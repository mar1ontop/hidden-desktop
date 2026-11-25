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

namespace Nf10.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<string, List<TextBlock>> _bookmarkLatestChapterExtraTextBlocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _bookmarkRefreshProgressGate = new();
    private int _bookmarkRefreshDisplayedProgress;

    private bool IsBookmarkRefreshUiAllowed()
    {
        return _isBookmarksDashboardActive || IsBookmarksSectionActive();
    }

    private void RegisterBookmarkLatestChapterExtraLabel(string bookmarkKey, TextBlock label)
    {
        if (!_bookmarkLatestChapterExtraTextBlocks.TryGetValue(bookmarkKey, out var labels))
        {
            labels = [];
            _bookmarkLatestChapterExtraTextBlocks[bookmarkKey] = labels;
        }

        labels.Add(label);
    }

    private void PruneStaleBookmarkLatestChapterExtraLabels()
    {
        var staleKeys = _bookmarkLatestChapterExtraTextBlocks.Keys
            .Where(key => !_bookmarkLatestChapterTextBlocks.ContainsKey(key))
            .ToList();

        foreach (var key in staleKeys)
        {
            _bookmarkLatestChapterExtraTextBlocks.Remove(key);
        }
    }

    private void ApplyBookmarkLatestLabel(string bookmarkKey, string latestText)
    {
        SetBookmarkLatestLabel(bookmarkKey, latestText);

        if (!_bookmarkLatestChapterExtraTextBlocks.TryGetValue(bookmarkKey, out var extraLabels))
        {
            return;
        }

        var formatted = FormatDashboardChapterLabel(latestText);
        foreach (var label in extraLabels)
        {
            if (label is not null)
            {
                label.Text = formatted;
            }
        }
    }

    private void EnsureBookmarkUpdatePopup()
    {
        if (_bookmarkUpdatePopup is not null)
        {
            return;
        }

        var popup = new Border
        {
            Width = 520,
            MaxWidth = 560,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
            SnapsToDevicePixels = true,
        };
        popup.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0A0A0ABrush");
        popup.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        _bookmarkUpdatePopupTranslate = new TranslateTransform(0, 6);
        popup.RenderTransform = _bookmarkUpdatePopupTranslate;

        var root = new StackPanel { Orientation = Orientation.Vertical };
        _bookmarkUpdatePopupTitle = new TextBlock
        {
            Text = "Bookmark Refresh",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        };
        _bookmarkUpdatePopupTitle.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        _bookmarkUpdatePopupDetail = new TextBlock
        {
            Text = "Preparing...",
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 8),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _bookmarkUpdatePopupDetail.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        _bookmarkUpdatePopupProgress = UiControls.CreateProgressBar("PopupDeterminateProgressBarStyle");

        root.Children.Add(_bookmarkUpdatePopupTitle);
        root.Children.Add(_bookmarkUpdatePopupDetail);
        root.Children.Add(_bookmarkUpdatePopupProgress);

        var feedLabel = new TextBlock
        {
            Text = "Checked series",
            FontSize = 10,
            Margin = new Thickness(0, 0, 0, 6),
        };
        feedLabel.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        root.Children.Add(feedLabel);

        _bookmarkUpdatePopupFeed = new StackPanel
        {
            Orientation = Orientation.Vertical,
        };
        _bookmarkUpdatePopupEmptyText = new TextBlock
        {
            Text = "No updates yet.",
            FontSize = 10,
            Margin = new Thickness(0, 0, 0, 4),
        };
        _bookmarkUpdatePopupEmptyText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        root.Children.Add(_bookmarkUpdatePopupFeed);

        RenderBookmarkUpdateFeed();

        popup.Child = root;
        _bookmarkUpdatePopup = popup;

        if (_bookmarkUpdatePopupHideTimer is null)
        {
            _bookmarkUpdatePopupHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
            _bookmarkUpdatePopupHideTimer.Tick += OnBookmarkUpdatePopupHideTimerTick;
        }

        if (MainWindowRootGrid.ColumnDefinitions.Count > 1)
        {
            Grid.SetColumn(popup, 1);
        }
        Grid.SetRowSpan(popup, 4);
        Panel.SetZIndex(popup, 9000);
        MainWindowRootGrid.Children.Add(popup);
    }

    private void OnBookmarkUpdatePopupHideTimerTick(object? sender, EventArgs e)
    {
        _bookmarkUpdatePopupHideTimer?.Stop();
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        HideBookmarkUpdatePopup();
    }

    private void ShowBookmarkUpdatePopup(string detail)
    {
        if (!CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed())
        {
            return;
        }

        EnsureBookmarkUpdatePopup();
        _bookmarkUpdatePopupHideTimer?.Stop();

        if (_bookmarkUpdatePopupTitle is not null)
        {
            _bookmarkUpdatePopupTitle.Text = "Bookmark Refresh";
        }

        if (_bookmarkUpdatePopupDetail is not null)
        {
            _bookmarkUpdatePopupDetail.Text = detail;
        }

        if (_bookmarkUpdatePopup is null)
        {
            return;
        }

        TransitionBookmarkUpdatePopup(show: true);
    }

    private void ScheduleBookmarkUpdatePopupHide()
    {
        if (!CanTouchMainWindowUi())
        {
            _bookmarkUpdatePopupHideTimer?.Stop();
            return;
        }

        _bookmarkUpdatePopupHideTimer?.Stop();
        _bookmarkUpdatePopupHideTimer?.Start();
    }

    private void HideBookmarkUpdatePopup()
    {
        if (!CanTouchMainWindowUi() ||
            _bookmarkUpdatePopup is null ||
            _bookmarkUpdatePopup.Visibility != Visibility.Visible)
        {
            return;
        }

        TransitionBookmarkUpdatePopup(show: false);
    }


    private void TransitionBookmarkUpdatePopup(bool show)
    {
        if (_bookmarkUpdatePopup is null)
        {
            return;
        }

        var popup = _bookmarkUpdatePopup;
        var translate = _bookmarkUpdatePopupTranslate;
        var transitionVersion = ++_bookmarkUpdatePopupTransitionVersion;
        var wasVisible = popup.Visibility == Visibility.Visible;


        var currentOpacity = popup.Opacity;
        var currentTranslateY = translate?.Y ?? 0;
        popup.BeginAnimation(UIElement.OpacityProperty, null);
        translate?.BeginAnimation(TranslateTransform.YProperty, null);
        popup.Opacity = currentOpacity;
        if (translate is not null)
        {
            translate.Y = currentTranslateY;
        }

        if (show)
        {
            popup.IsHitTestVisible = true;
            popup.Visibility = Visibility.Visible;

            if (!ShouldRunDecorativeAnimations)
            {
                popup.Opacity = 1;
                if (translate is not null)
                {
                    translate.Y = 0;
                }

                return;
            }

            var fromOpacity = wasVisible ? currentOpacity : 0;
            var fromTranslateY = wasVisible ? currentTranslateY : 6;
            popup.Opacity = 1;
            if (translate is not null)
            {
                translate.Y = 0;
            }

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            popup.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(fromOpacity, 1, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.Stop,
                },
                HandoffBehavior.SnapshotAndReplace);
            if (translate is not null)
            {
                translate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(fromTranslateY, 0, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = ease,
                        FillBehavior = FillBehavior.Stop,
                    },
                    HandoffBehavior.SnapshotAndReplace);
            }

            return;
        }

        popup.IsHitTestVisible = false;
        if (!ShouldRunDecorativeAnimations)
        {
            popup.Opacity = 0;
            if (translate is not null)
            {
                translate.Y = 6;
            }

            popup.Visibility = Visibility.Collapsed;
            return;
        }

        popup.Opacity = 0;
        if (translate is not null)
        {
            translate.Y = 6;
        }

        var hide = new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        hide.Completed += (_, _) =>
        {
            if (_isWindowClosed ||
                transitionVersion != _bookmarkUpdatePopupTransitionVersion ||
                !ReferenceEquals(_bookmarkUpdatePopup, popup))
            {
                return;
            }

            popup.Visibility = Visibility.Collapsed;
        };

        popup.BeginAnimation(UIElement.OpacityProperty, hide, HandoffBehavior.SnapshotAndReplace);
        if (translate is not null)
        {
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(currentTranslateY, 6, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop,
                },
                HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void AnimateBookmarkUpdatePopupProgress(double target, int durationMs)
    {
        if (_bookmarkUpdatePopupProgress is null)
        {
            return;
        }

        AnimateProgressValue(_bookmarkUpdatePopupProgress, target, durationMs);
    }

    private static void AnimateProgressValue(ProgressBar progress, double target, int durationMs)
    {
        target = Math.Clamp(target, progress.Minimum, progress.Maximum);
        var current = Math.Clamp(progress.Value, progress.Minimum, progress.Maximum);


        progress.BeginAnimation(RangeBase.ValueProperty, null);
        if (!ShouldRunDecorativeAnimations || Math.Abs(target - current) < 0.01)
        {
            progress.Value = target;
            return;
        }

        progress.Value = target;
        progress.BeginAnimation(RangeBase.ValueProperty,
            new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(Math.Max(0, durationMs)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void AppendBookmarkUpdateRecentItem(BookmarkUpdateEntry entry)
    {
        if (!CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed() || _bookmarkUpdatePopupFeed is null)
        {
            return;
        }

        if (entry.HasUpdate)
        {
            _bookmarkUpdateRecentItems.Insert(0, entry);
        }
        else
        {
            _bookmarkUpdateRecentItems.Add(entry);
        }

        if (_bookmarkUpdateRecentItems.Count > 6)
        {
            var nonUpdatedIndex = _bookmarkUpdateRecentItems.FindLastIndex(x => !x.HasUpdate);
            if (nonUpdatedIndex >= 0)
            {
                _bookmarkUpdateRecentItems.RemoveAt(nonUpdatedIndex);
            }
            else
            {
                _bookmarkUpdateRecentItems.RemoveAt(_bookmarkUpdateRecentItems.Count - 1);
            }
        }

        RenderBookmarkUpdateFeed();
    }

    private void RenderBookmarkUpdateFeed()
    {
        if (_bookmarkUpdatePopupFeed is null)
        {
            return;
        }

        _bookmarkUpdatePopupFeed.Children.Clear();
        if (_bookmarkUpdateRecentItems.Count == 0)
        {
            if (_bookmarkUpdatePopupEmptyText is not null)
            {
                _bookmarkUpdatePopupFeed.Children.Add(_bookmarkUpdatePopupEmptyText);
            }
            return;
        }

        foreach (var item in _bookmarkUpdateRecentItems)
        {
            _bookmarkUpdatePopupFeed.Children.Add(BuildBookmarkUpdateFeedItem(item));
        }
    }

    private UIElement BuildBookmarkUpdateFeedItem(BookmarkUpdateEntry entry)
    {
        var host = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 6),
        };
        host.SetResourceReference(Border.BackgroundProperty,
            entry.HasUpdate ? "ThemeSurface111111Brush" : "ThemeSurface0D0D0DBrush");
        host.SetResourceReference(Border.BorderBrushProperty,
            entry.HasUpdate ? "ThemeBorder3A3A3ABrush" : "ThemeBorder232323Brush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = new Border
        {
            Width = 44,
            Height = 60,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        cover.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder292929Brush");
        cover.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        cover.Child = CreateCoverThumbnail(entry.CoverUrl);
        Grid.SetColumn(cover, 0);
        grid.Children.Add(cover);

        var textStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var feedTitle = new TextBlock
        {
            Text = entry.Title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        feedTitle.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        textStack.Children.Add(feedTitle);

        var feedSite = new TextBlock
        {
            Text = SiteNameHelper.FormatDisplayName(entry.Site),
            FontSize = 10,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        feedSite.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        textStack.Children.Add(feedSite);

        var deltaText = !entry.FetchSucceeded
            ? "Check failed"
            : entry.NewChapters > 0
                ? $"+{entry.NewChapters} new chapters"
                : entry.LatestChanged
                    ? "Updated"
                    : "No new chapters";
        var feedDelta = new TextBlock
        {
            Text = $"{deltaText} • {entry.TotalChapters} total",
            FontSize = 10,
            Margin = new Thickness(0, 2, 0, 0),
        };
        feedDelta.SetResourceReference(TextBlock.ForegroundProperty,
            entry.HasUpdate ? "ThemeTextE8E8E8Brush" : "ThemeText7A7A7ABrush");
        textStack.Children.Add(feedDelta);

        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        host.Child = grid;
        return host;
    }

    private static bool HasResolvedBookmarkLatestBaseline(string? latestText)
    {
        return !string.IsNullOrWhiteSpace(latestText) && !ShouldRefetchBookmarkLatestLabel(latestText);
    }

    private void ResolveBookmarkRefreshBaseline(
        BookmarkRow row,
        string key,
        out string? previousLatest,
        out int previousChapterCount)
    {
        _latestChapterByCardKey.TryGetValue(key, out var cachedLatest);
        if (HasResolvedBookmarkLatestBaseline(cachedLatest))
        {
            previousLatest = cachedLatest;
        }
        else if (!string.IsNullOrWhiteSpace(row.LatestChapter) && !ShouldRefetchBookmarkLatestLabel(row.LatestChapter))
        {
            previousLatest = row.LatestChapter.Trim();
        }
        else
        {
            previousLatest = HasResolvedBookmarkLatestBaseline(cachedLatest)
                ? cachedLatest
                : row.LatestChapter?.Trim();
        }

        if (_bookmarkChapterCounts.TryGetValue(key, out previousChapterCount) && previousChapterCount > 0)
        {
            return;
        }

        previousChapterCount = Math.Max(0, row.ChapterCount);
    }

    private static int ComputeBookmarkNewChapterDelta(int chapterCount, int previousChapterCount, string? previousLatest)
    {
        var hasBaseline = previousChapterCount > 0 || HasResolvedBookmarkLatestBaseline(previousLatest);
        return hasBaseline ? Math.Max(0, chapterCount - Math.Max(0, previousChapterCount)) : 0;
    }

    private BookmarkUpdateEntry BuildBookmarkUpdateEntry(
        string title,
        string site,
        string? coverUrl,
        string latestText,
        string? previousLatest,
        int chapterCount,
        int previousChapterCount,
        bool fetchSucceeded = true)
    {
        var normalizedTitle = string.IsNullOrWhiteSpace(title) ? "Untitled series" : title.Trim();
        if (normalizedTitle.Length > 44)
        {
            normalizedTitle = normalizedTitle[..41] + "...";
        }

        var newChapters = ComputeBookmarkNewChapterDelta(chapterCount, previousChapterCount, previousLatest);

        var latestChanged = !string.Equals(previousLatest ?? string.Empty, latestText, StringComparison.OrdinalIgnoreCase)
            && !ShouldRefetchBookmarkLatestLabel(latestText)
            && (string.IsNullOrWhiteSpace(previousLatest) || !ShouldRefetchBookmarkLatestLabel(previousLatest));

        return new BookmarkUpdateEntry
        {
            Title = normalizedTitle,
            Site = site,
            CoverUrl = coverUrl,
            NewChapters = newChapters,
            TotalChapters = chapterCount,
            LatestChanged = latestChanged,
            FetchSucceeded = fetchSucceeded,
        };
    }

    private bool UpdateBookmarkUpdatePopupProgress(
        string title,
        string site,
        string? coverUrl,
        string latestText,
        string? previousLatest,
        int chapterCount,
        int previousChapterCount,
        int current,
        int total,
        bool fetchSucceeded = true)
    {
        if (!CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed())
        {
            return false;
        }

        if (_bookmarkUpdatePopupDetail is not null)
        {
            _bookmarkUpdatePopupDetail.Text = $"Fetching {current}/{total}...";
        }

        if (_bookmarkUpdatePopupProgress is not null)
        {
            var target = (double)current / Math.Max(1, total) * 100d;
            AnimateBookmarkUpdatePopupProgress(target, durationMs: 190);
        }

        var entry = BuildBookmarkUpdateEntry(
            title,
            site,
            coverUrl,
            latestText,
            previousLatest,
            chapterCount,
            previousChapterCount,
            fetchSucceeded);
        AppendBookmarkUpdateRecentItem(entry);
        return entry.HasUpdate;
    }

    private void CompleteBookmarkUpdatePopup(string message)
    {
        if (!CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed())
        {
            return;
        }

        if (_bookmarkUpdatePopupDetail is not null)
        {
            _bookmarkUpdatePopupDetail.Text = message;
        }

        if (_bookmarkUpdatePopupProgress is not null)
        {
            AnimateBookmarkUpdatePopupProgress(100, durationMs: 220);
        }
    }

    private void SetBookmarkFetchStatusVisible(bool visible)
    {
        if (!CanTouchMainWindowUi() || (visible && !IsBookmarkRefreshUiAllowed()))
        {
            return;
        }

        if (_bookmarkFetchRow is not null)
        {
            _bookmarkFetchRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_bookmarkFetchInfoText is not null)
        {
            _bookmarkFetchInfoText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_bookmarkFetchProgress is not null)
        {
            _bookmarkFetchProgress.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task<(int successCount, int total, int updatedCount)> RefreshBookmarkChapterMetadataAsync(bool showProgress, CancellationToken cancellationToken)
    {
        var history = GetBookmarkReadHistorySnapshot(forceReload: true);
        var rows = _bookmarkRows.ToList();
        var total = rows.Count;
        if (total == 0)
        {
            return (0, 0, 0);
        }

        if (showProgress && _bookmarkBackgroundRefreshRunning)
        {
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (CanTouchMainWindowUi())
                    {
                        StatusTextBlock.Text = "A background bookmark refresh is already running. Try again shortly.";
                    }
                }, DispatcherPriority.Normal, cancellationToken);
            }
            catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (InvalidOperationException)
            {

            }

            return (0, total, 0);
        }

        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return (0, total, 0);
        }

        using var refreshMetric = PerfTelemetry.Track(
            showProgress
                ? "bookmark.metadata.refresh.manual.ms"
                : "bookmark.metadata.refresh.background.ms");

        var successCount = 0;
        var completedCount = 0;
        var updatedCount = 0;
        var successfullyCheckedKeys = new System.Collections.Concurrent.ConcurrentBag<string>();
        var parallelism = Math.Clamp(BookmarkMetadataRefreshConcurrency, 1, total);


        var forceChapterRefresh = showProgress;


        var refreshBaselines = new Dictionary<string, (string? Latest, int ChapterCount)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var baselineKey = BookmarkRefreshItemContext.Create(row, _currentSite).Key;
            if (!refreshBaselines.ContainsKey(baselineKey))
            {
                ResolveBookmarkRefreshBaseline(row, baselineKey, out var baselineLatest, out var baselineCount);
                refreshBaselines[baselineKey] = (baselineLatest, baselineCount);
            }
        }

        if (showProgress)
        {
            lock (_bookmarkRefreshProgressGate)
            {
                _bookmarkRefreshDisplayedProgress = 0;
            }
        }

        await Parallel.ForEachAsync(
            rows,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellationToken,
            },
            async (row, token) =>
            {
                var refreshContext = BookmarkRefreshItemContext.Create(row, _currentSite);
                var key = refreshContext.Key;
                var site = refreshContext.Site;

                var latestText = "Chapter data unavailable";
                var unread = 0;
                var rowSucceeded = false;
                var rowTimer = Stopwatch.StartNew();
                IReadOnlyList<ChapterItem> chapters = [];

                if (!refreshContext.HasResolvableSite)
                {
                    PerfTelemetry.Record("bookmark.metadata.item.ms", rowTimer.Elapsed.TotalMilliseconds);
                }
                else
                {
                    try
                    {

                        using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        itemCts.CancelAfter(TimeSpan.FromSeconds(15));

                        chapters = await TrackSourceOperationAsync(
                            site,
                            sourceToken => _scraperService.GetChaptersAsync(site, row.Id, sourceToken, forceChapterRefresh),
                            itemCts.Token);

                        if (chapters.Count == 0)
                        {

                            latestText = "Chapter data unavailable";
                        }
                        else
                        {
                            TryGetReadSetForBookmark(history, row, out var readSet);
                            unread = CountUnreadChapters(chapters, readSet);

                            var latest = FindLatestChapter(chapters) ?? chapters.First();
                            latestText = latest.Name;
                            rowSucceeded = true;
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {


                        latestText = "Chapter data unavailable";
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        latestText = "Chapter data unavailable";
                    }
                    finally
                    {
                        PerfTelemetry.Record("bookmark.metadata.item.ms", rowTimer.Elapsed.TotalMilliseconds);
                    }
                }

                var completed = Interlocked.Increment(ref completedCount);
                if (rowSucceeded)
                {
                    Interlocked.Increment(ref successCount);
                    successfullyCheckedKeys.Add(key);
                }

                int progressIndex;
                if (showProgress)
                {
                    lock (_bookmarkRefreshProgressGate)
                    {
                        if (completed > _bookmarkRefreshDisplayedProgress)
                        {
                            _bookmarkRefreshDisplayedProgress = completed;
                        }

                        progressIndex = _bookmarkRefreshDisplayedProgress;
                    }
                }
                else
                {
                    progressIndex = completed;
                }

                bool updateDetected;
                try
                {
                    updateDetected = await Dispatcher.InvokeAsync(() =>
                    {


                        if (!refreshBaselines.TryGetValue(key, out var baseline))
                        {
                            ResolveBookmarkRefreshBaseline(row, key, out var fallbackLatest, out var fallbackCount);
                            baseline = (fallbackLatest, fallbackCount);
                        }

                        var previousLatest = baseline.Latest;
                        var previousChapterCount = baseline.ChapterCount;

                        if (rowSucceeded)
                        {
                            _latestChapterByCardKey[key] = latestText;
                            _bookmarkUnreadCounts[key] = Math.Max(0, unread);
                            _bookmarkChapterCounts[key] = chapters.Count;

                            if (CanTouchMainWindowUi())
                            {
                                ApplyBookmarkLatestLabel(key, latestText);
                                UpdateBookmarkUnreadBadgeVisual(key, unread);
                            }
                        }

                        if (!showProgress || !CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed())
                        {
                            return rowSucceeded && BuildBookmarkUpdateEntry(
                                row.Title,
                                site,
                                row.Image,
                                latestText,
                                previousLatest,
                                chapters.Count,
                                previousChapterCount).HasUpdate;
                        }

                        return UpdateBookmarkFetchUi(
                            row.Title,
                            site,
                            row.Image,
                            rowSucceeded ? latestText : (previousLatest ?? latestText),
                            previousLatest,
                            rowSucceeded ? chapters.Count : previousChapterCount,
                            previousChapterCount,
                            progressIndex,
                            total,
                            rowSucceeded);
                    }, DispatcherPriority.Background, token);
                }
                catch (TaskCanceledException)
                {
                    throw new OperationCanceledException(token);
                }
                catch (InvalidOperationException)
                {
                    return;
                }

                if (updateDetected)
                {
                    Interlocked.Increment(ref updatedCount);

                    try
                    {
                        NotifyNewChapterFromBookmark(
                            site,
                            row.Id,
                            row.Title,
                            row.Image,
                            latestText,
                            hasUpdate: true);
                    }
                    catch
                    {

                    }
                }
            });

        _bookmarkLastRefreshUtc = DateTime.UtcNow;

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                PersistBookmarkMetadataFromCaches(
                    forceSave: showProgress,
                    successfullyCheckedKeys: successfullyCheckedKeys);

                if (CanTouchMainWindowUi())
                {
                    ApplyBookmarkLatestLabelsFromCache();
                    UpdateBookmarkNavBadge();
                }
            }, DispatcherPriority.Background, cancellationToken);
        }
        catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (InvalidOperationException)
        {

        }

        return (successCount, total, updatedCount);
    }

    private void HydrateBookmarkMetadataCaches(IReadOnlyList<BookmarkRow> rows)
    {
        foreach (var row in rows)
        {
            var key = BuildBookmarkKey(row);
            if (!string.IsNullOrWhiteSpace(row.LatestChapter))
            {
                _latestChapterByCardKey[key] = row.LatestChapter.Trim();
            }

            _bookmarkChapterCounts[key] = Math.Max(0, row.ChapterCount);
            _bookmarkUnreadCounts[key] = Math.Max(0, row.UnreadCount);
        }
    }

    private void PersistBookmarkMetadataFromCaches(
        bool forceSave = false,
        IEnumerable<string>? successfullyCheckedKeys = null)
    {
        if (_bookmarkRows.Count == 0)
        {
            return;
        }

        var checkedKeySet = successfullyCheckedKeys is null
            ? null
            : new HashSet<string>(successfullyCheckedKeys, StringComparer.OrdinalIgnoreCase);

        var changed = forceSave;
        var now = DateTime.UtcNow;
        foreach (var row in _bookmarkRows)
        {
            var key = BuildBookmarkKey(row);
            var rowChanged = false;

            if (_latestChapterByCardKey.TryGetValue(key, out var latest) && !string.IsNullOrWhiteSpace(latest))
            {
                var normalizedLatest = latest.Trim();
                if (!string.Equals(row.LatestChapter, normalizedLatest, StringComparison.OrdinalIgnoreCase))
                {
                    row.LatestChapter = normalizedLatest;
                    rowChanged = true;
                }
            }

            if (_bookmarkChapterCounts.TryGetValue(key, out var chapterCount) && row.ChapterCount != chapterCount)
            {
                row.ChapterCount = chapterCount;
                rowChanged = true;
            }

            if (_bookmarkUnreadCounts.TryGetValue(key, out var unread) && row.UnreadCount != unread)
            {
                row.UnreadCount = unread;
                rowChanged = true;
            }

            if (checkedKeySet is not null && checkedKeySet.Contains(key))
            {
                if (!row.LastCheckedUtc.HasValue || row.LastCheckedUtc.Value < now)
                {
                    row.LastCheckedUtc = now;
                    rowChanged = true;
                }
            }

            if (rowChanged)
            {
                changed = true;
            }
        }

        if (changed)
        {
            SaveBookmarkRows(_bookmarkRows);
        }
    }

    private string ResolveBookmarkLatestLabel(string bookmarkKey, BookmarkRow row)
    {
        if (_latestChapterByCardKey.TryGetValue(bookmarkKey, out var latest) && !string.IsNullOrWhiteSpace(latest))
        {
            return FormatDashboardChapterLabel(latest);
        }

        if (!string.IsNullOrWhiteSpace(row.LatestChapter))
        {
            return FormatDashboardChapterLabel(row.LatestChapter);
        }

        return FormatDashboardChapterLabel(null);
    }

    private void ApplyBookmarkLatestLabelsFromCache()
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        PruneStaleBookmarkLatestChapterExtraLabels();

        foreach (var pair in _bookmarkLatestChapterTextBlocks)
        {
            if (_latestChapterByCardKey.TryGetValue(pair.Key, out var latest))
            {
                ApplyBookmarkLatestLabel(pair.Key, latest);
            }
        }

        foreach (var pair in _bookmarkUnreadCounts)
        {
            UpdateBookmarkUnreadBadgeVisual(pair.Key, pair.Value);
        }
    }

    private bool UpdateBookmarkFetchUi(
        string title,
        string site,
        string? coverUrl,
        string latestText,
        string? previousLatest,
        int chapterCount,
        int previousChapterCount,
        int current,
        int total,
        bool fetchSucceeded = true)
    {
        if (!CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed())
        {
            return false;
        }

        EnsureBookmarkUpdatePopup();
        _bookmarkUpdatePopupHideTimer?.Stop();
        if (_bookmarkUpdatePopup is { Visibility: Visibility.Visible })
        {
            if (_bookmarkUpdatePopupDetail is not null)
            {
                _bookmarkUpdatePopupDetail.Text = $"Fetching {current}/{total}...";
            }
        }
        else
        {
            ShowBookmarkUpdatePopup($"Fetching {current}/{total}...");
        }

        if (_bookmarkFetchInfoText is not null)
        {
            _bookmarkFetchInfoText.Text = $"Fetching {current}/{total}: {title} from {SiteNameHelper.FormatDisplayName(site)}";

            if (_bookmarkFetchInfoText.RenderTransform is not TranslateTransform t)
            {
                t = new TranslateTransform(0, 0);
                _bookmarkFetchInfoText.RenderTransform = t;
            }


            _bookmarkFetchInfoText.BeginAnimation(UIElement.OpacityProperty, null);
            _bookmarkFetchInfoText.Opacity = 1;
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.Y = 0;
        }

        if (_bookmarkFetchProgress is not null)
        {
            var target = (double)current / Math.Max(1, total) * 100d;
            AnimateProgressValue(_bookmarkFetchProgress, target, durationMs: 220);
        }

        return UpdateBookmarkUpdatePopupProgress(
            title,
            site,
            coverUrl,
            latestText,
            previousLatest,
            chapterCount,
            previousChapterCount,
            current,
            total,
            fetchSucceeded);
    }

    private void UpdateBookmarkFetchCompletion(int successCount, int total, int updatedCount)
    {
        if (!CanTouchMainWindowUi() || !IsBookmarkRefreshUiAllowed())
        {
            return;
        }

        var failedCount = Math.Max(0, total - successCount);
        var failedSuffix = failedCount > 0 ? $" • {failedCount} failed" : string.Empty;

        if (_bookmarkFetchInfoText is not null)
        {
            _bookmarkFetchInfoText.Text = updatedCount > 0
                ? $"Done. Checked {successCount}/{total} bookmarked series • {updatedCount} with new chapters{failedSuffix}."
                : failedCount > 0
                    ? $"Done. Checked {successCount}/{total} bookmarked series{failedSuffix}."
                    : $"Done. Checked {successCount}/{total} bookmarked series.";
            _bookmarkFetchInfoText.BeginAnimation(UIElement.OpacityProperty, null);
            _bookmarkFetchInfoText.Opacity = 1;
        }

        if (_bookmarkFetchProgress is not null)
        {
            AnimateProgressValue(_bookmarkFetchProgress, 100, durationMs: 280);
        }

        var detail = updatedCount > 0
            ? $"Done. Checked {successCount}/{total} series • {updatedCount} with new chapters{failedSuffix}."
            : failedCount > 0
                ? $"Done. Checked {successCount}/{total} series{failedSuffix}."
                : $"Done. Checked {successCount}/{total} series.";
        CompleteBookmarkUpdatePopup(detail);
    }

    private void UpdateBookmarkUnreadBadgeVisual(string bookmarkKey, int unread)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        if (_bookmarkUnreadTexts.TryGetValue(bookmarkKey, out var text) && _bookmarkUnreadBadges.TryGetValue(bookmarkKey, out var badge))
        {
            var normalizedUnread = Math.Max(0, unread);
            var nextLabel = normalizedUnread.ToString(CultureInfo.InvariantCulture);
            var displayChanged = !string.Equals(text.Text, nextLabel, StringComparison.Ordinal);

            text.Text = nextLabel;
            ApplyBookmarkUnreadBadgeChrome(badge, text, normalizedUnread);

            if (normalizedUnread > 0 && displayChanged && ShouldRunDecorativeAnimations)
            {
                AnimateUnreadBadgeTick(badge);
            }
        }
    }

    private void ApplyBookmarkUnreadBadgeChrome(Border badge, TextBlock text, int unread)
    {
        var hasUnread = unread > 0;
        badge.Visibility = hasUnread ? Visibility.Visible : Visibility.Collapsed;
        if (!hasUnread)
        {
            badge.BorderThickness = new Thickness(0);
            return;
        }

        badge.SetResourceReference(Border.BackgroundProperty, "ThemeUnreadBadgeSurfaceBrush");
        badge.BorderThickness = new Thickness(0);
        text.SetResourceReference(TextBlock.ForegroundProperty, "ThemeUnreadBadgeBrush");
    }

    private static void AnimateUnreadBadgeTick(Border badge)
    {
        if (badge.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            badge.RenderTransformOrigin = new Point(0.5, 0.5);
            badge.RenderTransform = scale;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (!MainWindow.ShouldRunDecorativeAnimations)
        {
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            return;
        }

        var pulseX = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(150),
        };
        pulseX.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        pulseX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));

        var pulseY = pulseX.Clone();
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulseX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulseY);
    }

    private void UpdateBookmarkSelectionInfo()
    {
        if (_bookmarkSelectionModeButton is not null
            && _bookmarkSelectionModeButton.IsChecked != _bookmarkSelectionStickyMode)
        {
            _suppressBookmarkSelectionModeSync = true;
            try
            {
                _bookmarkSelectionModeButton.IsChecked = _bookmarkSelectionStickyMode;
            }
            finally
            {
                _suppressBookmarkSelectionModeSync = false;
            }
        }

        if (_bookmarkSelectionCountText is not null)
        {
            var selected = _selectedBookmarkKeys.Count;
            _bookmarkSelectionCountText.Text = selected == 1
                ? "1 selected"
                : $"{selected} selected";
            _bookmarkSelectionCountText.SetResourceReference(TextBlock.ForegroundProperty,
                selected > 0 ? "ThemeTextE8E8E8Brush" : "ThemeText7A7A7ABrush");
        }

        ApplyBookmarkToolbarActionStates();
    }
}
