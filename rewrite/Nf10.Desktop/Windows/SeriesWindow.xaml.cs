using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class SeriesWindow : Window
{
    private static readonly object OpenWindowsLock = new();
    private static readonly Dictionary<string, WeakReference<SeriesWindow>> OpenWindows =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IScraperService _scraperService;
    private readonly string _site;
    private readonly MangaDetails _details;
    private readonly IReadOnlyList<ChapterItem> _chapters;
    private CancellationTokenSource? _loadCts;
    private int _loadGeneration;
    private bool _isLoadingChapter;
    private bool _suppressChapterSelection;
    private ChapterItem? _pendingChapter;
    private readonly List<ReaderPageSlot> _readerPageSlots = new();
    private readonly SemaphoreSlim _readerHydrationGate = new(1, 1);
    private CancellationTokenSource? _readerRefillCts;
    private int _readerHydratedCount;
    private const int ReaderHydrationOverscan = 3;
    private const int ReaderReleaseDistance = 10;
    private bool _isClosed;
    private IReadOnlyList<Models.SeriesChapterRowVm> _chapterRows = [];
    private readonly Dictionary<string, Models.SeriesChapterRowVm> _chapterRowsById = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _bulkDownloadCts;
    private CancellationTokenSource? _chapterDownloadCts;
    private DateTime _lastDownloadProgressUiUtc = DateTime.MinValue;
    private string? _loadedReaderChapterId;
    private int _loadedReaderPageCount;
    private DateTime _lastReaderProgressPersistUtc = DateTime.MinValue;
    private readonly object _readerHistoryQueueGate = new();
    private readonly HashSet<string> _recordedReaderHistoryChapterIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingReaderHistoryChapterIds = new(StringComparer.OrdinalIgnoreCase);
    private const int SeriesPageHydrationConcurrency = 3;
    private const int SeriesPageDecodeWidth = 1000;

    public SeriesWindow(IScraperService scraperService, string site, MangaDetails details, IReadOnlyList<ChapterItem> chapters)
    {
        InitializeComponent();
        _scraperService = scraperService;
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        _site = site;
        _details = details;
        _chapters = SortChaptersNewestFirst(chapters);

        Loaded += OnLoaded;
        Closed += OnWindowClosed;
        ReaderScrollViewer.ScrollChanged += OnSeriesReaderScrollChanged;

        OfflineChapterService.Instance.DownloadStateChanged += OnDownloadStateChanged;
        OfflineChapterService.Instance.DownloadProgressChanged += OnDownloadProgressChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        if (!TryRegisterAsActiveWindow())
        {
            return;
        }

        BeginEntranceAnimations();

        UpdateWindowTitle();
        SeriesTitleText.Text = _details.Title;
        OfflineChapterService.Instance.UpdateSeriesTitle(_site, _details.Id, _details.Title);

        SeriesMetaText.Text = $"Source: {SiteNameHelper.FormatDisplayName(_details.Source)} | Chapters: {_chapters.Count}";

        var synopsis = string.IsNullOrWhiteSpace(_details.Description)
            ? "No synopsis available."
            : _details.Description.Trim();
        if (synopsis.Length > 230)
        {
            synopsis = synopsis[..230] + "...";
        }

        SeriesStatusText.Text = synopsis;

        var readSet = await LoadReadHistorySetAsync();
        if (_isClosed)
        {
            return;
        }

        PopulateChapters(readSet);
    }

    private static bool PrefersReducedMotion =>
        UserPreferencesService.Instance.ReduceMotion || !SystemParameters.ClientAreaAnimation;

    private void BeginEntranceAnimations()
    {
        if (PrefersReducedMotion)
        {
            Opacity = 1;
            DetailPanel.Opacity = 1;
            ReaderPanel.Opacity = 1;
            DetailPanelTranslate.Y = 0;
            ReaderPanelTranslate.Y = 0;
            return;
        }

        if (TryFindResource("WindowFadeIn") is Storyboard windowFadeIn)
        {
            windowFadeIn.Begin(this);
        }
        else
        {
            Opacity = 1;
        }

        if (TryFindResource("DetailPanelFadeIn") is Storyboard detailFadeIn)
        {
            detailFadeIn.Begin(this);
        }
        else
        {
            DetailPanel.Opacity = 1;
            DetailPanelTranslate.Y = 0;
        }

        if (TryFindResource("ReaderPanelFadeIn") is Storyboard readerFadeIn)
        {
            readerFadeIn.Begin(this);
        }
        else
        {
            ReaderPanel.Opacity = 1;
            ReaderPanelTranslate.Y = 0;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Closed -= OnWindowClosed;
        try { PersistSeriesReaderProgress(force: true); } catch { }
        _isClosed = true;

        ReaderScrollViewer.ScrollChanged -= OnSeriesReaderScrollChanged;
        ReaderScrollViewer.SizeChanged -= OnReaderScrollViewerSizeChanged;

        OfflineChapterService.Instance.DownloadStateChanged -= OnDownloadStateChanged;
        OfflineChapterService.Instance.DownloadProgressChanged -= OnDownloadProgressChanged;


        CancelAndClearCts(ref _loadCts);
        CancelAndClearCts(ref _bulkDownloadCts);
        CancelAndClearCts(ref _chapterDownloadCts);
        CancelAndClearCts(ref _readerRefillCts);

        ClearPageVisuals();
        _chapterRows = [];
        _chapterRowsById.Clear();

        UnregisterOpenWindow();
    }

    private static void CancelAndClearCts(ref CancellationTokenSource? field)
    {
        var previous = field;
        field = null;
        if (previous is null)
        {
            return;
        }

        try { previous.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000).ConfigureAwait(false);
                previous.Dispose();
            }
            catch
            {

            }
        });
    }

    private static void CancelAndReplaceCts(ref CancellationTokenSource? field, CancellationTokenSource replacement)
    {
        var previous = field;
        field = replacement;
        if (previous is null)
        {
            return;
        }

        try { previous.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000).ConfigureAwait(false);
                previous.Dispose();
            }
            catch
            {

            }
        });
    }

    private void ClearPageVisuals()
    {
        try
        {
            ResetPageContainers();
        }
        catch
        {

        }
    }

    private void ResetPageContainers()
    {
        foreach (var child in PagesPanel.Children.OfType<Border>())
        {
            if (child.Child is Image image)
            {
                image.BeginAnimation(UIElement.OpacityProperty, null);
                image.Source = null;
            }

            child.Child = null;
        }

        PagesPanel.Children.Clear();
        lock (_readerPageSlots)
        {
            _readerPageSlots.Clear();
        }

        Volatile.Write(ref _readerHydratedCount, 0);
        CancelAndClearCts(ref _readerRefillCts);
    }

    private static string BuildSeriesWindowKey(string site, string mangaId)
    {
        var normalizedSite = string.IsNullOrWhiteSpace(site) ? string.Empty : site.Trim();
        var normalizedMangaId = string.IsNullOrWhiteSpace(mangaId) ? string.Empty : mangaId.Trim();
        return $"{normalizedSite}|{normalizedMangaId}";
    }

    private bool TryRegisterAsActiveWindow()
    {
        var key = BuildSeriesWindowKey(_site, _details.Id);
        lock (OpenWindowsLock)
        {
            if (OpenWindows.TryGetValue(key, out var existingRef) &&
                existingRef.TryGetTarget(out var existing) &&
                !ReferenceEquals(existing, this))
            {
                existing.Activate();
                existing.Focus();

                Opacity = 0;
                Visibility = Visibility.Hidden;
                Close();
                return false;
            }

            OpenWindows[key] = new WeakReference<SeriesWindow>(this);
        }

        return true;
    }

    private void UnregisterOpenWindow()
    {
        var key = BuildSeriesWindowKey(_site, _details.Id);
        lock (OpenWindowsLock)
        {
            if (OpenWindows.TryGetValue(key, out var existingRef) &&
                existingRef.TryGetTarget(out var registered) &&
                ReferenceEquals(registered, this))
            {
                OpenWindows.Remove(key);
            }
        }
    }

    private static IReadOnlyList<ChapterItem> SortChaptersNewestFirst(IReadOnlyList<ChapterItem> chapters)
    {
        if (chapters.Count <= 1)
        {
            return chapters;
        }

        return chapters
            .OrderByDescending(ch => ReadingResumeHelper.ScoreChapter(ch.Id, ch.Name))
            .ThenByDescending(ch => ch.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private bool IsCurrentLoad(int loadGeneration, CancellationToken ct) =>
        !_isClosed && !ct.IsCancellationRequested && loadGeneration == _loadGeneration;

    private bool TryRunOnUiThread(Action action)
    {
        if (_isClosed)
        {
            return false;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosed)
                    {
                        return;
                    }

                    try
                    {
                        action();
                    }
                    catch (InvalidOperationException)
                    {

                    }
                });
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (TaskCanceledException)
            {
                return false;
            }
        }

        if (_isClosed)
        {
            return false;
        }

        try
        {
            action();
            return true;
        }
        catch (InvalidOperationException)
        {

            return false;
        }
    }

    private async Task RunOnUiThreadAsync(Action action)
    {
        if (_isClosed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            if (!_isClosed)
            {
                try
                {
                    action();
                }
                catch (InvalidOperationException)
                {

                }
            }

            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed)
            {
                return;
            }

            try
            {
                action();
            }
            catch (InvalidOperationException)
            {

            }
        });
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject element)
    {
        var current = element;
        while (current is not null)
        {
            if (current is ScrollViewer scrollViewer)
            {
                return scrollViewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void ResetReaderScrollPosition()
    {
        if (ReaderScrollViewer is not null)
        {
            ReaderScrollViewer.ScrollToVerticalOffset(0);
            return;
        }

        var scrollViewer = FindAncestorScrollViewer(PagesPanel);
        scrollViewer?.ScrollToVerticalOffset(0);
    }

    private void OnSeriesReaderScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_isClosed && Math.Abs(e.VerticalChange) >= 0.5)
        {
            QueueReaderRefill();
        }

        if (_isClosed || _isLoadingChapter || Math.Abs(e.VerticalChange) < 0.5)
        {
            return;
        }

        PersistSeriesReaderProgress(force: false);
    }

    private void PersistSeriesReaderProgress(bool force)
    {
        var chapterId = _loadedReaderChapterId;
        if (_isClosed
            || string.IsNullOrWhiteSpace(chapterId)
            || _loadedReaderPageCount <= 0
            || ReaderScrollViewer is null
            || PagesPanel is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (!force && (now - _lastReaderProgressPersistUtc).TotalMilliseconds < 450)
        {
            return;
        }

        try
        {
            var pages = PagesPanel.Children.OfType<FrameworkElement>().ToList();
            if (pages.Count == 0)
            {
                return;
            }

            var viewportHeight = ReaderScrollViewer.ViewportHeight > 0
                ? ReaderScrollViewer.ViewportHeight
                : 800;
            var focusY = viewportHeight * 0.35;
            var selectedIndex = 0;
            var selectedTop = 0d;
            var selectedHeight = 1d;
            var bestDistance = double.MaxValue;

            for (var index = 0; index < pages.Count; index++)
            {
                var page = pages[index];
                var top = page.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
                var height = page.ActualHeight > 1
                    ? page.ActualHeight
                    : (page.Height > 1 ? page.Height : 600);
                var distance = focusY < top
                    ? top - focusY
                    : focusY > top + height
                        ? focusY - (top + height)
                        : 0;
                if (distance >= bestDistance)
                {
                    continue;
                }

                selectedIndex = index;
                selectedTop = top;
                selectedHeight = Math.Max(1, height);
                bestDistance = distance;
                if (distance <= 0)
                {
                    break;
                }
            }

            var pageFraction = ReadingResumeHelper.SanitizePageFraction(
                (focusY - selectedTop) / selectedHeight);
            var extentHeight = ReaderScrollViewer.ExtentHeight;
            var scrollFraction = extentHeight > 1 && double.IsFinite(extentHeight)
                ? ReadingResumeHelper.SanitizePageFraction(ReaderScrollViewer.VerticalOffset / extentHeight)
                : 0;

            _lastReaderProgressPersistUtc = now;
            ReadingProgressService.Instance.Save(
                _site,
                _details.Id,
                chapterId,
                selectedIndex,
                pageFraction,
                _loadedReaderPageCount,
                scrollFraction);
            QueueSeriesReadHistoryPersistence(chapterId);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series.reader", $"Could not persist reader progress: {ex.Message}");
        }
    }

    private void QueueSeriesReadHistoryPersistence(string chapterId)
    {
        if (string.IsNullOrWhiteSpace(chapterId))
        {
            return;
        }

        chapterId = chapterId.Trim();
        lock (_readerHistoryQueueGate)
        {
            if (_recordedReaderHistoryChapterIds.Contains(chapterId)
                || !_pendingReaderHistoryChapterIds.Add(chapterId))
            {
                return;
            }
        }

        var site = _site.Trim();
        var mangaId = _details.Id?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            lock (_readerHistoryQueueGate)
            {
                _pendingReaderHistoryChapterIds.Remove(chapterId);
            }
            return;
        }

        var chapterName = _chapters.FirstOrDefault(ch =>
            string.Equals(ch.Id, chapterId, StringComparison.OrdinalIgnoreCase))?.Name ?? chapterId;
        var historyEpoch = Volatile.Read(ref MainWindow.ReadHistoryEpoch);
        var cloudOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();

        _ = Task.Run(async () =>
        {
            var added = false;
            var persistedLocally = false;
            try
            {
                var root = ProjectPaths.ResolveRepoRoot();
                ProjectPaths.EnsureDataLayout(root);
                var path = ProjectPaths.ReadHistoryPath(root);
                lock (MainWindow.ReadHistoryFileGate)
                {
                    if (historyEpoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
                    {
                        return;
                    }

                    var history = ReadHistoryStorage.TryRead(path, out var loaded)
                        ? loaded
                        : new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                    var key = $"{site}|{mangaId}";
                    if (!history.TryGetValue(key, out var entries))
                    {
                        entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        history[key] = entries;
                    }

                    added = entries.Add(chapterId);
                    if (added)
                    {
                        AtomicFileWriter.WriteJsonAtomic(
                            path,
                            ReadHistoryStorage.ToSerializable(history.Select(static pair =>
                                new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value))),
                            new System.Text.Json.JsonSerializerOptions { WriteIndented = true },
                            createBackup: true);
                    }

                    persistedLocally = true;
                }

                lock (_readerHistoryQueueGate)
                {
                    _pendingReaderHistoryChapterIds.Remove(chapterId);
                    _recordedReaderHistoryChapterIds.Add(chapterId);
                }

                if (!added)
                {
                    return;
                }

                MainWindow.NotifyReadHistoryPersisted();
                if (cloudOwner is null)
                {
                    return;
                }

                if (!await ConnectivityService.Instance.IsInternetAvailableAsync().ConfigureAwait(false))
                {
                    await OfflineSyncQueue.Instance.EnqueueReadHistoryAsync(
                        site, mangaId, chapterId, chapterName, cloudOwner.Value).ConfigureAwait(false);
                    return;
                }

                await OfflineSyncQueue.Instance.EnqueueReadHistoryAsync(
                    site, mangaId, chapterId, chapterName, cloudOwner.Value).ConfigureAwait(false);
                OfflineSyncQueue.Instance.RequestSyncIfReady();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("series.history", $"Could not persist chapter history: {ex.Message}");
            }
            finally
            {
                if (!persistedLocally)
                {
                    lock (_readerHistoryQueueGate)
                    {
                        _pendingReaderHistoryChapterIds.Remove(chapterId);
                    }
                }
            }
        });
    }

    private void SelectChapterInList(ChapterItem chapter)
    {
        if (_isClosed || !ChaptersList.IsLoaded || chapter is null)
        {
            return;
        }

        if (!_chapterRowsById.TryGetValue(chapter.Id, out var row))
        {
            return;
        }

        _suppressChapterSelection = true;
        try
        {
            ChaptersList.SelectedItem = row;
            ChaptersList.ScrollIntoView(row);
        }
        finally
        {
            _suppressChapterSelection = false;
        }
    }

    private void UpdateWindowTitle(ChapterItem? chapter = null)
    {
        if (_isClosed || !IsLoaded)
        {
            return;
        }

        Title = chapter is null
            ? _details.Title
            : $"{_details.Title} - {FormatChapterDisplayName(chapter)}";
    }

    private void SetReaderPanelVisible(bool visible)
    {
        if (_isClosed || !IsLoaded)
        {
            return;
        }

        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ChapterTitleText.Visibility = visibility;
        ReaderScrollViewer.Visibility = visibility;
    }

    private static string FormatChapterDisplayName(ChapterItem chapter)
    {
        if (!string.IsNullOrWhiteSpace(chapter.Name))
        {
            return chapter.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(chapter.Id)
            ? "Untitled chapter"
            : $"Chapter {chapter.Id}";
    }

    private void PopulateChapters(HashSet<string>? readSet)
    {
        ChaptersList.SelectedItem = null;
        ChaptersList.ItemsSource = null;
        _chapterRows = [];
        _chapterRowsById.Clear();

        if (_chapters.Count == 0)
        {
            ChaptersEmptyState.Visibility = Visibility.Visible;
            ChaptersList.Visibility = Visibility.Collapsed;
            ChaptersList.ItemsSource = _chapterRows;
            ReadFirstButton.IsEnabled = false;
            DownloadAllButton.IsEnabled = false;
            return;
        }

        ChaptersEmptyState.Visibility = Visibility.Collapsed;
        ChaptersList.Visibility = Visibility.Visible;
        var downloadedIds = OfflineChapterService.Instance.GetDownloadedChapterIdSet(_site, _details.Id);

        var seriesProgress = ReadingProgressService.Instance.TryGet(_site, _details.Id);
        var rows = new List<Models.SeriesChapterRowVm>(_chapters.Count);
        foreach (var ch in _chapters)
        {
            var isDownloaded = downloadedIds.Contains(ch.Id);

            var isResumeChapter = seriesProgress is not null
                && string.Equals(seriesProgress.ChapterId, ch.Id, StringComparison.OrdinalIgnoreCase);
            var isFullyRead = readSet is not null && readSet.Contains(ch.Id) && !isResumeChapter;
            if (isResumeChapter && seriesProgress is not null)
            {
                var nearEnd = seriesProgress.PageCount > 0
                    && (seriesProgress.PageIndex + seriesProgress.PageFraction) >= seriesProgress.PageCount - 0.15;
                isFullyRead = nearEnd && readSet is not null && readSet.Contains(ch.Id);
            }
            else if (readSet is not null && readSet.Contains(ch.Id))
            {
                isFullyRead = true;
            }

            var percent = ReadingResumeHelper.ComputeChapterReadPercent(
                isFullyRead,
                isResumeChapter,
                seriesProgress?.PageIndex ?? 0,
                seriesProgress?.PageFraction ?? 0,
                seriesProgress?.PageCount ?? 0);
            var badgeText = ReadingResumeHelper.FormatChapterReadBadge(percent, isFullyRead, isResumeChapter);
            var row = new Models.SeriesChapterRowVm(ch, FormatChapterDisplayName(ch), string.Empty, string.Empty)
            {
                IsDownloaded = isDownloaded,
                IsRead = isFullyRead,
                ReadProgressText = badgeText,
                ReadProgressToolTip = ReadingResumeHelper.FormatChapterReadBadgeToolTip(badgeText, isResumeChapter),
            };
            rows.Add(row);
            if (!string.IsNullOrWhiteSpace(ch.Id))
            {
                _chapterRowsById[ch.Id] = row;
            }
        }

        _chapterRows = rows;
        ChaptersList.ItemsSource = _chapterRows;

        ReadFirstButton.IsEnabled = _chapters.Count > 0;
        DownloadAllButton.IsEnabled = _chapters.Count > 0;
        UpdateReadFirstButtonLabel(seriesProgress, readSet);
    }

    private Task<HashSet<string>> LoadReadHistorySetAsync()
    {
        var site = _site;
        var mangaId = _details.Id;
        return Task.Run(() => LoadReadHistorySet(site, mangaId));
    }

    internal static HashSet<string> LoadReadHistorySet(string site, string mangaId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            return result;
        }

        try
        {
            var path = ProjectPaths.ReadHistoryPath(ProjectPaths.ResolveRepoRoot());
            string json;
            lock (MainWindow.ReadHistoryFileGate)
            {
                if (!BoundedFileReader.TryReadUtf8Text(path, ReadHistoryStorage.MaxFileBytes, out json))
                {
                    return result;
                }
            }

            return ExtractReadHistorySet(json, site, mangaId);
        }
        catch
        {
            return result;
        }
    }

    internal static HashSet<string> ExtractReadHistorySet(string json, string site, string mangaId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)
            || string.IsNullOrWhiteSpace(site)
            || string.IsNullOrWhiteSpace(mangaId))
        {
            return result;
        }

        var history = ReadHistoryStorage.Parse(json);
        var primaryKey = $"{site.Trim()}|{mangaId.Trim()}";
        if (history.TryGetValue(primaryKey, out var primary))
        {
            return new HashSet<string>(primary, StringComparer.OrdinalIgnoreCase);
        }

        var legacyKey = $"{site.Trim()}_{mangaId.Trim()}";
        if (history.TryGetValue(legacyKey, out var legacy))
        {
            return new HashSet<string>(legacy, StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    private void UpdateReadFirstButtonLabel(
        ReadingProgressService.ProgressEntry? progress,
        HashSet<string>? readSet)
    {
        try
        {
            var hasProgress = (progress is not null && !string.IsNullOrWhiteSpace(progress.ChapterId))
                || readSet is { Count: > 0 };
            ReadFirstButton.Content = ReadingResumeHelper.FormatSeriesContinueButtonLabel(hasProgress);

            if (progress is not null && !string.IsNullOrWhiteSpace(progress.ChapterId))
            {
                var dest = ReadingResumeHelper.FormatContinueDestination(
                    progress.ChapterId,
                    progress.PageIndex,
                    progress.PageFraction,
                    progress.PageCount);
                ReadFirstButton.ToolTip = $"Continue from {dest}";
                return;
            }

            if (readSet is { Count: > 0 })
            {
                var lastId = ReadingResumeHelper.ResolveHistoryLabelChapterId(null, readSet);
                ReadFirstButton.ToolTip =
                    $"Continue from {ReadingResumeHelper.FormatContinueDestination(lastId, 0, 0, 0)}";
                return;
            }

            ReadFirstButton.ToolTip = "Open the first chapter";
        }
        catch
        {
            try
            {
                ReadFirstButton.Content = "First Chapter";
                ReadFirstButton.ToolTip = "Open the first chapter";
            }
            catch { }
        }
    }

    private void OnDownloadButtonPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {


        if (sender is not Button { Tag: ChapterItem ch })
        {
            return;
        }

        e.Handled = true;
        PerformChapterDownloadToggle(ch);
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChapterItem ch }) return;
        e.Handled = true;


        PerformChapterDownloadToggle(ch);
    }

    private void PerformChapterDownloadToggle(ChapterItem ch)
    {
        var isDownloaded = OfflineChapterService.Instance.HasChapter(_site, _details.Id, ch.Id);
        if (isDownloaded) return;

        var active = OfflineDownloadQueue.Instance.Snapshot()
            .FirstOrDefault(j =>
                j.IsActive &&
                string.Equals(j.Site, _site, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.MangaId, _details.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.ChapterId, ch.Id, StringComparison.OrdinalIgnoreCase));
        if (active is not null)
        {
            OfflineDownloadQueue.Instance.Cancel(active.JobId);
            UpdateDownloadRowState(ch.Id, isDownloaded: false, isDownloading: false);
            return;
        }

        OfflineDownloadQueue.Instance.Configure(_scraperService);
        var added = OfflineDownloadQueue.Instance.EnqueueChapter(_site, _details, ch);
        if (added > 0)
        {
            UpdateDownloadRowState(ch.Id, isDownloaded: false, isDownloading: true, progressText: "...");
        }
    }

    private void OnDownloadStateChanged(string site, string mangaId, string chapterId, string state)
    {
        if (_isClosed)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed
                || !string.Equals(_site, site, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_details.Id, mangaId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            UpdateDownloadRowState(
                chapterId,
                isDownloaded: string.Equals(state, "Complete", StringComparison.OrdinalIgnoreCase),
                isDownloading: !string.Equals(state, "Complete", StringComparison.OrdinalIgnoreCase),
                progressText: "...");
        });
    }

    private void OnDownloadProgressChanged(string site, string mangaId, string chapterId, double progress)
    {
        if (_isClosed)
        {
            return;
        }


        var now = DateTime.UtcNow;
        if ((now - _lastDownloadProgressUiUtc).TotalMilliseconds < 120 && progress < 0.999)
        {
            return;
        }

        _lastDownloadProgressUiUtc = now;

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed
                || !string.Equals(_site, site, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_details.Id, mangaId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            UpdateDownloadRowState(chapterId, isDownloaded: false, isDownloading: true, progressText: $"{(int)(progress * 100)}%");
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void UpdateDownloadRowState(string chapterId, bool isDownloaded, bool isDownloading, string progressText = "")
    {
        if (_isClosed || !IsLoaded || !_chapterRowsById.TryGetValue(chapterId, out var row))
        {
            return;
        }

        row.IsDownloaded = isDownloaded;
        row.IsDownloading = isDownloading && !isDownloaded;
        row.ProgressText = row.IsDownloading ? progressText : string.Empty;
    }

    private void OnDownloadAllClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_details is null || _chapters.Count == 0) return;

        var seriesActive = OfflineDownloadQueue.Instance.Snapshot()
            .Count(j =>
                j.IsActive &&
                string.Equals(j.Site, _site, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.MangaId, _details.Id, StringComparison.OrdinalIgnoreCase));
        if (seriesActive > 0)
        {
            var stop = Nf10.Desktop.Controls.DarkMessageBox.Show(
                this,
                "Downloads in progress",
                $"{seriesActive} download(s) already queued for this series. Cancel them?",
                "Cancel downloads", "Keep going");
            if (stop == "Cancel downloads")
            {
                OfflineDownloadQueue.Instance.CancelSeries(_site, _details.Id);
            }
            return;
        }

        var missing = _chapters
            .Where(ch => !OfflineChapterService.Instance.HasChapter(_site, _details.Id, ch.Id))
            .ToList();
        if (missing.Count == 0)
        {
            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Bulk Download", "All chapters are already downloaded.", "OK");
            return;
        }

        if (OfflineStorageService.Instance.HasLowFreeSpace())
        {
            Nf10.Desktop.Controls.DarkMessageBox.Show(
                this,
                "Low disk space",
                "Less than 1 GB free. Free some space before bulk downloading.",
                "OK");
            return;
        }

        var confirm = Nf10.Desktop.Controls.DarkMessageBox.Show(
            this,
            "Bulk Download",
            $"Queue {missing.Count} chapter(s) of \"{_details.Title}\"?",
            "Yes", "No");
        if (confirm != "Yes") return;

        OfflineDownloadQueue.Instance.Configure(_scraperService);
        OfflineDownloadQueue.Instance.EnqueueMany(_site, _details, missing);
        foreach (var ch in missing)
        {
            UpdateDownloadRowState(ch.Id, isDownloaded: false, isDownloading: true, progressText: "...");
        }
    }

    private async void OnReadFirstClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_chapters.Count == 0)
            {
                return;
            }

            var ordered = _chapters
                .OrderBy(ch => ReadingResumeHelper.ScoreChapter(ch.Id, ch.Name))
                .ThenBy(ch => ch.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var progress = ReadingProgressService.Instance.TryGet(_site, _details.Id);
            var readSet = await LoadReadHistorySetAsync();

            var continueId = ReadingResumeHelper.ResolveContinueChapterId(
                ordered.Select(c => c.Id).ToList(),
                progress?.ChapterId,
                readSet);
            var target = ordered.FirstOrDefault(c =>
                             string.Equals(c.Id, continueId, StringComparison.OrdinalIgnoreCase))
                         ?? ordered[0];

            int? resumePage = null;
            double resumeFraction = 0;
            double resumeChapterFraction = 0;
            if (progress is not null
                && string.Equals(progress.ChapterId, target.Id, StringComparison.OrdinalIgnoreCase))
            {
                resumePage = progress.PageIndex;
                resumeFraction = progress.PageFraction;
                resumeChapterFraction = progress.ChapterScrollFraction;
            }

            if (_isLoadingChapter)
            {
                _pendingChapter = target;
                ShowPendingChapterUi(target);
                return;
            }

            await LoadChapterAsync(target, resumePage, resumeFraction, resumeChapterFraction);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.series_window", "OnReadFirstClick failed.", ex);
        }
    }

    private async void OnChapterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (_suppressChapterSelection)
            {
                return;
            }

            if (ChaptersList.SelectedItem is not Models.SeriesChapterRowVm { Chapter: var chapter })
            {
                return;
            }

            if (_isLoadingChapter)
            {
                _pendingChapter = chapter;
                ShowPendingChapterUi(chapter);
                return;
            }

            await LoadChapterAsync(chapter);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.series_window", "OnChapterSelectionChanged failed.", ex);
        }
    }

    private async Task LoadChapterAsync(
        ChapterItem chapter,
        int? resumePageIndex = null,
        double resumePageFraction = 0,
        double resumeChapterScrollFraction = 0)
    {
        if (_isClosed)
        {
            return;
        }


        var loadCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        CancelAndReplaceCts(ref _loadCts, loadCts);
        var ct = loadCts.Token;
        var loadGeneration = ++_loadGeneration;

        var wantsPanelResume = resumePageIndex is int rIdx
            && (rIdx > 0
                || ReadingResumeHelper.SanitizePageFraction(resumePageFraction) > 0.02
                || ReadingResumeHelper.SanitizePageFraction(resumeChapterScrollFraction) > 0.02);
        var resumePage = resumePageIndex is int pi
            ? ReadingResumeHelper.SanitizePageIndex(pi)
            : 0;
        var resumeFraction = ReadingResumeHelper.SanitizePageFraction(resumePageFraction);
        var resumeChapterFraction = ReadingResumeHelper.SanitizePageFraction(resumeChapterScrollFraction);

        _isLoadingChapter = true;

        SetLoadingUiState(enabled: true);
        ReadFirstButton.IsEnabled = false;

        try
        {
            if (!IsCurrentLoad(loadGeneration, ct))
            {
                return;
            }

            await RunOnUiThreadAsync(() =>
            {
                _loadedReaderChapterId = null;
                _loadedReaderPageCount = 0;
                UpdateWindowTitle(chapter);
                SetReaderPanelVisible(true);
                ChapterTitleText.Text = FormatChapterDisplayName(chapter);
                ReaderStatusText.Text = "Loading chapter pages...";

                ResetPageContainers();

                ShowChapterLoadingShimmers();
                ResetReaderScrollPosition();
            });

            ChapterContent content;
            if (OfflineChapterService.Instance.TryGetChapterContent(_site, _details.Id, chapter.Id, out var offlineContent))
            {
                var root = ProjectPaths.ResolveRepoRoot();
                var resolvedUrls = new List<string>(offlineContent.PageUrls.Count);
                foreach (var page in offlineContent.PageUrls)
                {
                    if (!IsCurrentLoad(loadGeneration, ct))
                    {
                        return;
                    }

                    if (ChapterPageUriResolver.TryResolve(root, page, out var resolvedUri))
                    {
                        resolvedUrls.Add(resolvedUri);
                    }
                }

                if (!IsCurrentLoad(loadGeneration, ct))
                {
                    return;
                }

                if (resolvedUrls.Count == 0)
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        ReaderStatusText.Text = "Offline chapter files could not be resolved.";
                    });
                    return;
                }

                if (resolvedUrls.Count != offlineContent.PageUrls.Count)
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        ReaderStatusText.Text = $"Offline chapter incomplete ({resolvedUrls.Count}/{offlineContent.PageUrls.Count} pages). Re-download to read.";
                    });
                    return;
                }

                content = new ChapterContent
                {
                    MangaId = offlineContent.MangaId,
                    ChapterId = offlineContent.ChapterId,
                    PageUrls = resolvedUrls
                };
            }
            else
            {
                content = await _scraperService.GetChapterContentAsync(_site, _details.Id, chapter.Id, cancellationToken: ct);
            }

            if (!IsCurrentLoad(loadGeneration, ct))
            {
                return;
            }

            var pageUrls = content.PageUrls;
            if (pageUrls is null || pageUrls.Count == 0)
            {
                await RunOnUiThreadAsync(() =>
                {
                    ReaderStatusText.Text = "No pages were found for this chapter.";
                });
                return;
            }

            var rootPath = ProjectPaths.ResolveRepoRoot();
            var slots = new List<ReaderPageSlot>();
            var pageIndex = 0;
            foreach (var pageUrl in pageUrls)
            {
                if (!IsCurrentLoad(loadGeneration, ct))
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(pageUrl))
                {
                    continue;
                }

                var resolvedUri = ChapterPageUriResolver.TryResolve(rootPath, pageUrl, out var localUri)
                    ? localUri
                    : pageUrl.Trim();

                var container = CreatePageContainer(pageIndex);
                var slot = new ReaderPageSlot { Container = container, Url = resolvedUri, Index = pageIndex };
                container.Tag = slot;
                slots.Add(slot);
                pageIndex++;
            }

            if (!IsCurrentLoad(loadGeneration, ct))
            {
                return;
            }

            if (slots.Count == 0)
            {
                await RunOnUiThreadAsync(() =>
                {
                    ReaderStatusText.Text = "No valid page URLs were found for this chapter.";
                });
                return;
            }

            await RunOnUiThreadAsync(() =>
            {
                PagesPanel.Children.Clear();
                lock (_readerPageSlots)
                {
                    _readerPageSlots.Clear();
                    _readerPageSlots.AddRange(slots);
                }

                Volatile.Write(ref _readerHydratedCount, 0);
                foreach (var slot in slots)
                {

                    PagesPanel.Children.Add(slot.Container);
                }

                ResetReaderScrollPosition();
                ReaderStatusText.Text = $"Loading pages 0/{slots.Count}...";
            });

            var initialWindow = await GetReaderHydrationWindowAsync(ReaderHydrationOverscan).ConfigureAwait(false);
            if (!IsCurrentLoad(loadGeneration, ct))
            {
                return;
            }

            var loaded = await HydrateReaderSlotsAsync(initialWindow, ct, loadGeneration).ConfigureAwait(false);
            if (!IsCurrentLoad(loadGeneration, ct))
            {
                return;
            }

            await RunOnUiThreadAsync(() =>
            {
                if (wantsPanelResume)
                {
                    TryApplySeriesPanelResume(slots.Count, resumePage, resumeFraction, resumeChapterFraction);
                }
                else
                {
                    ResetReaderScrollPosition();
                }

                ReaderStatusText.Text = loaded == slots.Count
                    ? $"Loaded {loaded} pages."
                    : $"Loaded {loaded}/{slots.Count} nearby pages; the rest load as you scroll.";

                _loadedReaderChapterId = chapter.Id?.Trim();
                _loadedReaderPageCount = slots.Count;
                PersistSeriesReaderProgress(force: true);
            });


            if (wantsPanelResume && IsCurrentLoad(loadGeneration, ct) && !_isClosed)
            {
                foreach (var delayMs in new[] { 250, 700 })
                {
                    try
                    {
                        await Task.Delay(delayMs, ct).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (!IsCurrentLoad(loadGeneration, ct) || _isClosed)
                    {
                        return;
                    }

                    await RunOnUiThreadAsync(() =>
                    {
                        if (!IsCurrentLoad(loadGeneration, ct) || _isClosed)
                        {
                            return;
                        }

                        TryApplySeriesPanelResume(slots.Count, resumePage, resumeFraction, resumeChapterFraction);
                        PersistSeriesReaderProgress(force: true);
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (loadGeneration == _loadGeneration && !_isClosed)
            {
                await RunOnUiThreadAsync(() =>
                {
                    ReaderStatusText.Text = "The chapter request timed out. Try again in a moment.";
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("series.reader", "Failed to load chapter content.", ex);
            if (IsCurrentLoad(loadGeneration, ct))
            {
                await RunOnUiThreadAsync(() =>
                {
                    ReaderStatusText.Text = "Failed to load this chapter. Please try again.";
                });
            }
        }
        finally
        {
            if (loadGeneration == _loadGeneration)
            {
                _isLoadingChapter = false;
                if (!_isClosed)
                {
                    SetLoadingUiState(enabled: true);
                }

                var next = _pendingChapter;
                _pendingChapter = null;
                if (!_isClosed)
                {
                    HidePendingChapterUi();
                    SelectChapterInList(chapter);
                }

                if (next is not null && !_isClosed
                    && !string.Equals(next.Id, chapter.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _ = LoadQueuedChapterAsync(next);
                }
            }
        }
    }


    private void TryApplySeriesPanelResume(
        int pageCount,
        int resumePageIndex,
        double resumePageFraction,
        double resumeChapterScrollFraction)
    {
        if (_isClosed || ReaderScrollViewer is null || PagesPanel is null)
        {
            return;
        }

        try
        {
            ReaderScrollViewer.UpdateLayout();
            PagesPanel.UpdateLayout();

            var targetOffset = double.NaN;
            var extent = ReaderScrollViewer.ExtentHeight;
            var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 0;
            var totalH = extent > 1 ? extent : 0;

            if (resumeChapterScrollFraction > 0.02 && totalH > 1)
            {
                targetOffset = Math.Max(0, totalH * resumeChapterScrollFraction);
                if (viewport > 0)
                {
                    targetOffset = Math.Max(0, targetOffset - viewport * 0.12);
                }
            }
            else if (pageCount > 0 && PagesPanel.Children.Count > 0)
            {
                var idx = Math.Min(Math.Max(0, resumePageIndex), PagesPanel.Children.Count - 1);
                if (PagesPanel.Children[idx] is FrameworkElement page)
                {
                    page.UpdateLayout();
                    var top = page.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y
                              + ReaderScrollViewer.VerticalOffset;
                    var h = page.ActualHeight > 1 ? page.ActualHeight
                        : (page.Height > 1 ? page.Height : 600);
                    targetOffset = top + (h * resumePageFraction);
                }
            }

            if (!double.IsFinite(targetOffset) || targetOffset < 0)
            {
                return;
            }

            var max = ReaderScrollViewer.ScrollableHeight;
            if (double.IsFinite(max) && max > 0)
            {
                targetOffset = Math.Min(targetOffset, max);
            }

            ReaderScrollViewer.ScrollToVerticalOffset(targetOffset);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series.reader", $"Series panel resume failed: {ex.Message}");
        }
    }

    private void SetLoadingUiState(bool enabled)
    {
        if (_isClosed || !IsLoaded)
        {
            return;
        }

        ReadFirstButton.IsEnabled = enabled && _chapters.Count > 0;
        ChaptersList.IsEnabled = enabled;
    }

    private void ShowChapterLoadingShimmers()
    {
        if (_isClosed || PagesPanel is null)
        {
            return;
        }

        PagesPanel.Children.Clear();

        var width = Math.Max(280, ReaderScrollViewer?.ViewportWidth > 40
            ? ReaderScrollViewer.ViewportWidth - 24
            : 420);
        var skeleton = DashboardCardFactory.CreateReaderPageSkeleton(
            width,
            statusText: "Loading chapter…",
            aspect: 1.2);
        PagesPanel.Children.Add(skeleton);
    }

    private static Border CreatePageContainer(int pageIndex)
    {
        var b = new Border
        {
            Height = double.NaN,
            MinHeight = 160,
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(0),
            ClipToBounds = true,
            Child = CreatePagePlaceholderContent(pageIndex),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        b.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
        return b;
    }

    private static TextBlock CreatePagePlaceholderContent(int pageIndex)
    {
        var tb = new TextBlock
        {
            Text = $"Loading page {pageIndex + 1}…",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0, 90, 0, 90),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        return tb;
    }

    private async Task<int> HydrateReaderSlotsAsync(
        IReadOnlyList<ReaderPageSlot> candidates,
        CancellationToken ct,
        int loadGeneration)
    {
        var work = new List<ReaderPageSlot>();
        lock (_readerPageSlots)
        {
            foreach (var slot in candidates)
            {
                if (slot.Failed || slot.Hydrated || slot.Loading)
                {
                    continue;
                }

                slot.Loading = true;
                work.Add(slot);
            }
        }

        if (work.Count == 0)
        {
            return Volatile.Read(ref _readerHydratedCount);
        }

        await _readerHydrationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var parallelism = Math.Clamp(SeriesPageHydrationConcurrency, 1, work.Count);
            try
            {
                await Parallel.ForEachAsync(
                    work,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = parallelism,
                        CancellationToken = ct,
                    },
                    async (slot, token) =>
                    {
                        if (!IsCurrentLoad(loadGeneration, token))
                        {
                            MarkSlotIdle(slot);
                            return;
                        }

                        try
                        {
                            var bitmap = await ImageCacheService.Instance
                                .GetBitmapAsync(slot.Url, SeriesPageDecodeWidth, token)
                                .ConfigureAwait(false);

                            if (!IsCurrentLoad(loadGeneration, token))
                            {
                                MarkSlotIdle(slot);
                                return;
                            }

                            if (bitmap is null)
                            {
                                await RunOnUiThreadAsync(() => MarkSlotFailed(slot)).ConfigureAwait(false);
                                return;
                            }

                            var reportHydrated = 0;
                            var shouldReport = false;
                            await RunOnUiThreadAsync(() =>
                            {
                                if (!IsCurrentLoad(loadGeneration, token))
                                {
                                    MarkSlotIdle(slot);
                                    return;
                                }

                                AttachSlotBitmap(slot, bitmap);
                                if (slot.Counted)
                                {
                                    return;
                                }

                                slot.Counted = true;
                                reportHydrated = Interlocked.Increment(ref _readerHydratedCount);
                                shouldReport = true;
                            }).ConfigureAwait(false);

                            if (shouldReport)
                            {
                                await ReportReaderHydrationProgressAsync(reportHydrated, loadGeneration, token).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            MarkSlotIdle(slot);
                        }
                        catch (Exception ex)
                        {
                            MarkSlotIdle(slot);
                            if (!IsCurrentLoad(loadGeneration, token))
                            {
                                return;
                            }

                            AppLogger.Warn("series.reader", $"Image load failed for {slot.Url}: {ex.Message}");
                            await RunOnUiThreadAsync(() =>
                            {
                                if (IsCurrentLoad(loadGeneration, token))
                                {
                                    MarkSlotFailed(slot);
                                }
                            }).ConfigureAwait(false);
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        finally
        {
            try { _readerHydrationGate.Release(); } catch { }
        }

        return Volatile.Read(ref _readerHydratedCount);
    }

    private async Task<List<ReaderPageSlot>> GetReaderHydrationWindowAsync(int overscan)
    {
        var window = new List<ReaderPageSlot>();
        await RunOnUiThreadAsync(() =>
        {
            window = ComputeReaderHydrationWindow(overscan);
        }).ConfigureAwait(false);
        return window;
    }

    private List<ReaderPageSlot> ComputeReaderHydrationWindow(int overscan)
    {
        var window = new List<ReaderPageSlot>();
        List<ReaderPageSlot> snapshot;
        lock (_readerPageSlots)
        {
            snapshot = _readerPageSlots.ToList();
        }

        if (snapshot.Count == 0 || ReaderScrollViewer is null)
        {
            return window;
        }

        try
        {
            ReaderScrollViewer.UpdateLayout();
            var viewportHeight = ReaderScrollViewer.ViewportHeight > 0
                ? ReaderScrollViewer.ViewportHeight
                : 800;
            var first = -1;
            var last = -1;
            for (var i = 0; i < snapshot.Count; i++)
            {
                var container = snapshot[i].Container;
                double top;
                try
                {
                    top = container.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                var height = container.ActualHeight > 1 ? container.ActualHeight : 400;
                if (top + height >= 0 && top <= viewportHeight)
                {
                    if (first < 0)
                    {
                        first = i;
                    }

                    last = i;
                }
                else if (first >= 0 && top > viewportHeight)
                {
                    break;
                }
            }

            if (first < 0)
            {
                first = 0;
                last = Math.Min(snapshot.Count - 1, 5);
            }

            first = Math.Max(0, first - overscan);
            last = Math.Min(snapshot.Count - 1, last + overscan);
            for (var i = first; i <= last; i++)
            {
                window.Add(snapshot[i]);
            }
        }
        catch (InvalidOperationException)
        {
        }

        return window;
    }

    private void QueueReaderRefill()
    {
        if (_isClosed)
        {
            return;
        }

        lock (_readerPageSlots)
        {
            if (_readerPageSlots.Count == 0)
            {
                return;
            }
        }

        CancelAndReplaceCts(ref _readerRefillCts, new CancellationTokenSource());
        var debounce = _readerRefillCts!.Token;
        var loadGeneration = _loadGeneration;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(140, debounce).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (debounce.IsCancellationRequested || _isClosed)
            {
                return;
            }

            try
            {
                await RefillReaderHydrationAsync(loadGeneration).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Warn("series.reader", $"Reader refill failed: {ex.Message}");
            }
        });
    }

    private async Task RefillReaderHydrationAsync(int loadGeneration)
    {
        var loadCts = _loadCts;
        if (loadCts is null)
        {
            return;
        }

        var ct = loadCts.Token;
        if (!IsCurrentLoad(loadGeneration, ct))
        {
            return;
        }

        var window = await GetReaderHydrationWindowAsync(ReaderHydrationOverscan).ConfigureAwait(false);
        if (!IsCurrentLoad(loadGeneration, ct) || _isClosed)
        {
            return;
        }

        await RunOnUiThreadAsync(() =>
        {
            if (IsCurrentLoad(loadGeneration, ct) && !_isClosed)
            {
                ReleaseDistantReaderPages();
            }
        }).ConfigureAwait(false);

        if (!IsCurrentLoad(loadGeneration, ct))
        {
            return;
        }

        await HydrateReaderSlotsAsync(window, ct, loadGeneration).ConfigureAwait(false);
    }

    private void ReleaseDistantReaderPages()
    {
        List<ReaderPageSlot> snapshot;
        lock (_readerPageSlots)
        {
            snapshot = _readerPageSlots.ToList();
        }

        if (snapshot.Count == 0)
        {
            return;
        }

        var visible = ComputeReaderHydrationWindow(0);
        if (visible.Count == 0)
        {
            return;
        }

        var keepFrom = Math.Max(0, visible[0].Index - ReaderReleaseDistance);
        var keepTo = Math.Min(snapshot.Count - 1, visible[^1].Index + ReaderReleaseDistance);
        foreach (var slot in snapshot)
        {
            if (slot.Index < keepFrom || slot.Index > keepTo)
            {
                ReleaseReaderSlot(slot);
            }
        }
    }

    private static void ReleaseReaderSlot(ReaderPageSlot slot)
    {
        if (!slot.Hydrated || slot.Loading)
        {
            return;
        }

        if (slot.Container.Child is not Image image)
        {
            return;
        }

        try
        {
            if (slot.Container.ActualHeight > 1)
            {
                slot.Container.Height = slot.Container.ActualHeight;
            }

            image.Source = null;
            slot.Container.Child = CreatePagePlaceholderContent(slot.Index);
            slot.Container.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
            slot.Hydrated = false;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void AttachSlotBitmap(ReaderPageSlot slot, ImageSource bitmap)
    {
        slot.Container.Height = double.NaN;
        slot.Container.ClearValue(Border.BackgroundProperty);
        var image = new Image
        {
            Source = bitmap,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Fant);
        slot.Container.Child = image;
        slot.Loading = false;
        slot.Hydrated = true;
        slot.Failed = false;
    }

    private static void MarkSlotIdle(ReaderPageSlot slot)
    {
        slot.Loading = false;
    }

    private static void MarkSlotFailed(ReaderPageSlot slot)
    {
        slot.Loading = false;
        slot.Failed = true;
        MarkContainerFailed(slot.Container);
    }

    private Task ReportReaderHydrationProgressAsync(int hydrated, int loadGeneration, CancellationToken token)
    {
        int total;
        lock (_readerPageSlots)
        {
            total = _readerPageSlots.Count;
        }

        if (hydrated != 1 && hydrated != total && hydrated % 3 != 0)
        {
            return Task.CompletedTask;
        }

        return RunOnUiThreadAsync(() =>
        {
            if (IsCurrentLoad(loadGeneration, token))
            {
                ReaderStatusText.Text = $"Loading pages {hydrated}/{total}...";
            }
        });
    }

    private void ShowPendingChapterUi(ChapterItem chapter)
    {
        TryRunOnUiThread(() =>
        {
            PendingChapterText.Text = $"Queued: {FormatChapterDisplayName(chapter)} — starts when the current chapter finishes loading.";
            PendingChapterText.Visibility = Visibility.Visible;
        });
    }

    private void HidePendingChapterUi()
    {
        TryRunOnUiThread(() =>
        {
            PendingChapterText.Visibility = Visibility.Collapsed;
            PendingChapterText.Text = string.Empty;
        });
    }

    private async Task LoadQueuedChapterAsync(ChapterItem chapter)
    {
        try
        {
            await LoadChapterAsync(chapter).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.series_window", "LoadQueuedChapterAsync failed.", ex);
        }
    }

    private void OnReaderScrollViewerKeyDown(object sender, KeyEventArgs e)
    {
        if (_isClosed || ReaderScrollViewer is null)
        {
            return;
        }

        var handled = true;
        switch (e.Key)
        {
            case Key.Up:
                ReaderScrollViewer.ScrollToVerticalOffset(Math.Max(0, ReaderScrollViewer.VerticalOffset - 80));
                break;
            case Key.Down:
                ReaderScrollViewer.ScrollToVerticalOffset(Math.Min(ReaderScrollViewer.ScrollableHeight, ReaderScrollViewer.VerticalOffset + 80));
                break;
            case Key.PageUp:
                ReaderScrollViewer.PageUp();
                break;
            case Key.PageDown:
            case Key.Space:
                if (e.Key == Key.Space && (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    ReaderScrollViewer.PageUp();
                }
                else
                {
                    ReaderScrollViewer.PageDown();
                }

                break;
            case Key.Home:
                ReaderScrollViewer.ScrollToHome();
                break;
            case Key.End:
                ReaderScrollViewer.ScrollToEnd();
                break;
            default:
                handled = false;
                break;
        }

        if (handled)
        {
            e.Handled = true;
        }
    }

    private void OnReaderScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || PagesPanel is null)
        {
            return;
        }

        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1)
        {
            return;
        }

        lock (_readerPageSlots)
        {
            if (_readerPageSlots.Count > 0)
            {
                return;
            }
        }

        if (!_isLoadingChapter || PagesPanel.Children.Count != 1)
        {
            return;
        }

        try
        {
            ShowChapterLoadingShimmers();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed class ReaderPageSlot
    {
        public required Border Container { get; init; }

        public required string Url { get; init; }

        public required int Index { get; init; }

        public bool Hydrated;

        public bool Loading;

        public bool Failed;

        public bool Counted;
    }

    private void RefreshAllDownloadButtonStates()
    {
        var downloadedIds = OfflineChapterService.Instance.GetDownloadedChapterIdSet(_site, _details.Id);
        foreach (var chapterId in _chapterRowsById.Keys)
        {
            UpdateDownloadRowState(chapterId, downloadedIds.Contains(chapterId), isDownloading: false);
        }
    }

    private static void MarkContainerFailed(Border container)
    {
        container.Height = 90;
        container.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
        container.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder292929Brush");
        var tb = new TextBlock
        {
            Text = "Image failed to load",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        container.Child = tb;
    }

}
