using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using WinForms = System.Windows.Forms;
using Nf10.Core.Bridge;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? _populateLatestChapterLabelsCts;
    private CancellationTokenSource? _animeSeasonLabelEnrichmentCts;

    private bool IsLatestChapterLabelFetchStillValid(int expectedLoadVersion, CancellationToken cancellationToken = default)
    {
        return !_isWindowClosed
            && expectedLoadVersion == _loadVersion
            && IsHomeDashboardFeedContext()
            && !cancellationToken.IsCancellationRequested;
    }

    private bool IsLabelFetchAfterBackgroundHopStillValid(
        int expectedLoadVersion,
        bool dashboardContextAtFetch,
        CancellationToken cancellationToken = default)
    {


        return dashboardContextAtFetch
            && !_isWindowClosed
            && Volatile.Read(ref _loadVersion) == expectedLoadVersion
            && !cancellationToken.IsCancellationRequested;
    }

    private List<BookmarkRow> GetBookmarkRowsForDashboard(bool forceReload)
    {
        var now = DateTime.UtcNow;
        if (!forceReload &&
            _bookmarkRowsCache is not null &&
            now - _bookmarkRowsCachedAtUtc <= BookmarkRowsCacheTtl)
        {
            return CloneBookmarkRows(_bookmarkRowsCache);
        }

        var rows = LoadBookmarkRows().ToList();
        _bookmarkRowsCache = CloneBookmarkRows(rows);
        _bookmarkRowsCachedAtUtc = now;
        return rows;
    }

    private void InvalidateBookmarkRowsCache()
    {
        _bookmarkRowsCache = null;
        _bookmarkRowsCachedAtUtc = DateTime.MinValue;
    }

    private async Task<Dictionary<string, HashSet<string>>> EnsureReadHistorySnapshotAsync(bool forceReload)
    {
        var now = DateTime.UtcNow;
        if (!forceReload
            && _bookmarkReadHistoryCache is not null
            && now - _bookmarkReadHistoryCachedAtUtc <= BookmarkReadHistoryCacheTtl)
        {
            return CloneReadHistorySnapshot(_bookmarkReadHistoryCache);
        }

        var history = await Task.Run(LoadReadHistory).ConfigureAwait(true);
        _bookmarkReadHistoryCache = CloneReadHistorySnapshot(history);
        _bookmarkReadHistoryCachedAtUtc = DateTime.UtcNow;
        return history;
    }

    private Dictionary<string, HashSet<string>> GetBookmarkReadHistorySnapshot(bool forceReload = false)
    {
        var now = DateTime.UtcNow;
        if (!forceReload &&
            _bookmarkReadHistoryCache is not null &&
            now - _bookmarkReadHistoryCachedAtUtc <= BookmarkReadHistoryCacheTtl)
        {
            return CloneReadHistorySnapshot(_bookmarkReadHistoryCache);
        }

        var history = LoadReadHistory();
        _bookmarkReadHistoryCache = CloneReadHistorySnapshot(history);
        _bookmarkReadHistoryCachedAtUtc = now;
        return history;
    }

    private static Dictionary<string, HashSet<string>> CloneReadHistorySnapshot(Dictionary<string, HashSet<string>> source)
    {
        return source.ToDictionary(
            kvp => kvp.Key,
            kvp => new HashSet<string>(kvp.Value, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
    }

    private void InvalidateBookmarkReadHistoryCache()
    {
        _bookmarkReadHistoryCache = null;
        _bookmarkReadHistoryCachedAtUtc = DateTime.MinValue;
        InvalidateHistoryRowsCache();
    }

    private void InvalidateHistoryRowsCache()
    {
        _historyRowsCache = null;
        _historyRowsCachedAtUtc = DateTime.MinValue;
    }

    private static List<HistoryRow> CloneHistoryRows(IEnumerable<HistoryRow> rows)
    {
        return rows.Select(row => new HistoryRow
        {
            Id = row.Id,
            Site = row.Site,
            Title = row.Title,
            Image = row.Image,
            LastReadChapterId = row.LastReadChapterId,
            LastReadChapterLabel = row.LastReadChapterLabel,
            UpdatedAtUtc = row.UpdatedAtUtc,
            IsFinished = row.IsFinished,
        }).ToList();
    }

    private static List<BookmarkRow> CloneBookmarkRows(IEnumerable<BookmarkRow> rows)
    {
        return rows.Select(row => new BookmarkRow
        {
            Id = row.Id,
            Title = row.Title,
            Site = row.Site,
            Image = row.Image,
            Collection = row.Collection,
            Section = row.Section,
            LatestChapter = row.LatestChapter,
            ChapterCount = row.ChapterCount,
            UnreadCount = row.UnreadCount,
            LastCheckedUtc = row.LastCheckedUtc,
        }).ToList();
    }

    private static TranslateTransform? FindEntryTranslateTransform(UIElement element)
    {
        switch (element.RenderTransform)
        {
            case TranslateTransform direct:
                return direct;
            case TransformGroup group:
                foreach (var child in group.Children)
                {
                    if (child is TranslateTransform nested)
                    {
                        return nested;
                    }
                }
                return null;
            default:
                return null;
        }
    }

    private static TranslateTransform EnsureEntryTranslateTransform(UIElement element, double startOffsetY)
    {
        var existing = FindEntryTranslateTransform(element);
        if (existing is not null)
        {
            existing.Y = startOffsetY;
            return existing;
        }

        var created = new TranslateTransform(0, startOffsetY);
        var current = element.RenderTransform;
        if (current is null || current == Transform.Identity)
        {
            element.RenderTransform = created;
            return created;
        }

        if (current is TransformGroup group)
        {
            group.Children.Add(created);
            return created;
        }

        var combined = new TransformGroup();
        combined.Children.Add(current);
        combined.Children.Add(created);
        element.RenderTransform = combined;
        return created;
    }

    private static void AnimateBookmarkElementEntry(UIElement element, int sequenceIndex, double startOffsetY = 12)
    {


        if (sequenceIndex > 26 || !MainWindow.ShouldRunDecorativeAnimations)
        {
            try { element.BeginAnimation(UIElement.OpacityProperty, null); } catch { }
            element.Opacity = 1;
            var settled = FindEntryTranslateTransform(element);
            if (settled is not null)
            {
                try { settled.BeginAnimation(TranslateTransform.YProperty, null); } catch { }
                settled.Y = 0;
            }
            return;
        }

        var delay = TimeSpan.FromMilliseconds(Math.Min(220, Math.Max(0, sequenceIndex) * 22));
        element.Opacity = 0;

        var translate = EnsureEntryTranslateTransform(element, startOffsetY);

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            BeginTime = delay,
            EasingFunction = ease,
        };
        MainWindow.SafeBeginAnimation(element, UIElement.OpacityProperty, fade);

        var rise = new DoubleAnimation(startOffsetY, 0, TimeSpan.FromMilliseconds(210))
        {
            BeginTime = delay,
            EasingFunction = ease,
        };
        if (translate != null) MainWindow.SafeBeginAnimation(translate, TranslateTransform.YProperty, rise);
    }

    private async Task RefreshBookmarkMetadataIfNeededAsync(bool force)
    {
        if (!CanTouchMainWindowUi()
            || !IsBookmarksSectionActive()
            || _bookmarkRows.Count == 0
            || _bookmarkUpdateRunning
            || _bookmarkBackgroundRefreshRunning
            || _bookmarkLabelRefreshInFlight)
        {
            return;
        }

        var age = DateTime.UtcNow - _bookmarkLastRefreshUtc;
        var hasStaleLatestLabels = _bookmarkRows.Any(row =>
        {
            var key = BuildBookmarkKey(row);
            return !_latestChapterByCardKey.TryGetValue(key, out var latestText) || ShouldRefetchBookmarkLatestLabel(latestText);
        });

        if (!force && !hasStaleLatestLabels && age < TimeSpan.FromMinutes(6))
        {
            return;
        }

        _bookmarkBackgroundRefreshRunning = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            await RefreshBookmarkChapterMetadataAsync(showProgress: false, cts.Token);
        }
        catch
        {

        }
        finally
        {
            _bookmarkBackgroundRefreshRunning = false;
        }
    }

    private async Task RefreshStaleBookmarkLatestLabelsAsync(IReadOnlyList<BookmarkRow> rows, int expectedRenderVersion)
    {
        if (!CanTouchMainWindowUi()
            || rows.Count == 0
            || _bookmarkUpdateRunning
            || _bookmarkBackgroundRefreshRunning
            || _bookmarkLabelRefreshInFlight)
        {
            return;
        }

        var candidates = rows
            .Where(row =>
            {
                var key = BuildBookmarkKey(row);
                return !_latestChapterByCardKey.TryGetValue(key, out var latestText) || ShouldRefetchBookmarkLatestLabel(latestText);
            })
            .Take(18)
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        _bookmarkLabelRefreshInFlight = true;

        try
        {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var gate = new SemaphoreSlim(6, 6);
        var history = GetBookmarkReadHistorySnapshot();
        var successfullyCheckedKeys = new ConcurrentBag<string>();

        var tasks = candidates.Select(async row =>
        {
            var entered = false;
            try
            {
                await gate.WaitAsync(cts.Token);
                entered = true;

                var site = NormalizeSiteTag(row.Site);
                if (string.IsNullOrWhiteSpace(site))
                {


                    if (string.IsNullOrWhiteSpace(row.Site))
                    {
                        site = NormalizeSiteTag(_currentSite);
                    }

                    if (string.IsNullOrWhiteSpace(site))
                    {
                        return;
                    }
                }

                var latestText = LatestChapterFetchFailedText;
                var unread = 0;
                var chapterCount = 0;
                var fetchSucceeded = false;

                try
                {
                    var chapters = await TrackSourceOperationAsync(
                        site,
                        token => _scraperService.GetChaptersAsync(site, row.Id, token),
                        cts.Token);

                    fetchSucceeded = true;
                    chapterCount = chapters.Count;

                    if (chapters.Count == 0)
                    {
                        latestText = "No chapters";
                    }
                    else
                    {
                        var latest = FindLatestChapter(chapters) ?? chapters.First();
                        latestText = latest.Name;

                        TryGetReadSetForBookmark(history, row, out var readSet);
                        unread = CountUnreadChapters(chapters, readSet);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {

                }

                if (expectedRenderVersion != _bookmarkRenderVersion || !_isBookmarksDashboardActive)
                {
                    return;
                }

                var key = BuildBookmarkKey(row);
                if (fetchSucceeded)
                {
                    successfullyCheckedKeys.Add(key);
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (!CanTouchMainWindowUi()
                        || expectedRenderVersion != _bookmarkRenderVersion
                        || !_isBookmarksDashboardActive)
                    {
                        return;
                    }

                    if (fetchSucceeded)
                    {
                        MarkLatestLabelResolved(key, latestText);
                        _bookmarkChapterCounts[key] = chapterCount;
                    }
                    else
                    {


                        MarkLatestLabelFailed(key);
                    }
                    _bookmarkUnreadCounts[key] = Math.Max(0, unread);

                    ApplyBookmarkLatestLabel(key, fetchSucceeded ? latestText : LatestChapterFetchFailedText);
                    UpdateBookmarkUnreadBadgeVisual(key, unread);
                }, DispatcherPriority.Background, cts.Token);
            }
            catch (OperationCanceledException)
            {

            }
            finally
            {
                if (entered)
                {
                    gate.Release();
                }
            }
        });

        try
        {
            await Task.WhenAll(tasks);
            if (expectedRenderVersion != _bookmarkRenderVersion || !_isBookmarksDashboardActive)
            {
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (!CanTouchMainWindowUi()
                    || expectedRenderVersion != _bookmarkRenderVersion
                    || !_isBookmarksDashboardActive)
                {
                    return;
                }

                PersistBookmarkMetadataFromCaches(successfullyCheckedKeys: successfullyCheckedKeys);
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "RefreshStaleBookmarkLatestLabelsAsync failed.", ex);
        }
        }
        finally
        {
            _bookmarkLabelRefreshInFlight = false;
        }
    }

    private async void OnBookmarkAutoRefreshTick(object? sender, EventArgs e)
    {
        try
        {
            if (!IsBookmarksSectionActive())
            {
                return;
            }

            await RefreshBookmarkMetadataIfNeededAsync(force: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Unhandled exception in bookmark auto-refresh tick.", ex);
        }
    }

    private void StartBookmarkAutoRefreshTimer()
    {
        if (!_bookmarkAutoRefreshTimer.IsEnabled)
        {
            _bookmarkAutoRefreshTimer.Start();
        }
    }

    private void StopBookmarkAutoRefreshTimer()
    {
        if (_bookmarkAutoRefreshTimer.IsEnabled)
        {
            _bookmarkAutoRefreshTimer.Stop();
        }
    }

    private static string GetBookmarkContinueLabel(HashSet<string>? readSet, string? site = null, string? mangaId = null)
    {
        if (!string.IsNullOrWhiteSpace(site) && !string.IsNullOrWhiteSpace(mangaId))
        {
            if (SiteNameHelper.IsAnimeSite(site))
            {
                var watching = WatchingProgressService.Instance.TryGet(site, mangaId);
                if (watching is not null && !string.IsNullOrWhiteSpace(watching.EpisodeId))
                {
                    return !string.IsNullOrWhiteSpace(watching.EpisodeTitle)
                        ? watching.EpisodeTitle
                        : $"Ep. {watching.EpisodeId}";
                }
            }
            else
            {
                var progress = ReadingProgressService.Instance.TryGet(site, mangaId);
                if (progress is not null && !string.IsNullOrWhiteSpace(progress.ChapterId))
                {
                    return ReadingResumeHelper.FormatContinueDestination(
                        progress.ChapterId,
                        progress.PageIndex,
                        progress.PageFraction,
                        progress.PageCount);
                }
            }
        }

        if (readSet is null || readSet.Count == 0)
        {
            return "Start";
        }

        var maxValue = readSet
            .Select(ParseChapterSortValue)
            .DefaultIfEmpty(-1)
            .Max();

        return maxValue >= 0
            ? $"Ch. {maxValue:0.##}"
            : "Continue";
    }

    private static double ParseChapterSortValue(string value) =>
        ReadingResumeHelper.ParseChapterSortValue(value);

    private int CountUnreadChapters(IReadOnlyList<ChapterItem> chapters, HashSet<string>? readSet)
    {
        if (readSet is null || readSet.Count == 0)
        {
            return chapters.Count;
        }

        return chapters.Count(ch => !readSet.Contains(ch.Id));
    }

    private void RefreshBookmarkUnreadCountsFromHistory(bool forceReloadHistory = false)
    {
        if (_bookmarkRows.Count == 0)
        {
            return;
        }

        var history = GetBookmarkReadHistorySnapshot(forceReload: forceReloadHistory);
        foreach (var row in _bookmarkRows.ToList())
        {
            var key = BuildBookmarkKey(row);
            var chapterCount = _bookmarkChapterCounts.TryGetValue(key, out var cachedChapters) && cachedChapters > 0
                ? cachedChapters
                : Math.Max(0, row.ChapterCount);

            if (chapterCount <= 0)
            {
                continue;
            }

            TryGetReadSetForBookmark(history, row, out var readSet);
            var unread = readSet is null || readSet.Count == 0
                ? chapterCount
                : Math.Max(0, chapterCount - readSet.Count);

            _bookmarkUnreadCounts[key] = unread;
            row.UnreadCount = unread;
        }
    }

    private bool TryGetReadSetForBookmark(Dictionary<string, HashSet<string>> history, BookmarkRow row, out HashSet<string>? readSet)
    {
        return TryGetReadHistorySet(history, row.Site, row.Id, out readSet);
    }

    private static bool TryGetReadHistorySet(
        Dictionary<string, HashSet<string>> history,
        string? site,
        string mangaId,
        out HashSet<string>? readSet)
    {
        var normalizedSite = NormalizeSiteTag(site);
        var normalizedMangaId = (mangaId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSite) || string.IsNullOrWhiteSpace(normalizedMangaId))
        {
            readSet = null;
            return false;
        }

        var keyPipe = $"{normalizedSite}|{normalizedMangaId}";
        if (history.TryGetValue(keyPipe, out readSet))
        {
            return true;
        }

        var keyUnderscore = $"{normalizedSite}_{normalizedMangaId}";
        if (history.TryGetValue(keyUnderscore, out readSet))
        {
            return true;
        }

        readSet = null;
        return false;
    }

    private void SetBookmarkLatestLabel(string bookmarkKey, string latestText)
    {
        if (_bookmarkLatestChapterTextBlocks.TryGetValue(bookmarkKey, out var label) && label is not null)
        {
            label.Text = FormatDashboardChapterLabel(latestText);
        }
        if (_bookmarkLatestButtonTexts.TryGetValue(bookmarkKey, out var btnTextList))
        {
            foreach (var tb in btnTextList)
            {
                if (tb is not null)
                    tb.Text = latestText;
            }
        }
    }

    private static bool ShouldRefetchBookmarkLatestLabel(string? latestText)
    {
        if (string.IsNullOrWhiteSpace(latestText))
        {
            return true;
        }

        return latestText.Equals("...", StringComparison.OrdinalIgnoreCase)
            || latestText.Equals("Chapter data unavailable", StringComparison.OrdinalIgnoreCase)
            || latestText.Equals("Open series for latest chapter", StringComparison.OrdinalIgnoreCase);
    }

    private async Task OpenBookmarkChapterAsync(MangaCard card, bool openLatest)
    {
        if (!CanTouchMainWindowUi() || card is null || string.IsNullOrWhiteSpace(card.Id))
        {
            return;
        }

        var site = NormalizeSiteTag(string.IsNullOrWhiteSpace(card.Source) ? _currentSite : card.Source);
        try
        {
            SetLoadingState(true);
            var chapters = await TrackSourceOperationAsync(
                site,
                token => _scraperService.GetChaptersAsync(site, card.Id, token));

            if (!CanTouchMainWindowUi())
            {
                return;
            }

            if (chapters.Count == 0)
            {
                StatusTextBlock.Text = $"No chapters found for {card.Title}.";
                return;
            }

            MangaDetails details;
            try
            {
                details = await TrackSourceOperationAsync(
                    site,
                    token => _scraperService.GetMangaDetailsAsync(site, card.Id, token));
            }
            catch
            {
                details = new MangaDetails
                {
                    Id = card.Id,
                    Title = card.Title,
                    Description = string.Empty,
                    ImageUrl = card.ImageUrl,
                    Source = site,
                };
            }


            if (!string.Equals(NormalizeSiteTag(details.Source), site, StringComparison.OrdinalIgnoreCase))
            {
                details = new MangaDetails
                {
                    Id = details.Id,
                    Title = details.Title,
                    Description = details.Description,
                    ImageUrl = details.ImageUrl,
                    Source = site,
                };
            }

            if (!CanTouchMainWindowUi())
            {
                return;
            }

            var history = GetBookmarkReadHistorySnapshot(forceReload: true);
            var bookmarkLookup = new BookmarkRow { Id = card.Id, Site = site, Title = card.Title };
            TryGetReadSetForBookmark(history, bookmarkLookup, out var readSetForSeries);

            var latestChapter = FindLatestChapter(chapters) ?? chapters.First();
            var latestLabel = latestChapter.Name;
            var unreadCount = CountUnreadChapters(chapters, readSetForSeries);
            var bookmarkKey = $"{site}|{card.Id}";

            _latestChapterByCardKey[bookmarkKey] = latestLabel;
            _bookmarkChapterCounts[bookmarkKey] = chapters.Count;
            _bookmarkUnreadCounts[bookmarkKey] = Math.Max(0, unreadCount);
            ApplyBookmarkLatestLabel(bookmarkKey, latestLabel);
            UpdateBookmarkUnreadBadgeVisual(bookmarkKey, unreadCount);

            ChapterItem? target = null;
            int? resumePageIndex = null;
            double resumePageFraction = 0;
            double resumeChapterScrollFraction = 0;
            if (openLatest)
            {
                target = latestChapter;
            }
            else
            {
                var ordered = chapters
                    .OrderBy(ChapterSortValue)
                    .ThenBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (SiteNameHelper.IsAnimeSite(site))
                {
                    var watching = WatchingProgressService.Instance.TryGet(site, card.Id);
                    if (watching is not null && !string.IsNullOrWhiteSpace(watching.EpisodeId))
                    {
                        var ep = ordered.FirstOrDefault(ch => string.Equals(ch.Id, watching.EpisodeId, StringComparison.OrdinalIgnoreCase));
                        if (ep is not null)
                        {
                            target = ep;
                        }
                    }
                    target ??= ordered.FirstOrDefault() ?? latestChapter;
                }
                else
                {
                    var progress = ReadingProgressService.Instance.TryGet(site, card.Id);
                    var continueId = ReadingResumeHelper.ResolveContinueChapterId(
                        ordered.Select(c => c.Id).ToList(),
                        progress?.ChapterId,
                        readSetForSeries);

                    target = ordered.FirstOrDefault(ch =>
                                 string.Equals(ch.Id, continueId, StringComparison.OrdinalIgnoreCase))
                             ?? ordered.FirstOrDefault()
                             ?? latestChapter;

                    if (progress is not null
                        && string.Equals(progress.ChapterId, target.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        resumePageIndex = progress.PageIndex;
                        resumePageFraction = progress.PageFraction;
                        resumeChapterScrollFraction = progress.ChapterScrollFraction;
                    }
                }
            }

            if (target is null || string.IsNullOrWhiteSpace(target.Id))
            {
                StatusTextBlock.Text = $"Could not resolve a chapter for {card.Title}.";
                return;
            }

            if (!CanTouchMainWindowUi())
            {
                return;
            }

            _activeSeriesSite = site;
            _activeSeriesDetails = details;
            _activeSeriesChapters = chapters;
            SetLoadingState(false);

            if (SiteNameHelper.IsAnimeSite(site))
            {
                await OpenEpisodeInPlayerAsync(site, details, target);
                return;
            }

            await OpenChapterInReaderAsync(
                site,
                details,
                target,
                resumePageIndex,
                resumePageFraction,
                resumeChapterScrollFraction);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Failed to open bookmark chapter.", ex);
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark chapter");
            }
        }
        finally
        {
            if (CanTouchMainWindowUi())
            {
                SetLoadingState(false);
            }
        }
    }

    private void SeedLatestChapterHints(
        IEnumerable<MangaCard> cards,
        int? expectedLoadVersion = null,
        CancellationToken cancellationToken = default)
    {
        var cardsBySource = cards
            .Where(card => !string.IsNullOrWhiteSpace(card.Id))
            .GroupBy(
                card => NormalizeSiteTag(string.IsNullOrWhiteSpace(card.Source) ? _currentSite : card.Source),
                StringComparer.OrdinalIgnoreCase);

        foreach (var group in cardsBySource)
        {
            if (expectedLoadVersion.HasValue &&
                !IsLatestChapterLabelFetchStillValid(expectedLoadVersion.Value, cancellationToken))
            {
                return;
            }

            var cachedLabels = _scraperService.GetCachedLatestChapterLabels(
                group.Key,
                group.Select(card => card.Id).ToList());
            foreach (var card in group)
            {
                if (expectedLoadVersion.HasValue &&
                    !IsLatestChapterLabelFetchStillValid(expectedLoadVersion.Value, cancellationToken))
                {
                    return;
                }

                var key = BuildCardKey(card);
                if (_latestChapterByCardKey.TryGetValue(key, out var existing) && IsResolvedLatestChapterLabel(existing))
                {
                    continue;
                }

                if (cachedLabels.TryGetValue(card.Id, out var cachedLabel) && IsResolvedLatestChapterLabel(cachedLabel))
                {
                    _latestChapterByCardKey[key] = cachedLabel;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(card.LatestChapterHint))
                {
                    _latestChapterByCardKey[key] = card.LatestChapterHint.Trim();
                    continue;
                }

                if (TryExtractLatestChapterFromTitle(card.Title, out var fromTitle))
                {
                    _latestChapterByCardKey[key] = fromTitle;
                }
            }
        }
    }

    private static bool TryExtractLatestChapterFromTitle(string? title, out string chapterLabel)
    {
        chapterLabel = string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var match = ChapterLabelInTitleRegex().Match(title.Trim());
        if (!match.Success)
        {
            return false;
        }

        chapterLabel = match.Groups[1].Value.Trim();
        return !string.IsNullOrWhiteSpace(chapterLabel);
    }

    private DateTime _lastLabelPopUtc = DateTime.MinValue;
    private const int LabelDebounceMs = 900;


    private const string LatestChapterFetchFailedText = "Chapter data unavailable";
    private static readonly TimeSpan LatestLabelFailureRetryCooldown = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, DateTime> _latestLabelFailedAtUtc = new(StringComparer.OrdinalIgnoreCase);

    private async Task PopulateLatestChapterLabelsAsync(IReadOnlyList<MangaCard> cards, int expectedLoadVersion)
    {
        if (cards.Count == 0 || !IsLatestChapterLabelFetchStillValid(expectedLoadVersion))
        {
            return;
        }

        if ((DateTime.UtcNow - _lastLabelPopUtc).TotalMilliseconds < LabelDebounceMs)
        {
            return;
        }
        _lastLabelPopUtc = DateTime.UtcNow;

        var fetchCts = new CancellationTokenSource();
        UiCts.CancelAndReplace(ref _populateLatestChapterLabelsCts, fetchCts);

        try
        {
            if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, fetchCts.Token))
            {
                return;
            }

            SeedLatestChapterHints(cards, expectedLoadVersion, fetchCts.Token);

            if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, fetchCts.Token))
            {
                return;
            }

            var loadingLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var card in cards)
            {
                if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, fetchCts.Token))
                {
                    return;
                }

                var key = BuildCardKey(card);
                if (_latestChapterByCardKey.TryGetValue(key, out var cached) && IsResolvedLatestChapterLabel(cached))
                {
                    loadingLabels[key] = cached;
                    continue;
                }


                loadingLabels[key] = "...";
            }

            if (loadingLabels.Count > 0)
            {
                await ApplyLatestChapterLabelsAsync(loadingLabels, expectedLoadVersion);
            }

            if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, fetchCts.Token))
            {
                return;
            }

            var pendingCount = cards.Count(card =>
            {
                var key = BuildCardKey(card);
                return !_latestChapterByCardKey.TryGetValue(key, out var cached) || !IsResolvedLatestChapterLabel(cached);
            });

            var timeoutSeconds = Math.Clamp(12 + (pendingCount / 4), 20, 90);
            await FetchLatestChapterLabelsAsync(
                cards,
                expectedLoadVersion,
                maxConcurrency: 6,
                fetchTimeoutSeconds: timeoutSeconds,
                fetchCts.Token);

            if (IsLatestChapterLabelFetchStillValid(expectedLoadVersion, fetchCts.Token))
            {
                BeginAnimeSeasonLabelEnrichment(cards, expectedLoadVersion);
            }
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.dashboard", "PopulateLatestChapterLabelsAsync failed.", ex);
        }
        finally
        {
            if (ReferenceEquals(_populateLatestChapterLabelsCts, fetchCts))
            {
                _populateLatestChapterLabelsCts = null;
            }

            fetchCts.Dispose();
        }
    }

    private static bool IsResolvedLatestChapterLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return false;
        }

        return !label.Equals("...", StringComparison.Ordinal)
            && !label.Equals("Latest: ...", StringComparison.OrdinalIgnoreCase)
            && !label.Equals("Open series for latest chapter", StringComparison.OrdinalIgnoreCase)
            && !label.Equals("Latest chapter...", StringComparison.OrdinalIgnoreCase)
            && !IsFailedLatestChapterLabel(label);
    }

    private static bool IsFailedLatestChapterLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label)
        && label.Equals(LatestChapterFetchFailedText, StringComparison.OrdinalIgnoreCase);

    private bool IsLatestLabelFailureCoolingDown(string key) =>
        _latestLabelFailedAtUtc.TryGetValue(key, out var failedAtUtc)
        && DateTime.UtcNow - failedAtUtc < LatestLabelFailureRetryCooldown;

    private void MarkLatestLabelResolved(string key, string label)
    {
        _latestChapterByCardKey[key] = label;
        _latestLabelFailedAtUtc.TryRemove(key, out _);
    }

    private void MarkLatestLabelFailed(string key)
    {
        _latestLabelFailedAtUtc[key] = DateTime.UtcNow;


        if (_latestChapterByCardKey.TryGetValue(key, out var current) && !IsResolvedLatestChapterLabel(current))
        {
            _latestChapterByCardKey.TryRemove(key, out _);
        }
    }

    private void BeginAnimeSeasonLabelEnrichment(IReadOnlyList<MangaCard> cards, int expectedLoadVersion)
    {
        var animeCards = new List<(MangaCard Card, string Key, string LatestLabel)>();
        foreach (var card in cards)
        {
            if (!SiteNameHelper.IsAnimeSite(
                    NormalizeSiteTag(string.IsNullOrWhiteSpace(card.Source) ? _currentSite : card.Source))
                || string.IsNullOrWhiteSpace(card.Title))
            {
                continue;
            }

            var key = BuildCardKey(card);
            if (_latestChapterByCardKey.TryGetValue(key, out var latestLabel)
                && IsResolvedLatestChapterLabel(latestLabel)
                && !IsSeasonQualifiedAnimeLabel(latestLabel))
            {
                animeCards.Add((card, key, latestLabel));
            }
        }

        if (animeCards.Count == 0 || !IsLatestChapterLabelFetchStillValid(expectedLoadVersion))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        UiCts.CancelAndReplace(ref _animeSeasonLabelEnrichmentCts, cts);
        _ = EnrichAnimeSeasonLabelsAsync(animeCards, expectedLoadVersion, cts);
    }

    private async Task EnrichAnimeSeasonLabelsAsync(
        IReadOnlyList<(MangaCard Card, string Key, string LatestLabel)> cards,
        int expectedLoadVersion,
        CancellationTokenSource cts)
    {
        try
        {
            var updates = new ConcurrentDictionary<string, (string SourceLabel, string FormattedLabel)>(StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(
                cards,
                new ParallelOptions
                {
                    CancellationToken = cts.Token,
                    MaxDegreeOfParallelism = 2,
                },
                async (candidate, token) =>
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    var installment = await AnimeInstallmentResolver.ResolveAsync(candidate.Card.Title, token).ConfigureAwait(false);
                    if (installment is not null && !token.IsCancellationRequested)
                    {
                        updates[candidate.Key] = (
                            candidate.LatestLabel,
                            FormatSeasonQualifiedLatestLabel(installment.SeasonNumber, candidate.LatestLabel));
                    }
                });

            if (updates.Count == 0 || cts.IsCancellationRequested)
            {
                return;
            }

            var appliedLabels = await Dispatcher.InvokeAsync(() =>
            {
                if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cts.Token))
                {
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, update) in updates)
                {
                    if (_latestChapterByCardKey.TryGetValue(key, out var currentLabel)
                        && string.Equals(currentLabel, update.SourceLabel, StringComparison.Ordinal)
                        && !IsSeasonQualifiedAnimeLabel(currentLabel))
                    {
                        _latestChapterByCardKey[key] = update.FormattedLabel;
                        result[key] = update.FormattedLabel;
                    }
                }

                return result;
            }, DispatcherPriority.Background);

            if (appliedLabels.Count > 0)
            {
                await ApplyLatestChapterLabelsAsync(appliedLabels, expectedLoadVersion);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.installment", $"Season label enrichment failed ({ex.GetType().Name}).");
        }
        finally
        {
            if (ReferenceEquals(_animeSeasonLabelEnrichmentCts, cts))
            {
                _animeSeasonLabelEnrichmentCts = null;
            }

            cts.Dispose();
        }
    }

    private static bool IsSeasonQualifiedAnimeLabel(string label) =>
        label.StartsWith("Season ", StringComparison.OrdinalIgnoreCase)
        && label.Contains(" · ", StringComparison.Ordinal);

    [GeneratedRegex(@"\s+·\s+Latest:\s*", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonInnerLatestPrefixRegex();

    private static string FormatSeasonQualifiedLatestLabel(int seasonNumber, string latestLabel)
    {


        var normalized = latestLabel.Trim();
        if (normalized.StartsWith("Latest:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["Latest:".Length..].Trim();
        }

        return $"Season {seasonNumber} · {normalized}";
    }

    private async Task FetchLatestChapterLabelsAsync(
        IReadOnlyList<MangaCard> cards,
        int expectedLoadVersion,
        int maxConcurrency,
        int fetchTimeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        if (cards.Count == 0 || !IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cancellationToken))
        {
            return;
        }

        var pendingLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var grouped = cards.GroupBy(
            card => NormalizeSiteTag(string.IsNullOrWhiteSpace(card.Source) ? _currentSite : card.Source),
            StringComparer.OrdinalIgnoreCase);

        using var concurrencyGate = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
        var fetchTasks = new List<Task>();

        foreach (var group in grouped)
        {
            if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cancellationToken))
            {
                return;
            }

            var source = group.Key;
            var toFetch = new List<MangaCard>();
            foreach (var card in group)
            {
                var key = BuildCardKey(card);
                if (_latestChapterByCardKey.TryGetValue(key, out var cached) && IsResolvedLatestChapterLabel(cached))
                {
                    pendingLabels[key] = cached;
                    continue;
                }

                if (IsLatestLabelFailureCoolingDown(key))
                {
                    continue;
                }

                toFetch.Add(card);
            }

            if (toFetch.Count == 0)
            {
                continue;
            }

            const int bridgeBatchSize = 80;
            for (var offset = 0; offset < toFetch.Count; offset += bridgeBatchSize)
            {
                if (!IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cancellationToken))
                {
                    return;
                }

                var batch = toFetch.Skip(offset).Take(bridgeBatchSize).ToList();
                fetchTasks.Add(FetchLatestChapterLabelBatchAsync(
                    source,
                    batch,
                    expectedLoadVersion,
                    fetchTimeoutSeconds,
                    concurrencyGate,
                    pendingLabels,
                    cancellationToken));
            }
        }

        if (fetchTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(fetchTasks);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cancellationToken) && pendingLabels.Count > 0)
        {
            await ApplyLatestChapterLabelsAsync(pendingLabels, expectedLoadVersion);
        }
    }

    private async Task FetchLatestChapterLabelBatchAsync(
        string source,
        IReadOnlyList<MangaCard> batch,
        int expectedLoadVersion,
        int fetchTimeoutSeconds,
        SemaphoreSlim concurrencyGate,
        Dictionary<string, string> pendingLabels,
        CancellationToken cancellationToken = default)
    {
        await concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            var dashboardContextAtFetch = IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cancellationToken);
            if (!dashboardContextAtFetch)
            {
                return;
            }

            Dictionary<string, string> batchLabels;
            try
            {
                var batchTimeoutSeconds = Math.Clamp(Math.Max(fetchTimeoutSeconds, 10 + batch.Count), 14, 90);
                using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                fetchCts.CancelAfter(TimeSpan.FromSeconds(batchTimeoutSeconds));
                var mangaIds = batch.Select(card => card.Id).ToList();
                var labels = await TrackSourceOperationAsync(
                    source,
                    token => _scraperService.GetLatestChapterLabelsAsync(source, mangaIds, token),
                    fetchCts.Token);


                dashboardContextAtFetch = IsLatestChapterLabelFetchStillValid(expectedLoadVersion, cancellationToken);

                var installments = new ConcurrentDictionary<string, AnimeInstallmentResolver.AnimeInstallment?>(StringComparer.OrdinalIgnoreCase);
                if (SiteNameHelper.IsAnimeSite(source))
                {
                    var seasonTasks = batch.Select(async card =>
                    {
                        var resolved = labels.TryGetValue(card.Id, out var candidate) && IsResolvedLatestChapterLabel(candidate)
                            ? await AnimeInstallmentResolver.ResolveAsync(card.Title, fetchCts.Token).ConfigureAwait(false)
                            : null;
                        installments[card.Id] = resolved;
                    });
                    await Task.WhenAll(seasonTasks).ConfigureAwait(false);
                }

                batchLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var card in batch)
                {
                    if (!IsLabelFetchAfterBackgroundHopStillValid(expectedLoadVersion, dashboardContextAtFetch, cancellationToken))
                    {
                        return;
                    }

                    var key = BuildCardKey(card);
                    if (labels.TryGetValue(card.Id, out var resolved) && !string.IsNullOrWhiteSpace(resolved))
                    {
                        var label = resolved;
                        if (installments.TryGetValue(card.Id, out var installment) && installment is not null)
                        {
                            label = FormatSeasonQualifiedLatestLabel(installment.SeasonNumber, label);
                        }
                        if (IsLabelFetchAfterBackgroundHopStillValid(expectedLoadVersion, dashboardContextAtFetch, cancellationToken))
                        {
                            MarkLatestLabelResolved(key, label);
                            batchLabels[key] = label;
                        }
                    }
                    else if (IsLabelFetchAfterBackgroundHopStillValid(expectedLoadVersion, dashboardContextAtFetch, cancellationToken))
                    {


                        MarkLatestLabelFailed(key);
                        batchLabels[key] = LatestChapterFetchFailedText;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {


                batchLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var card in batch)
                {
                    if (!IsLabelFetchAfterBackgroundHopStillValid(expectedLoadVersion, dashboardContextAtFetch, cancellationToken))
                    {
                        return;
                    }

                    var key = BuildCardKey(card);
                    MarkLatestLabelFailed(key);
                    batchLabels[key] = LatestChapterFetchFailedText;
                }
            }

            if (!IsLabelFetchAfterBackgroundHopStillValid(expectedLoadVersion, dashboardContextAtFetch, cancellationToken) || batchLabels.Count == 0)
            {
                return;
            }

            lock (pendingLabels)
            {
                foreach (var pair in batchLabels)
                {
                    pendingLabels[pair.Key] = pair.Value;
                }
            }

            await ApplyLatestChapterLabelsAsync(batchLabels, expectedLoadVersion);
        }
        finally
        {
            concurrencyGate.Release();
        }
    }

    private async Task ApplyLatestChapterLabelsAsync(IReadOnlyDictionary<string, string> labels, int? expectedLoadVersion = null)
    {
        if (labels.Count == 0 || _isWindowClosed)
        {
            return;
        }

        if (expectedLoadVersion.HasValue && expectedLoadVersion.Value != _loadVersion)
        {
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (_isWindowClosed || (expectedLoadVersion.HasValue && expectedLoadVersion.Value != _loadVersion))
            {
                return;
            }

            PruneDetachedLatestChapterTextBlocks();

            foreach (var (key, label) in labels)
            {
                var formatted = FormatDashboardChapterLabel(label);

                ApplyChapterLabelToDictKey(key, formatted);
                ApplyChapterLabelToDictKey("latest|" + key, formatted);
                ApplyChapterLabelToDictKey("popular|" + key, formatted);
            }

            ApplyLabelsToRealizedDashboardCardsFast(LatestPanel, labels);
            ApplyLabelsToRealizedDashboardCardsFast(PopularPanel, labels);
        }, DispatcherPriority.Background);
    }

    private void PruneDetachedLatestChapterTextBlocks()
    {


        var liveKeys = CollectLiveDashboardCardKeys();
        var staleKeys = _latestChapterTextBlocks
            .Where(pair => !IsVisualDescendantOf(pair.Value, LatestPanel, PopularPanel)
                && !liveKeys.Contains(StripDashboardLabelFeedPrefix(pair.Key)))
            .Select(pair => pair.Key)
            .ToList();

        foreach (var key in staleKeys)
        {
            _latestChapterTextBlocks.Remove(key);
        }
    }

    private HashSet<string> CollectLiveDashboardCardKeys()
    {
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _latestItems)
        {
            if (item is Grid row)
            {
                CollectCardKeysFromLatestRow(row, liveKeys);
            }
            else if (item is FrameworkElement { Tag: MangaCard singleCard })
            {
                liveKeys.Add(BuildCardKey(singleCard));
            }
        }

        foreach (var item in _popularItems)
        {
            if (item is FrameworkElement { Tag: MangaCard popularCard })
            {
                liveKeys.Add(BuildCardKey(popularCard));
            }
        }

        return liveKeys;
    }

    private static string StripDashboardLabelFeedPrefix(string key)
    {
        const string latestPrefix = "latest|";
        const string popularPrefix = "popular|";
        if (key.StartsWith(latestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return key.Substring(latestPrefix.Length);
        }

        if (key.StartsWith(popularPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return key.Substring(popularPrefix.Length);
        }

        return key;
    }

    private static bool IsVisualDescendantOf(DependencyObject? element, params DependencyObject[] ancestors)
    {
        while (element is not null)
        {
            foreach (var ancestor in ancestors)
            {
                if (ReferenceEquals(element, ancestor))
                {
                    return true;
                }
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private static string FormatDashboardChapterLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return "Latest: ...";
        }

        var trimmed = label.Trim();
        if (trimmed.Equals("...", StringComparison.Ordinal))
        {
            return "Latest: ...";
        }

        if (trimmed.StartsWith("Latest:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }


        if (IsSeasonQualifiedAnimeLabel(trimmed))
        {
            var normalized = SeasonInnerLatestPrefixRegex().Replace(trimmed, " · ").Trim();
            return normalized.StartsWith("Latest:", StringComparison.OrdinalIgnoreCase)
                ? normalized
                : $"Latest: {normalized}";
        }

        if (trimmed.Equals("Latest chapter...", StringComparison.OrdinalIgnoreCase))
        {
            return "Latest: ...";
        }

        return $"Latest: {trimmed}";
    }

    private void SetLatestChapterLabel(MangaCard card, string label)
    {
        var key = BuildCardKey(card);
        var formatted = FormatDashboardChapterLabel(label);
        ApplyChapterLabelToDictKey(key, formatted);
        ApplyChapterLabelToDictKey("latest|" + key, formatted);
        ApplyChapterLabelToDictKey("popular|" + key, formatted);

        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = label };
        ApplyLabelsToRealizedDashboardCardsFast(LatestPanel, labels);
        ApplyLabelsToRealizedDashboardCardsFast(PopularPanel, labels);
    }

    private void ApplyChapterLabelToDictKey(string key, string formatted)
    {
        if (_latestChapterTextBlocks.TryGetValue(key, out var textBlock) &&
            IsVisualDescendantOf(textBlock, LatestPanel, PopularPanel))
        {
            textBlock.Text = formatted;
        }
    }

    private Dictionary<string, string> BuildDashboardContinueMap(IReadOnlyList<MangaCard> cards)
    {
        var history = GetBookmarkReadHistorySnapshot();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var card in cards)
        {
            var site = NormalizeSiteTag(card.Source);
            if (string.IsNullOrWhiteSpace(site))
            {
                site = _currentSite;
            }

            var progress = ReadingProgressService.Instance.TryGet(site, card.Id);
            TryGetReadHistorySet(history, site, card.Id, out var readSet);
            var hasProgress = progress is not null && !string.IsNullOrWhiteSpace(progress.ChapterId);
            var hasHistory = readSet is { Count: > 0 };
            if (!hasProgress && !hasHistory)
            {
                continue;
            }

            var continueLabel = GetBookmarkContinueLabel(readSet, site, card.Id);
            if (string.IsNullOrWhiteSpace(continueLabel)
                || string.Equals(continueLabel, "Start", StringComparison.OrdinalIgnoreCase))
            {
                continueLabel = "Continue";
            }

            map[BuildCardKey(card)] = continueLabel;
        }

        return map;
    }

    private static string BuildCardKey(MangaCard card)
    {
        return DashboardRenderer.BuildCardKey(card);
    }

    private static string BuildBookmarkKey(BookmarkRow row)
    {
        return $"{NormalizeSiteTag(row.Site)}|{row.Id}";
    }

    private static string NormalizeSiteTag(string? site)
    {
        return SiteNameHelper.TryNormalizeSite(site, out var normalized)
            ? normalized
            : string.Empty;
    }

    private static double ChapterSortValue(ChapterItem chapter)
    {
        if (double.TryParse(chapter.Id, NumberStyles.Any, CultureInfo.InvariantCulture, out var idVal))
        {
            return idVal;
        }

        var chapterName = chapter.Name ?? string.Empty;


        var marked = System.Text.RegularExpressions.Regex.Match(
            chapterName,
            @"(?:chapter|chap|ch|episode|ep|#)\.?\s*(\d+(?:\.\d+)?)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (marked.Success && double.TryParse(marked.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var markedVal))
        {
            return markedVal;
        }


        var matches = System.Text.RegularExpressions.Regex.Matches(chapterName, @"(\d+(?:\.\d+)?)");
        if (matches.Count > 0 && double.TryParse(matches[^1].Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var nameVal))
        {
            return nameVal;
        }

        return -1;
    }

    private static ChapterItem? FindLatestChapter(IReadOnlyList<ChapterItem> chapters)
    {
        ChapterItem? latest = null;
        var bestScore = double.MinValue;

        foreach (var chapter in chapters)
        {
            var score = ChapterSortValue(chapter);
            if (latest is null || score > bestScore)
            {
                latest = chapter;
                bestScore = score;
            }
        }

        return latest;
    }

    private void AnimateSettingsIconSpin()
    {
        if (SettingsIconGlyph is null)
        {
            return;
        }

        if (SettingsIconGlyph.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform(0);
            SettingsIconGlyph.RenderTransform = rotate;
        }

        var currentAngle = rotate.Angle % 360;
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        if (!MainWindow.ShouldRunDecorativeAnimations)
        {
            rotate.Angle = 0;
            return;
        }


        rotate.Angle = 0;
        var spin = new DoubleAnimation(currentAngle, currentAngle + 360, TimeSpan.FromMilliseconds(420))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        rotate.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
    }

    private void StartRefreshIconSpin()
    {
        if (RefreshIconGlyph is null || !MainWindow.ShouldRunDecorativeAnimations)
        {
            return;
        }

        if (RefreshIconGlyph.RenderTransform is not RotateTransform rotate)
        {
            rotate = new RotateTransform(0);
            RefreshIconGlyph.RenderTransform = rotate;
        }

        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(780))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        MainWindow.SafeBeginAnimation(rotate, RotateTransform.AngleProperty, spin);
    }

    private void StopRefreshIconSpin()
    {
        if (RefreshIconGlyph is null)
        {
            return;
        }

        if (RefreshIconGlyph.RenderTransform is not RotateTransform rotate)
        {
            return;
        }

        var currentAngle = rotate.Angle % 360;
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        if (!MainWindow.ShouldRunDecorativeAnimations)
        {
            rotate.Angle = 0;
            return;
        }

        rotate.Angle = 0;
        var settle = new DoubleAnimation(currentAngle, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        rotate.BeginAnimation(RotateTransform.AngleProperty, settle, HandoffBehavior.SnapshotAndReplace);
    }
}
