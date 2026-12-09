using System;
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
    private bool _bookmarkNavUnreadPresentationActive;
    private int _bookmarkNavUnreadPresentationVersion;

    private bool CanTouchMainWindowUi() =>
        !_isWindowClosed && IsLoaded && !Dispatcher.HasShutdownStarted;

    private void SetDashboardBookmarkMode(bool bookmarksMode)
    {
        if (_isWindowClosed)
        {
            return;
        }

        if (_isHistoryDashboardActive)
        {
            SetDashboardHistoryMode(false);
        }

        if (_isBookmarksDashboardActive == bookmarksMode)
        {
            return;
        }

        _isBookmarksDashboardActive = bookmarksMode;
        UpdateBookmarkNavBadge(animateExpansion: bookmarksMode);


        try { if (_latestPanelScrollViewer != null) SmoothScroll.ResetTarget(_latestPanelScrollViewer); } catch { }
        try { if (BookmarkCardsScrollViewer != null) SmoothScroll.ResetTarget(BookmarkCardsScrollViewer); } catch { }
        if (bookmarksMode)
        {

            BumpCoverCacheEpoch();
            _latestItems.Clear();
            _popularItems.Clear();
            LatestHeaderPanel.Visibility = Visibility.Collapsed;
            LatestPanel.Visibility = Visibility.Collapsed;
            BookmarksDashboardGrid.Visibility = Visibility.Visible;

            HideHeroRailInstant();
            HidePopularSectionChrome();
            DashboardGapColumn.Width = new GridLength(0);
            DashboardPopularColumn.Width = new GridLength(0);
            Grid.SetColumnSpan(LatestSectionContainer, 3);
            LatestContentDock.Margin = new Thickness(0);
            StopHeroAutoScroll();
            if (IsBookmarksSectionActive())
            {
                StartBookmarkAutoRefreshTimer();
                _bookmarkSelectionOverlaysVisible = ShouldShowBookmarkSelectionOverlays();
                UpdateBookmarkSelectionOverlayState();
                UpdateBookmarkSelectionInfo();
            }


            if (SourceHealthPanel != null)
            {
                SourceHealthPanel.Visibility = Visibility.Collapsed;
            }
            if (ProjectStatusBorder != null)
            {
                ProjectStatusBorder.Visibility = Visibility.Collapsed;
            }


            ScheduleLatestScrollUiRefresh();
            return;
        }


        StopBookmarkAutoRefreshTimer();
        _bookmarkSearchDebounce.Stop();

        _bookmarkUpdatePopupHideTimer?.Stop();
        try
        {
            _bookmarkUpdateCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {

        }

        _bookmarkUpdateRunning = false;
        _bookmarkUpdateCts?.Dispose();
        _bookmarkUpdateCts = null;
        _bookmarkUpdateRecentItems.Clear();
        ++_bookmarkUpdatePopupTransitionVersion;
        if (_bookmarkUpdatePopup is not null)
        {
            _bookmarkUpdatePopup.BeginAnimation(UIElement.OpacityProperty, null);
            _bookmarkUpdatePopup.Opacity = 0;
            _bookmarkUpdatePopup.Visibility = Visibility.Collapsed;
            _bookmarkUpdatePopup.IsHitTestVisible = false;
        }

        if (_bookmarkUpdatePopupTranslate is not null)
        {
            _bookmarkUpdatePopupTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            _bookmarkUpdatePopupTranslate.Y = 6;
        }

        if (_bookmarkUpdatePopupFeed is not null)
        {
            _bookmarkUpdatePopupFeed.Children.Clear();
        }

        _bookmarkSelectionBoxes.Clear();
        _selectedBookmarkKeys.Clear();
        _bookmarkSelectionStickyMode = false;
        _bookmarkSelectionOverlaysVisible = false;
        _bookmarkLatestChapterTextBlocks.Clear();
        _bookmarkLatestChapterExtraTextBlocks.Clear();
        _bookmarkLatestButtonTexts.Clear();
        _bookmarkUnreadBadges.Clear();
        _bookmarkUnreadTexts.Clear();
        if (_bookmarkSelectionModeButton is not null)
        {
            _bookmarkSelectionModeButton.Checked -= OnBookmarkSelectionModeToggled;
            _bookmarkSelectionModeButton.Unchecked -= OnBookmarkSelectionModeToggled;
            _bookmarkSelectionModeButton.IsChecked = false;
            _bookmarkSelectionModeButton.Checked += OnBookmarkSelectionModeToggled;
            _bookmarkSelectionModeButton.Unchecked += OnBookmarkSelectionModeToggled;
        }

        if (_bookmarkSelectionBar is not null)
        {
            _bookmarkSelectionBar.Visibility = Visibility.Collapsed;
        }


        ClearBookmarkStrips();

        if (BookmarkCardsScrollViewer is not null)
        {
            SmoothScroll.ResetTarget(BookmarkCardsScrollViewer);
            SmoothScroll.ForceOffset(BookmarkCardsScrollViewer, 0);
        }

        BookmarkSidebarFoldersPanel?.Children.Clear();
        BookmarkSidebarSourcesPanel?.Children.Clear();

        LatestHeaderPanel.Visibility = Visibility.Visible;
        LatestPanel.Visibility = Visibility.Visible;
        BookmarksDashboardGrid.Visibility = Visibility.Collapsed;


        if (_latestPanelScrollViewer != null)
        {
            SmoothScroll.ResetTarget(_latestPanelScrollViewer);
        }

        BumpCoverCacheEpoch();
        _latestItems.Clear();
        _popularItems.Clear();

        if (_bookmarkFetchRow != null)
        {
            _bookmarkFetchRow.Visibility = Visibility.Collapsed;
        }

        SetBookmarkFetchStatusVisible(false);

        LatestContentDock.Margin = new Thickness(0, 0, 4, 0);

        var restoreHomeDashboardChrome =
            _dashboardSection == DashboardSectionMode.Home &&
            !_isSearchModeActive;


        SyncDashboardChromeForCurrentSection();
        if (ShouldShowHomeDashboardChrome())
        {
            SchedulePopularScrollUiRefresh();
        }

        ScheduleLatestScrollUiRefresh();


        UpdateSourceHealthPanel();
    }

    private void SetDashboardHistoryMode(bool historyMode)
    {
        if (_isWindowClosed || _isHistoryDashboardActive == historyMode)
            return;

        _isHistoryDashboardActive = historyMode;
        try { if (HistoryCardsScrollViewer is not null) SmoothScroll.ResetTarget(HistoryCardsScrollViewer); } catch { }

        if (historyMode)
        {
            BumpCoverCacheEpoch();
            _latestItems.Clear();
            _popularItems.Clear();
            LatestHeaderPanel.Visibility = Visibility.Collapsed;
            LatestPanel.Visibility = Visibility.Collapsed;
            BookmarksDashboardGrid.Visibility = Visibility.Collapsed;
            HistoryDashboardGrid.Visibility = Visibility.Visible;
            HideHeroRailInstant();
            HidePopularSectionChrome();
            DashboardGapColumn.Width = new GridLength(0);
            DashboardPopularColumn.Width = new GridLength(0);
            Grid.SetColumnSpan(LatestSectionContainer, 3);
            LatestContentDock.Margin = new Thickness(0);
            StopHeroAutoScroll();
            if (SourceHealthPanel is not null) SourceHealthPanel.Visibility = Visibility.Collapsed;
            if (ProjectStatusBorder is not null) ProjectStatusBorder.Visibility = Visibility.Collapsed;
            return;
        }

        HistoryDashboardGrid.Visibility = Visibility.Collapsed;
        ClearHistoryStrips();
        HistoryEmptyStateHost.Child = null;
        HistoryEmptyStateHost.Visibility = Visibility.Collapsed;
        HistorySidebarSourcesPanel.Children.Clear();
        if (!_isBookmarksDashboardActive)
        {
            LatestHeaderPanel.Visibility = Visibility.Visible;
            LatestPanel.Visibility = Visibility.Visible;
            LatestContentDock.Margin = new Thickness(0, 0, 4, 0);
        }
    }

    private void OnMainWindowPreviewKeyChanged(object sender, KeyEventArgs e)
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent && e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent &&
            e.Key == Key.Escape &&
            _isFullscreen)
        {
            ExitFullscreen();
            e.Handled = true;
            return;
        }

        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent &&
            e.Key == Key.Escape &&
            IsDownloadQueueFlyoutOpen)
        {
            HideDownloadQueueFlyout();
            e.Handled = true;
            return;
        }

        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent &&
            e.Key == Key.Escape &&
            SeriesCoverViewerModal.Visibility == Visibility.Visible)
        {
            CloseSeriesCoverModal();
            e.Handled = true;
            return;
        }

        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent &&
            e.Key == Key.Escape &&
            SeriesLoadingOverlay.Visibility == Visibility.Visible)
        {
            RequestSeriesLoadCancel("Canceled loading series.");
            e.Handled = true;
            return;
        }


        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent &&
            e.Key == Key.Escape &&
            _searchInProgress)
        {
            CancelActiveSearch("Search canceled by user.");
            e.Handled = true;
            return;
        }

        if (e.RoutedEvent == Keyboard.PreviewKeyDownEvent &&
            e.Key == Key.A &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            _dashboardSection == DashboardSectionMode.Downloaded &&
            Keyboard.FocusedElement is not TextBoxBase)
        {
            SelectAllDownloadedSeries();
            e.Handled = true;
            return;
        }

        if (!_isBookmarksDashboardActive)
        {
            return;
        }

        if (e.Key != Key.LeftCtrl && e.Key != Key.RightCtrl)
        {
            return;
        }

        UpdateBookmarkSelectionOverlayState();
    }

    private void OnSeriesLoadingCancelClick(object sender, RoutedEventArgs e)
    {
        RequestSeriesLoadCancel("Canceling series load...");
    }

    private void RequestSeriesLoadCancel(string statusMessage)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        var cts = _seriesLoadCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        _seriesLoadCancelledByUser = true;
        ++_seriesLoadVersion;
        ++_seriesChapterRenderVersion;
        ClearSeriesChapterListUi();

        try
        {
            cts.Cancel();
        }
        catch
        {

        }

        SeriesLoadingSubText.Text = "Canceling request...";
        StatusTextBlock.Text = statusMessage;
        HideSeriesLoadingOverlay();
        ShowDashboardMode(animate: false);
    }

    private void ResetMainWindowUiScale()
    {
        if (_isWindowClosed || MainWindowScaleTransform is null)
        {
            return;
        }

        MainWindowScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MainWindowScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        MainWindowScaleTransform.ScaleX = 1;
        MainWindowScaleTransform.ScaleY = 1;
    }

    private void EnterFullscreen()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted || _isFullscreen)
        {
            return;
        }

        _preFullscreenWindowState = WindowState;
        _preFullscreenWindowStyle = WindowStyle;
        _preFullscreenResizeMode = ResizeMode;
        _preFullscreenTopmost = Topmost;
        _preFullscreenWidth = Width > 0 ? Width : 1540;
        _preFullscreenHeight = Height > 0 ? Height : 930;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = _preFullscreenTopmost;
        WindowState = WindowState.Normal;
        WindowState = WindowState.Maximized;
        ResetMainWindowUiScale();
        _isFullscreen = true;
    }

    private void ExitFullscreen()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted || !_isFullscreen)
        {
            return;
        }

        WindowStyle = _preFullscreenWindowStyle;
        ResizeMode = _preFullscreenResizeMode;
        Topmost = _preFullscreenTopmost;
        WindowState = _preFullscreenWindowState;
        if (WindowState == WindowState.Normal)
        {
            Width = _preFullscreenWidth;
            Height = _preFullscreenHeight;
        }

        ResetMainWindowUiScale();
        _isFullscreen = false;
    }

    private void ToggleFullscreen()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (_isFullscreen)
        {
            ExitFullscreen();
            return;
        }

        EnterFullscreen();
    }

    private bool ShouldShowBookmarkSelectionOverlays() =>
        _bookmarkSelectionStickyMode ||
        Keyboard.IsKeyDown(Key.LeftCtrl) ||
        Keyboard.IsKeyDown(Key.RightCtrl);

    private void UpdateBookmarkSelectionOverlayState()
    {
        if (!CanTouchMainWindowUi() || !_isBookmarksDashboardActive)
        {
            return;
        }

        var shouldShow = ShouldShowBookmarkSelectionOverlays();
        _bookmarkSelectionOverlaysVisible = shouldShow;
        var visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;

        foreach (var box in _bookmarkSelectionBoxes.Values)
        {
            if (box.Parent is FrameworkElement overlay)
            {
                overlay.Visibility = visibility;
            }
            else
            {
                box.Visibility = visibility;
            }
        }
    }

    private void SyncBookmarkSelectionCheckboxStates()
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        foreach (var pair in _bookmarkSelectionBoxes)
        {
            var isSelected = _selectedBookmarkKeys.Contains(pair.Key);
            if (pair.Value.IsChecked != isSelected)
            {
                pair.Value.IsChecked = isSelected;
            }
        }
    }

    private void ToggleBookmarkSelection(string bookmarkKey)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        if (_selectedBookmarkKeys.Contains(bookmarkKey))
        {
            _selectedBookmarkKeys.Remove(bookmarkKey);
        }
        else
        {
            _selectedBookmarkKeys.Add(bookmarkKey);
        }

        if (_bookmarkSelectionBoxes.TryGetValue(bookmarkKey, out var box))
        {
            var isSelected = _selectedBookmarkKeys.Contains(bookmarkKey);
            if (box.IsChecked != isSelected)
            {
                box.IsChecked = isSelected;
            }
        }

        UpdateBookmarkSelectionInfo();
        UpdateBookmarkSelectionOverlayState();
    }

    private void OnBookmarkCardMouseMove(UIElement dragSurface, string bookmarkKey, MouseEventArgs args)
    {
        if (!CanTouchMainWindowUi() ||
            !_isBookmarksDashboardActive ||
            _bookmarkUpdateRunning ||
            args.LeftButton != MouseButtonState.Pressed ||
            !_bookmarkDragStartPoint.HasValue ||
            !string.Equals(_bookmarkDragSourceKey, bookmarkKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var currentPosition = args.GetPosition(dragSurface);
        var delta = currentPosition - _bookmarkDragStartPoint.Value;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var dragKeys = ResolveBookmarkDragKeys(bookmarkKey);
        if (dragKeys.Count == 0)
        {
            return;
        }

        if (dragSurface.IsMouseCaptured)
        {
            dragSurface.ReleaseMouseCapture();
        }

        try
        {
            var payload = new DataObject();
            payload.SetData(BookmarkDragDataFormat, dragKeys.ToArray());
            payload.SetData(DataFormats.StringFormat, string.Join("\n", dragKeys));
            _bookmarkDragStarted = true;

            if (dragSurface is FrameworkElement fe && !UserPreferencesService.Instance.ReduceMotion)
            {
                fe.Opacity = 0.72;
            }
            DragDrop.DoDragDrop(dragSurface, payload, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Bookmark drag failed.", ex);
            StatusTextBlock.Text = $"Bookmark drag failed: {UiCopy.SanitizeDetail(ex.Message)}";
        }
        finally
        {
            ClearBookmarkDragState(dragSurface);
        }
    }

    private void ClearBookmarkDragState(UIElement dragSurface)
    {
        _bookmarkDragStartPoint = null;
        _bookmarkDragSourceKey = null;
        _bookmarkDragStarted = false;
        if (dragSurface is FrameworkElement fe)
        {
            fe.Opacity = 1.0;
        }
        if (dragSurface.IsMouseCaptured)
        {
            dragSurface.ReleaseMouseCapture();
        }
    }

    private List<string> ResolveBookmarkDragKeys(string sourceKey)
    {
        if (_selectedBookmarkKeys.Contains(sourceKey) && _selectedBookmarkKeys.Count > 0)
        {
            return _selectedBookmarkKeys.ToList();
        }

        return [sourceKey];
    }

    private async Task MoveBookmarksToSectionAsync(IEnumerable<string> bookmarkKeys, string targetSection)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        var target = (targetSection ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            StatusTextBlock.Text = "Choose a target section first.";
            return;
        }

        _bookmarkCustomSections.Add(target);

        var keySet = new HashSet<string>(
            bookmarkKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (keySet.Count == 0)
        {
            StatusTextBlock.Text = "Select bookmarks before moving.";
            return;
        }

        var moved = 0;
        foreach (var row in _bookmarkRows.ToList())
        {
            var key = BuildBookmarkKey(row);
            if (!keySet.Contains(key))
            {
                continue;
            }

            if (string.Equals(GetBookmarkSection(row), target, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SetBookmarkSection(row, target);
            moved++;
        }

        if (moved == 0)
        {
            StatusTextBlock.Text = $"Selected bookmarks are already in '{target}'.";
            return;
        }

        SaveBookmarkRows(_bookmarkRows);

        _selectedBookmarkKeys.Clear();
        foreach (var key in keySet)
        {
            _selectedBookmarkKeys.Add(key);
        }

        _bookmarkSectionFilter = "All";
        _bookmarkSelectionStickyMode = true;
        await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmarks");
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        StatusTextBlock.Text = $"Moved {moved} bookmark{(moved == 1 ? string.Empty : "s")} to {target}.";
    }

    private void OnBookmarkSectionDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!TryGetBookmarkDragKeys(e.Data, out var keys) || keys.Count == 0)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        if (sender is FrameworkElement { Tag: string targetSection } &&
            !string.IsNullOrWhiteSpace(targetSection) &&
            AllBookmarkDragKeysAlreadyInSection(keys, targetSection))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Move;
    }

    private async void OnBookmarkSectionDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            if (_dashboardSection != DashboardSectionMode.Bookmarks)
            {
                return;
            }

            if (sender is not FrameworkElement { Tag: string targetSection })
            {
                return;
            }

            if (!TryGetBookmarkDragKeys(e.Data, out var keys) || keys.Count == 0)
            {
                return;
            }

            if (AllBookmarkDragKeysAlreadyInSection(keys, targetSection))
            {
                StatusTextBlock.Text = $"Selected bookmarks are already in '{targetSection}'.";
                return;
            }

            await MoveBookmarksToSectionAsync(keys, targetSection);
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                AppLogger.Error("ui.bookmarks", "Bookmark move failed.", ex);
                StatusTextBlock.Text = $"Bookmark move failed: {UiCopy.SanitizeDetail(ex.Message)}";
            }
        }
    }

    private bool AllBookmarkDragKeysAlreadyInSection(IReadOnlyCollection<string> keys, string targetSection)
    {
        if (keys.Count == 0)
        {
            return false;
        }

        var keySet = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        var matched = 0;
        var alreadyInTarget = 0;
        foreach (var row in _bookmarkRows)
        {
            var key = BuildBookmarkKey(row);
            if (!keySet.Contains(key))
            {
                continue;
            }

            matched++;
            if (string.Equals(GetBookmarkSection(row), targetSection, StringComparison.OrdinalIgnoreCase))
            {
                alreadyInTarget++;
            }

            if (matched == keySet.Count)
            {
                break;
            }
        }

        return matched > 0 && matched == alreadyInTarget;
    }

    private static bool TryGetBookmarkDragKeys(IDataObject data, out List<string> keys)
    {
        keys = [];

        if (data.GetData(BookmarkDragDataFormat) is string[] typed)
        {
            keys = typed
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return keys.Count > 0;
        }

        if (data.GetData(DataFormats.StringFormat) is string serialized)
        {
            keys = serialized
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(k => k.Trim())
                .Where(k => k.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return keys.Count > 0;
        }

        return false;
    }

    private bool IsBookmarksSectionActive()
    {
        return _dashboardSection == DashboardSectionMode.Bookmarks;
    }

    private int ResolveBookmarkUnreadCount(BookmarkRow row)
    {
        var key = BuildBookmarkKey(row);
        if (_bookmarkUnreadCounts.TryGetValue(key, out var cachedUnread))
        {
            return Math.Max(0, cachedUnread);
        }

        return Math.Max(0, row.UnreadCount);
    }

    private IEnumerable<BookmarkRow> GetFilteredBookmarkRows(IReadOnlyList<BookmarkRow> rows)
    {
        var filtered = rows.AsEnumerable();

        if (!string.Equals(_bookmarkSectionFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(r => string.Equals(GetBookmarkSection(r), _bookmarkSectionFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(_bookmarkStatusFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            // Hoisted: the previous lambda recomputed UtcNow.AddDays(-7) per row.
            var recentCutoffUtc = DateTime.UtcNow.AddDays(-7);
            filtered = _bookmarkStatusFilter switch
            {
                "Unread" => filtered.Where(r => ResolveBookmarkUnreadCount(r) > 0),
                "Updates" => filtered.Where(r =>
                    ResolveBookmarkUnreadCount(r) > 0 ||
                    (r.LastCheckedUtc.HasValue && r.LastCheckedUtc.Value > recentCutoffUtc)),
                _ => filtered,
            };
        }

        if (!string.Equals(_bookmarkSiteFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(r => string.Equals(string.IsNullOrWhiteSpace(r.Site) ? "Unknown" : r.Site, _bookmarkSiteFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(_bookmarkSearchQuery))
        {
            var q = _bookmarkSearchQuery;
            filtered = filtered.Where(r =>
                (r.Title ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (r.Id ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (r.Site ?? string.Empty).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                GetBookmarkSection(r).Contains(q, StringComparison.OrdinalIgnoreCase));
        }


        filtered = _bookmarkSortMode switch
        {
            "Unread" => filtered.OrderByDescending(r => ResolveBookmarkUnreadCount(r))
                                .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
            "Recent" => filtered.OrderByDescending(r => r.LastCheckedUtc ?? DateTime.MinValue)
                                .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
            _ => filtered.OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
        };

        return filtered;
    }

    private void RefreshBookmarkToolbarState()
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        if (_bookmarkMoveCombo is not null)
        {
            var currentMoveSelection = _bookmarkMoveCombo.SelectedItem?.ToString();
            var rawSections = GetBookmarkSections().ToList();
            var sections = rawSections
                .OrderBy(s =>
                    string.Equals(s, "All", StringComparison.OrdinalIgnoreCase) ? "" :
                    string.Equals(s, "Unsorted", StringComparison.OrdinalIgnoreCase) ? "zzzzz" :
                    string.Equals(s, "Uncategorized", StringComparison.OrdinalIgnoreCase) ? "zzzzz" :
                    s,
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (_bookmarkSectionPillsContainer is not null)
            {
                _bookmarkSectionPillsContainer.Children.Clear();

                var sectionCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                sectionCounts["All"] = _bookmarkRows.Count;
                foreach (var row in _bookmarkRows)
                {
                    var sec = GetBookmarkSection(row);
                    if (!sectionCounts.TryGetValue(sec, out var count))
                    {
                        count = 0;
                    }

                    sectionCounts[sec] = count + 1;
                }

                _bookmarkSectionPillsContainer.Children.Add(CreateSectionPill("All", sectionCounts.GetValueOrDefault("All", 0)));
                foreach (var section in sections)
                {
                    _bookmarkSectionPillsContainer.Children.Add(CreateSectionPill(section, sectionCounts.GetValueOrDefault(section, 0)));
                }
            }

            if (_bookmarkStatusPillAll is not null)
            {
                UpdateStatusPillActiveState();
            }

            _bookmarkMoveCombo.Items.Clear();
            foreach (var section in sections)
            {
                _bookmarkMoveCombo.Items.Add(section);
            }

            var preferredMoveTarget = !string.IsNullOrWhiteSpace(currentMoveSelection)
                ? currentMoveSelection
                : (!string.Equals(_bookmarkSectionFilter, "All", StringComparison.OrdinalIgnoreCase)
                    ? _bookmarkSectionFilter
                    : null);

            if (!string.IsNullOrWhiteSpace(preferredMoveTarget) &&
                _bookmarkMoveCombo.Items.Cast<object>().Any(i => string.Equals(i.ToString(), preferredMoveTarget, StringComparison.OrdinalIgnoreCase)))
            {
                _bookmarkMoveCombo.SelectedItem = sections.First(s => string.Equals(s, preferredMoveTarget, StringComparison.OrdinalIgnoreCase));
            }
            else if (_bookmarkMoveCombo.Items.Count > 0)
            {
                _bookmarkMoveCombo.SelectedIndex = 0;
            }
        }

        UpdateBookmarkSelectionInfo();
        UpdateBookmarkSelectionOverlayState();
        UpdateBookmarkNavBadge();
        UpdateBookmarkSortButtonLabel();
    }

    private Button CreateSectionPill(string sectionName, int count)
    {
        var isActive = string.Equals(_bookmarkSectionFilter, sectionName, StringComparison.OrdinalIgnoreCase);
        
        var pill = new Button
        {
            Style = isActive 
                ? (Style)FindResource("BookmarkSectionPillActiveStyle")
                : (Style)FindResource("BookmarkSectionPillButtonStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };


        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        stack.Children.Add(new TextBlock 
        { 
            Text = sectionName, 
            VerticalAlignment = VerticalAlignment.Center 
        });


        var countBadge = new Border
        {
            Background = isActive 
                ? ThemeBrush("ThemeSurface141414Brush") 
                : ThemeBrush("ThemeSurface151515Brush"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        countBadge.Child = new TextBlock
        {
            Text = count.ToString(CultureInfo.InvariantCulture),
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            Foreground = isActive
                ? ThemeBrush("ThemeTextF2F2F2Brush")
                : ThemeBrush("ThemeText7A7A7ABrush"),
        };
        stack.Children.Add(countBadge);
        
        pill.Content = stack;
        pill.Click += (s, e) => OnSectionPillClicked(sectionName);
        pill.AllowDrop = !string.Equals(sectionName, "All", StringComparison.OrdinalIgnoreCase);
        pill.Tag = sectionName;
        if (pill.AllowDrop)
        {
            pill.DragOver += OnBookmarkSectionDragOver;
            pill.Drop += OnBookmarkSectionDrop;
        }


        if (!string.Equals(sectionName, "All", StringComparison.OrdinalIgnoreCase) && 
            !string.Equals(sectionName, "Unsorted", StringComparison.OrdinalIgnoreCase))
        {
            var menu = new ContextMenu
            {
                Style = TryFindResource("BookmarkContextMenuStyle") as Style,
            };
            
            var renameItem = new MenuItem 
            { 
                Header = "Rename Section...", 
                Style = TryFindResource("BookmarkContextMenuItemStyle") as Style 
            };
            renameItem.Click += async (sender, args) => await PromptRenameSectionAsync(sectionName);
            menu.Items.Add(renameItem);

            var deleteItem = new MenuItem 
            { 
                Header = "Delete Section", 
                Style = TryFindResource("BookmarkContextMenuItemStyle") as Style 
            };
            deleteItem.Click += async (sender, args) => await DeleteBookmarkSectionAsync(sectionName);
            menu.Items.Add(deleteItem);

            pill.ContextMenu = menu;
        }

        return pill;
    }

    private async void OnSectionPillClicked(string section)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            if (string.Equals(section, _bookmarkSectionFilter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _bookmarkSectionFilter = section;
            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark section filter");
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark section filter", ex.Message);
            }
        }
    }

    private async void OnStatusPillClicked(string status)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            if (string.Equals(status, _bookmarkStatusFilter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _bookmarkStatusFilter = status;
            UpdateStatusPillActiveState();
            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark status filter");
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark status filter", ex.Message);
            }
        }
    }

    private void UpdateStatusPillActiveState()
    {
        if (!CanTouchMainWindowUi() ||
            _bookmarkStatusPillAll is null ||
            _bookmarkStatusPillUnread is null ||
            _bookmarkStatusPillUpdates is null)
        {
            return;
        }

        var activeStyle = (Style)FindResource("BookmarkStatusSegmentActiveStyle");
        var normalStyle = (Style)FindResource("BookmarkStatusSegmentButtonStyle");

        _bookmarkStatusPillAll.Style = string.Equals(_bookmarkStatusFilter, "All", StringComparison.OrdinalIgnoreCase) ? activeStyle : normalStyle;
        _bookmarkStatusPillUnread.Style = string.Equals(_bookmarkStatusFilter, "Unread", StringComparison.OrdinalIgnoreCase) ? activeStyle : normalStyle;
        _bookmarkStatusPillUpdates.Style = string.Equals(_bookmarkStatusFilter, "Updates", StringComparison.OrdinalIgnoreCase) ? activeStyle : normalStyle;
    }

    private async Task PromptRenameSectionAsync(string sectionName)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            var dialog = new TextInputWindow("Enter new name for the section:", "Rename Section", sectionName)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() != true || !CanTouchMainWindowUi())
            {
                return;
            }

            var newName = dialog.InputValue.Trim();
            if (string.IsNullOrWhiteSpace(newName))
            {
                StatusTextBlock.Text = "Section name cannot be empty.";
                return;
            }

            await RenameBookmarkSectionAsync(sectionName, newName);
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                AppLogger.Error("ui.bookmarks", "Failed to rename section.", ex);
                StatusTextBlock.Text = $"Failed to rename section: {UiCopy.SanitizeDetail(ex.Message)}";
            }
        }
    }

    private async Task RenameBookmarkSectionAsync(string oldSection, string newSection)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        oldSection = oldSection.Trim();
        newSection = newSection.Trim();
        if (string.IsNullOrWhiteSpace(newSection) || string.Equals(oldSection, newSection, StringComparison.OrdinalIgnoreCase))
            return;

        if (GetBookmarkSections().Any(s => string.Equals(s, newSection, StringComparison.OrdinalIgnoreCase) && !string.Equals(s, oldSection, StringComparison.OrdinalIgnoreCase)))
        {
            StatusTextBlock.Text = $"Section '{newSection}' already exists.";
            return;
        }

        if (_bookmarkCustomSections.Contains(oldSection))
        {
            _bookmarkCustomSections.Remove(oldSection);
        }
        _bookmarkCustomSections.Add(newSection);
        SaveBookmarkCollections();

        var totalUpdated = 0;
        var modes = new[] { Nf10.Core.Models.AppMediaMode.Manga, Nf10.Core.Models.AppMediaMode.Anime, Nf10.Core.Models.AppMediaMode.LightNovel };
        var currentMode = UserPreferencesService.Instance.AppMediaMode;

        foreach (var mode in modes)
        {
            var rows = (mode == currentMode) ? _bookmarkRows.ToList() : LoadBookmarkRows(mode).ToList();
            var updated = 0;
            foreach (var row in rows)
            {
                if (string.Equals(GetBookmarkSection(row), oldSection, StringComparison.OrdinalIgnoreCase))
                {
                    SetBookmarkSection(row, newSection);
                    updated++;
                }
            }

            if (updated > 0)
            {
                SaveBookmarkRows(rows, mode);
                totalUpdated += updated;
                if (mode == currentMode)
                {
                    _bookmarkRows = rows;
                }
            }
        }

        if (string.Equals(_bookmarkSectionFilter, oldSection, StringComparison.OrdinalIgnoreCase))
        {
            _bookmarkSectionFilter = newSection;
        }

        await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "rename section");
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        StatusTextBlock.Text = $"Renamed section '{oldSection}' to '{newSection}' ({totalUpdated} bookmarks updated).";
    }

    private async Task DeleteBookmarkSectionAsync(string section)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        section = section.Trim();
        if (string.Equals(section, "All", StringComparison.OrdinalIgnoreCase) || string.Equals(section, "Unsorted", StringComparison.OrdinalIgnoreCase))
            return;

        string result;
        try
        {
            result = Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Delete Section", $"Are you sure you want to delete the section '{section}'? Bookmarks in this section will be moved to 'Unsorted'.", "Yes", "No");
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                AppLogger.Error("ui.bookmarks", "Failed to delete section.", ex);
                StatusTextBlock.Text = $"Failed to delete section: {UiCopy.SanitizeDetail(ex.Message)}";
            }

            return;
        }

        if (result != "Yes" || !CanTouchMainWindowUi())
        {
            return;
        }

        if (_bookmarkCustomSections.Contains(section))
        {
            _bookmarkCustomSections.Remove(section);
        }
        SaveBookmarkCollections();

        var totalUpdated = 0;
        var modes = new[] { Nf10.Core.Models.AppMediaMode.Manga, Nf10.Core.Models.AppMediaMode.Anime, Nf10.Core.Models.AppMediaMode.LightNovel };
        var currentMode = UserPreferencesService.Instance.AppMediaMode;

        foreach (var mode in modes)
        {
            var rows = (mode == currentMode) ? _bookmarkRows.ToList() : LoadBookmarkRows(mode).ToList();
            var updated = 0;
            foreach (var row in rows)
            {
                if (string.Equals(GetBookmarkSection(row), section, StringComparison.OrdinalIgnoreCase))
                {
                    SetBookmarkSection(row, "Unsorted");
                    updated++;
                }
            }

            if (updated > 0)
            {
                SaveBookmarkRows(rows, mode);
                totalUpdated += updated;
                if (mode == currentMode)
                {
                    _bookmarkRows = rows;
                }
            }
        }

        if (string.Equals(_bookmarkSectionFilter, section, StringComparison.OrdinalIgnoreCase))
        {
            _bookmarkSectionFilter = "All";
        }

        await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "delete section");
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        StatusTextBlock.Text = $"Deleted section '{section}'. {totalUpdated} bookmarks moved to Unsorted.";
    }

    private void ApplyBookmarkToolbarActionStates()
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        var selectedCount = _selectedBookmarkKeys.Count;
        var hasSelection = selectedCount > 0;
        var hasVisible = GetFilteredBookmarkRows(_bookmarkRows).Any();
        var actionsLocked = _bookmarkUpdateRunning;
        var hasActiveFilters =
            !string.Equals(_bookmarkSectionFilter, "All", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_bookmarkStatusFilter, "All", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(_bookmarkSearchQuery);

        if (_bookmarkSelectionBar is not null)
        {
            var showSelectionBar = _bookmarkSelectionStickyMode || hasSelection;
            _bookmarkSelectionBar.Visibility = showSelectionBar ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_bookmarkClearSelectionButton is not null)
        {
            _bookmarkClearSelectionButton.IsEnabled = hasSelection && !actionsLocked;
        }

        if (_bookmarkMoveButton is not null)
        {
            _bookmarkMoveButton.IsEnabled = hasSelection && !actionsLocked;
        }

        if (_bookmarkDeleteButton is not null)
        {
            _bookmarkDeleteButton.IsEnabled = hasSelection && !actionsLocked;
        }

        if (_bookmarkMoveCombo is not null)
        {
            _bookmarkMoveCombo.IsEnabled = hasSelection && !actionsLocked;
        }

        if (_bookmarkSelectAllButton is not null)
        {
            _bookmarkSelectAllButton.IsEnabled = hasVisible && !actionsLocked;
        }

        if (_bookmarkSelectionModeButton is not null)
        {
            _bookmarkSelectionModeButton.IsEnabled = !actionsLocked;
        }

        if (_bookmarkReloadButton is not null)
        {
            _bookmarkReloadButton.IsEnabled = !actionsLocked;
        }

        if (_bookmarkNewSectionButton is not null)
        {
            _bookmarkNewSectionButton.IsEnabled = !actionsLocked;
        }

        if (_bookmarkClearFiltersButton is not null)
        {
            _bookmarkClearFiltersButton.IsEnabled = !string.IsNullOrEmpty(_bookmarkSearchText?.Text) && !actionsLocked;
        }

        if (_bookmarkSectionPillsContainer is not null)
        {
            _bookmarkSectionPillsContainer.IsEnabled = !actionsLocked;
        }

        if (_bookmarkStatusPillAll is not null) _bookmarkStatusPillAll.IsEnabled = !actionsLocked;
        if (_bookmarkStatusPillUnread is not null) _bookmarkStatusPillUnread.IsEnabled = !actionsLocked;
        if (_bookmarkStatusPillUpdates is not null) _bookmarkStatusPillUpdates.IsEnabled = !actionsLocked;

        if (_bookmarkSearchText is not null)
        {
            _bookmarkSearchText.IsEnabled = !actionsLocked;
        }

        if (this.FindName("BookmarkSortBtn") is Button sortBtn)
        {
            sortBtn.IsEnabled = !actionsLocked;
        }

        if (_bookmarkUpdateButton is not null)
        {
            if (actionsLocked)
            {
                _bookmarkUpdateButton.IsEnabled = true;
                SetBookmarkUpdateButtonContent(
                    "LucideXIconGeometry",
                    "",
                    "Stop the current bookmark refresh.");
            }
            else
            {
                _bookmarkUpdateButton.IsEnabled = _bookmarkRows.Count > 0;
                SetBookmarkUpdateButtonContent(
                    "LucideDownloadIconGeometry",
                    "",
                    "Check all bookmarks for new chapters");
            }
        }
    }

    private IEnumerable<string> GetBookmarkSections()
    {
        var sections = _bookmarkRows
            .Select(GetBookmarkSection)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var section in _bookmarkCustomSections)
        {
            if (!sections.Any(s => string.Equals(s, section, StringComparison.OrdinalIgnoreCase)))
            {
                sections.Add(section);
            }
        }

        sections = sections
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!sections.Any(s => string.Equals(s, "Unsorted", StringComparison.OrdinalIgnoreCase)))
        {
            sections.Insert(0, "Unsorted");
        }

        return sections;
    }

    private void UpdateBookmarkNavBadge(bool animateExpansion = true)
    {


        if (_isWindowClosed
            || Dispatcher.HasShutdownStarted
            || BookmarkNavUnreadBadge is null
            || BookmarkNavUnreadText is null
            || BookmarkNavUnreadSlot is null)
        {
            return;
        }

        var totalUnread = _bookmarkUnreadCounts.Values.Sum();
        var shouldShow = totalUnread > 0 && _isBookmarksDashboardActive;
        if (!shouldShow)
        {
            HideBookmarkNavUnreadBadge();
            return;
        }

        BookmarkNavUnreadText.Text = totalUnread.ToString(CultureInfo.InvariantCulture);
        if (_bookmarkNavUnreadPresentationActive)
        {
            BookmarkNavUnreadBadge.Visibility = Visibility.Visible;
            return;
        }

        ShowBookmarkNavUnreadBadge(animateExpansion);
    }

    private double GetBookmarkNavUnreadSlotWidth()


        => _topCommandBarDensity switch
        {
            TopCommandBarDensity.IconOnly => 32.0,
            TopCommandBarDensity.Compact => 38.0,
            _ => 46.0,
        };

    private void UpdateBookmarkNavUnreadBadgeLayout(bool animateExpansion)
    {
        if (BookmarkNavUnreadSlot is null)
        {
            return;
        }

        var shouldShow = _isBookmarksDashboardActive && _bookmarkUnreadCounts.Values.Sum() > 0;
        if (!shouldShow)
        {
            HideBookmarkNavUnreadBadge();
            return;
        }

        if (_bookmarkNavUnreadPresentationActive)
        {
            BookmarkNavUnreadSlot.Width = GridLength.Auto;
            return;
        }

        ShowBookmarkNavUnreadBadge(animateExpansion);
    }

    private void ShowBookmarkNavUnreadBadge(bool animateExpansion)
    {
        if (BookmarkNavUnreadBadge is null || BookmarkNavUnreadSlot is null)
        {
            return;
        }

        _bookmarkNavUnreadPresentationVersion++;
        _bookmarkNavUnreadPresentationActive = true;
        BookmarkNavUnreadSlot.Width = GridLength.Auto;
        BookmarkNavUnreadBadge.Visibility = Visibility.Visible;

        var scale = BookmarkNavUnreadBadgeScale;
        BookmarkNavUnreadBadge.BeginAnimation(UIElement.OpacityProperty, null);
        scale?.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale?.BeginAnimation(ScaleTransform.ScaleYProperty, null);


        if (!animateExpansion || !ShouldRunDecorativeAnimations)
        {
            BookmarkNavUnreadBadge.Opacity = 1;
            if (scale is not null)
            {
                scale.ScaleX = 1;
                scale.ScaleY = 1;
            }
            return;
        }

        BookmarkNavUnreadBadge.Opacity = 1;
        if (scale is not null)
        {
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }

        if (scale is not null)
        {
            var duration = TimeSpan.FromMilliseconds(150);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var scaleIn = new DoubleAnimation(0.96, 1, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleIn, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleIn.Clone(), HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void HideBookmarkNavUnreadBadge()
    {
        _bookmarkNavUnreadPresentationActive = false;
        _bookmarkNavUnreadPresentationVersion++;

        if (BookmarkNavUnreadBadge is not null)
        {
            BookmarkNavUnreadBadge.BeginAnimation(UIElement.OpacityProperty, null);
            BookmarkNavUnreadBadge.Opacity = 0;
            BookmarkNavUnreadBadge.Visibility = Visibility.Collapsed;
        }

        if (BookmarkNavUnreadBadgeScale is not null)
        {
            BookmarkNavUnreadBadgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BookmarkNavUnreadBadgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BookmarkNavUnreadBadgeScale.ScaleX = 0.96;
            BookmarkNavUnreadBadgeScale.ScaleY = 0.96;
        }

        if (BookmarkNavUnreadSlot is not null)
        {
            BookmarkNavUnreadSlot.Width = new GridLength(0);
        }


    }

    private static string GetBookmarkSection(BookmarkRow row)
    {
        var section = row.Section;
        if (string.IsNullOrWhiteSpace(section))
        {
            section = row.Collection;
        }

        return string.IsNullOrWhiteSpace(section) ? "Unsorted" : section.Trim();
    }

    private void SetBookmarkSection(BookmarkRow row, string section)
    {
        row.Section = section;
        row.Collection = section;
    }

    private void OnBookmarkCardSelectChanged(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        if (sender is not CheckBox cb || cb.Tag is not string key)
        {
            return;
        }

        if (cb.IsChecked == true)
        {
            _selectedBookmarkKeys.Add(key);
        }
        else
        {
            _selectedBookmarkKeys.Remove(key);
        }

        UpdateBookmarkSelectionInfo();

        UpdateBookmarkSelectionOverlayState();
    }


    private void OnBookmarkSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        try
        {
            _bookmarkCardsPopulateCts?.Cancel();
        }
        catch
        {

        }

        _bookmarkPendingSearchQuery = _bookmarkSearchText?.Text?.Trim() ?? string.Empty;
        var hasText = !string.IsNullOrEmpty(_bookmarkSearchText?.Text);
        if (_bookmarkClearFiltersButton is not null)
        {
            _bookmarkClearFiltersButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        }

        if (this.FindName("BookmarkSidebarSearchClearBtn") is Button clearBtn)
        {
            clearBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        }
        _bookmarkSearchDebounce.Stop();
        _bookmarkSearchDebounce.Start();
    }

    private async void OnBookmarkSearchDebounceTick(object? sender, EventArgs e)
    {
        _bookmarkSearchDebounce.Stop();
        try
        {
            if (!CanTouchMainWindowUi() || !IsBookmarksSectionActive())
            {
                return;
            }

            if (string.Equals(_bookmarkSearchQuery, _bookmarkPendingSearchQuery, StringComparison.Ordinal))
            {
                return;
            }

            _bookmarkSearchQuery = _bookmarkPendingSearchQuery;

            UiCts.CancelAndReplace(ref _bookmarkCardsPopulateCts, new CancellationTokenSource());

            await PopulateBookmarksDashboardSafeAsync(
                _bookmarkRows,
                "bookmark search",
                BookmarkPopulateScope.CardsOnly);
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Unhandled exception in bookmark search debounce tick.", ex);
        }
    }

    private void OnBookmarkSelectionModeToggled(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi() || !_isBookmarksDashboardActive || _suppressBookmarkSelectionModeSync)
        {
            return;
        }

        _bookmarkSelectionStickyMode = _bookmarkSelectionModeButton?.IsChecked == true;
        if (!_bookmarkSelectionStickyMode &&
            !Keyboard.IsKeyDown(Key.LeftCtrl) &&
            !Keyboard.IsKeyDown(Key.RightCtrl))
        {
            _selectedBookmarkKeys.Clear();
            SyncBookmarkSelectionCheckboxStates();
        }

        UpdateBookmarkSelectionInfo();
        UpdateBookmarkSelectionOverlayState();
    }

    private async void OnBookmarkSelectAllClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            _bookmarkSelectionStickyMode = true;
            _selectedBookmarkKeys.Clear();
            foreach (var row in GetFilteredBookmarkRows(_bookmarkRows))
            {
                _selectedBookmarkKeys.Add(BuildBookmarkKey(row));
            }

            SyncBookmarkSelectionCheckboxStates();
            UpdateBookmarkSelectionInfo();
            UpdateBookmarkSelectionOverlayState();
            ApplyBookmarkToolbarActionStates();
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark selection", ex.Message);
            }
        }
    }

    private async void OnBookmarkClearSelectionClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            _selectedBookmarkKeys.Clear();
            _bookmarkSelectionStickyMode = false;
            SyncBookmarkSelectionCheckboxStates();
            UpdateBookmarkSelectionInfo();
            UpdateBookmarkSelectionOverlayState();
            ApplyBookmarkToolbarActionStates();
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark selection", ex.Message);
            }
        }
    }

    private async void OnBookmarkDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            if (_selectedBookmarkKeys.Count == 0)
            {
                StatusTextBlock.Text = "Select one or more bookmarks to delete.";
                return;
            }

            await DeleteBookmarksByKeysAsync(_selectedBookmarkKeys.ToList());
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmarks", ex.Message);
            }
        }
    }

    private async Task DeleteBookmarksByKeysAsync(IEnumerable<string> bookmarkKeys)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            var keySet = new HashSet<string>(
                bookmarkKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (keySet.Count == 0)
            {
                StatusTextBlock.Text = "Select one or more bookmarks to delete.";
                return;
            }

            var removed = _bookmarkRows.RemoveAll(row => keySet.Contains(BuildBookmarkKey(row)));
            if (removed == 0)
            {
                StatusTextBlock.Text = "Selected bookmarks were not found.";
                return;
            }

            SaveBookmarkRows(_bookmarkRows);

            foreach (var key in keySet)
            {
                _selectedBookmarkKeys.Remove(key);
                _bookmarkLatestChapterTextBlocks.Remove(key);
                _bookmarkLatestChapterExtraTextBlocks.Remove(key);
                _bookmarkLatestButtonTexts.Remove(key);
                _bookmarkUnreadCounts.Remove(key);
                _bookmarkChapterCounts.Remove(key);
                _latestChapterByCardKey.TryRemove(key, out _);
            }

            if (_selectedBookmarkKeys.Count == 0)
            {
                _bookmarkSelectionStickyMode = false;
            }

            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmarks");
            if (!CanTouchMainWindowUi())
            {
                return;
            }

            StatusTextBlock.Text = removed == 1
                ? "Deleted bookmark."
                : $"Deleted {removed} bookmarks.";
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Delete bookmarks failed.", ex);
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("delete bookmarks", ex.Message);
            }
        }
    }

    private async void OnBookmarkMoveSelectedClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            if (_selectedBookmarkKeys.Count == 0)
            {
                StatusTextBlock.Text = "Select bookmarks before moving.";
                return;
            }

            var targetSection = _bookmarkMoveCombo?.SelectedItem?.ToString();
            if (string.IsNullOrWhiteSpace(targetSection))
            {
                StatusTextBlock.Text = "Choose a target section first.";
                return;
            }

            await MoveBookmarksToSectionAsync(_selectedBookmarkKeys, targetSection);
            if (!CanTouchMainWindowUi())
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmarks", ex.Message);
            }
        }
    }

    private async void OnBookmarkCreateSectionClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        try
        {
            var dialog = new TextInputWindow("Enter new section name:", "Create Section")
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() != true || !CanTouchMainWindowUi())
            {
                return;
            }

            var sectionName = dialog.InputValue.Trim();

            if (string.IsNullOrWhiteSpace(sectionName))
            {
                StatusTextBlock.Text = "Enter a section name.";
                return;
            }

            if (GetBookmarkSections().Any(s => string.Equals(s, sectionName, StringComparison.OrdinalIgnoreCase)))
            {
                StatusTextBlock.Text = $"Section '{sectionName}' already exists.";
                return;
            }

            _bookmarkCustomSections.Add(sectionName);
            SaveBookmarkCollections();

            if (_bookmarkMoveCombo is not null)
            {
                _bookmarkMoveCombo.Items.Add(sectionName);
                _bookmarkMoveCombo.SelectedItem = sectionName;
            }

            if (_selectedBookmarkKeys.Count > 0)
            {
                await MoveBookmarksToSectionAsync(_selectedBookmarkKeys, sectionName);
                return;
            }

            _bookmarkSectionFilter = "All";
            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark section");
            StatusTextBlock.Text = $"Section '{sectionName}' created. Drag selected bookmarks into section areas to move quickly.";
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark section", ex.Message);
            }
        }
    }

    private async void OnBookmarkUpdateChaptersClick(object? sender, RoutedEventArgs e)
    {
        if (_bookmarkUpdateRunning)
        {
            _bookmarkUpdateCts?.Cancel();
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = "Canceling bookmark update...";
                ShowBookmarkUpdatePopup("Canceling update...");
            }

            return;
        }

        if (!CanTouchMainWindowUi())
        {
            return;
        }

        if (_bookmarkRows.Count == 0)
        {
            StatusTextBlock.Text = "No bookmarks to update.";
            return;
        }

        if (OfflineSessionPolicy.IsOffline || !OfflineSessionPolicy.CanScrapeOnline)
        {
            StatusTextBlock.Text = UiCopy.OfflineBookmarkUpdateStatus;
            return;
        }

        _bookmarkUpdateRunning = true;
        _bookmarkUpdateCts = new CancellationTokenSource();
        EnsureBookmarkUpdatePopup();
        _bookmarkUpdateRecentItems.Clear();
        RenderBookmarkUpdateFeed();
        ShowBookmarkUpdatePopup("Starting bookmark refresh...");
        SetBookmarkFetchStatusVisible(true);
        if (_bookmarkFetchInfoText is not null)
        {
            _bookmarkFetchInfoText.Text = "Starting bookmark refresh...";
        }
        if (_bookmarkFetchProgress is not null)
        {
            _bookmarkFetchProgress.Value = 0;
        }
        if (_bookmarkUpdatePopupProgress is not null)
        {
            _bookmarkUpdatePopupProgress.BeginAnimation(RangeBase.ValueProperty, null);
            _bookmarkUpdatePopupProgress.Value = 0;
        }

        ApplyBookmarkToolbarActionStates();

        try
        {
            var (successCount, total, updatedCount) = await RefreshBookmarkChapterMetadataAsync(showProgress: true, _bookmarkUpdateCts.Token);
            if (!CanTouchMainWindowUi())
            {
                return;
            }

            UpdateBookmarkFetchCompletion(successCount, total, updatedCount);
            if (!string.Equals(_bookmarkStatusFilter, "All", StringComparison.OrdinalIgnoreCase) && IsBookmarksSectionActive())
            {
                await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmarks");
                if (!CanTouchMainWindowUi())
                {
                    return;
                }
            }

            StatusTextBlock.Text = updatedCount > 0
                ? $"Bookmark updates complete: {successCount}/{total} checked, {updatedCount} with changes" + (total > successCount ? $" ({total - successCount} failed)." : ".")
                : $"Bookmark updates complete: {successCount}/{total} checked" + (total > successCount ? $" ({total - successCount} failed)." : ".");
            ScheduleBookmarkUpdatePopupHide();
        }
        catch (OperationCanceledException)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = "Bookmark update canceled.";
                if (_bookmarkFetchInfoText is not null)
                {
                    _bookmarkFetchInfoText.Text = "Update canceled.";
                }

                CompleteBookmarkUpdatePopup("Update canceled.");
                ScheduleBookmarkUpdatePopupHide();
            }
        }
        catch (Exception ex)
        {
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark updates", ex.Message);
                if (_bookmarkFetchInfoText is not null)
                {
                    _bookmarkFetchInfoText.Text = "Could not update bookmarks. Try again.";
                }

                CompleteBookmarkUpdatePopup("Could not update bookmarks. See status for details.");
                ScheduleBookmarkUpdatePopupHide();
            }
        }
        finally
        {
            _bookmarkUpdateRunning = false;
            _bookmarkUpdateCts?.Dispose();
            _bookmarkUpdateCts = null;
            if (CanTouchMainWindowUi())
            {
                SetBookmarkFetchStatusVisible(false);
                ApplyBookmarkToolbarActionStates();
            }
        }
    }
}
