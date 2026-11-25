using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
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
    private void UnsubscribeBookmarkToolbarHandlers()
    {
        if (_bookmarkSectionPillsScrollViewer is not null)
        {
            _bookmarkSectionPillsScrollViewer.PreviewMouseWheel -= OnBookmarkSectionPillsPreviewMouseWheel;
        }

        if (_bookmarkNewSectionButton is not null)
        {
            _bookmarkNewSectionButton.Click -= OnBookmarkCreateSectionClick;
        }

        if (_bookmarkSearchText is not null && !ReferenceEquals(_bookmarkSearchText, BookmarkSidebarSearchText))
        {
            _bookmarkSearchText.TextChanged -= OnBookmarkSearchTextChanged;
        }

        if (_bookmarkClearFiltersButton is not null)
        {
            _bookmarkClearFiltersButton.Click -= OnBookmarkClearSearchClick;
        }

        if (_bookmarkStatusPillAll is not null)
        {
            _bookmarkStatusPillAll.Click -= OnBookmarkStatusPillAllClick;
        }

        if (_bookmarkStatusPillUnread is not null)
        {
            _bookmarkStatusPillUnread.Click -= OnBookmarkStatusPillUnreadClick;
        }

        if (_bookmarkStatusPillUpdates is not null)
        {
            _bookmarkStatusPillUpdates.Click -= OnBookmarkStatusPillUpdatesClick;
        }

        if (_bookmarkSelectionModeButton is not null)
        {
            _bookmarkSelectionModeButton.Checked -= OnBookmarkSelectionModeToggled;
            _bookmarkSelectionModeButton.Unchecked -= OnBookmarkSelectionModeToggled;
        }

        if (_bookmarkUpdateButton is not null)
        {
            _bookmarkUpdateButton.Click -= OnBookmarkUpdateChaptersClick;
        }

        if (_bookmarkReloadButton is not null)
        {
            _bookmarkReloadButton.Click -= OnBookmarksReloadClick;
        }

        if (_bookmarkSelectAllButton is not null)
        {
            _bookmarkSelectAllButton.Click -= OnBookmarkSelectAllClick;
        }

        if (_bookmarkClearSelectionButton is not null)
        {
            _bookmarkClearSelectionButton.Click -= OnBookmarkClearSelectionClick;
        }

        if (_bookmarkMoveButton is not null)
        {
            _bookmarkMoveButton.Click -= OnBookmarkMoveSelectedClick;
        }

        if (_bookmarkDeleteButton is not null)
        {
            _bookmarkDeleteButton.Click -= OnBookmarkDeleteSelectedClick;
        }
    }

    private void OnBookmarkSectionPillsPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    private void OnBookmarkStatusPillAllClick(object sender, RoutedEventArgs e) => OnStatusPillClicked("All");

    private void OnBookmarkStatusPillUnreadClick(object sender, RoutedEventArgs e) => OnStatusPillClicked("Unread");

    private void OnBookmarkStatusPillUpdatesClick(object sender, RoutedEventArgs e) => OnStatusPillClicked("Updates");

    private UIElement BuildBookmarksToolbar()
    {
        UnsubscribeBookmarkToolbarHandlers();
        DetachBookmarkToolbarHandlers();

        const double toolbarGap = 6;

        var root = new Border
        {
            Background = ThemeBrush("ThemeSurface0A0A0ABrush"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            BorderBrush = ThemeBrush("ThemeBorder232323Brush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };

        var layout = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });


        var singleRowGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        singleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });


        _bookmarkSectionPillsContainer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _bookmarkSectionPillsScrollViewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.HorizontalOnly,
            Margin = new Thickness(0, 0, 6, 0),
            Content = _bookmarkSectionPillsContainer
        };
        _bookmarkSectionPillsScrollViewer.PreviewMouseWheel += OnBookmarkSectionPillsPreviewMouseWheel;
        Grid.SetColumn(_bookmarkSectionPillsScrollViewer, 0);
        singleRowGrid.Children.Add(_bookmarkSectionPillsScrollViewer);


        _bookmarkNewSectionButton = MakeToolbarIconOnlyButton(
            "LucidePlusIconGeometry",
            "BookmarkCmdIconSecondaryStyle",
            OnBookmarkCreateSectionClick,
            "Create a new section");
        _bookmarkNewSectionButton.VerticalAlignment = VerticalAlignment.Center;
        _bookmarkNewSectionButton.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(_bookmarkNewSectionButton, 1);
        singleRowGrid.Children.Add(_bookmarkNewSectionButton);

        Border CreateToolbarDivider() => new Border
        {
            Style = (Style)FindResource("BookmarkCmdDividerStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };


        var leftDivider = CreateToolbarDivider();
        Grid.SetColumn(leftDivider, 2);
        singleRowGrid.Children.Add(leftDivider);


        var searchGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _bookmarkSearchText = new TextBox
        {
            Style = (Style)FindResource("BookmarkToolbarSearchBoxStyle"),
            Text = _bookmarkSearchQuery,
            Tag = "Search bookmarks…",
            ToolTip = "Search bookmarks by title or id.",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 160,
            Padding = new Thickness(34, 0, 34, 0),
        };
        _bookmarkSearchText.TextChanged += OnBookmarkSearchTextChanged;
        searchGrid.Children.Add(_bookmarkSearchText);

        _bookmarkClearFiltersButton = new Button
        {
            Content = CreateLucideIcon("LucideXIconGeometry", 10),
            Style = (Style)FindResource("BookmarkSearchClearButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = string.IsNullOrEmpty(_bookmarkSearchQuery) ? Visibility.Collapsed : Visibility.Visible
        };
        UiControls.SetTooltip(_bookmarkClearFiltersButton, "Clear search");
        AutomationProperties.SetName(_bookmarkClearFiltersButton, "Clear search");
        _bookmarkClearFiltersButton.Click += OnBookmarkClearSearchClick;
        searchGrid.Children.Add(_bookmarkClearFiltersButton);

        Grid.SetColumn(searchGrid, 3);
        singleRowGrid.Children.Add(searchGrid);
        _bookmarkToolbarFilterGroup = searchGrid;


        _bookmarkStatusPillAll = new Button
        {
            Content = "All",
            Style = (Style)FindResource("BookmarkStatusSegmentButtonStyle"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _bookmarkStatusPillAll.Click += OnBookmarkStatusPillAllClick;

        _bookmarkStatusPillUnread = new Button
        {
            Content = "Unread",
            Style = (Style)FindResource("BookmarkStatusSegmentButtonStyle"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _bookmarkStatusPillUnread.Click += OnBookmarkStatusPillUnreadClick;

        _bookmarkStatusPillUpdates = new Button
        {
            Content = "Updates",
            Style = (Style)FindResource("BookmarkStatusSegmentButtonStyle"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _bookmarkStatusPillUpdates.Click += OnBookmarkStatusPillUpdatesClick;

        var statusGroupStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusGroupStack.Children.Add(_bookmarkStatusPillAll);
        statusGroupStack.Children.Add(_bookmarkStatusPillUnread);
        statusGroupStack.Children.Add(_bookmarkStatusPillUpdates);

        var statusSegmentCapsule = new Border
        {
            Background = ThemeBrush("ThemeSurface101010Brush"),
            BorderBrush = ThemeBrush("ThemeBorder232323Brush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(17),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Child = statusGroupStack
        };
        Grid.SetColumn(statusSegmentCapsule, 4);
        singleRowGrid.Children.Add(statusSegmentCapsule);


        var rightDivider = CreateToolbarDivider();
        Grid.SetColumn(rightDivider, 5);
        singleRowGrid.Children.Add(rightDivider);


        _bookmarkSelectionModeButton = new ToggleButton
        {
            Content = BuildToolbarButtonContent("LucideListChecksIconGeometry", "Multi-select"),
            Style = (Style)FindResource("BookmarkCmdToggleEmphasisStyle"),
            ToolTip = "Keep selection checkboxes visible",
            IsChecked = _bookmarkSelectionStickyMode,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _bookmarkSelectionModeButton.Checked += OnBookmarkSelectionModeToggled;
        _bookmarkSelectionModeButton.Unchecked += OnBookmarkSelectionModeToggled;
        Grid.SetColumn(_bookmarkSelectionModeButton, 6);
        singleRowGrid.Children.Add(_bookmarkSelectionModeButton);


        _bookmarkUpdateButton = MakeToolbarIconButton(
            "",
            "LucideDownloadIconGeometry",
            "BookmarkCmdPrimaryStyle",
            OnBookmarkUpdateChaptersClick,
            "Check all bookmarks for new chapters");
        _bookmarkUpdateButton.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(_bookmarkUpdateButton, 7);
        singleRowGrid.Children.Add(_bookmarkUpdateButton);


        _bookmarkReloadButton = MakeToolbarIconButton(
            "",
            "LucideRotateCcwIconGeometry",
            "BookmarkCmdSecondaryStyle",
            OnBookmarksReloadClick,
            "Reload bookmarks from disk");
        _bookmarkReloadButton.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(_bookmarkReloadButton, 8);
        singleRowGrid.Children.Add(_bookmarkReloadButton);


        Grid.SetRow(singleRowGrid, 0);
        layout.Children.Add(singleRowGrid);


        _bookmarkSelectionCountText = new TextBlock
        {
            Text = "0 selected",
            Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var selectionBadge = new Border
        {
            Style = (Style)FindResource("BookmarkSelectionBadgeStyle"),
            Margin = new Thickness(0, 0, toolbarGap, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _bookmarkSelectionCountText,
        };

        _bookmarkSelectAllButton = MakeToolbarIconButton(
            "Select All",
            "LucideSquareCheckIconGeometry",
            "BookmarkCmdButtonStyle",
            OnBookmarkSelectAllClick,
            "Select all visible");
        _bookmarkSelectAllButton.Margin = new Thickness(0, 0, toolbarGap, 0);

        _bookmarkClearSelectionButton = MakeToolbarIconButton(
            "Clear sel",
            "LucideXIconGeometry",
            "BookmarkCmdButtonStyle",
            OnBookmarkClearSelectionClick,
            "Clear selection");
        _bookmarkClearSelectionButton.Margin = new Thickness(0, 0, toolbarGap, 0);

        _bookmarkMoveCombo = CreateBookmarkToolbarCombo("Move selected bookmarks to this section", "BookmarkToolbarComboProminentStyle");
        _bookmarkMoveCombo.MinWidth = 140;
        _bookmarkMoveCombo.Margin = new Thickness(0, 0, toolbarGap, 0);
        _bookmarkMoveCombo.VerticalAlignment = VerticalAlignment.Center;

        _bookmarkMoveButton = MakeToolbarIconButton(
            "Move",
            "LucideArrowRightIconGeometry",
            "BookmarkCmdButtonStyle",
            OnBookmarkMoveSelectedClick,
            "Move selected to target section");
        _bookmarkMoveButton.Margin = new Thickness(0, 0, toolbarGap, 0);

        _bookmarkDeleteButton = MakeToolbarIconOnlyButton(
            "LucideTrashIconGeometry",
            "BookmarkCmdIconDangerStyle",
            OnBookmarkDeleteSelectedClick,
            "Delete selected bookmarks");
        _bookmarkDeleteButton.VerticalAlignment = VerticalAlignment.Center;

        _bookmarkSelectionBar = new Border
        {
            Background = ThemeBrush("ThemeSurface0D0D0DBrush"),
            BorderBrush = ThemeBrush("ThemeBorder232323Brush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 8, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = _bookmarkSelectionStickyMode || _selectedBookmarkKeys.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed,
        };

        var selectionLayoutGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        selectionLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        selectionLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectionLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var selectionLeftGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        selectionLeftGroup.Children.Add(selectionBadge);
        selectionLeftGroup.Children.Add(_bookmarkSelectAllButton);
        selectionLeftGroup.Children.Add(_bookmarkClearSelectionButton);
        Grid.SetColumn(selectionLeftGroup, 0);
        selectionLayoutGrid.Children.Add(selectionLeftGroup);
        _bookmarkToolbarSelectionGroup = selectionLeftGroup;

        var selectionRightGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        selectionRightGroup.Children.Add(_bookmarkMoveCombo);
        selectionRightGroup.Children.Add(_bookmarkMoveButton);

        var deleteDivider = new Border
        {
            Style = (Style)FindResource("BookmarkCmdDividerStyle"),
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0),
        };
        selectionRightGroup.Children.Add(deleteDivider);
        selectionRightGroup.Children.Add(_bookmarkDeleteButton);
        Grid.SetColumn(selectionRightGroup, 2);
        selectionLayoutGrid.Children.Add(selectionRightGroup);
        _bookmarkToolbarOrganizeGroup = selectionRightGroup;

        _bookmarkSelectionBar.Child = selectionLayoutGrid;

        Grid.SetRow(_bookmarkSelectionBar, 1);
        layout.Children.Add(_bookmarkSelectionBar);


        _bookmarkFetchRow = new Grid
        {
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        _bookmarkFetchRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _bookmarkFetchRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _bookmarkFetchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _bookmarkFetchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });

        var fetchDivider = new Border
        {
            Height = 1,
            Background = ThemeBrush("ThemeBorder232323Brush"),
            Margin = new Thickness(0, 0, 0, 6),
        };
        Grid.SetRow(fetchDivider, 0);
        Grid.SetColumnSpan(fetchDivider, 2);
        _bookmarkFetchRow.Children.Add(fetchDivider);

        _bookmarkFetchInfoText = new TextBlock
        {
            Text = string.Empty,
            Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };
        Grid.SetRow(_bookmarkFetchInfoText, 1);
        Grid.SetColumn(_bookmarkFetchInfoText, 0);
        _bookmarkFetchRow.Children.Add(_bookmarkFetchInfoText);

        _bookmarkFetchProgress = UiControls.CreateProgressBar("PanelDeterminateProgressBarStyle", bar =>
        {
            bar.Visibility = Visibility.Collapsed;
            bar.VerticalAlignment = VerticalAlignment.Center;
            bar.HorizontalAlignment = HorizontalAlignment.Stretch;
        });
        Grid.SetRow(_bookmarkFetchProgress, 1);
        Grid.SetColumn(_bookmarkFetchProgress, 1);
        _bookmarkFetchRow.Children.Add(_bookmarkFetchProgress);

        Grid.SetRow(_bookmarkFetchRow, 2);
        layout.Children.Add(_bookmarkFetchRow);

        root.Child = layout;
        return root;
    }

    private Border CreateBookmarkSectionHeader(string sectionName, int itemCount)
    {
        var header = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = ThemeBrush("ThemeBorder232323Brush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(0, 0, 0, 6),
            AllowDrop = true,
            Tag = sectionName,
        };

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var folderIcon = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("LucideFolderIconGeometry"),
            Stroke = ThemeBrush("ThemeText7A7A7ABrush"),
            StrokeThickness = 1.5,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };

        var titleGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleGroup.Children.Add(folderIcon);

        var title = new TextBlock
        {
            Text = sectionName,
            Foreground = ThemeBrush("ThemeTextCFCFCFBrush"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleGroup.Children.Add(title);
        Grid.SetColumn(titleGroup, 0);
        content.Children.Add(titleGroup);

        var countBadge = new Border
        {
            Background = ThemeBrush("ThemeSurface141414Brush"),
            BorderBrush = ThemeBrush("ThemeBorder282828Brush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Opacity = 0.92,
            Child = new TextBlock
            {
                Text = itemCount.ToString(CultureInfo.InvariantCulture),
                Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
                FontSize = 11,
                FontWeight = FontWeights.Medium,
            },
        };
        Grid.SetColumn(countBadge, 1);
        content.Children.Add(countBadge);

        var hint = new TextBlock
        {
            Text = "Drop to move here",
            Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            Opacity = 0.75,
        };
        Grid.SetColumn(hint, 2);
        content.Children.Add(hint);

        header.DragOver += (_, e) =>
        {
            hint.Visibility = Visibility.Visible;
            OnBookmarkSectionDragOver(header, e);
        };
        header.DragLeave += (_, _) => hint.Visibility = Visibility.Collapsed;
        header.Drop += (_, e) =>
        {
            hint.Visibility = Visibility.Collapsed;
            OnBookmarkSectionDrop(header, e);
        };

        header.Child = content;
        return header;
    }

    private Button MakeToolbarButton(string text, string styleKey, RoutedEventHandler? handler, string? tooltip = null)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)FindResource(styleKey),
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 6, 6),
        };
        UiControls.SetTooltip(btn, tooltip);
        if (handler is not null)
        {
            btn.Click += handler;
        }

        return btn;
    }

    private void SetBookmarkUpdateButtonContent(string iconResourceKey, string text, string? tooltip = null)
    {
        if (_bookmarkUpdateButton is null)
        {
            return;
        }

        _bookmarkUpdateButton.Content = BuildToolbarButtonContent(iconResourceKey, text);
        UiControls.SetTooltip(_bookmarkUpdateButton, tooltip);
    }

    private Button MakeToolbarIconButton(string text, string iconResourceKey, string styleKey, RoutedEventHandler? handler, string? tooltip = null)
    {
        var btn = new Button
        {
            Content = BuildToolbarButtonContent(iconResourceKey, text),
            Style = (Style)FindResource(styleKey),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiControls.SetTooltip(btn, tooltip);
        if (handler is not null)
        {
            btn.Click += handler;
        }

        return btn;
    }

    private Button MakeToolbarIconOnlyButton(string iconResourceKey, string styleKey, RoutedEventHandler? handler, string? tooltip = null)
    {
        var btn = new Button
        {
            Content = CreateLucideIcon(iconResourceKey, 16),
            Style = (Style)FindResource(styleKey),
            Cursor = Cursors.Hand,
            Width = 34,
            MinWidth = 34,
            MaxWidth = 34,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiControls.SetTooltip(btn, tooltip);
        if (handler is not null)
        {
            btn.Click += handler;
        }

        return btn;
    }

    private ComboBox CreateBookmarkToolbarCombo(string toolTip, string styleKey = "BookmarkToolbarComboStyle")
    {
        var combo = new ComboBox
        {
            Style = (Style)FindResource(styleKey),
            ItemContainerStyle = (Style)FindResource("BookmarkToolbarComboItemStyle"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        UiControls.SetTooltip(combo, toolTip);
        return combo;
    }


    private async void OnBookmarkResetFiltersClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!CanTouchMainWindowUi())
            {
                return;
            }

            _bookmarkSectionFilter = "All";
            _bookmarkStatusFilter = "All";
            _bookmarkSiteFilter = "All";
            _bookmarkSearchQuery = string.Empty;
            if (_bookmarkSearchText is not null)
            {
                _bookmarkSearchText.Text = string.Empty;
            }

            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark filters");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Unhandled exception in bookmark filter reset.", ex);
        }
    }

    private void OnBookmarkClearSearchClick(object sender, RoutedEventArgs e)
    {
        if (_bookmarkSearchText is not null)
        {
            _bookmarkSearchText.Text = string.Empty;
        }

        if (BookmarkSidebarSearchText is not null && !ReferenceEquals(BookmarkSidebarSearchText, _bookmarkSearchText))
        {
            BookmarkSidebarSearchText.Text = string.Empty;
        }
        if (_bookmarkSearchText is not null)
        {
            _bookmarkSearchText.Focus();
        }
        else if (BookmarkSidebarSearchText is not null)
        {
            BookmarkSidebarSearchText.Focus();
        }
    }

    private async void OnBookmarkCycleSortClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!CanTouchMainWindowUi() || !IsBookmarksSectionActive())
            {
                return;
            }

            _bookmarkSortMode = _bookmarkSortMode switch
            {
                "Title" => "Unread",
                "Unread" => "Recent",
                _ => "Title"
            };

            UpdateBookmarkSortButtonLabel();

            await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark sort cycle");
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Cycle sort click failed", ex);
        }
    }

    private void UpdateBookmarkSortButtonLabel()
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        var text = _bookmarkSortMode switch
        {
            "Unread" => "Unread",
            "Recent" => "Recent",
            _ => "A-Z"
        };


        if (this.FindName("BookmarkSortBtnText") is TextBlock tb)
        {
            tb.Text = text;
        }


        if (this.FindName("BookmarkSortBtn") is Button sortBtn)
        {
            UiControls.SetTooltip(sortBtn, $"Sort: {_bookmarkSortMode} (click to cycle)");
        }
    }


    private UIElement CreateLucideIcon(string geometryKey, double size)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource(geometryKey),
            Style = (Style)FindResource("LucideIconPathStyle"),
            Stretch = Stretch.Uniform,
        };
        path.SetBinding(System.Windows.Shapes.Path.StrokeProperty, new System.Windows.Data.Binding("Foreground")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(
                System.Windows.Data.RelativeSourceMode.FindAncestor,
                typeof(Control),
                1),
        });
        return new Viewbox
        {
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = path,
        };
    }

    private UIElement BuildToolbarButtonContent(string iconResourceKey, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return CreateLucideIcon(iconResourceKey, 16);
        }

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(CreateLucideIcon(iconResourceKey, 16));
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            LineHeight = 16,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return panel;
    }

    private static string SanitizeBookmarkTitleForDialog(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "this bookmark";
        }

        var collapsed = Regex.Replace(title.Trim(), @"\s+", " ");
        if (collapsed.Length > 120)
        {
            collapsed = collapsed[..117] + "...";
        }

        return collapsed;
    }

    private UIElement CreateBookmarkCard(BookmarkRow row, Dictionary<string, HashSet<string>> readHistory)
    {
        var card = ToMangaCard(row);
        var cardKey = BuildBookmarkKey(row);

        var host = new Border
        {
            Width = 210,
            Margin = new Thickness(0, 0, 12, 12),
            Background = ThemeBrush("ThemeSurface101010Brush"),
            BorderBrush = ThemeBrush("ThemeBorder232323Brush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(0),
            ClipToBounds = true,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };

        var defaultCardBorder = ThemeBrush("ThemeBorder232323Brush");
        var hoverCardBorder = ThemeBrush("ThemeBorder3A3A3ABrush");
        var defaultCardBackground = ThemeBrush("ThemeSurface101010Brush");
        var hoverCardBackground = ThemeBrush("ThemeSurface141414Brush");
        host.MouseEnter += (_, _) =>
        {
            host.BorderBrush = hoverCardBorder;
            host.Background = hoverCardBackground;
        };
        host.MouseLeave += (_, _) =>
        {
            host.BorderBrush = defaultCardBorder;
            host.Background = defaultCardBackground;
        };

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
        };

        var coverContainer = new Grid { Height = 260 };
        var coverBorder = new Border
        {
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            ClipToBounds = true,
            Background = ThemeBrush("ThemeSurface141414Brush"),
        };
        coverBorder.Child = CreatePosterImage(card.ImageUrl, includeGradientOverlay: false);
        coverContainer.Children.Add(coverBorder);

        var sweepOverlay = CreateSweepOverlay();
        sweepOverlay.CornerRadius = coverBorder.CornerRadius;
        Panel.SetZIndex(sweepOverlay, 1);
        coverContainer.Children.Add(sweepOverlay);
        AttachOverlaySweep(host, sweepOverlay);

        var coverShade = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 54,
            IsHitTestVisible = false,
        };
        coverShade.SetResourceReference(Border.BackgroundProperty, "ThemeCoverScrimBottom180Brush");
        coverContainer.Children.Add(coverShade);

        var coverTopShade = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            Height = 44,
            IsHitTestVisible = false,
        };
        coverTopShade.SetResourceReference(Border.BackgroundProperty, "ThemeCoverScrimTop140Brush");
        coverContainer.Children.Add(coverTopShade);

        var selectCheck = new CheckBox
        {
            Style = (Style)FindResource("DarkCheckBoxStyle"),
            IsChecked = _selectedBookmarkKeys.Contains(cardKey),
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Tag = cardKey,
            FocusVisualStyle = null,
        };
        selectCheck.Checked += OnBookmarkCardSelectChanged;
        selectCheck.Unchecked += OnBookmarkCardSelectChanged;
        _bookmarkSelectionBoxes[cardKey] = selectCheck;

        var selectOverlay = new Border
        {
            BorderBrush = ThemeBrush("ThemeBorder3A3A3ABrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Visibility = _bookmarkSelectionOverlaysVisible ? Visibility.Visible : Visibility.Collapsed,
            Child = selectCheck,
        };
        selectOverlay.SetResourceReference(Border.BackgroundProperty, "ThemeBookmarkSelectOverlayBrush");
        Panel.SetZIndex(selectOverlay, 2);
        selectCheck.GotKeyboardFocus += (s, e) => selectOverlay.BorderBrush = ThemeBrush("ThemeInputActiveBorderBrush") ?? selectOverlay.BorderBrush;
        selectCheck.LostKeyboardFocus += (s, e) => selectOverlay.BorderBrush = ThemeBrush("ThemeBorder3A3A3ABrush") ?? selectOverlay.BorderBrush;
        coverContainer.Children.Add(selectOverlay);

        var hasCachedUnread = _bookmarkUnreadCounts.TryGetValue(cardKey, out var cachedUnread) && cachedUnread > 0;
        var unreadBorder = new Border
        {
            Style = (Style)FindResource("BookmarkUnreadCardBadgeStyle"),
            Margin = new Thickness(10, 10, 0, 0),
            Visibility = hasCachedUnread ? Visibility.Visible : Visibility.Collapsed,
        };
        var unreadText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        unreadBorder.Child = unreadText;
        ApplyBookmarkUnreadBadgeChrome(unreadBorder, unreadText, hasCachedUnread ? cachedUnread : 0);
        _bookmarkUnreadBadges[cardKey] = unreadBorder;
        _bookmarkUnreadTexts[cardKey] = unreadText;
        if (hasCachedUnread)
        {
            unreadText.Text = cachedUnread.ToString(CultureInfo.InvariantCulture);
        }
        Panel.SetZIndex(unreadBorder, 2);
        coverContainer.Children.Add(unreadBorder);

        AttachHoverScaleAnimation(host, 1.012);
        coverBorder.Cursor = Cursors.Hand;
        coverBorder.Focusable = true;
        KeyboardNavigation.SetIsTabStop(coverBorder, true);
        System.Windows.Automation.AutomationProperties.SetName(coverBorder, card.Title);
        coverBorder.KeyDown += async (_, args) =>
        {
            try
            {
                if (args.Key is not (Key.Enter or Key.Space) || !CanTouchMainWindowUi())
                {
                    return;
                }

                args.Handled = true;
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || ShouldShowBookmarkSelectionOverlays())
                {
                    ToggleBookmarkSelection(cardKey);
                    return;
                }

                await OpenSeriesFromBookmarkAsync(card);
            }
            catch (Exception ex)
            {
                AppLogger.Error("ui.bookmarks", "Unhandled exception opening bookmark series from keyboard.", ex);
            }
        };
        coverBorder.GotKeyboardFocus += (_, _) =>
        {
            coverBorder.BorderBrush = ThemeBrush("ThemeInputFocusBorderBrush");
            coverBorder.BorderThickness = new Thickness(2);
        };
        coverBorder.LostKeyboardFocus += (_, _) =>
        {
            coverBorder.BorderBrush = null;
            coverBorder.BorderThickness = new Thickness(0);
        };
        coverBorder.MouseLeftButtonDown += (_, args) =>
        {
            if (!CanTouchMainWindowUi())
            {
                return;
            }

            var controlHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            var selectionModeActive = ShouldShowBookmarkSelectionOverlays();
            if (controlHeld || selectionModeActive)
            {
                _bookmarkDragStartPoint = args.GetPosition(coverBorder);
                _bookmarkDragSourceKey = cardKey;
                _bookmarkDragStarted = false;
                coverBorder.CaptureMouse();
                args.Handled = true;
            }
        };
        coverBorder.MouseMove += (_, args) => OnBookmarkCardMouseMove(coverBorder, cardKey, args);
        coverBorder.MouseLeftButtonUp += (_, args) =>
        {
            if (_bookmarkDragStartPoint.HasValue && string.Equals(_bookmarkDragSourceKey, cardKey, StringComparison.OrdinalIgnoreCase))
            {
                var shouldToggleSelection = !_bookmarkDragStarted &&
                    (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || ShouldShowBookmarkSelectionOverlays());
                if (shouldToggleSelection)
                {
                    ToggleBookmarkSelection(cardKey);
                }

                args.Handled = true;
            }

            ClearBookmarkDragState(coverBorder);
        };

        host.MouseLeftButtonUp += async (_, args) =>
        {
            if (args.Handled
                || !CanTouchMainWindowUi()
                || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                || ShouldShowBookmarkSelectionOverlays())
            {
                return;
            }

            try
            {
                await OpenSeriesFromBookmarkAsync(card);
            }
            catch (Exception ex)
            {
                AppLogger.Error("ui.bookmarks", "Unhandled exception opening bookmark series from card.", ex);
            }
        };

        stack.Children.Add(coverContainer);

        var metaPanel = new StackPanel
        {
            Margin = new Thickness(10, 8, 10, 8),
        };

        metaPanel.Children.Add(new TextBlock
        {
            Text = card.Title,
            Foreground = ThemeBrush("ThemeTextF2F2F2Brush"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 2),
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 40,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        metaPanel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(row.Site) ? "Unknown source" : SiteNameHelper.FormatDisplayName(row.Site),
            Foreground = ThemeBrush("ThemeTextA9A9A9Brush"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 6),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        TryGetReadSetForBookmark(readHistory, row, out var readSet);
        var continueLabel = GetBookmarkContinueLabel(readSet, row.Site, row.Id);
        var continueChipText = string.Equals(continueLabel, "Start", StringComparison.OrdinalIgnoreCase)
            ? "Start"
            : string.Equals(continueLabel, "Continue", StringComparison.OrdinalIgnoreCase)
                ? "Continue"
                : $"Continue · {continueLabel}";
        var latestStr = _latestChapterByCardKey.TryGetValue(cardKey, out var latestVal) ? latestVal : "...";

        var tagsPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var progressTag = DashboardCardFactory.CreateBookmarkContinueChip(
            continueChipText,
            ThemeBrush("ThemeSurface222222Brush"),
            ThemeBrush("ThemeBorder3A3A3ABrush"),
            ThemeBrush("ThemeTextF2F2F2Brush"));
        progressTag.MouseLeftButtonUp += async (s, e) =>
        {
            e.Handled = true;
            await OpenBookmarkChapterAsync(card, openLatest: false);
        };
        progressTag.MouseEnter += (s, e) => progressTag.Background = ThemeBrush("ThemeSurface202020Brush") ?? progressTag.Background;
        progressTag.MouseLeave += (s, e) => progressTag.Background = ThemeBrush("ThemeSurface222222Brush") ?? progressTag.Background;
        tagsPanel.Children.Add(progressTag);

        var latestTagTextBlock = new TextBlock
        {
            Text = $"Latest: {latestStr}",
            Foreground = ThemeBrush("ThemeTextF2F2F2Brush"),
            FontSize = 10,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var latestTag = new Border
        {
            Background = ThemeBrush("ThemeSurface222222Brush"),
            BorderBrush = ThemeBrush("ThemeBorder3A3A3ABrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 0, 4),
            MaxWidth = 190,
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            Child = latestTagTextBlock
        };
        _bookmarkLatestChapterExtraTextBlocks.Remove(cardKey);
        _bookmarkLatestChapterTextBlocks[cardKey] = latestTagTextBlock;

        latestTag.MouseLeftButtonUp += async (s, e) =>
        {
            e.Handled = true;
            await OpenBookmarkChapterAsync(card, openLatest: true);
        };
        latestTag.MouseEnter += (s, e) => latestTag.Background = ThemeBrush("ThemeSurface202020Brush") ?? latestTag.Background;
        latestTag.MouseLeave += (s, e) => latestTag.Background = ThemeBrush("ThemeSurface222222Brush") ?? latestTag.Background;
        tagsPanel.Children.Add(latestTag);

        metaPanel.Children.Add(tagsPanel);
        stack.Children.Add(metaPanel);

        var contextMenu = BuildBookmarkCardContextMenu(row, card, cardKey);
        host.ContextMenu = contextMenu;
        stack.ContextMenu = contextMenu;
        coverBorder.ContextMenu = contextMenu;

        host.Child = stack;
        return host;
    }

    private ContextMenu BuildBookmarkCardContextMenu(BookmarkRow row, MangaCard card, string cardKey)
    {
        var menuStyle = TryFindResource("BookmarkContextMenuStyle") as Style;
        var itemStyle = TryFindResource("BookmarkContextMenuItemStyle") as Style;
        var separatorStyle = TryFindResource("BookmarkContextMenuSeparatorStyle") as Style;

        var menu = new ContextMenu
        {
            Style = menuStyle,
        };

        var openSeriesItem = new MenuItem { Header = "Open series", Style = itemStyle };
        openSeriesItem.Click += async (_, _) => await OpenSeriesFromBookmarkAsync(card);
        menu.Items.Add(openSeriesItem);

        var markAllReadItem = new MenuItem { Header = "Mark all chapters as read", Style = itemStyle };
        markAllReadItem.Click += async (_, _) => await MarkBookmarkChaptersAsReadAsync(row, card);
        menu.Items.Add(markAllReadItem);

        menu.Items.Add(new Separator { Style = separatorStyle });

        var toggleSelectionItem = new MenuItem { Style = itemStyle };
        toggleSelectionItem.Click += (_, _) =>
        {
            _bookmarkSelectionStickyMode = true;
            ToggleBookmarkSelection(cardKey);
            UpdateBookmarkSelectionOverlayState();
        };
        menu.Items.Add(toggleSelectionItem);

        var moveToSectionItem = new MenuItem
        {
            Header = "Move to section",
            Style = itemStyle,
            ItemContainerStyle = itemStyle,
        };
        menu.Items.Add(moveToSectionItem);

        var copyTitleItem = new MenuItem { Header = "Copy Title", Style = itemStyle };
        copyTitleItem.Click += (_, _) => { try { Clipboard.SetText(row.Title ?? ""); } catch { } };
        menu.Items.Add(copyTitleItem);

        menu.Items.Add(new Separator { Style = separatorStyle });

        var deleteItem = new MenuItem { Header = "Remove Bookmark", Style = itemStyle };
        deleteItem.Click += async (_, _) =>
        {
            var safeTitle = SanitizeBookmarkTitleForDialog(row.Title);
            var result = Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Remove", $"Remove \"{safeTitle}\" from bookmarks?", "Yes", "No");
            if (result != "Yes") return;
            await DeleteBookmarksByKeysAsync([cardKey]);
        };
        menu.Items.Add(deleteItem);

        menu.Opened += (_, _) =>
        {
            toggleSelectionItem.Header = _selectedBookmarkKeys.Contains(cardKey)
                ? "Remove from selection"
                : "Add to selection";

            moveToSectionItem.Items.Clear();
            var currentSection = GetBookmarkSection(row);
            var sections = GetBookmarkSections().ToList();
            foreach (var section in sections)
            {
                var sectionTarget = section;
                var sectionMenuItem = new MenuItem
                {
                    Header = sectionTarget,
                    IsEnabled = !string.Equals(currentSection, sectionTarget, StringComparison.OrdinalIgnoreCase),
                    Style = itemStyle,
                };
                sectionMenuItem.Click += async (_, _) => await MoveBookmarksToSectionAsync([cardKey], sectionTarget);
                moveToSectionItem.Items.Add(sectionMenuItem);
            }

            if (moveToSectionItem.Items.Count == 0)
            {
                moveToSectionItem.Items.Add(new MenuItem
                {
                    Header = "No sections available",
                    IsEnabled = false,
                    Style = itemStyle,
                });
            }
        };

        return menu;
    }

    private async Task MarkBookmarkChaptersAsReadAsync(BookmarkRow row, MangaCard card)
    {
        var bookmarkId = row.Id?.Trim() ?? string.Empty;
        var bookmarkKey = BuildBookmarkKey(row);
        if (!CanTouchMainWindowUi() || string.IsNullOrWhiteSpace(bookmarkId))
        {
            return;
        }

        var site = NormalizeSiteTag(string.IsNullOrWhiteSpace(card.Source) ? row.Site ?? _currentSite : card.Source);
        if (string.IsNullOrWhiteSpace(site))
        {
            StatusTextBlock.Text = "Cannot mark this bookmark as read because its source is missing.";
            return;
        }

        try
        {
            StatusTextBlock.Text = $"Loading chapters for {card.Title}…";
            IReadOnlyList<ChapterItem> chapters;
            if (_activeSeriesDetails is not null
                && string.Equals(_activeSeriesDetails.Id, bookmarkId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_activeSeriesSite, site, StringComparison.OrdinalIgnoreCase)
                && _activeSeriesChapters.Count > 0)
            {
                chapters = _activeSeriesChapters;
            }
            else
            {
                chapters = await TrackSourceOperationAsync(
                    site,
                    token => _scraperService.GetChaptersAsync(site, bookmarkId, token));
            }

            if (!CanTouchMainWindowUi())
            {
                return;
            }

            if (chapters.Count == 0)
            {
                StatusTextBlock.Text = $"No chapters found for {card.Title}.";
                return;
            }

            var ids = chapters
                .Select(chapter => chapter.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (ids.Count == 0)
            {
                StatusTextBlock.Text = $"No valid chapter IDs were found for {card.Title}. Nothing was changed.";
                return;
            }

            var added = MergeReadHistoryChapterIds(site, bookmarkId, ids);
            var persistedHistory = GetBookmarkReadHistorySnapshot(forceReload: true);
            TryGetReadHistorySet(persistedHistory, site, bookmarkId, out var persistedReadSet);
            if (persistedReadSet is null || ids.Any(id => !persistedReadSet.Contains(id)))
            {
                StatusTextBlock.Text = $"Could not save the read state for {card.Title}. Please try again.";
                return;
            }


            _bookmarkChapterCounts[bookmarkKey] = ids.Count;
            _bookmarkUnreadCounts[bookmarkKey] = 0;
            row.ChapterCount = ids.Count;
            row.UnreadCount = 0;
            PersistBookmarkMetadataFromCaches(forceSave: true);
            UpdateBookmarkUnreadBadgeVisual(bookmarkKey, 0);
            UpdateBookmarkNavBadge();

            var cloudOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
            if (cloudOwner is not null)
            {
                var historyRows = chapters
                    .Select(chapter => (ChapterId: chapter.Id?.Trim() ?? string.Empty, ChapterName: chapter.Name?.Trim() ?? chapter.Id?.Trim() ?? string.Empty))
                    .Where(item => !string.IsNullOrWhiteSpace(item.ChapterId))
                    .ToArray();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await OfflineSyncQueue.Instance.EnqueueReadHistoryBatchAsync(
                            site, bookmarkId, historyRows, cloudOwner.Value, readPercent: 100).ConfigureAwait(false);
                        OfflineSyncQueue.Instance.RequestSyncIfReady();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("bookmarks.cloud", $"Failed to sync read history to cloud: {ex.Message}");
                    }
                });
            }

            StatusTextBlock.Text = added == 0
                ? $"All chapters for {card.Title} are already marked as read."
                : $"Marked {added} chapters as read for {card.Title}.";
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Mark as read cancelled.";
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Failed to mark bookmark chapters as read.", ex);
            if (CanTouchMainWindowUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("bookmark chapters");
            }
        }
    }

    private async Task OpenSeriesFromBookmarkAsync(MangaCard card)
    {
        try
        {
            await OpenSeriesAsync(card);
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.bookmarks", "Failed to open bookmark.", ex);
            StatusTextBlock.Text = $"Failed to open bookmark: {UiCopy.SanitizeDetail(ex.Message)}";
        }
    }
}
