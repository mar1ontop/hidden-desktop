using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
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
    private sealed record DownloadedSeriesSelection(
        bool IsAnime,
        string Site,
        string SeriesId,
        string Title,
        bool IsLightNovel = false);

    private readonly Dictionary<string, DownloadedSeriesSelection> _downloadedSeriesSelections = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedDownloadedSeriesKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _downloadedSelectionOutlines = new(StringComparer.OrdinalIgnoreCase);

    private async void OnBookmarksClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadBookmarksDashboardAsync(forceReload: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "OnBookmarksClick failed.", ex);
        }
    }

    private async void OnBookmarksReloadClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadBookmarksDashboardAsync(forceReload: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "OnBookmarksReloadClick failed.", ex);
        }
    }

    private async Task LoadBookmarksDashboardAsync(bool forceReload)
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        PrepareLeavingSeriesForDashboardNavigation();
        PrepareViewTransitionDirection(DashboardSectionMode.Bookmarks);
        _dashboardSection = DashboardSectionMode.Bookmarks;
        UpdateTopNavActivePill();
        _historyLoadVersion++;
        var thisLoadVersion = ++_loadVersion;
        _bookmarkRenderVersion++;
        CancelActiveSearch();
        SetSearchModeLayout(active: false);


        _latestItems.Clear();
        ClearBookmarkStrips();

        ShowDashboardMode();
        SetDashboardBookmarkMode(true);
        SyncDashboardChromeForCurrentSection();
        LatestSectionTitle.Text = "Bookmarks";
        BookmarkEmptyStateHost.Child = DashboardCardFactory.CreateBookmarkSkeletonWrap(8);
        BookmarkEmptyStateHost.Visibility = Visibility.Visible;

        try
        {
            _bookmarkRows = GetBookmarkRowsForDashboard(forceReload);
            if (!IsBookmarksDashboardLoadStillValid(thisLoadVersion))
            {
                return;
            }

            HydrateBookmarkMetadataCaches(_bookmarkRows);
            RefreshBookmarkUnreadCountsFromHistory(forceReloadHistory: forceReload);
            PersistBookmarkMetadataFromCaches();
            UpdateBookmarkNavBadge();

            if (forceReload)
            {
                InvalidateBookmarkReadHistoryCache();
                _selectedBookmarkKeys.Clear();
                _bookmarkSelectionStickyMode = false;
                _bookmarkSectionFilter = "All";
                _bookmarkSearchQuery = string.Empty;
                _bookmarkPendingSearchQuery = string.Empty;
                _bookmarkSortMode = "Title";
                if (BookmarkSidebarSearchText is not null)
                {
                    BookmarkSidebarSearchText.Text = string.Empty;
                }

                if (_bookmarkClearFiltersButton is not null)
                {
                    _bookmarkClearFiltersButton.Visibility = Visibility.Collapsed;
                }
            }

            _bookmarkPendingSearchQuery = _bookmarkSearchQuery;
            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmarks");

            if (!IsBookmarksDashboardLoadStillValid(thisLoadVersion))
            {
                return;
            }

            if (_bookmarkRows.Count == 0)
            {
                StatusTextBlock.Text = UiCopy.BookmarksEmptyDetail;
            }
            else
            {
                StatusTextBlock.Text = $"Loaded {_bookmarkRows.Count} bookmark{(_bookmarkRows.Count == 1 ? string.Empty : "s")}.";
                _ = RefreshBookmarkMetadataIfNeededAsync(force: forceReload);
            }
        }
        catch (Exception ex)
        {
            if (!IsBookmarksDashboardLoadStillValid(thisLoadVersion))
            {
                return;
            }

            AppLogger.Error("ui.bookmarks", "LoadBookmarksDashboard failed.", ex);
            StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmarks");
        }
    }

    private async void OnDownloadedClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await PopulateDownloadedMode();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.downloaded", "OnDownloadedClick failed.", ex);
        }
    }

    private async Task PopulateDownloadedMode()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }


        if (_isBookmarksDashboardActive)
        {
            _bookmarkRenderVersion++;
            SetDashboardBookmarkMode(false);
        }

        PrepareViewTransitionDirection(DashboardSectionMode.Downloaded);
        _dashboardSection = DashboardSectionMode.Downloaded;
        UpdateTopNavActivePill();
        _historyLoadVersion++;
        var thisLoadVersion = ++_loadVersion;
        CancelActiveSearch();
        SetSearchModeLayout(active: false);

        _latestItems.Clear();
        ResetDownloadedSelectionState();
        _popularItems.Clear();

        _lastDashboardRenderSignature = null;
        _lastDashboardLayoutFingerprint = null;
        BumpCoverCacheEpoch();
        StopHeroAutoScroll();
        try { HeroRailPanel.Children.Clear(); } catch { }


        ShowDashboardMode(animate: false);
        SyncDashboardChromeForCurrentSection();
        LatestSectionTitle.Text = "Downloaded";
        PopulateLatestSkeletonRows();

        try
        {
            var mediaMode = UserPreferencesService.Instance.AppMediaMode;
            if (mediaMode == Nf10.Core.Models.AppMediaMode.Anime)
            {
                await PopulateDownloadedAnimeModeAsync(thisLoadVersion);
            }
            else if (mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel)
            {
                await PopulateDownloadedLightNovelModeAsync(thisLoadVersion);
            }
            else
            {
                await PopulateDownloadedMangaModeAsync(thisLoadVersion);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("history.offline", "Failed to populate downloaded mode.", ex);
            if (thisLoadVersion != _loadVersion || _isWindowClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            StatusTextBlock.Text = UiCopy.CouldNotLoad("downloads");
        }
    }

    private async Task PopulateDownloadedMangaModeAsync(int thisLoadVersion)
    {
        // The chapter index load can rebuild the whole offline tree. Keep that scan off the UI thread.
        var downloaded = await Task.Run(OfflineChapterService.Instance.GetDownloadedSeries).ConfigureAwait(true);
        if (thisLoadVersion != _loadVersion || _isWindowClosed) return;

        _latestItems.Clear();
        AddDownloadedActiveTransfersPanel();
        if (downloaded.Count == 0)
        {
            if (OfflineSessionPolicy.IsOffline)
            {
                _latestItems.Add(EmptyStatePanelFactory.CreateOfflineMain(
                    viewDownloadsAction: ("Refresh", () => _ = PopulateDownloadedMode())));
                StatusTextBlock.Text = UiCopy.OfflineHomeDetail;
            }
            else
            {
                _latestItems.Add(EmptyStatePanelFactory.CreateDownloadedEmpty());
                StatusTextBlock.Text = UiCopy.DownloadedEmptyDetail;
            }
            return;
        }

        LatestSectionTitle.Text = "Downloaded Manga";

        var root = ProjectPaths.ResolveRepoRoot();
        var seriesSnapshot = downloaded.ToList();
        var resolvedCovers = await Task.Run(() => seriesSnapshot.Select(series =>
        {
            var coverUrl = series.CoverUrl;
            var resolved = OfflineChapterService.Instance.ResolveSeriesCoverDisplayUrl(
                series.Site,
                series.MangaId,
                fallbackRemoteUrl: coverUrl);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }

            return TryResolveSafeOfflineCoverUri(root, series.LocalCoverPath, out var localCoverUri)
                ? localCoverUri
                : coverUrl ?? string.Empty;
        }).ToList()).ConfigureAwait(true);
        if (thisLoadVersion != _loadVersion)
        {
            return;
        }

        int count = 0;
        const int cols = 2;
        for (var i = 0; i < seriesSnapshot.Count; i += cols)
        {
            if (thisLoadVersion != _loadVersion) return;

            var row = new Grid { Margin = new Thickness(0, 0, 0, 8), MinHeight = 104 };
            for (var c = 0; c < cols; c++)
            {
                if (c > 0)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                }
                row.ColumnDefinitions.Add(new ColumnDefinition());
            }

            for (var c = 0; c < cols; c++)
            {
                var index = i + c;
                if (index >= seriesSnapshot.Count) break;

                var series = seriesSnapshot[index];
                var coverUrl = resolvedCovers[index];

                var card = new MangaCard
                {
                    Id = series.MangaId,
                    Title = series.Title,
                    ImageUrl = coverUrl ?? string.Empty,
                    Source = series.Site,
                };

                var cardUi = DashboardCardFactory.CreateLatestCard(
                    card,
                    column: c * 2,
                    isSearchModeActive: false,
                    sourceLabel: series.Site.ToUpperInvariant(),
                    hasReadProgress: false,
                    continueLabel: null,
                    cachedLatestChapter: $"{series.ChapterCount} chapters offline",
                    createPosterImage: CreateLatestThumbPosterImage,
                    openSeriesAsync: c => OpenSeriesAsync(c),
                    attachHoverScaleAnimation: (el, scale) => AttachHoverScaleAnimation(el, scale),
                    attachButtonRipple: btn => AttachButtonRipple(btn),
                    createSweepOverlay: () => CreateSweepOverlay(),
                    attachOverlaySweep: (btn, sweep) => AttachOverlaySweep(btn, sweep),
                    onLatestChapterTextCreated: _ => { },
                    onPrefetchSeries: PrefetchSeriesDataForCard
                );

                var selection = new DownloadedSeriesSelection(
                    IsAnime: false,
                    series.Site,
                    series.MangaId,
                    series.Title);
                var selectableCard = CreateSelectableDownloadedCard(cardUi, selection);
                Grid.SetColumn(selectableCard, c * 2);
                row.Children.Add(selectableCard);
            }

            _latestItems.Add(row);
            count++;
            if (count % 6 == 0) await Task.Yield();
        }

        if (thisLoadVersion == _loadVersion)
        {
            StatusTextBlock.Text = $"Found {seriesSnapshot.Count} series with offline content.";
        }
    }

    private async Task PopulateDownloadedLightNovelModeAsync(int thisLoadVersion)
    {
        // Each saved chapter is stat'd on disk. Keep that scan off the UI thread.
        var downloaded = await Task.Run(OfflineLightNovelService.Instance.GetDownloadedSeries).ConfigureAwait(true);
        if (thisLoadVersion != _loadVersion || _isWindowClosed) return;

        _latestItems.Clear();
        AddDownloadedActiveTransfersPanel();
        if (downloaded.Count == 0)
        {
            if (OfflineSessionPolicy.IsOffline)
            {
                _latestItems.Add(EmptyStatePanelFactory.CreateOfflineMain(
                    viewDownloadsAction: ("Refresh", () => _ = PopulateDownloadedMode())));
                StatusTextBlock.Text = UiCopy.OfflineHomeDetail;
            }
            else
            {
                _latestItems.Add(EmptyStatePanelFactory.CreateDownloadedEmpty());
                StatusTextBlock.Text = UiCopy.DownloadedEmptyDetail;
            }
            return;
        }

        LatestSectionTitle.Text = "Downloaded Light Novels";
        var seriesSnapshot = downloaded.ToList();
        int count = 0;
        const int cols = 2;
        for (var i = 0; i < seriesSnapshot.Count; i += cols)
        {
            if (thisLoadVersion != _loadVersion) return;

            var row = new Grid { Margin = new Thickness(0, 0, 0, 8), MinHeight = 104 };
            for (var c = 0; c < cols; c++)
            {
                if (c > 0)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                }
                row.ColumnDefinitions.Add(new ColumnDefinition());
            }

            for (var c = 0; c < cols; c++)
            {
                var index = i + c;
                if (index >= seriesSnapshot.Count) break;

                var series = seriesSnapshot[index];
                var card = new MangaCard
                {
                    Id = series.SeriesId,
                    Title = series.Title,
                    ImageUrl = series.CoverUrl ?? string.Empty,
                    Source = series.Site,
                };
                var cardUi = DashboardCardFactory.CreateLatestCard(
                    card,
                    column: c * 2,
                    isSearchModeActive: false,
                    sourceLabel: series.Site.ToUpperInvariant(),
                    hasReadProgress: false,
                    continueLabel: null,
                    cachedLatestChapter: $"{series.ChapterCount} chapters offline",
                    createPosterImage: CreateLatestThumbPosterImage,
                    openSeriesAsync: c => OpenSeriesAsync(c),
                    attachHoverScaleAnimation: (el, scale) => AttachHoverScaleAnimation(el, scale),
                    attachButtonRipple: btn => AttachButtonRipple(btn),
                    createSweepOverlay: () => CreateSweepOverlay(),
                    attachOverlaySweep: (btn, sweep) => AttachOverlaySweep(btn, sweep),
                    onLatestChapterTextCreated: _ => { },
                    onPrefetchSeries: PrefetchSeriesDataForCard);
                var selection = new DownloadedSeriesSelection(
                    IsAnime: false,
                    series.Site,
                    series.SeriesId,
                    series.Title,
                    IsLightNovel: true);
                var selectableCard = CreateSelectableDownloadedCard(cardUi, selection);
                Grid.SetColumn(selectableCard, c * 2);
                row.Children.Add(selectableCard);
            }

            _latestItems.Add(row);
            count++;
            if (count % 6 == 0) await Task.Yield();
        }

        if (thisLoadVersion == _loadVersion)
        {
            StatusTextBlock.Text = $"Found {seriesSnapshot.Count} light novels with offline chapters.";
        }
    }

    private async Task PopulateDownloadedAnimeModeAsync(int thisLoadVersion)
    {
        // Completeness checks open every downloaded video. Keep that scan off the UI thread.
        var downloaded = await Task.Run(OfflineAnimeService.Instance.GetDownloadedSeries).ConfigureAwait(true);
        if (thisLoadVersion != _loadVersion || _isWindowClosed) return;

        _latestItems.Clear();
        AddDownloadedActiveTransfersPanel();
        if (downloaded.Count == 0)
        {
            if (OfflineSessionPolicy.IsOffline)
            {
                _latestItems.Add(EmptyStatePanelFactory.CreateOfflineMain(
                    viewDownloadsAction: ("Refresh", () => _ = PopulateDownloadedMode())));
                StatusTextBlock.Text = UiCopy.OfflineHomeDetail;
            }
            else
            {
                _latestItems.Add(EmptyStatePanelFactory.CreateDownloadedEmpty());
                StatusTextBlock.Text = "No offline anime yet. Download episodes from a series page.";
            }
            return;
        }

        LatestSectionTitle.Text = "Downloaded Anime";

        var animeSnapshot = downloaded.ToList();
        var animeCovers = await Task.Run(() => animeSnapshot.Select(series =>
        {
            var coverUrl = series.CoverUrl ?? string.Empty;
            var localCoverPath = OfflineAnimeService.ResolveLocalPath(series.LocalCoverPath);
            if (!string.IsNullOrWhiteSpace(localCoverPath) && File.Exists(localCoverPath))
            {
                return new Uri(localCoverPath).AbsoluteUri;
            }

            return coverUrl;
        }).ToList()).ConfigureAwait(true);
        if (thisLoadVersion != _loadVersion)
        {
            return;
        }

        int count = 0;
        const int cols = 2;
        for (var i = 0; i < animeSnapshot.Count; i += cols)
        {
            if (thisLoadVersion != _loadVersion) return;

            var row = new Grid { Margin = new Thickness(0, 0, 0, 8), MinHeight = 104 };
            for (var c = 0; c < cols; c++)
            {
                if (c > 0)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                }
                row.ColumnDefinitions.Add(new ColumnDefinition());
            }

            for (var c = 0; c < cols; c++)
            {
                var index = i + c;
                if (index >= animeSnapshot.Count) break;

                var series = animeSnapshot[index];
                var coverUrl = animeCovers[index];

                var card = new MangaCard
                {
                    Id = series.SeriesId,
                    Title = series.Title,
                    ImageUrl = coverUrl ?? string.Empty,
                    Source = series.Site,
                };

                var unitLabel = series.EpisodeCount == 1 ? "episode" : "episodes";
                var cardUi = DashboardCardFactory.CreateLatestCard(
                    card,
                    column: c * 2,
                    isSearchModeActive: false,
                    sourceLabel: series.Site.ToUpperInvariant(),
                    hasReadProgress: false,
                    continueLabel: null,
                    cachedLatestChapter: $"{series.EpisodeCount} {unitLabel} offline",
                    createPosterImage: CreateLatestThumbPosterImage,
                    openSeriesAsync: c => OpenSeriesAsync(c),
                    attachHoverScaleAnimation: (el, scale) => AttachHoverScaleAnimation(el, scale),
                    attachButtonRipple: btn => AttachButtonRipple(btn),
                    createSweepOverlay: () => CreateSweepOverlay(),
                    attachOverlaySweep: (btn, sweep) => AttachOverlaySweep(btn, sweep),
                    onLatestChapterTextCreated: _ => { },
                    onPrefetchSeries: PrefetchSeriesDataForCard
                );

                var selection = new DownloadedSeriesSelection(
                    IsAnime: true,
                    series.Site,
                    series.SeriesId,
                    series.Title);
                var selectableCard = CreateSelectableDownloadedCard(cardUi, selection);
                Grid.SetColumn(selectableCard, c * 2);
                row.Children.Add(selectableCard);
            }

            _latestItems.Add(row);
            count++;
            if (count % 6 == 0) await Task.Yield();
        }

        if (thisLoadVersion == _loadVersion)
        {
            StatusTextBlock.Text = $"Found {animeSnapshot.Count} anime series offline.";
        }
    }

    private async void OnDeleteOfflineAnimeSeriesClick(OfflineAnimeService.OfflineAnimeSeriesSummary series)
    {
        var confirm = Nf10.Desktop.Controls.DarkMessageBox.Show(
            this,
            "Delete Data",
            $"Delete all offline episodes for '{series.Title}'? This cannot be undone.",
            "Delete",
            "Cancel");
        if (confirm == "Delete")
        {
            try
            {
                await OfflineAnimeService.Instance.DeleteSeriesAsync(series.Site, series.SeriesId);
                await PopulateDownloadedMode();
            }
            catch (Exception ex)
            {
                AppLogger.Error("offline.anime", "Delete offline anime series failed.", ex);
                Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Delete Data", "Could not delete this offline series. Please try again.", "OK");
            }
        }
    }

    private void ResetDownloadedSelectionState()
    {
        _downloadedSeriesSelections.Clear();
        _selectedDownloadedSeriesKeys.Clear();
        _downloadedSelectionOutlines.Clear();
    }

    private static string BuildDownloadedSelectionKey(DownloadedSeriesSelection selection) =>
        $"{(selection.IsLightNovel ? "ln" : selection.IsAnime ? "anime" : "manga")}|{selection.Site.Trim()}|{selection.SeriesId.Trim()}";

    private Grid CreateSelectableDownloadedCard(UIElement cardUi, DownloadedSeriesSelection selection)
    {
        var key = BuildDownloadedSelectionKey(selection);
        _downloadedSeriesSelections[key] = selection;

        var host = new Grid { ClipToBounds = false };
        host.Children.Add(cardUi);
        var outline = new Border
        {
            BorderBrush = ThemeBrush("ThemeAccentBrush"),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        if (cardUi.RenderTransform is Transform cardTransform)
        {
            outline.RenderTransform = cardTransform;
            outline.RenderTransformOrigin = cardUi.RenderTransformOrigin;
        }
        host.Children.Add(outline);
        _downloadedSelectionOutlines[key] = outline;
        host.ContextMenu = BuildDownloadedSeriesContextMenu(selection);
        host.ContextMenuOpening += (_, _) =>
        {
            if (!_selectedDownloadedSeriesKeys.Contains(key))
            {
                _selectedDownloadedSeriesKeys.Clear();
                _selectedDownloadedSeriesKeys.Add(key);
                UpdateDownloadedSelectionVisuals();
            }
        };
        host.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (!Keyboard.IsKeyDown(Key.LeftCtrl) && !Keyboard.IsKeyDown(Key.RightCtrl))
            {
                return;
            }

            if (!_selectedDownloadedSeriesKeys.Add(key))
            {
                _selectedDownloadedSeriesKeys.Remove(key);
            }

            UpdateDownloadedSelectionVisuals();
            args.Handled = true;
        };
        return host;
    }

    private ContextMenu BuildDownloadedSeriesContextMenu(DownloadedSeriesSelection selection)
    {
        var menuStyle = TryFindResource("DarkContextMenuStyle") as Style;
        var itemStyle = TryFindResource("DarkMenuItemStyle") as Style;
        var separatorStyle = TryFindResource("BookmarkContextMenuSeparatorStyle") as Style;
        var key = BuildDownloadedSelectionKey(selection);
        var menu = new ContextMenu { Style = menuStyle };

        var open = new MenuItem { Header = "Open series", Style = itemStyle };
        open.Click += async (_, _) => await OpenSeriesAsync(new MangaCard
        {
            Id = selection.SeriesId,
            Title = selection.Title,
            Source = selection.Site,
        });
        menu.Items.Add(open);

        var selectAll = new MenuItem { Header = "Select all downloaded", Style = itemStyle };
        selectAll.Click += (_, _) => SelectAllDownloadedSeries();
        menu.Items.Add(selectAll);

        var clearSelection = new MenuItem { Header = "Clear selection", Style = itemStyle };
        clearSelection.Click += (_, _) =>
        {
            _selectedDownloadedSeriesKeys.Clear();
            UpdateDownloadedSelectionVisuals();
        };
        menu.Items.Add(clearSelection);
        menu.Items.Add(new Separator { Style = separatorStyle });

        var delete = new MenuItem { Style = itemStyle };
        delete.Click += async (_, _) => await DeleteSelectedDownloadedSeriesAsync();
        menu.Items.Add(delete);
        menu.Opened += (_, _) =>
        {
            var selectedCount = _selectedDownloadedSeriesKeys.Contains(key)
                ? _selectedDownloadedSeriesKeys.Count
                : 1;
            delete.Header = selectedCount == 1
                ? "Delete offline data"
                : $"Delete offline data for {selectedCount} series";
        };
        return menu;
    }

    private void SelectAllDownloadedSeries()
    {
        if (_dashboardSection != DashboardSectionMode.Downloaded)
        {
            return;
        }

        _selectedDownloadedSeriesKeys.Clear();
        foreach (var key in _downloadedSeriesSelections.Keys)
        {
            _selectedDownloadedSeriesKeys.Add(key);
        }

        UpdateDownloadedSelectionVisuals();
        StatusTextBlock.Text = _selectedDownloadedSeriesKeys.Count == 0
            ? "No downloaded series to select."
            : _selectedDownloadedSeriesKeys.Count == 1
                ? "1 downloaded series selected."
                : $"{_selectedDownloadedSeriesKeys.Count} downloaded series selected.";
    }

    private void UpdateDownloadedSelectionVisuals()
    {
        foreach (var pair in _downloadedSelectionOutlines)
        {
            pair.Value.Visibility = _selectedDownloadedSeriesKeys.Contains(pair.Key)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async Task DeleteSelectedDownloadedSeriesAsync()
    {
        var targets = _selectedDownloadedSeriesKeys
            .Where(_downloadedSeriesSelections.ContainsKey)
            .Select(key => _downloadedSeriesSelections[key])
            .ToList();
        if (targets.Count == 0)
        {
            StatusTextBlock.Text = "Select one or more downloaded series first.";
            return;
        }

        var description = targets.Count == 1
            ? $"Delete all offline data for '{targets[0].Title}'?"
            : $"Delete all offline data for {targets.Count} selected series?";
        var result = Nf10.Desktop.Controls.DarkMessageBox.Show(
            this,
            "Delete offline data",
            description,
            "Delete",
            "Cancel");
        if (result != "Delete")
        {
            return;
        }

        var deleted = 0;
        foreach (var target in targets)
        {
            try
            {
                if (target.IsLightNovel)
                {
                    await OfflineLightNovelService.Instance.DeleteSeriesAsync(target.Site, target.SeriesId);
                }
                else if (target.IsAnime)
                {
                    await OfflineAnimeService.Instance.DeleteSeriesAsync(target.Site, target.SeriesId);
                }
                else
                {
                    await OfflineChapterService.Instance.DeleteSeriesAsync(target.Site, target.SeriesId);
                }

                deleted++;
            }
            catch (Exception ex)
            {
                AppLogger.Error("offline", $"Delete offline series failed for {target.Site}/{target.SeriesId}.", ex);
            }
        }

        await PopulateDownloadedMode();
        StatusTextBlock.Text = deleted == 1
            ? "Deleted offline data for 1 series."
            : $"Deleted offline data for {deleted} series.";
    }

    private async void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadHistoryDashboardAsync(forceRefresh: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.history", "OnHistoryClick failed.", ex);
        }
    }

    private async void OnHistoryRefreshClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadHistoryDashboardAsync(forceRefresh: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.history", "OnHistoryRefreshClick failed.", ex);
        }
    }

    private async void OnHistoryClearClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var isAnime = UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
            var title = isAnime ? "Clear Watching History" : "Clear Reading History";
            var message = isAnime ? "This will permanently clear all anime watching history. Continue?" : "This will permanently clear all reading history. Continue?";
            var confirm = Nf10.Desktop.Controls.DarkMessageBox.Show(this, title, message, "Clear", "Cancel");

            if (confirm != "Clear")
            {
                StatusTextBlock.Text = "Clear history canceled.";
                return;
            }

            if (isAnime)
            {
                WatchingProgressService.Instance.ClearAll();
            }
            else
            {


                var cloudHistoryClearOwner = SupabaseApiService.Instance.BeginClearReadHistory();
                var queueOwnerUserId = cloudHistoryClearOwner?.UserId
                    ?? SupabaseApiService.Instance.CurrentUserId;
                ClearReadHistoryFile();

                try
                {
                    await Task.Run(() => OfflineSyncQueue.Instance.DiscardForOwner(queueOwnerUserId));
                }
                catch (Exception queueEx)
                {
                    AppLogger.Warn("history", $"Pending history-sync discard failed: {queueEx.Message}");
                }

                if (cloudHistoryClearOwner is not null)
                {


                    ReadHistoryDeleteOutbox.RecordClearAll();
                }

                InvalidateBookmarkReadHistoryCache();
                RefreshBookmarkUnreadCountsFromHistory(forceReloadHistory: true);
                PersistBookmarkMetadataFromCaches();
                UpdateBookmarkNavBadge();
            }

            InvalidateHistoryRowsCache();
            await LoadHistoryDashboardAsync(forceRefresh: true);
            if (!_isWindowClosed && _dashboardSection == DashboardSectionMode.History)
            {
                StatusTextBlock.Text = isAnime ? "Watching history cleared." : "Reading history cleared.";
            }

            if (!_isWindowClosed && _isBookmarksDashboardActive)
            {
                await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "history cleared");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("history", "Failed to clear history.", ex);
            if (!_isWindowClosed)
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("history");
            }
        }
    }

    private async Task LoadHistoryDashboardAsync(bool forceRefresh)
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        PrepareLeavingSeriesForDashboardNavigation();
        PrepareViewTransitionDirection(DashboardSectionMode.History);
        _dashboardSection = DashboardSectionMode.History;
        UpdateTopNavActivePill();
        var thisHistoryVersion = ++_historyLoadVersion;
        ++_loadVersion;


        _latestItems.Clear();
        _popularItems.Clear();

        if (_isBookmarksDashboardActive)
        {
            _bookmarkRenderVersion++;
        }

        if (forceRefresh)
        {
            InvalidateHistoryRowsCache();
            InvalidateBookmarkReadHistoryCache();
        }

        CancelActiveSearch();
        SetSearchModeLayout(active: false);
        ShowDashboardMode();
        SetLoadingState(true);

        SetDashboardBookmarkMode(false);
        SetDashboardHistoryMode(true);
        HidePopularSectionChrome();
        DashboardPopularColumn.Width = new GridLength(0);
        DashboardGapColumn.Width = new GridLength(0);
        DashboardMainColumn.Width = new GridLength(1, GridUnitType.Star);
        Grid.SetColumnSpan(LatestSectionContainer, 3);
        SyncDashboardChromeForCurrentSection();
        _latestItems.Clear();
        ShowHistorySkeletons();
        StatusTextBlock.Text = "Loading history...";

        try
        {
            _selectedBookmarkKeys.Clear();
            _bookmarkSelectionStickyMode = false;

            var rows = await BuildHistoryRowsAsync(forceRefresh, thisHistoryVersion);
            if (!IsHistoryDashboardLoadStillValid(thisHistoryVersion))
            {
                return;
            }

            await PopulateHistoryDashboardAsync(rows, thisHistoryVersion);
            if (!IsHistoryDashboardLoadStillValid(thisHistoryVersion))
            {
                return;
            }

            var isAnimeMode = UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
            StatusTextBlock.Text = rows.Count == 0
                ? (isAnimeMode ? "No anime watching history yet. Watch episodes to build history." : "No reading history yet. Open chapters to build history.")
                : $"Loaded {rows.Count} history entries.";
        }
        catch (Exception ex)
        {
            if (!IsHistoryDashboardLoadStillValid(thisHistoryVersion))
            {
                return;
            }

            AppLogger.Error("ui.history", "LoadHistoryDashboard failed.", ex);
            StatusTextBlock.Text = UiCopy.CouldNotLoad("history");
        }
        finally
        {
            if (!_isWindowClosed
                && !Dispatcher.HasShutdownStarted
                && (IsHistoryDashboardLoadStillValid(thisHistoryVersion)
                    || _dashboardSection != DashboardSectionMode.History))
            {
                SetLoadingState(false);
            }
        }
    }

    private async Task DeleteHistoryRowAsync(HistoryRow row)
    {
        try
        {
            var site = NormalizeSiteTag(row.Site);
            var seriesId = (row.Id ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(seriesId))
            {
                return;
            }

            var isAnime = UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
            if (isAnime)
            {
                WatchingProgressService.Instance.RemoveSeries(site, seriesId);
            }
            else
            {
                RemoveReadHistorySeries(site, seriesId);

                try
                {
                    ReadingProgressService.Instance.Clear(site, seriesId);
                }
                catch (Exception progressEx)
                {
                    AppLogger.Warn("history", $"Reading-progress delete failed: {progressEx.Message}");
                }


                var cloudOwner = SupabaseApiService.Instance.BeginClearReadHistory();
                var queueOwnerUserId = cloudOwner?.UserId
                    ?? SupabaseApiService.Instance.CurrentUserId;
                try
                {
                    await Task.Run(() => OfflineSyncQueue.Instance.DiscardForSeries(queueOwnerUserId, site, seriesId));
                }
                catch (Exception queueEx)
                {
                    AppLogger.Warn("history", $"Pending history-sync discard failed: {queueEx.Message}");
                }

                if (cloudOwner is not null)
                {


                    ReadHistoryDeleteOutbox.RecordSeriesDelete($"{site}|{seriesId}");
                }

                InvalidateBookmarkReadHistoryCache();
                RefreshBookmarkUnreadCountsFromHistory(forceReloadHistory: true);
                PersistBookmarkMetadataFromCaches();
                UpdateBookmarkNavBadge();
            }

            RemoveHistoryMetadataCache($"{site}|{seriesId}");
            InvalidateHistoryRowsCache();
            await LoadHistoryDashboardAsync(forceRefresh: true);
            if (!_isWindowClosed && _dashboardSection == DashboardSectionMode.History)
            {
                StatusTextBlock.Text = $"Removed \"{row.Title}\" from history.";
            }

            if (!_isWindowClosed && _isBookmarksDashboardActive)
            {
                await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "history deleted");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("history", "Delete history series failed.", ex);
            if (CanTouchUi())
            {
                StatusTextBlock.Text = $"Couldn't delete history: {UiCopy.SanitizeDetail(ex.Message)}";
            }
        }
    }

    private bool RemoveReadHistorySeries(string site, string seriesId)
    {
        try
        {
            var root = ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var path = ProjectPaths.ReadHistoryPath(root);

            lock (ReadHistoryFileGate)
            {
                if (!ReadHistoryStorage.TryRead(path, out var history))
                {
                    return false;
                }

                var doomed = history.Keys
                    .Where(key => TryParseHistoryKey(key, out var keySite, out var keyMangaId)
                        && string.Equals(NormalizeSiteTag(keySite), site, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(keyMangaId, seriesId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (doomed.Count == 0)
                {
                    return false;
                }

                foreach (var key in doomed)
                {
                    history.Remove(key);
                }

                var dictToSave = ReadHistoryStorage.ToSerializable(history.Select(static pair =>
                    new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value)));
                AtomicFileWriter.WriteJsonAtomic(
                    path,
                    dictToSave,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true },
                    createBackup: true);
            }

            NotifyReadHistoryCleared();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("history", "RemoveReadHistorySeries failed.", ex);
            return false;
        }
    }

    private async Task<List<HistoryRow>> BuildHistoryRowsAsync(bool forceRefresh, int historyLoadVersion)
    {
        if (!forceRefresh &&
            _historyRowsCache is not null &&
            DateTime.UtcNow - _historyRowsCachedAtUtc <= HistoryRowsCacheTtl)
        {
            return CloneHistoryRows(_historyRowsCache);
        }

        if (UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime)
        {
            var watchingEntries = WatchingProgressService.Instance.GetRecent(80);
            if (watchingEntries.Count == 0)
            {
                _historyRowsCache = [];
                _historyRowsCachedAtUtc = DateTime.UtcNow;
                return [];
            }

            var animeBookmarkRows = _bookmarkRows.Count > 0 ? _bookmarkRows : LoadBookmarkRows();
            var animeBookmarkLookup = animeBookmarkRows
                .GroupBy(BuildBookmarkKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var animeRows = new List<HistoryRow>();
            var animeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in watchingEntries)
            {
                if (string.IsNullOrWhiteSpace(entry.SeriesId))
                {
                    continue;
                }

                var normalizedSite = NormalizeSiteTag(entry.Site);
                if (string.IsNullOrWhiteSpace(normalizedSite))
                {
                    continue;
                }

                var key = $"{normalizedSite}|{entry.SeriesId}";
                if (!animeSeen.Add(key))
                {
                    continue;
                }

                var epLabel = !string.IsNullOrWhiteSpace(entry.EpisodeTitle)
                    ? entry.EpisodeTitle
                    : FormatHistoryChapterLabel(entry.EpisodeId);

                var row = new HistoryRow
                {
                    Id = entry.SeriesId,
                    Site = normalizedSite,
                    Title = !string.IsNullOrWhiteSpace(entry.SeriesTitle) ? entry.SeriesTitle : HumanizeHistoryId(entry.SeriesId),
                    Image = entry.CoverUrl ?? string.Empty,
                    LastReadChapterId = entry.EpisodeId,
                    LastReadChapterLabel = epLabel,
                    UpdatedAtUtc = entry.UpdatedUtc,
                };

                if (animeBookmarkLookup.TryGetValue(key, out var bm))
                {
                    if (!string.IsNullOrWhiteSpace(bm.Title))
                    {
                        row.Title = bm.Title;
                    }

                    if (!string.IsNullOrWhiteSpace(bm.Image))
                    {
                        row.Image = bm.Image;
                    }
                }

                if (TryGetHistoryMetadataCache(key, out var cachedMeta))
                {
                    if (!string.IsNullOrWhiteSpace(cachedMeta.Title))
                    {
                        row.Title = cachedMeta.Title;
                    }

                    if (!string.IsNullOrWhiteSpace(cachedMeta.Image))
                    {
                        row.Image = cachedMeta.Image;
                    }
                }

                if (HasMeaningfulHistoryMetadata(row.Id, row.Title, row.Image))
                {
                    StoreHistoryMetadataCache(key, row.Title, row.Image);
                }

                animeRows.Add(row);
            }

            _historyRowsCache = CloneHistoryRows(animeRows);
            _historyRowsCachedAtUtc = DateTime.UtcNow;
            return animeRows;
        }

        var history = await EnsureReadHistorySnapshotAsync(forceRefresh);
        if (history.Count == 0)
        {
            _historyRowsCache = [];
            _historyRowsCachedAtUtc = DateTime.UtcNow;
            return [];
        }

        var bookmarkRows = _bookmarkRows.Count > 0 ? _bookmarkRows : LoadBookmarkRows();
        var bookmarkLookup = bookmarkRows
            .GroupBy(BuildBookmarkKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<HistoryRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in history.Reverse())
        {
            if (!TryParseHistoryKey(kvp.Key, out var site, out var mangaId))
            {
                continue;
            }

            var chapterSet = kvp.Value ?? [];
            if (chapterSet.Count == 0)
            {
                continue;
            }

            var normalizedSite = NormalizeSiteTag(site);
            if (string.IsNullOrWhiteSpace(normalizedSite))
            {
                continue;
            }

            if (!SiteNameHelper.SiteBelongsToMode(normalizedSite, UserPreferencesService.Instance.AppMediaMode))
            {
                continue;
            }

            var key = $"{normalizedSite}|{mangaId}";
            if (!seen.Add(key))
            {
                continue;
            }

            var progress = ReadingProgressService.Instance.TryGet(normalizedSite, mangaId);
            var lastReadChapterId = ReadingResumeHelper.ResolveHistoryLabelChapterId(
                progress?.ChapterId,
                chapterSet);

            var row = new HistoryRow
            {
                Id = mangaId,
                Site = normalizedSite,
                Title = HumanizeHistoryId(mangaId),
                Image = string.Empty,
                LastReadChapterId = lastReadChapterId,
                LastReadChapterLabel = FormatHistoryChapterLabel(lastReadChapterId),
                UpdatedAtUtc = progress?.UpdatedAtUtc ?? DateTime.MinValue,
                IsFinished = progress is { PageCount: > 0 }
                    && progress.PageIndex >= progress.PageCount - 1
                    && progress.PageFraction >= 0.85,
            };

            if (bookmarkLookup.TryGetValue(key, out var bookmark))
            {
                if (!string.IsNullOrWhiteSpace(bookmark.Title))
                {
                    row.Title = bookmark.Title;
                }

                if (!string.IsNullOrWhiteSpace(bookmark.Image))
                {
                    row.Image = bookmark.Image;
                }
            }

            if (TryGetHistoryMetadataCache(key, out var cachedMetadata))
            {
                if (!string.IsNullOrWhiteSpace(cachedMetadata.Title))
                {
                    row.Title = cachedMetadata.Title;
                }

                if (!string.IsNullOrWhiteSpace(cachedMetadata.Image))
                {
                    row.Image = cachedMetadata.Image;
                }
            }

            if (!HasMeaningfulHistoryMetadata(row.Id, row.Title, row.Image))
            {
                RemoveHistoryMetadataCache(key);
            }
            else
            {
                StoreHistoryMetadataCache(key, row.Title, row.Image);
            }

            rows.Add(row);
        }

        await EnrichHistoryRowsFromHomeFeedsAsync(rows);
        if (!IsHistoryDashboardLoadStillValid(historyLoadVersion))
        {
            return rows;
        }

        const int maxEnrichmentRows = 15;
        var enrichTargets = rows
            .Where(NeedsHistoryMetadataEnrichment)
            .Take(maxEnrichmentRows)
            .ToList();

        if (enrichTargets.Count > 0)
        {
            using var gate = new SemaphoreSlim(3, 3);
            using var enrichCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var token = enrichCts.Token;

            var tasks = enrichTargets.Select(async row =>
            {
                var acquired = false;
                try
                {
                    await gate.WaitAsync(token);
                    acquired = true;

                    var details = await TrackSourceOperationAsync(
                        row.Site,
                        ct => _scraperService.GetMangaDetailsAsync(row.Site, row.Id, ct),
                        token);
                    if (!string.IsNullOrWhiteSpace(details.Title))
                    {
                        row.Title = details.Title;
                    }

                    if (!string.IsNullOrWhiteSpace(details.ImageUrl))
                    {
                        row.Image = details.ImageUrl;
                    }

                    var rowKey = $"{NormalizeSiteTag(row.Site)}|{row.Id}";
                    if (HasMeaningfulHistoryMetadata(row.Id, row.Title, row.Image))
                    {
                        StoreHistoryMetadataCache(rowKey, row.Title, row.Image);
                    }
                    else
                    {
                        RemoveHistoryMetadataCache(rowKey);
                    }
                }
                catch
                {

                }
                finally
                {
                    if (acquired)
                    {
                        gate.Release();
                    }
                }
            });

            try
            {
                await Task.WhenAll(tasks);
            }
            catch
            {

            }

            if (!IsHistoryDashboardLoadStillValid(historyLoadVersion))
            {
                return rows;
            }
        }

        foreach (var row in rows)
        {
            var key = $"{NormalizeSiteTag(row.Site)}|{row.Id}";
            if (!HasMeaningfulHistoryMetadata(row.Id, row.Title, row.Image))
            {
                RemoveHistoryMetadataCache(key);
                continue;
            }

            StoreHistoryMetadataCache(key, row.Title, row.Image);
        }

        if (IsHistoryDashboardLoadStillValid(historyLoadVersion))
        {
            _historyRowsCache = CloneHistoryRows(rows);
            _historyRowsCachedAtUtc = DateTime.UtcNow;
        }

        return rows;
    }

    private async Task EnrichHistoryRowsFromHomeFeedsAsync(IReadOnlyList<HistoryRow> rows)
    {
        var unresolvedBySite = rows
            .Where(NeedsHistoryMetadataEnrichment)
            .GroupBy(r => NormalizeSiteTag(r.Site), StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key))
            .OrderByDescending(g => g.Count())
            .Take(4)
            .Select(g => (Site: g.Key, Rows: g.ToList()))
            .ToList();

        if (unresolvedBySite.Count == 0)
        {
            return;
        }

        var parallelism = Math.Min(2, unresolvedBySite.Count);
        using var gate = new SemaphoreSlim(parallelism, parallelism);
        using var enrichCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = enrichCts.Token;

        var tasks = unresolvedBySite.Select(async siteRows =>
        {
            var acquired = false;
            try
            {
                await gate.WaitAsync(token);
                acquired = true;

                HomePayload payload;
                if (!TryGetWarmSourcePayload(siteRows.Site, out payload))
                {
                    payload = await TrackSourceOperationAsync(
                        siteRows.Site,
                        ct => _scraperService.GetHomeAsync(siteRows.Site, ct),
                        token);

                    if ((payload.Updated.Count + payload.Popular.Count) > 0)
                    {
                        RememberSourcePayload(siteRows.Site, payload);
                    }
                }

                if ((payload.Updated.Count + payload.Popular.Count) == 0)
                {
                    return;
                }

                ApplyHistoryMetadataFromHomePayload(siteRows.Rows, payload);
            }
            catch
            {

            }
            finally
            {
                if (acquired)
                {
                    gate.Release();
                }
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch
        {

        }
    }

    private static void ApplyHistoryMetadataFromHomePayload(IReadOnlyList<HistoryRow> rows, HomePayload payload)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var exactLookup = new Dictionary<string, MangaCard>(StringComparer.OrdinalIgnoreCase);
        var compactLookup = new Dictionary<string, MangaCard>(StringComparer.OrdinalIgnoreCase);

        foreach (var card in payload.Updated.Concat(payload.Popular))
        {
            var cardId = (card.Id ?? string.Empty).Trim();
            if (cardId.Length == 0)
            {
                continue;
            }

            exactLookup.TryAdd(cardId, card);

            var compactKey = CompactHistorySeriesKey(cardId);
            if (compactKey.Length > 0)
            {
                compactLookup.TryAdd(compactKey, card);
            }
        }

        foreach (var row in rows)
        {
            if (!NeedsHistoryMetadataEnrichment(row))
            {
                continue;
            }

            if (!TryResolveHistoryCardMetadata(row.Id, exactLookup, compactLookup, out var card) || card is null)
            {
                continue;
            }

            if (IsHistoryTitleFallback(row) && !string.IsNullOrWhiteSpace(card.Title))
            {
                row.Title = card.Title;
            }

            if (string.IsNullOrWhiteSpace(row.Image) && !string.IsNullOrWhiteSpace(card.ImageUrl))
            {
                row.Image = card.ImageUrl;
            }

            var cacheKey = $"{NormalizeSiteTag(row.Site)}|{row.Id}";
            if (HasMeaningfulHistoryMetadata(row.Id, row.Title, row.Image))
            {
                StoreHistoryMetadataCache(cacheKey, row.Title, row.Image);
            }
        }
    }

    private static bool TryResolveHistoryCardMetadata(
        string mangaId,
        IReadOnlyDictionary<string, MangaCard> exactLookup,
        IReadOnlyDictionary<string, MangaCard> compactLookup,
        out MangaCard? card)
    {
        card = null;
        var targetId = (mangaId ?? string.Empty).Trim();
        if (targetId.Length == 0)
        {
            return false;
        }

        if (exactLookup.TryGetValue(targetId, out var exact))
        {
            card = exact;
            return true;
        }

        var compactTarget = CompactHistorySeriesKey(targetId);
        if (compactTarget.Length > 0 && compactLookup.TryGetValue(compactTarget, out var compact))
        {
            card = compact;
            return true;
        }

        return false;
    }

    private static bool NeedsHistoryMetadataEnrichment(HistoryRow row)
    {
        return string.IsNullOrWhiteSpace(row.Image) || IsHistoryTitleFallback(row);
    }

    private static bool IsHistoryTitleFallback(HistoryRow row)
    {
        var current = (row.Title ?? string.Empty).Trim();
        if (current.Length == 0)
        {
            return true;
        }

        return string.Equals(current, HumanizeHistoryId(row.Id), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasMeaningfulHistoryMetadata(string mangaId, string? title, string? image)
    {
        if (!string.IsNullOrWhiteSpace(image))
        {
            return true;
        }

        var safeTitle = (title ?? string.Empty).Trim();
        if (safeTitle.Length == 0)
        {
            return false;
        }

        return !string.Equals(safeTitle, HumanizeHistoryId(mangaId), StringComparison.OrdinalIgnoreCase);
    }

    private static string CompactHistorySeriesKey(string value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        return builder.ToString();
    }

    private async Task PopulateHistoryDashboardAsync(IReadOnlyList<HistoryRow> rows, int historyLoadVersion)
    {
        if (!IsHistoryDashboardLoadStillValid(historyLoadVersion))
        {
            return;
        }

        SetDashboardHistoryMode(true);
        _historyDashboardRows = CloneHistoryRows(rows);
        await RenderFilteredHistoryAsync(historyLoadVersion);
    }

    private async Task RenderFilteredHistoryAsync(int historyLoadVersion)
    {
        if (!IsHistoryDashboardLoadStillValid(historyLoadVersion))
            return;

        if (UserPreferencesService.Instance.AppMediaMode == AppMediaMode.Anime
            && _historyCategoryFilter == "finished")
        {
            _historyCategoryFilter = "all";
        }

        var renderVersion = ++_historyRenderVersion;
        var filtered = FilterAndSortHistoryRows(_historyDashboardRows).ToList();
        UpdateHistorySidebar(_historyDashboardRows);
        ClearHistoryStrips();
        HistoryEmptyStateHost.Child = null;
        HistoryEmptyStateHost.Visibility = Visibility.Collapsed;
        HistoryActiveSectionTitle.Text = BuildHistoryActiveTitle(filtered.Count);

        if (filtered.Count == 0)
        {
            var isAnime = UserPreferencesService.Instance.AppMediaMode == AppMediaMode.Anime;
            var trulyEmpty = _historyDashboardRows.Count == 0;
            var title = trulyEmpty
                ? (isAnime ? "No watching history yet" : "No reading history yet")
                : "No matching history";
            var detail = trulyEmpty
                ? (isAnime
                    ? "Start watching any episode and it will appear here so you can pick up where you left off."
                    : "Start reading any chapter and it will appear here so you can pick up where you left off.")
                : "Try adjusting your search or filters to find what you're looking for.";

            (string Label, Action Handler)? action = trulyEmpty
                ? (isAnime ? "Explore Anime" : "Explore Manga", (Action)(() => OnHomeClick(this, new RoutedEventArgs())))
                : null;

            var empty = EmptyStatePanelFactory.CreateInline(
                title,
                detail,
                margin: new Thickness(0, 12, 0, 12),
                action: action,
                centerContent: false);

            HistoryEmptyStateHost.Child = empty;
            HistoryEmptyStateHost.Visibility = Visibility.Visible;
            return;
        }

        HistoryEmptyStateHost.Child = null;
        HistoryEmptyStateHost.Visibility = Visibility.Collapsed;
        if (!IsHistoryDashboardLoadStillValid(historyLoadVersion) || renderVersion != _historyRenderVersion)
        {
            return;
        }

        BindHistoryStrips(filtered);
    }

    private IEnumerable<HistoryRow> FilterAndSortHistoryRows(IEnumerable<HistoryRow> rows)
    {
        var query = _historySearchQuery.Trim();
        var filtered = rows.Where(row =>
        {
            if (_historyCategoryFilter == "continue" && row.IsFinished) return false;
            if (_historyCategoryFilter == "finished" && !row.IsFinished) return false;
            if (_historySiteFilter != "all" && !string.Equals(row.Site, _historySiteFilter, StringComparison.OrdinalIgnoreCase)) return false;

            var timeBucket = GetHistoryTimeBucket(row.UpdatedAtUtc);
            if (_historyTimeFilter != "all" && _historyTimeFilter != timeBucket) return false;

            return string.IsNullOrWhiteSpace(query)
                || row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.Site.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.LastReadChapterLabel.Contains(query, StringComparison.OrdinalIgnoreCase);
        });

        return _historySortMode == "title"
            ? filtered.OrderBy(row => row.Title, StringComparer.OrdinalIgnoreCase)
            : filtered.OrderByDescending(row => row.UpdatedAtUtc).ThenBy(row => row.Title, StringComparer.OrdinalIgnoreCase);
    }

    private void UpdateHistorySidebar(IReadOnlyList<HistoryRow> rows)
    {
        var isAnime = UserPreferencesService.Instance.AppMediaMode == AppMediaMode.Anime;
        var continueCount = rows.Count(row => !row.IsFinished);
        var finishedCount = rows.Count(row => row.IsFinished);
        var todayCount = rows.Count(row => GetHistoryTimeBucket(row.UpdatedAtUtc) == "today");
        var weekCount = rows.Count(row => GetHistoryTimeBucket(row.UpdatedAtUtc) == "week");
        var olderCount = rows.Count(row => GetHistoryTimeBucket(row.UpdatedAtUtc) == "older");

        ApplyHistorySidebarButton(HistorySidebarAll, "LucideHistoryIconGeometry", "All History", rows.Count, _historyCategoryFilter == "all" && _historyTimeFilter == "all" && _historySiteFilter == "all");
        ApplyHistorySidebarButton(HistorySidebarContinue, "LucideHistoryIconGeometry", isAnime ? "Continue Watching" : "Continue Reading", continueCount, _historyCategoryFilter == "continue");
        ApplyHistorySidebarButton(HistorySidebarFinished, "LucideHistoryIconGeometry", "Recently Finished", finishedCount, _historyCategoryFilter == "finished");
        HistorySidebarFinished.Visibility = isAnime ? Visibility.Collapsed : Visibility.Visible;
        ApplyHistorySidebarButton(HistorySidebarToday, "LucideHistoryIconGeometry", "Today", todayCount, _historyTimeFilter == "today");
        ApplyHistorySidebarButton(HistorySidebarWeek, "LucideHistoryIconGeometry", "This Week", weekCount, _historyTimeFilter == "week");
        ApplyHistorySidebarButton(HistorySidebarOlder, "LucideHistoryIconGeometry", "Older", olderCount, _historyTimeFilter == "older");

        HistorySidebarSourcesPanel.Children.Clear();
        foreach (var group in rows.GroupBy(row => row.Site, StringComparer.OrdinalIgnoreCase).OrderBy(group => SiteNameHelper.FormatDisplayName(group.Key), StringComparer.OrdinalIgnoreCase))
        {
            var site = group.Key;
            var active = string.Equals(_historySiteFilter, site, StringComparison.OrdinalIgnoreCase);
            var button = new Button
            {
                Tag = "site:" + site,
                Style = (Style)FindResource(active ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle"),
                Content = BuildSidebarItemContent("LucideGlobeIconGeometry", SiteNameHelper.FormatDisplayName(site), group.Count(), active),
            };
            button.Click += OnHistorySidebarFilterClick;
            HistorySidebarSourcesPanel.Children.Add(button);
        }

        HistorySortButtonText.Text = _historySortMode == "title" ? "A–Z" : "Recent";
        HistorySearchClearButton.Visibility = string.IsNullOrWhiteSpace(_historySearchQuery) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string GetHistoryTimeBucket(DateTime updatedAtUtc)
    {
        if (updatedAtUtc == DateTime.MinValue) return "older";
        var date = updatedAtUtc.ToLocalTime().Date;
        var today = DateTime.Now.Date;
        if (date >= today) return "today";
        if (date >= today.AddDays(-6)) return "week";
        return "older";
    }

    private void ApplyHistorySidebarButton(Button button, string iconKey, string text, int count, bool active)
    {
        button.Style = (Style)FindResource(active ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle");
        button.Content = BuildSidebarItemContent(iconKey, text, count, active);
    }

    private string BuildHistoryActiveTitle(int count)
    {
        if (!string.IsNullOrWhiteSpace(_historySearchQuery)) return $"Search ({count})";
        if (_historySiteFilter != "all") return $"{SiteNameHelper.FormatDisplayName(_historySiteFilter)} ({count})";
        if (_historyTimeFilter == "today") return $"Today ({count})";
        if (_historyTimeFilter == "week") return $"This Week ({count})";
        if (_historyTimeFilter == "older") return $"Older ({count})";
        if (_historyCategoryFilter == "continue") return $"Continue ({count})";
        if (_historyCategoryFilter == "finished") return $"Recently Finished ({count})";
        return $"History ({count})";
    }

    private void ShowHistorySkeletons()
    {
        ClearHistoryStrips();
        HistoryActiveSectionTitle.Text = "History";
        var skeletons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        for (var index = 0; index < 8; index++)
        {
            var skeleton = DashboardCardFactory.CreateHistorySkeleton();
            if (skeleton is FrameworkElement element)
            {
                element.Width = 180;
                element.Margin = new Thickness(0, 0, 12, 12);
            }

            skeletons.Children.Add(skeleton);
        }

        HistoryEmptyStateHost.Child = skeletons;
        HistoryEmptyStateHost.Visibility = Visibility.Visible;
    }

    private async void OnHistorySidebarFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (tag.StartsWith("category:", StringComparison.Ordinal))
        {
            _historyCategoryFilter = tag[9..];
            _historyTimeFilter = "all";
            _historySiteFilter = "all";
        }
        else if (tag.StartsWith("time:", StringComparison.Ordinal))
        {
            _historyTimeFilter = tag[5..];
            _historyCategoryFilter = "all";
            _historySiteFilter = "all";
        }
        else if (tag.StartsWith("site:", StringComparison.Ordinal))
        {
            var site = tag[5..];
            _historySiteFilter = string.Equals(_historySiteFilter, site, StringComparison.OrdinalIgnoreCase) ? "all" : site;
            _historyCategoryFilter = "all";
            _historyTimeFilter = "all";
        }

        try
        {
            if (HistoryCardsScrollViewer is not null)
            {
                SmoothScroll.ForceOffset(HistoryCardsScrollViewer, 0);
            }
        }
        catch { }
        await RenderFilteredHistoryAsync(_historyLoadVersion);
    }

    private void OnHistorySearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _historySearchDebounceTimer?.Stop();
        _historySearchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _historySearchDebounceTimer.Tick += async (_, _) =>
        {
            _historySearchDebounceTimer?.Stop();
            _historySearchDebounceTimer = null;
            _historySearchQuery = HistorySearchText.Text ?? string.Empty;
            await RenderFilteredHistoryAsync(_historyLoadVersion);
        };
        _historySearchDebounceTimer.Start();
    }

    private async void OnHistoryClearSearchClick(object sender, RoutedEventArgs e)
    {
        _historySearchDebounceTimer?.Stop();
        _historySearchDebounceTimer = null;
        HistorySearchText.Text = string.Empty;
        _historySearchQuery = string.Empty;
        HistorySearchText.Focus();
        await RenderFilteredHistoryAsync(_historyLoadVersion);
    }

    private async void OnHistorySortClick(object sender, RoutedEventArgs e)
    {
        _historySortMode = _historySortMode == "recent" ? "title" : "recent";
        await RenderFilteredHistoryAsync(_historyLoadVersion);
    }


    private FrameworkElement BuildHistoryToolbar()
    {
        var isAnime = UserPreferencesService.Instance.AppMediaMode == AppMediaMode.Anime;

        var root = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 16),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        root.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0A0A0ABrush");
        root.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");
        root.BorderThickness = new Thickness(1);

        var grid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new TextBlock
        {
            Text = isAnime
                ? "Watching history remembers where you left off in each episode."
                : "Reading history remembers where you left off in each series.",
            Foreground = ThemeBrush("ThemeTextA9A9A9Brush"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 12, 0),
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var refreshTooltip = isAnime ? "Reload watching history." : "Reload reading history.";
        var refresh = MakeToolbarButton("Refresh History", "BookmarkToolbarButtonStyle", OnHistoryRefreshClick, refreshTooltip);
        actions.Children.Add(refresh);

        var clearTooltip = isAnime ? "Delete all watching history." : "Delete all reading history.";
        var clear = MakeToolbarButton("Clear History", "BookmarkToolbarDangerButtonStyle", OnHistoryClearClick, clearTooltip);
        actions.Children.Add(clear);

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        root.Child = grid;
        return root;
    }

    private int ResolveHistoryColumnCount()
    {
        var width = ResolveLatestContentWidth();
        return Utilities.DashboardChromeLayout.GetHistoryColumnCount(width);
    }

    private double ResolveLatestContentWidth()
    {
        try
        {
            AttachLatestPanelScrollViewer();
            if (_latestPanelScrollViewer is { ViewportWidth: > 1 } sv)
            {
                return sv.ViewportWidth;
            }

            if (LatestPanel is { ActualWidth: > 1 } panel)
            {
                return panel.ActualWidth;
            }

            if (LatestSectionContainer is { ActualWidth: > 1 } section)
            {
                return Math.Max(0, section.ActualWidth - 24);
            }
        }
        catch
        {

        }

        return 0;
    }

    private void AddHistorySkeletonRows(int minRows = 2)
    {
        var columns = ResolveHistoryColumnCount();
        var skeletonCount = Utilities.DashboardChromeLayout.GetHistorySkeletonCount(
            ResolveLatestContentWidth(),
            minRows);
        var rows = (skeletonCount + columns - 1) / columns;
        for (var r = 0; r < rows; r++)
        {
            var row = BuildHistoryCardRowGrid(columns);
            for (var c = 0; c < columns; c++)
            {
                var skeletonIndex = (r * columns) + c;
                if (skeletonIndex >= skeletonCount)
                {
                    break;
                }

                var skeleton = DashboardCardFactory.CreateHistorySkeleton();
                if (skeleton is FrameworkElement fe)
                {
                    fe.Width = double.NaN;
                    fe.HorizontalAlignment = HorizontalAlignment.Stretch;
                    fe.Margin = new Thickness(0, 0, c < columns - 1 ? 12 : 0, 18);
                }

                Grid.SetColumn(skeleton, c * 2);
                row.Children.Add(skeleton);
            }

            _latestItems.Add(row);
        }
    }

    private static Grid BuildHistoryCardRowGrid(int columns)
    {
        var row = new Grid
        {
            Margin = new Thickness(0, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        for (var c = 0; c < columns; c++)
        {
            if (c > 0)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            }

            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        return row;
    }

    private UIElement CreateHistoryCard(HistoryRow row)
    {
        var card = new MangaCard
        {
            Id = row.Id,
            Title = row.Title,
            Source = row.Site,
            ImageUrl = row.Image,
        };

        var host = new Border
        {
            Width = 180,
            Margin = new Thickness(0, 0, 12, 12),
            Background = ThemeBrush("ThemeSurface101010Brush"),
            BorderBrush = ThemeBrush("ThemeBorder232323Brush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(0),
            ClipToBounds = true,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Cursor = Cursors.Hand,
            ToolTip = $"{row.Title}\n{SiteNameHelper.FormatDisplayName(row.Site)} · {row.Id}",
        };

        var defaultBorder = ThemeBrush("ThemeBorder232323Brush");
        var hoverBorder = ThemeBrush("ThemeBorder3A3A3ABrush");
        var defaultBackground = ThemeBrush("ThemeSurface101010Brush");
        var hoverBackground = ThemeBrush("ThemeSurface141414Brush");
        host.MouseEnter += (_, _) => { host.BorderBrush = hoverBorder; host.Background = hoverBackground; };
        host.MouseLeave += (_, _) => { host.BorderBrush = defaultBorder; host.Background = defaultBackground; };

        var stack = new StackPanel();

        var coverGrid = new Grid { Height = 260 };
        var coverBorder = new Border
        {
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            ClipToBounds = true,
            Background = ThemeBrush("ThemeSurface141414Brush"),
        };
        coverBorder.Child = CreatePosterImage(card.ImageUrl, includeGradientOverlay: false);
        coverGrid.Children.Add(coverBorder);

        var sweepOverlay = CreateSweepOverlay();
        sweepOverlay.CornerRadius = coverBorder.CornerRadius;
        Panel.SetZIndex(sweepOverlay, 1);
        coverGrid.Children.Add(sweepOverlay);
        AttachOverlaySweep(host, sweepOverlay);

        var coverShade = new Border
        {
            Height = 58,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
        };
        coverShade.SetResourceReference(Border.BackgroundProperty, "ThemeCoverScrimBottom190Brush");
        coverGrid.Children.Add(coverShade);

        var coverTopShade = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            Height = 44,
            IsHitTestVisible = false,
        };
        coverTopShade.SetResourceReference(Border.BackgroundProperty, "ThemeCoverScrimTop140Brush");
        coverGrid.Children.Add(coverTopShade);

        var continueDestination = FormatHistoryContinueDestination(row.LastReadChapterLabel);
        var continueLabel = string.IsNullOrWhiteSpace(continueDestination)
            ? "Continue"
            : $"Continue · {continueDestination}";
        var continuePill = DashboardCardFactory.CreateHistoryContinuePill(
            continueLabel,
            ThemeBrush("ThemeSurface222222Brush"),
            ThemeBrush("ThemeBorder3A3A3ABrush"),
            ThemeBrush("ThemeTextF2F2F2Brush"));
        continuePill.MouseLeftButtonUp += async (_, args) =>
        {
            args.Handled = true;
            await OpenBookmarkChapterAsync(card, openLatest: false);
        };
        Panel.SetZIndex(continuePill, 2);
        coverGrid.Children.Add(continuePill);

        var menu = new ContextMenu
        {
            Style = TryFindResource("BookmarkContextMenuStyle") as Style
                ?? TryFindResource("DarkContextMenuStyle") as Style,
        };
        var menuItemStyle = TryFindResource("BookmarkContextMenuItemStyle") as Style
            ?? TryFindResource("DarkMenuItemStyle") as Style;
        var openSeries = new MenuItem { Header = "Open series", Style = menuItemStyle };
        openSeries.Click += async (_, _) => await OpenSeriesFromBookmarkAsync(card);
        var continueReading = new MenuItem { Header = "Continue", Style = menuItemStyle };
        continueReading.Click += async (_, _) => await OpenBookmarkChapterAsync(card, openLatest: false);
        menu.Items.Add(openSeries);
        menu.Items.Add(continueReading);
        var deleteHistory = new MenuItem { Header = "Delete from history", Style = menuItemStyle };
        deleteHistory.Click += async (_, _) => await DeleteHistoryRowAsync(row);
        menu.Items.Add(deleteHistory);

        host.ContextMenu = menu;

        AttachHoverScaleAnimation(host, 1.012);
        coverGrid.Cursor = Cursors.Hand;
        coverGrid.MouseLeftButtonUp += async (_, _) =>
        {
            if (!continuePill.IsMouseOver)
                await OpenSeriesFromBookmarkAsync(card);
        };
        stack.Children.Add(coverGrid);

        var meta = new StackPanel
        {
            Margin = new Thickness(10, 8, 10, 9),
            Cursor = Cursors.Hand,
        };
        meta.MouseLeftButtonUp += async (_, _) => await OpenSeriesFromBookmarkAsync(card);

        meta.Children.Add(new TextBlock
        {
            Text = row.Title,
            Foreground = ThemeBrush("ThemeTextF2F2F2Brush"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 3),
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 40,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        meta.Children.Add(new TextBlock
        {
            Text = $"{SiteNameHelper.FormatDisplayName(row.Site)} · {FormatHistoryRelativeTime(row.UpdatedAtUtc)}",
            Foreground = ThemeBrush("ThemeTextA9A9A9Brush"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(meta);

        host.Child = stack;
        return host;
    }

    private static string FormatHistoryRelativeTime(DateTime updatedAtUtc)
    {
        if (updatedAtUtc == DateTime.MinValue) return "Earlier";
        var age = DateTime.UtcNow - updatedAtUtc;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (age < TimeSpan.FromMinutes(1)) return "Just now";
        if (age < TimeSpan.FromHours(1)) return $"{Math.Max(1, (int)age.TotalMinutes)}m ago";
        if (age < TimeSpan.FromDays(1)) return $"{Math.Max(1, (int)age.TotalHours)}h ago";
        if (age < TimeSpan.FromDays(2)) return "Yesterday";
        if (age < TimeSpan.FromDays(7)) return $"{(int)age.TotalDays}d ago";
        return updatedAtUtc.ToLocalTime().ToString("d MMM", CultureInfo.CurrentCulture);
    }

    private static string FormatHistoryContinueDestination(string? label)
    {
        var value = (label ?? string.Empty).Trim();
        if (value.StartsWith("Read up to ", StringComparison.OrdinalIgnoreCase))
            value = value[11..].Trim();
        if (value.StartsWith("Watched up to ", StringComparison.OrdinalIgnoreCase))
            value = value[14..].Trim();
        return value.Equals("Read progress saved", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : value;
    }

    private static bool TryParseHistoryKey(string historyKey, out string site, out string mangaId)
    {
        site = string.Empty;
        mangaId = string.Empty;

        var key = (historyKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var knownSites = SiteNameHelper.SupportedSites;
        foreach (var known in knownSites)
        {
            var underscorePrefix = known + "_";
            if (key.StartsWith(underscorePrefix, StringComparison.OrdinalIgnoreCase))
            {
                site = known;
                mangaId = key[underscorePrefix.Length..].Trim();
                return mangaId.Length > 0;
            }

            var pipePrefix = known + "|";
            if (key.StartsWith(pipePrefix, StringComparison.OrdinalIgnoreCase))
            {
                site = known;
                mangaId = key[pipePrefix.Length..].Trim();
                return mangaId.Length > 0;
            }
        }

        var splitIndex = key.IndexOf('_');
        if (splitIndex < 1)
        {
            splitIndex = key.IndexOf('|');
        }

        if (splitIndex < 1 || splitIndex >= key.Length - 1)
        {
            return false;
        }

        site = NormalizeSiteTag(key[..splitIndex]);
        mangaId = key[(splitIndex + 1)..].Trim();
        return !string.IsNullOrWhiteSpace(site) && !string.IsNullOrWhiteSpace(mangaId);
    }

    private static string FormatHistoryChapterLabel(string chapterId)
    {
        var value = (chapterId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Read progress saved";
        }

        var sortValue = ParseChapterSortValue(value);
        if (sortValue > 0)
        {
            return $"Read up to Chapter {sortValue:0.##}";
        }

        var pretty = value.Replace('-', ' ').Replace('_', ' ').Trim();
        if (pretty.Length > 34 && !pretty.Contains("chapter", StringComparison.OrdinalIgnoreCase))
        {
            return "Read progress saved";
        }

        return $"Read up to {pretty}";
    }

    private static string HumanizeHistoryId(string id)
    {
        var value = (id ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return "Untitled";
        }

        var normalized = value.Replace('-', ' ').Replace('_', ' ').Trim();
        return string.Join(' ', normalized
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
    }

    private static bool TryGetHistoryMetadataCache(string key, out HistoryMetadataCacheEntry entry)
    {
        lock (_historyMetadataCacheLock)
        {
            if (!_historyMetadataCache.TryGetValue(key, out entry!))
            {
                return false;
            }

            if (DateTime.UtcNow - entry.CachedAtUtc > HistoryMetadataCacheTtl)
            {
                _historyMetadataCache.Remove(key);
                return false;
            }

            return true;
        }
    }

    private static void StoreHistoryMetadataCache(string key, string title, string image)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_historyMetadataCacheLock)
        {
            if (_historyMetadataCache.Count >= MaxHistoryMetadataCacheEntries)
            {
                string? oldestKey = null;
                var oldestUtc = DateTime.MaxValue;
                foreach (var pair in _historyMetadataCache)
                {
                    if (pair.Value.CachedAtUtc < oldestUtc)
                    {
                        oldestUtc = pair.Value.CachedAtUtc;
                        oldestKey = pair.Key;
                    }
                }
                if (!string.IsNullOrEmpty(oldestKey))
                {
                    _historyMetadataCache.Remove(oldestKey);
                }
            }

            _historyMetadataCache[key] = new HistoryMetadataCacheEntry
            {
                Title = title ?? string.Empty,
                Image = image ?? string.Empty,
                CachedAtUtc = DateTime.UtcNow,
            };
        }
    }

    private static void RemoveHistoryMetadataCache(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_historyMetadataCacheLock)
        {
            _historyMetadataCache.Remove(key);
        }
    }

    private bool IsHistoryDashboardLoadStillValid(int historyLoadVersion) =>
        !_isWindowClosed &&
        !Dispatcher.HasShutdownStarted &&
        historyLoadVersion == _historyLoadVersion &&
        _dashboardSection == DashboardSectionMode.History;

    private bool IsBookmarksDashboardLoadStillValid(int loadVersion) =>
        !_isWindowClosed &&
        !Dispatcher.HasShutdownStarted &&
        loadVersion == _loadVersion &&
        _dashboardSection == DashboardSectionMode.Bookmarks;

    private bool IsBookmarkDashboardRenderStillValid(int renderVersion) =>
        !_isWindowClosed &&
        !Dispatcher.HasShutdownStarted &&
        renderVersion == _bookmarkRenderVersion &&
        _dashboardSection == DashboardSectionMode.Bookmarks;

    private static bool TryResolveSafeOfflineCoverUri(string repoRoot, string? localCoverPath, out string? coverUri)
    {
        coverUri = null;
        if (string.IsNullOrWhiteSpace(localCoverPath))
        {
            return false;
        }

        if (localCoverPath.Contains('\\', StringComparison.Ordinal) ||
            Path.IsPathRooted(localCoverPath) ||
            localCoverPath.Contains("..", StringComparison.Ordinal) ||
            !localCoverPath.StartsWith("offline_chapters/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var dataRoot = Path.GetFullPath(Path.Combine(repoRoot, "data"));
            var absPath = Path.GetFullPath(Path.Combine(
                dataRoot,
                localCoverPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!absPath.StartsWith(dataRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(absPath))
            {
                return false;
            }

            coverUri = new Uri(absPath).AbsoluteUri;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
