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
    private enum BookmarkPopulateScope
    {
        Full,
        CardsOnly,
    }

    private async Task PopulateBookmarksDashboardAsync(
        IReadOnlyList<BookmarkRow> rows,
        BookmarkPopulateScope scope = BookmarkPopulateScope.Full)
    {
        rows ??= Array.Empty<BookmarkRow>();
        var safeRows = rows.Where(static r => r is not null).ToList();

        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (_dashboardSection != DashboardSectionMode.Bookmarks)
        {
            return;
        }


        if (scope == BookmarkPopulateScope.Full)
        {
            _bookmarkCardRenderLimit = BookmarkCardPageSize;
            ++_bookmarkRenderVersion;
            ++_bookmarkCardsPopulateVersion;
            try { _bookmarkCardsPopulateCts?.Cancel(); } catch { }
        }
        else
        {
            ++_bookmarkCardsPopulateVersion;

            ++_bookmarkRenderVersion;
        }

        var renderVersion = scope == BookmarkPopulateScope.Full
            ? _bookmarkRenderVersion
            : _bookmarkCardsPopulateVersion;
        bool IsCurrentBookmarkRender() =>
            !_isWindowClosed
            && !Dispatcher.HasShutdownStarted
            && _dashboardSection == DashboardSectionMode.Bookmarks
            && _isBookmarksDashboardActive
            && (scope == BookmarkPopulateScope.Full
                ? renderVersion == _bookmarkRenderVersion
                : renderVersion == _bookmarkCardsPopulateVersion);


        if (!IsCurrentBookmarkRender())
        {
            return;
        }

        var renderCompleted = false;
        using var bookmarkRenderMetric = PerfTelemetry.Track("bookmark.dashboard.render.ms");

        var searchBox = _bookmarkSearchText ?? BookmarkSidebarSearchText;
        bool searchHadFocus = searchBox is not null && searchBox.IsKeyboardFocusWithin;
        int caretIndex = searchBox?.CaretIndex ?? 0;
        int selectionStart = searchBox?.SelectionStart ?? 0;
        int selectionLength = searchBox?.SelectionLength ?? 0;

        if (!_isBookmarksDashboardActive)
        {
            SetDashboardBookmarkMode(true);
        }

        if (!IsCurrentBookmarkRender())
        {
            return;
        }

        if (scope == BookmarkPopulateScope.Full)
        {

            _latestItems.Clear();
        }

        var previousCardsScrollOffset = scope == BookmarkPopulateScope.CardsOnly
            ? BookmarkCardsScrollViewer?.VerticalOffset ?? 0
            : 0;
        ClearBookmarkStrips();


        _bookmarkLatestChapterTextBlocks.Clear();
        _bookmarkLatestChapterExtraTextBlocks.Clear();
        _bookmarkLatestButtonTexts.Clear();
        _bookmarkSelectionBoxes.Clear();
        _bookmarkUnreadBadges.Clear();
        _bookmarkUnreadTexts.Clear();
        _bookmarkSelectionOverlaysVisible = ShouldShowBookmarkSelectionOverlays();

        if (scope == BookmarkPopulateScope.Full && BookmarkCardsScrollViewer is not null)
        {
            SmoothScroll.ResetTarget(BookmarkCardsScrollViewer);
            SmoothScroll.ForceOffset(BookmarkCardsScrollViewer, 0);
        }

        if (scope == BookmarkPopulateScope.CardsOnly)
        {
            List<BookmarkRow> filteredRowsOnly;
            if (safeRows.Count >= 20)
            {
                var rowsSnapshot = safeRows;
                filteredRowsOnly = await Task.Run(() => GetFilteredBookmarkRows(rowsSnapshot).ToList());
                if (!IsCurrentBookmarkRender())
                {
                    return;
                }
            }
            else
            {
                filteredRowsOnly = GetFilteredBookmarkRows(safeRows).ToList();
            }

            BookmarkActiveSectionTitle.Text = BuildBookmarkActiveSectionTitle(filteredRowsOnly.Count);
            UpdateBookmarkSortButtonLabel();
            await PopulateBookmarkCardsGridAsync(
                filteredRowsOnly,
                renderVersion,
                scope,
                searchHadFocus,
                searchBox,
                caretIndex,
                selectionStart,
                selectionLength,
                IsCurrentBookmarkRender);
            if (previousCardsScrollOffset > 0 && BookmarkCardsScrollViewer is not null && IsCurrentBookmarkRender())
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
                {
                    if (IsCurrentBookmarkRender())
                    {
                        SmoothScroll.ForceOffset(BookmarkCardsScrollViewer, previousCardsScrollOffset);
                    }
                }));
            }
            return;
        }


        // Single pass over the library: status counts plus per-section and
        // per-site tallies. Previously this scanned the rows 3+ times here and
        // once more per sidebar folder and per source below, and recomputed
        // DateTime.UtcNow.AddDays(-7) for every row.
        int allCount = safeRows.Count;
        int unreadCount = 0;
        int updatesCount = 0;
        var oneWeekAgoUtc = DateTime.UtcNow.AddDays(-7);
        var sectionCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var siteCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in safeRows)
        {
            var unread = ResolveBookmarkUnreadCount(row);
            if (unread > 0)
            {
                unreadCount++;
                updatesCount++;
            }
            else if (row.LastCheckedUtc.HasValue && row.LastCheckedUtc.Value > oneWeekAgoUtc)
            {
                updatesCount++;
            }

            var section = GetBookmarkSection(row);
            sectionCounts[section] = sectionCounts.TryGetValue(section, out var sectionCount) ? sectionCount + 1 : 1;

            var site = string.IsNullOrWhiteSpace(row.Site) ? "Unknown" : row.Site;
            siteCounts[site] = siteCounts.TryGetValue(site, out var siteCount) ? siteCount + 1 : 1;
        }


        BookmarkSidebarAll.Content = BuildSidebarItemContent("LucideBookmarkIconGeometry", "All Bookmarks", allCount, _bookmarkSectionFilter == "All" && _bookmarkStatusFilter == "All" && _bookmarkSiteFilter == "All");
        BookmarkSidebarAll.Style = (Style)FindResource(_bookmarkSectionFilter == "All" && _bookmarkStatusFilter == "All" && _bookmarkSiteFilter == "All" ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle");

        BookmarkSidebarUnread.Content = BuildSidebarItemContent("LucideEyeOffIconGeometry", "Unread", unreadCount, _bookmarkStatusFilter == "Unread");
        BookmarkSidebarUnread.Style = (Style)FindResource(_bookmarkStatusFilter == "Unread" ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle");

        BookmarkSidebarUpdates.Content = BuildSidebarItemContent("LucideClockIconGeometry", "Updates", updatesCount, _bookmarkStatusFilter == "Updates");
        BookmarkSidebarUpdates.Style = (Style)FindResource(_bookmarkStatusFilter == "Updates" ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle");


        BookmarkSidebarFoldersPanel.Children.Clear();
        var sections = GetBookmarkSections().ToList();
        
        foreach (var section in sections)
        {
            var folderName = section;
            var folderCount = sectionCounts.TryGetValue(folderName, out var counted) ? counted : 0;
            bool isCurrentActive = _bookmarkSectionFilter == folderName && _bookmarkStatusFilter == "All" && _bookmarkSiteFilter == "All";
            
            var folderBtn = new Button
            {
                Style = (Style)FindResource(isCurrentActive ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle"),
                Content = BuildSidebarItemContent("LucideFolderIconGeometry", folderName, folderCount, isCurrentActive),
                Tag = folderName,
                AllowDrop = true
            };
            
            folderBtn.DragOver += OnBookmarkSectionDragOver;
            folderBtn.Drop += OnBookmarkSectionDrop;

            folderBtn.Click += async (_, _) =>
            {
                _bookmarkSectionFilter = folderName;
                _bookmarkStatusFilter = "All";
                _bookmarkSiteFilter = "All";
                await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "sidebar folder click");
            };


            var cm = new ContextMenu
            {
                Style = (Style)FindResource("BookmarkContextMenuStyle"),
            };
            var renameItem = new MenuItem { Header = "Rename", Style = (Style)FindResource("BookmarkContextMenuItemStyle") };
            renameItem.Click += async (s, e) => await PromptRenameSectionAsync(folderName);
            cm.Items.Add(renameItem);

            if (!string.Equals(folderName, "Unsorted", StringComparison.OrdinalIgnoreCase))
            {
                var deleteItem = new MenuItem { Header = "Delete", Style = (Style)FindResource("BookmarkContextMenuItemStyle") };
                deleteItem.Click += async (s, e) => await DeleteBookmarkSectionAsync(folderName);
                cm.Items.Add(deleteItem);
            }
            folderBtn.ContextMenu = cm;

            BookmarkSidebarFoldersPanel.Children.Add(folderBtn);
        }


        BookmarkSidebarSourcesPanel.Children.Clear();
        var sites = siteCounts.Keys
            .OrderBy(s => s)
            .ToList();

        foreach (var site in sites)
        {
            var siteName = site;
            var siteCount = siteCounts.TryGetValue(siteName, out var counted) ? counted : 0;
            bool isCurrentActive = _bookmarkSiteFilter == siteName;
            
            var siteBtn = new Button
            {
                Style = (Style)FindResource(isCurrentActive ? "BookmarkSidebarItemActiveStyle" : "BookmarkSidebarItemStyle"),
                Content = BuildSidebarItemContent("LucideGlobeIconGeometry", siteName, siteCount, isCurrentActive),
                Tag = siteName
            };
            
            siteBtn.Click += async (_, _) =>
            {
                _bookmarkSiteFilter = siteName;
                _bookmarkSectionFilter = "All";
                _bookmarkStatusFilter = "All";
                await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "sidebar site click");
            };

            BookmarkSidebarSourcesPanel.Children.Add(siteBtn);
        }

        var filteredRows = GetFilteredBookmarkRows(safeRows).ToList();


        BookmarkActiveSectionTitle.Text = BuildBookmarkActiveSectionTitle(filteredRows.Count);


        UpdateBookmarkSortButtonLabel();


        if (searchHadFocus && searchBox is not null)
        {
            var txt = searchBox;
            txt.Focus();
            if (selectionLength > 0) txt.Select(selectionStart, selectionLength);
            else txt.CaretIndex = Math.Min(caretIndex, txt.Text?.Length ?? 0);

            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsCurrentBookmarkRender() || txt is null)
                {
                    return;
                }

                try
                {
                    if (!txt.IsKeyboardFocusWithin)
                    {
                        txt.Focus();
                        if (selectionLength > 0) txt.Select(selectionStart, selectionLength);
                        else txt.CaretIndex = Math.Min(caretIndex, txt.Text?.Length ?? 0);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("ui.bookmarks", "Deferred bookmark search focus restore failed.", ex);
                }
            }), DispatcherPriority.Input);
        }

        if (!IsCurrentBookmarkRender())
        {
            return;
        }

        renderCompleted = await PopulateBookmarkCardsGridAsync(
            filteredRows,
            renderVersion,
            scope,
            searchHadFocus,
            searchBox,
            caretIndex,
            selectionStart,
            selectionLength,
            IsCurrentBookmarkRender);
    }

    private string BuildBookmarkActiveSectionTitle(int filteredCount)
    {
        string activeTitle = "Bookmarks";
        if (_bookmarkSiteFilter != "All") activeTitle = $"Source: {_bookmarkSiteFilter}";
        else if (_bookmarkSectionFilter != "All") activeTitle = _bookmarkSectionFilter;
        else if (_bookmarkStatusFilter != "All") activeTitle = _bookmarkStatusFilter;
        return $"{activeTitle} ({filteredCount})";
    }

    private async Task<bool> PopulateBookmarkCardsGridAsync(
        IReadOnlyList<BookmarkRow> filteredRows,
        int renderVersion,
        BookmarkPopulateScope scope,
        bool searchHadFocus,
        TextBox? searchBox,
        int caretIndex,
        int selectionStart,
        int selectionLength,
        Func<bool> isCurrentBookmarkRender)
    {
        var renderCompleted = false;
        try
        {
            _bookmarkVisibleCount = filteredRows.Count;

            if (filteredRows.Count == 0)
            {
                if (!isCurrentBookmarkRender())
                {
                    return false;
                }

                var trulyEmpty = _bookmarkRows.Count == 0;
                var selectedFolderIsEmpty = !string.Equals(_bookmarkSectionFilter, "All", StringComparison.OrdinalIgnoreCase)
                    && !_bookmarkRows.Any(row => string.Equals(
                        GetBookmarkSection(row),
                        _bookmarkSectionFilter,
                        StringComparison.OrdinalIgnoreCase));
                BookmarkEmptyStateHost.Child = EmptyStatePanelFactory.CreateInline(
                    selectedFolderIsEmpty
                        ? UiCopy.BookmarksFolderEmptyTitle
                        : trulyEmpty ? UiCopy.BookmarksEmptyTitle : UiCopy.BookmarksFilteredEmptyTitle,
                    selectedFolderIsEmpty
                        ? UiCopy.BookmarksFolderEmptyDetail
                        : trulyEmpty ? UiCopy.BookmarksEmptyDetail : UiCopy.BookmarksFilteredEmptyDetail);
                BookmarkEmptyStateHost.Visibility = Visibility.Visible;
                RefreshBookmarkToolbarState();
                renderCompleted = true;
                return true;
            }

            BookmarkEmptyStateHost.Child = null;
            BookmarkEmptyStateHost.Visibility = Visibility.Collapsed;
            var readHistory = await EnsureReadHistorySnapshotAsync(forceReload: false);
            if (!isCurrentBookmarkRender())
            {
                return false;
            }

            var rowsToRender = filteredRows.Take(_bookmarkCardRenderLimit).ToList();
            _bookmarkPagingRows = filteredRows.ToList();
            BindBookmarkStrips(rowsToRender, readHistory);
            if (BookmarkLoadMoreButton is not null)
            {
                var remaining = filteredRows.Count - rowsToRender.Count;
                BookmarkLoadMoreButton.Content = remaining > 0 ? $"Load more ({remaining} remaining)" : "Load more";
                BookmarkLoadMoreButton.Visibility = remaining > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (searchHadFocus && searchBox is not null)
            {
                var txt = searchBox;
                txt.Focus();
                if (selectionLength > 0) txt.Select(selectionStart, selectionLength);
                else txt.CaretIndex = Math.Min(caretIndex, txt.Text?.Length ?? 0);
            }

            var labelRefreshVersion = scope == BookmarkPopulateScope.Full
                ? renderVersion
                : _bookmarkRenderVersion;
            _ = RefreshStaleBookmarkLatestLabelsAsync(rowsToRender, labelRefreshVersion);
            RefreshBookmarkToolbarState();
            renderCompleted = true;
            return true;
        }
        finally
        {
            if (!renderCompleted
                && _isBookmarksDashboardActive
                && (scope == BookmarkPopulateScope.Full
                    ? renderVersion == _bookmarkRenderVersion
                    : renderVersion == _bookmarkCardsPopulateVersion))
            {
                _bookmarkLatestChapterExtraTextBlocks.Clear();
                _bookmarkLatestChapterTextBlocks.Clear();
                _bookmarkLatestButtonTexts.Clear();
                _bookmarkSelectionBoxes.Clear();
                _bookmarkUnreadBadges.Clear();
                _bookmarkUnreadTexts.Clear();
                ClearBookmarkStrips();
            }
        }
    }

    private async void OnBookmarkSidebarFilterClick(object sender, RoutedEventArgs e)
    {
        try
        {
        if (sender is Button btn)
        {
            _bookmarkSiteFilter = "All";
            if (btn == BookmarkSidebarAll)
            {
                _bookmarkSectionFilter = "All";
                _bookmarkStatusFilter = "All";
            }
            else if (btn == BookmarkSidebarUnread)
            {
                _bookmarkSectionFilter = "All";
                _bookmarkStatusFilter = "Unread";
            }
            else if (btn == BookmarkSidebarUpdates)
            {
                _bookmarkSectionFilter = "All";
                _bookmarkStatusFilter = "Updates";
            }

            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "sidebar library filter click");
        }
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "OnBookmarkSidebarFilterClick failed.", ex);
        }
    }

    private UIElement BuildSidebarItemContent(string iconGeometryKey, string text, int count, bool isActive)
    {
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = CreateLucideIcon(iconGeometryKey, 16);
        if (icon is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Center;
        }
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = isActive ? ThemeBrush("ThemeTextF2F2F2Brush") : ThemeBrush("ThemeTextCFCFCFBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(textBlock, 1);
        grid.Children.Add(textBlock);

        if (count > 0 || text == "All Bookmarks")
        {
            var badge = new Border
            {
                Background = isActive ? ThemeBrush("ThemeSurface222222Brush") : ThemeBrush("ThemeSurface141414Brush"),
                BorderBrush = isActive ? ThemeBrush("ThemeBorder3A3A3ABrush") : ThemeBrush("ThemeBorder232323Brush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = count.ToString(CultureInfo.InvariantCulture),
                    Foreground = isActive ? ThemeBrush("ThemeTextF2F2F2Brush") : ThemeBrush("ThemeText7A7A7ABrush"),
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                }
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        return grid;
    }

    private async Task PopulateBookmarksDashboardSafeAsync(
        IReadOnlyList<BookmarkRow>? rows,
        string failureContext,
        BookmarkPopulateScope scope = BookmarkPopulateScope.Full)
    {
        rows ??= Array.Empty<BookmarkRow>();

        try
        {
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => PopulateBookmarksDashboardAsync(rows, scope)).Task.Unwrap();
                return;
            }

            await PopulateBookmarksDashboardAsync(rows, scope);
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", $"PopulateBookmarksDashboard failed during: {failureContext}", ex);
            if (StatusTextBlock is not null)
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad(failureContext, ex.Message);
            }
        }
    }

    private const double BookmarkToolbarRowHeight = 40;
    private const double BookmarkToolbarSingleRowBreakpoint = 900;
    private const double BookmarkToolbarFilterRowBreakpoint = 560;

    private void DetachBookmarkToolbarHandlers()
    {
        UnsubscribeBookmarkToolbarHandlers();

        if (_bookmarkSectionPillsContainer is not null)
        {
            _bookmarkSectionPillsContainer.Children.Clear();
            _bookmarkSectionPillsContainer = null;
        }
        _bookmarkSectionPillsScrollViewer = null;

        _bookmarkStatusPillAll = null;
        _bookmarkStatusPillUnread = null;
        _bookmarkStatusPillUpdates = null;

        _bookmarkSelectionModeButton = null;

        if (_bookmarkSearchText is not null && !ReferenceEquals(_bookmarkSearchText, BookmarkSidebarSearchText))
        {
            _bookmarkSearchText.TextChanged -= OnBookmarkSearchTextChanged;
        }

        _bookmarkSearchText = BookmarkSidebarSearchText;


        _bookmarkMoveCombo = null;
        _bookmarkUpdateButton = null;
        _bookmarkSelectAllButton = null;
        _bookmarkClearSelectionButton = null;
        _bookmarkMoveButton = null;
        _bookmarkNewSectionButton = null;
        _bookmarkReloadButton = null;
        _bookmarkDeleteButton = null;
        _bookmarkSelectionCountText = null;
        _bookmarkToolbarFilterGroup = null;
        _bookmarkClearFiltersButton = null;
        _bookmarkToolbarSelectionGroup = null;
        _bookmarkToolbarOrganizeGroup = null;
        _bookmarkSelectionBar = null;
        _bookmarkFetchRow = null;
        _bookmarkFetchInfoText = null;
        _bookmarkFetchProgress = null;
    }
}
