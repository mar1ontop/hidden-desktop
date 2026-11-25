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
using System.Threading;
using WinForms = System.Windows.Forms;
using Nf10.Core.Bridge;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class MainWindow
{


    private const double InsightsRailCardPitch = DashboardCardFactory.HeroCardWidth + 10.0;
    private const int InsightsRailLeadingBufferCards = 2;
    private const int InsightsRailTrailingBufferCards = 4;

    private readonly List<InsightsRailPosterState> _insightsRailPosterStates = [];
    private int _insightsRailPosterGeneration;
    private bool _insightsRailPosterMaterializationQueued;

    private void OnInsightsClick(object sender, RoutedEventArgs e)
    {
        if (!UserPreferencesService.Instance.EnableReadingInsights)
        {
            var animeOff = UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
            Nf10.Desktop.Controls.DarkMessageBox.Show(
                this,
                animeOff ? "Watching Insights" : "Reading Insights",
                animeOff
                    ? "Watching insights tracking is currently disabled. You can enable it in Settings."
                    : "Reading insights tracking is currently disabled. You can enable it in Settings.",
                "OK");
            return;
        }

        PrepareViewTransitionDirection(DashboardSectionMode.Insights);
        _dashboardSection = DashboardSectionMode.Insights;
        UpdateTopNavActivePill();
        SetDashboardBookmarkMode(false);
        CancelActiveSearch();
        SetSearchModeLayout(active: false);
        ShowInsightsMode();
    }


    private void ShowInsightsMode(bool animate = true)
    {
        if (InsightsGrid is null)
        {
            return;
        }

        if (InsightsExtraStatsGrid is not null)
        {
            InsightsExtraStatsGrid.Visibility = Visibility.Collapsed;
        }
        if (ToggleExtraStatsButton is not null)
        {
            ToggleExtraStatsButton.Content = "Show Advanced Stats";
        }

        SetDashboardBookmarkMode(false);
        CancelActiveSearch();
        SetSearchModeLayout(active: false, animate: animate);
        PopulateInsightsView();

        InsightsGrid.ClearValue(FrameworkElement.StyleProperty);

        var transitionVersion = BeginViewTransition();
        HideSeriesLoadingOverlay();
        StopSeriesBackdrop();

        if (SeriesScrollViewer.Visibility == Visibility.Visible)
        {
            SeriesScrollViewer.Visibility = Visibility.Collapsed;
        }

        if (ShouldAnimateViewTransition(animate))
        {
            FadeInElement(InsightsGrid, UiMotionNormalMs);
            AnimateViewDirectionalEnter(InsightsGrid, EnsureElementTranslateTransform(InsightsGrid), _viewTransitionDirection);
            FadeOutElement(DashboardGrid, transitionVersion);
            FadeOutElement(HeroRailContainer, transitionVersion, durationMs: UiMotionFastMs);
            FadeOutElement(SeriesGrid, transitionVersion);
        }
        else
        {
            ShowElementInstant(InsightsGrid);
            HideElementInstant(DashboardGrid);
            HideHeroRailInstant();
            HideElementInstant(SeriesGrid);
        }

        ProfileGrid.Visibility = Visibility.Collapsed;


        StopHeroAutoScroll();
        QueueInsightsRailPosterMaterialization(DispatcherPriority.ContextIdle);
        ClearActiveSeriesViewState();
    }


    private void ShowDashboardMode(bool animate = true)
    {
        var transitionVersion = BeginViewTransition();
        animate = ShouldAnimateViewTransition(animate);

        HideSeriesLoadingOverlay();
        PauseInsightsRailPosterWork();


        SeriesScrollViewer.Visibility = Visibility.Collapsed;
        if (!animate)
        {
            HideElementInstant(SeriesGrid);
            HideElementInstant(InsightsGrid);
        }

        DashboardGrid.Visibility = Visibility.Visible;
        if (_dashboardSection == DashboardSectionMode.Home)
        {
            DiscordRichPresenceService.Instance.PublishIdlePresence();
            if (!_isSearchModeActive)
            {
                HideSearchSourceStatusUi();
            }
        }

        if (animate)
        {
            FadeInElement(DashboardGrid);
            AnimateViewDirectionalEnter(DashboardGrid, DashboardGridTranslate, _viewTransitionDirection);
        }
        else
        {
            ShowElementInstant(DashboardGrid);
            ResetTranslateY(DashboardGridTranslate);
        }


        var showHeroRail = ShouldShowHomeDashboardChrome() && HeroRailPanel.Children.Count > 0;
        if (showHeroRail)
        {
            if (animate)
            {
                FadeInElement(HeroRailContainer);
            }
            else
            {
                ShowHeroRailInstant();
            }

            StartHeroAutoScroll();
        }
        else
        {
            StopHeroAutoScroll();
            if (animate)
            {
                FadeOutElement(HeroRailContainer, transitionVersion, durationMs: UiMotionFastMs);
            }
            else
            {
                HideHeroRailInstant();
            }
        }


        if (animate)
        {
            FadeOutElement(SeriesGrid, transitionVersion);
            FadeOutElement(InsightsGrid, transitionVersion);
        }
        else
        {
            HideElementInstant(SeriesGrid);
            HideElementInstant(InsightsGrid);
        }

        ClearActiveSeriesViewState();

        StopSeriesBackdrop();

        ProfileGrid.Visibility = Visibility.Collapsed;


        SyncDashboardChromeForCurrentSection();
        ScheduleLatestScrollUiRefresh();
    }

    private void ShowSeriesMode(bool animate = true)
    {
        CancelPendingDashboardDeferredRenders();
        var transitionVersion = BeginViewTransition();
        animate = ShouldAnimateViewTransition(animate);
        PauseInsightsRailPosterWork();
        if (animate)
        {
            MarkSeriesDrillInTransition();
        }

        if (_activeSeriesDetails is not null)
        {
            var site = string.IsNullOrWhiteSpace(_activeSeriesSite)
                ? _activeSeriesDetails.Source
                : _activeSeriesSite;

            var isAnimeSeries = SiteNameHelper.IsAnimeSite(site)
                || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;

            DiscordRichPresenceService.Instance.PublishSeriesPresence(
                _activeSeriesDetails.Title,
                site,
                _activeSeriesChapters.Count,
                _activeSeriesDetails.ImageUrl,
                isAnime: isAnimeSeries);
        }

        SeriesScrollViewer.Visibility = Visibility.Visible;
        PlayCommentsSectionSlideIn(animate);
        if (animate)
        {
            FadeInElement(SeriesGrid, UiMotionNormalMs);
            AnimateViewDirectionalEnter(SeriesGrid, EnsureElementTranslateTransform(SeriesGrid), _viewTransitionDirection);
            FadeOutElement(DashboardGrid, transitionVersion);
            FadeOutElement(HeroRailContainer, transitionVersion, durationMs: UiMotionFastMs);
            FadeOutElement(InsightsGrid, transitionVersion);
        }
        else
        {
            ShowElementInstant(SeriesGrid);
            HideElementInstant(DashboardGrid);
            HideHeroRailInstant();
            HideElementInstant(InsightsGrid);
        }

        ProfileGrid.Visibility = Visibility.Collapsed;
        StopHeroAutoScroll();
        ScheduleLatestScrollUiRefresh();
    }


    private void ClearActiveSeriesViewState()
    {


        try
        {
            if (SeriesScrollViewer is not null)
            {
                SeriesScrollViewer.Visibility = Visibility.Collapsed;
            }

            if (SeriesGrid is not null && SeriesGrid.Visibility == Visibility.Visible)
            {
                SeriesGrid.BeginAnimation(UIElement.OpacityProperty, null);
                SeriesGrid.Visibility = Visibility.Collapsed;
                SeriesGrid.Opacity = 0;
            }
        }
        catch
        {

        }

        try
        {
            _bulkDownloadCts?.Cancel();
        }
        catch
        {

        }
        finally
        {
            _bulkDownloadCts?.Dispose();
            _bulkDownloadCts = null;
        }

        _chapterDownloadCts?.Cancel();
        _chapterDownloadCts?.Dispose();
        _chapterDownloadCts = null;

        _activeSeriesDetails = null;
        _activeSeriesSite = SiteNameHelper.GetDefaultSite();
        _activeSeriesChapters = [];
        ClearSeriesChapterListUi();
        ResetCommentsSectionTransform();
    }

    private void PlayCommentsSectionSlideIn(bool animate)
    {
        if (CommentsSection is null)
        {
            return;
        }

        if (!animate || TryFindResource("CommentsSectionSlideIn") is not Storyboard slideIn)
        {
            CommentsSection.Opacity = 1;
            if (CommentsSection.RenderTransform is TranslateTransform translate)
            {
                translate.Y = 0;
            }

            return;
        }

        slideIn.Begin(this);
    }

    private void ResetCommentsSectionTransform()
    {
        if (CommentsSection is null)
        {
            return;
        }

        CommentsSection.Opacity = 0;
        if (CommentsSection.RenderTransform is TranslateTransform translate)
        {
            translate.Y = 20;
        }
    }

    private void PopulateInsightsView()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(PopulateInsightsView, DispatcherPriority.Normal);
            return;
        }

        if (!IsLoaded || InsightsGrid is null)
        {
            return;
        }

        var mediaMode = UserPreferencesService.Instance.AppMediaMode;
        var animeMode = mediaMode == Nf10.Core.Models.AppMediaMode.Anime;
        var lightNovelMode = mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel;
        var unit = animeMode ? "episodes" : "chapters";

        try
        {
            if (InsightsTitleText is not null)
                InsightsTitleText.Text = animeMode ? "Watching Insights" : lightNovelMode ? "Light Novel Insights" : "Reading Insights";
            if (InsightsAverageChapterLabelText is not null)
                InsightsAverageChapterLabelText.Text = animeMode ? "Avg Episode" : "Avg Chapter";
            if (InsightsTotalChaptersLabelText is not null)
                InsightsTotalChaptersLabelText.Text = animeMode ? "Total Episodes" : "Total Chapters";
            if (InsightsLifetimeLabelText is not null)
                InsightsLifetimeLabelText.Text = animeMode ? "Lifetime Watched" : "Lifetime Read";
            if (InsightsDaysTitleText is not null)
                InsightsDaysTitleText.Text = animeMode ? "Days You Watch The Most" : "Days You Read The Most";
            if (InsightsPeakHoursTitleText is not null)
                InsightsPeakHoursTitleText.Text = animeMode ? "Peak Watching Hours" : "Peak Reading Hours";
            if (InsightsSeriesTitleText is not null)
                InsightsSeriesTitleText.Text = animeMode ? "Your Watched Series" : lightNovelMode ? "Your Light Novels" : "Your Read Series";
        }
        catch { }

        var insightBookmarkRows = _bookmarkRows.Count > 0
            ? _bookmarkRows
            : GetBookmarkRowsForDashboard(forceReload: false);

        ReadingAnalyticsService.ReadingInsightsSummary summary;
        try
        {
            summary = ReadingAnalyticsService.Instance.BuildSummary(
                (site, mangaId) => LookupMangaMetadata(site, mangaId, insightBookmarkRows),
                mediaMode: UserPreferencesService.Instance.AppMediaMode);
        }
        catch (Exception ex)
        {
            AppLogger.Error("insights.ui", "Failed to build reading insights summary.", ex);

            if (InsightsSampleCountText is not null)
            {
                InsightsSampleCountText.Text = "(unavailable)";
            }

            if (InsightsAccuracyText is not null)
            {
                InsightsAccuracyText.Text = UiCopy.CouldNotLoad("reading insights", ex.Message);
                InsightsAccuracyText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeStatusErrorBrush");
            }

            if (InsightsWeeklyHoursText is not null)
            {
                InsightsWeeklyHoursText.Text = "-";
            }

            if (InsightsMonthlyHoursText is not null)
            {
                InsightsMonthlyHoursText.Text = "-";
            }

            if (InsightsAverageChapterText is not null)
            {
                InsightsAverageChapterText.Text = "-";
            }

            if (InsightsPeakTimeText is not null)
            {
                InsightsPeakTimeText.Text = "-";
            }

            if (InsightsTotalChaptersText is not null)
            {
                InsightsTotalChaptersText.Text = "-";
            }

            if (InsightsLifetimeHoursText is not null)
            {
                InsightsLifetimeHoursText.Text = "-";
            }

            if (InsightsPreferredSourceText is not null)
            {
                InsightsPreferredSourceText.Text = "-";
                InsightsPreferredSourceText.ToolTip = null;
            }

            if (InsightsLongestSessionText is not null)
            {
                InsightsLongestSessionText.Text = "-";
                InsightsLongestSessionText.ToolTip = null;
            }

            RenderInsightsBars(
                InsightsDayOfWeekBarsPanel,
                null,
                "ThemeBorder232323Brush",
                "ThemeTextE8E8E8Brush");
            RenderInsightsBars(
                InsightsPeakHourBarsPanel,
                null,
                "ThemeBorder232323Brush",
                "ThemeTextA9A9A9Brush");

            if (InsightsTopMangaPanel is not null)
            {
                ResetInsightsRailPosterStates();
                InsightsTopMangaPanel.Children.Clear();
                InsightsTopMangaPanel.Children.Add(new TextBlock
                {
                    Text = UiCopy.CouldNotLoad("top series", ex.Message),
                    Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
                    FontSize = 12,
                    Margin = new Thickness(0, 10, 0, 0),
                    FontStyle = FontStyles.Italic,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            return;
        }

        if (InsightsSampleCountText is not null)
        {
            InsightsSampleCountText.Text = $"({summary.ChapterCount} {unit} | {summary.SessionCount} sessions)";
        }

        if (InsightsWeeklyHoursText is not null)
        {
            InsightsWeeklyHoursText.Text = $"{summary.WeeklyTotalHours:0.0} h";
        }

        if (InsightsMonthlyHoursText is not null)
        {
            InsightsMonthlyHoursText.Text = $"{summary.MonthlyTotalHours:0.0} h";
        }

        if (InsightsAverageChapterText is not null)
        {
            InsightsAverageChapterText.Text = $"{summary.AverageChapterMinutes:0.0} min";
        }

        if (InsightsPeakTimeText is not null)
        {
            var peakTime = $"{summary.PeakDayLabel} | {summary.PeakHourLabel} | {summary.ActiveDaysLast30} active days";
            InsightsPeakTimeText.Text = peakTime;
            InsightsPeakTimeText.ToolTip = peakTime;
        }

        if (InsightsTotalChaptersText is not null)
        {
            InsightsTotalChaptersText.Text = $"{summary.TotalChapters}";
        }

        if (InsightsLifetimeHoursText is not null)
        {
            InsightsLifetimeHoursText.Text = $"{summary.LifetimeHours:0.0} h";
        }

        PopulateInsightsTimeEquivalents(summary.LifetimeHours, mediaMode);

        if (InsightsPreferredSourceText is not null)
        {
            InsightsPreferredSourceText.Text = summary.PreferredSource;
            InsightsPreferredSourceText.ToolTip = summary.PreferredSource;
        }

        if (InsightsLongestSessionText is not null)
        {
            InsightsLongestSessionText.Text = summary.LongestSessionLabel;
            InsightsLongestSessionText.ToolTip = summary.LongestSessionLabel;
        }

        if (InsightsAccuracyBorder is not null || InsightsAccuracyText is not null)
        {
            if (!summary.HasAccurateSample)
            {
                var remaining = Math.Max(0, 30 - summary.ChapterCount);
                if (InsightsAccuracyText is not null)
                {
                    InsightsAccuracyText.Text = animeMode
                        ? $"Watch {remaining} more {unit} for stronger accuracy. Current streak: {summary.CurrentStreakDays} day(s)."
                        : lightNovelMode
                            ? $"Read {remaining} more light novel {unit} for stronger accuracy. Current streak: {summary.CurrentStreakDays} day(s)."
                            : $"Read {remaining} more {unit} for stronger accuracy. Current streak: {summary.CurrentStreakDays} day(s).";
                    InsightsAccuracyText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
                }

                if (InsightsAccuracyBorder is not null)
                {
                    InsightsAccuracyBorder.Visibility = Visibility.Visible;
                }
            }
            else
            {
                if (InsightsAccuracyBorder is not null)
                {
                    InsightsAccuracyBorder.Visibility = Visibility.Collapsed;
                }
            }
        }

        RenderInsightsBars(InsightsDayOfWeekBarsPanel, summary.DayOfWeekBars, "ThemeBorder232323Brush", "ThemeTextE8E8E8Brush");
        RenderInsightsBars(InsightsPeakHourBarsPanel, summary.PeakHourBars, "ThemeBorder232323Brush", "ThemeTextA9A9A9Brush");

        if (InsightsTopMangaPanel is not null)
        {
            ResetInsightsRailPosterStates();
            InsightsTopMangaPanel.Children.Clear();
            var readSeries = summary.TopManga ?? [];

            var hiddenKeys = ReadingAnalyticsService.Instance.GetHiddenSeriesKeys();
            if (ResetHiddenSeriesButton is not null)
            {
                ResetHiddenSeriesButton.Visibility = hiddenKeys.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (InsightsReadSeriesSubtitleText is not null)
            {
                if (readSeries.Count == 0)
                {
                    InsightsReadSeriesSubtitleText.Text = animeMode
                        ? "Anime series you have watched · time spent on each"
                        : lightNovelMode
                            ? "Light novels you have read · time spent on each"
                            : "All series you have read · time spent on each";
                }
                else
                {
                    var totalHours = readSeries.Sum(m => m.TotalHours);
                    InsightsReadSeriesSubtitleText.Text =
                        $"{readSeries.Count} series · {FormatInsightsDuration(totalHours)} total · scroll horizontally";
                }
            }

            if (readSeries.Count == 0)
            {
                InsightsTopMangaPanel.Children.Add(new TextBlock
                {
                    Text = animeMode
                        ? "No anime watching data yet. Open episodes to fill this rail."
                        : lightNovelMode
                            ? "No light novel data yet. Open chapters to fill this rail."
                            : "No reading data yet. Open chapters to fill this rail with every series you have read.",
                    Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
                    FontSize = 12,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontStyle = FontStyles.Italic,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 420,
                });
            }
            else
            {
                foreach (var entry in readSeries)
                {
                    if (entry is null)
                    {
                        continue;
                    }

                    InsightsTopMangaPanel.Children.Add(CreateInsightsSeriesHeroCard(entry));
                }


                QueueInsightsRailPosterMaterialization(DispatcherPriority.ContextIdle);
            }
        }
    }

    private static string FormatInsightsDuration(double totalHours)
    {
        var hours = (int)Math.Floor(Math.Max(0, totalHours));
        var minutes = (int)Math.Round((Math.Max(0, totalHours) - hours) * 60);
        if (minutes >= 60)
        {
            hours++;
            minutes = 0;
        }

        if (hours <= 0 && minutes <= 0)
        {
            return "0m";
        }

        return hours > 0 ? $"{hours}h {minutes}m" : $"{minutes}m";
    }

    private (string Title, string CoverUrl) LookupMangaMetadata(
        string site,
        string mangaId,
        IReadOnlyList<BookmarkRow>? bookmarkRows = null)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            return (string.Empty, string.Empty);
        }

        var key = $"{site.ToLowerInvariant()}|{mangaId}";


        bookmarkRows ??= _bookmarkRows.Count > 0
            ? _bookmarkRows
            : GetBookmarkRowsForDashboard(forceReload: false);
        var bookmark = bookmarkRows.FirstOrDefault(b =>
            b is not null &&
            string.Equals(b.Site, site, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.Id, mangaId, StringComparison.OrdinalIgnoreCase));
        if (bookmark is not null && !string.IsNullOrEmpty(bookmark.Title))
        {
            return (bookmark.Title, bookmark.Image ?? string.Empty);
        }


        if (TryGetHistoryMetadataCache(key, out var cachedMetadata))
        {
            return (cachedMetadata.Title ?? string.Empty, cachedMetadata.Image ?? string.Empty);
        }


        var offlineSummary = OfflineChapterService.Instance.GetSeriesSummary(site, mangaId);
        if (offlineSummary is not null && !string.IsNullOrEmpty(offlineSummary.Title))
        {
            var cover = offlineSummary.CoverUrl ?? string.Empty;
            if (!string.IsNullOrEmpty(offlineSummary.LocalCoverPath))
            {
                try
                {
                    var dataDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(ProjectPaths.ResolveRepoRoot(), "data"));
                    var absPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(dataDir, offlineSummary.LocalCoverPath));
                    if (absPath.StartsWith(dataDir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        && System.IO.File.Exists(absPath))
                    {
                        cover = new Uri(absPath).AbsoluteUri;
                    }
                }
                catch { }
            }
            return (offlineSummary.Title ?? string.Empty, cover);
        }

        return (string.Empty, string.Empty);
    }


    private UIElement CreateInsightsSeriesHeroCard(ReadingAnalyticsService.TopMangaEntry entry)
    {
        if (entry is null)
        {
            return new TextBlock
            {
                Text = "Unavailable series entry.",
                Foreground = ThemeBrush("ThemeText7A7A7ABrush"),
                FontSize = 12,
            };
        }

        var canOpenSeries = !string.IsNullOrWhiteSpace(entry.Site) && !string.IsNullOrWhiteSpace(entry.MangaId);
        var cardWidth = DashboardCardFactory.HeroCardWidth;
        var cardHeight = DashboardCardFactory.HeroCardHeight;

        var root = new Border
        {
            Width = cardWidth,
            Height = cardHeight,
            Margin = new Thickness(0, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrush("ThemeBorder292929Brush"),
            Background = ThemeBrush("ThemeSurface141414Brush"),
            ClipToBounds = true,
            Cursor = canOpenSeries ? Cursors.Hand : Cursors.Arrow,
            SnapsToDevicePixels = true,
        };

        var layer = new Grid();
        layer.Children.Add(CreateDeferredInsightsRailPoster(entry.CoverUrl));

        var sweepOverlay = CreateSweepOverlay();
        layer.Children.Add(sweepOverlay);
        AttachOverlaySweep(root, sweepOverlay);

        var scrim = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 72,
            IsHitTestVisible = false,
        };
        scrim.SetResourceReference(Border.BackgroundProperty, "ThemeCoverScrimBottom210Brush");
        layer.Children.Add(scrim);

        var caption = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 8, 8),
            IsHitTestVisible = false,
        };
        caption.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry.Title) ? "Untitled" : entry.Title,
            Foreground = ThemeBrush("ThemeTextF2F2F2Brush"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        caption.Children.Add(new TextBlock
        {
            Text = $"{FormatInsightsDuration(entry.TotalHours)} · {entry.ChaptersRead} ch",
            Foreground = ThemeBrush("ThemeTextCFCFCFBrush"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        layer.Children.Add(caption);

        root.Child = layer;
        AttachHoverScaleAnimation(root, 1.012);

        var mangaCard = new MangaCard
        {
            Id = entry.MangaId ?? string.Empty,
            Title = entry.Title ?? string.Empty,
            ImageUrl = entry.CoverUrl ?? string.Empty,
            Source = entry.Site ?? string.Empty,
        };

        if (canOpenSeries)
        {
            var host = new Button
            {
                Content = root,
                Template = DashboardCardFactory.SharedFlatCardButtonTemplate,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Cursor = Cursors.Hand,
                Tag = mangaCard,
            };
            AutomationProperties.SetName(host, $"Open {(string.IsNullOrWhiteSpace(entry.Title) ? "series" : entry.Title)}");
            AutomationProperties.SetHelpText(host, "Open series details");
            host.Click += async (_, _) =>
            {
                try
                {
                    await OpenSeriesAsync(mangaCard);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("insights.read-series", "Failed to open series from insights hero rail.", ex);
                }
            };
            CardFocusRing.Attach(host);

            var menuStyle = TryFindResource("BookmarkContextMenuStyle") as Style;
            var itemStyle = TryFindResource("BookmarkContextMenuItemStyle") as Style;
            var contextMenu = new ContextMenu
            {
                Style = menuStyle,
            };
            var hideMenuItem = new MenuItem
            {
                Header = "Hide from Insights",
                ToolTip = "Removes this series from insights charts and the series rail.",
                Style = itemStyle,
            };
            hideMenuItem.Click += (_, menuArgs) =>
            {
                menuArgs.Handled = true;
                try
                {
                    var animeHide = UserPreferencesService.Instance.AppMediaMode
                        == Nf10.Core.Models.AppMediaMode.Anime;
                    var confirm = Nf10.Desktop.Controls.DarkMessageBox.Show(
                        this,
                        "Hide Series",
                        animeHide
                            ? $"Hide \"{entry.Title}\" from insights? Its watching time will be excluded from charts and this rail."
                            : $"Hide \"{entry.Title}\" from insights? Its reading time will be excluded from charts and this rail.",
                        "Hide",
                        "Cancel");
                    if (confirm == "Hide"
                        && !string.IsNullOrWhiteSpace(entry.Site)
                        && !string.IsNullOrWhiteSpace(entry.MangaId))
                    {
                        ReadingAnalyticsService.Instance.HideSeriesFromInsights(entry.Site, entry.MangaId);
                        PopulateInsightsView();
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("insights.read-series", "Failed to hide series from insights.", ex);
                }
            };
            contextMenu.Items.Add(hideMenuItem);
            host.ContextMenu = contextMenu;
            SetInsightsHeroTooltip(host, entry);
            return host;
        }

        SetInsightsHeroTooltip(root, entry);
        return root;
    }

    private static void SetInsightsHeroTooltip(UIElement target, ReadingAnalyticsService.TopMangaEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Title))
        {
            return;
        }

        ToolTipService.SetToolTip(
            target,
            $"{entry.Title}\n{FormatInsightsDuration(entry.TotalHours)} · {entry.ChaptersRead} "
            + (UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime
                ? "episodes"
                : "chapters"));
    }

    private sealed class InsightsRailPosterState
    {
        private CancellationTokenSource? _loadCts;

        public InsightsRailPosterState(Grid host, string? coverUrl, int generation)
        {
            Host = host;
            CoverUrl = coverUrl ?? string.Empty;
            Generation = generation;
        }

        public Grid Host { get; }
        public string CoverUrl { get; }
        public int Generation { get; }
        public bool IsMaterialized { get; set; }

        public CancellationToken BeginLoad()
        {
            CancelPendingLoad();


            _loadCts = new CancellationTokenSource();
            return _loadCts.Token;
        }

        public void CancelPendingLoad()
        {
            try
            {
                _loadCts?.Cancel();
            }
            catch
            {


            }

            _loadCts = null;
        }
    }

    private Grid CreateDeferredInsightsRailPoster(string? coverUrl)
    {
        var host = new Grid
        {
            ClipToBounds = true,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };
        host.SetResourceReference(Panel.BackgroundProperty, "ThemeSurface141414Brush");

        var state = new InsightsRailPosterState(host, coverUrl, _insightsRailPosterGeneration);
        host.Tag = state;
        host.Unloaded += (_, _) => state.CancelPendingLoad();
        host.Children.Add(CreateInsightsRailPosterPlaceholder());
        _insightsRailPosterStates.Add(state);
        return host;
    }

    private Border CreateInsightsRailPosterPlaceholder()
    {
        var placeholder = new Border
        {
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };
        placeholder.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
        placeholder.Child = Utilities.SkeletonShimmerAnimator.CreateCoverLoadingShimmer(
            140,
            new CornerRadius(6));
        return placeholder;
    }

    private void ResetInsightsRailPosterStates()
    {
        _insightsRailPosterGeneration++;
        _insightsRailPosterMaterializationQueued = false;

        foreach (var state in _insightsRailPosterStates)
        {
            state.CancelPendingLoad();
        }

        _insightsRailPosterStates.Clear();
        _insightsRailMaterializedFirstIndex = -1;
        _insightsRailMaterializedLastIndex = -1;
    }

    private int _insightsRailMaterializedFirstIndex = -1;
    private int _insightsRailMaterializedLastIndex = -1;

    internal static (int FirstIndex, int LastIndex) GetInsightsRailMaterializationRange(
        double horizontalOffset,
        double viewportWidth,
        int itemCount)
    {
        if (itemCount <= 0)
        {
            return (0, -1);
        }

        var safeOffset = double.IsFinite(horizontalOffset)
            ? Math.Max(0, horizontalOffset)
            : 0;


        var safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 1
            ? viewportWidth
            : InsightsRailCardPitch * 6;

        var visibleFirst = (int)Math.Floor(Math.Clamp(
            safeOffset / InsightsRailCardPitch,
            0,
            itemCount - 1));
        var visibleLast = Math.Max(
            visibleFirst,
            (int)Math.Ceiling(Math.Clamp(
                (safeOffset + safeViewport) / InsightsRailCardPitch,
                0,
                itemCount)) - 1);

        var first = Math.Max(0, visibleFirst - InsightsRailLeadingBufferCards);
        var last = Math.Min(itemCount - 1, visibleLast + InsightsRailTrailingBufferCards);
        return (first, Math.Max(first, last));
    }

    private void OnInsightsReadSeriesRailScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.HorizontalChange) > 0.01 ||
            Math.Abs(e.ViewportWidthChange) > 0.01 ||
            Math.Abs(e.ExtentWidthChange) > 0.01)
        {
            QueueInsightsRailPosterMaterialization(DispatcherPriority.Background);
        }
    }

    private void OnInsightsReadSeriesRailSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            QueueInsightsRailPosterMaterialization(DispatcherPriority.Background);
        }
    }

    private void QueueInsightsRailPosterMaterialization(DispatcherPriority priority)
    {
        if (_insightsRailPosterMaterializationQueued ||
            _isWindowClosed ||
            _insightsRailPosterStates.Count == 0 ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _insightsRailPosterMaterializationQueued = true;
        var expectedGeneration = _insightsRailPosterGeneration;
        Dispatcher.BeginInvoke(() =>
        {
            _insightsRailPosterMaterializationQueued = false;
            if (_isWindowClosed ||
                expectedGeneration != _insightsRailPosterGeneration ||
                _dashboardSection != DashboardSectionMode.Insights)
            {
                return;
            }

            MaterializeVisibleInsightsRailPosters();
        }, priority);
    }

    private void MaterializeVisibleInsightsRailPosters()
    {
        if (InsightsTopMangaScrollViewer is null || _insightsRailPosterStates.Count == 0)
        {
            return;
        }

        var range = GetInsightsRailMaterializationRange(
            InsightsTopMangaScrollViewer.HorizontalOffset,
            InsightsTopMangaScrollViewer.ViewportWidth,
            _insightsRailPosterStates.Count);
        if (range.LastIndex < range.FirstIndex ||
            (range.FirstIndex == _insightsRailMaterializedFirstIndex &&
             range.LastIndex == _insightsRailMaterializedLastIndex))
        {
            return;
        }


        for (var index = range.FirstIndex; index <= range.LastIndex; index++)
        {
            MaterializeInsightsRailPoster(_insightsRailPosterStates[index]);
        }

        if (_insightsRailMaterializedFirstIndex >= 0)
        {
            for (var index = _insightsRailMaterializedFirstIndex;
                 index <= _insightsRailMaterializedLastIndex;
                 index++)
            {
                if (index < range.FirstIndex || index > range.LastIndex)
                {
                    DematerializeInsightsRailPoster(_insightsRailPosterStates[index]);
                }
            }
        }

        _insightsRailMaterializedFirstIndex = range.FirstIndex;
        _insightsRailMaterializedLastIndex = range.LastIndex;
    }

    private void MaterializeInsightsRailPoster(InsightsRailPosterState state)
    {
        if (state.IsMaterialized ||
            state.Generation != _insightsRailPosterGeneration ||
            state.Host.Parent is null)
        {
            return;
        }

        state.Host.Children.Clear();
        var loadToken = state.BeginLoad();
        state.Host.Children.Add(CreatePosterVisual(
            state.CoverUrl,
            includeGradientOverlay: true,
            fontSize: 10,
            decodePixelWidth: DashboardCardFactory.CardCoverDecodePixelWidth,
            ct: loadToken));
        state.IsMaterialized = true;
    }

    private void DematerializeInsightsRailPoster(InsightsRailPosterState state)
    {
        if (!state.IsMaterialized)
        {
            return;
        }

        state.CancelPendingLoad();
        state.IsMaterialized = false;
        if (state.Host.Parent is null)
        {
            return;
        }

        state.Host.Children.Clear();
        state.Host.Children.Add(CreateInsightsRailPosterPlaceholder());
    }

    private void PauseInsightsRailPosterWork()
    {
        foreach (var state in _insightsRailPosterStates)
        {
            DematerializeInsightsRailPoster(state);
        }

        _insightsRailMaterializedFirstIndex = -1;
        _insightsRailMaterializedLastIndex = -1;
    }

    private static void RenderInsightsBars(Panel? host, IReadOnlyList<ReadingAnalyticsService.InsightBar>? bars, string trackBrushKey, string fillBrushKey)
    {
        if (host is null)
        {
            return;
        }

        host.Children.Clear();
        if (bars is null || bars.Count == 0)
        {
            var emptyTb = new TextBlock
            {
                Text = "No data yet.",
                FontSize = 12,
            };
            emptyTb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            host.Children.Add(emptyTb);
            return;
        }

        var validBars = bars.Where(static b => b is not null).ToList();
        if (validBars.Count == 0)
        {
            var emptyTb = new TextBlock
            {
                Text = "No data yet.",
                FontSize = 12,
            };
            emptyTb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            host.Children.Add(emptyTb);
            return;
        }

        var maxHours = Math.Max(0.05, validBars.Max(static b => b!.Hours));

        for (var index = 0; index < validBars.Count; index++)
        {
            var bar = validBars[index];

            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

            var label = new TextBlock
            {
                Text = bar.Label ?? string.Empty,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextCFCFCFBrush");
            Grid.SetColumn(label, 0);
            row.Children.Add(label);

            const double trackHeight = 10;
            var pillRadius = new CornerRadius(trackHeight / 2);
            var track = new Grid
            {
                Height = trackHeight,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0),
            };
            var trackBackground = new Border
            {
                CornerRadius = pillRadius,
            };
            trackBackground.SetResourceReference(Border.BackgroundProperty, trackBrushKey);
            track.Children.Add(trackBackground);

            var ratio = Math.Clamp(bar.Hours / maxHours, 0, 1);
            var displayRatio = Math.Clamp(Math.Max(0.04, ratio), 0.04, 1.0);
            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(displayRatio, GridUnitType.Star) });
            if (displayRatio < 0.995)
            {
                split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0 - displayRatio, GridUnitType.Star) });
            }

            var fill = new Border
            {
                CornerRadius = pillRadius,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            fill.SetResourceReference(Border.BackgroundProperty, fillBrushKey);
            Grid.SetColumn(fill, 0);
            split.Children.Add(fill);
            track.Children.Add(split);
            Grid.SetColumn(track, 1);
            row.Children.Add(track);


            track.ToolTip = $"{bar.Label}: {bar.Hours:0.0} h";

            var value = new TextBlock
            {
                Text = $"{bar.Hours:0.0} h",
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                FontSize = 12,
                Opacity = 0.82,
            };
            value.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
            Grid.SetColumn(value, 2);
            row.Children.Add(value);

            host.Children.Add(row);
        }
    }

    private void OnResetHiddenSeriesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var hiddenKeys = ReadingAnalyticsService.Instance.GetHiddenSeriesKeys();
            foreach (var key in hiddenKeys)
            {
                var parts = key.Split('|');
                if (parts.Length == 2)
                {
                    ReadingAnalyticsService.Instance.UnhideSeriesFromInsights(parts[0], parts[1]);
                }
            }
            PopulateInsightsView();
        }
        catch (Exception ex)
        {
            AppLogger.Error("insights.ui", "Failed to restore hidden series.", ex);
        }
    }

    private void OnToggleExtraStatsClick(object sender, RoutedEventArgs e)
    {
        if (InsightsExtraStatsGrid is null)
        {
            return;
        }

        if (InsightsExtraStatsGrid.Visibility == Visibility.Visible)
        {
            InsightsExtraStatsGrid.Visibility = Visibility.Collapsed;
            ToggleExtraStatsButton.Content = "Show Advanced Stats";
        }
        else
        {
            InsightsExtraStatsGrid.Visibility = Visibility.Visible;
            ToggleExtraStatsButton.Content = "Hide Advanced Stats";
        }
    }

    private double _lastInsightsLifetimeHours = 0;
    private Nf10.Core.Models.AppMediaMode _lastInsightsMediaMode = Nf10.Core.Models.AppMediaMode.Manga;
    private int _insightsTimeComparisonSeedOffset = 0;

    private void OnInsightsTimeEquivalentsShuffleClick(object sender, RoutedEventArgs e)
    {
        _insightsTimeComparisonSeedOffset++;
        PopulateInsightsTimeEquivalents(_lastInsightsLifetimeHours, _lastInsightsMediaMode);
    }

    private record InsightsTimeEquivalentCandidate(
        string Category,
        string AmountText,
        string Description,
        double MinHours = 0.1);

    private void PopulateInsightsTimeEquivalents(double lifetimeHours, Nf10.Core.Models.AppMediaMode mediaMode)
    {
        _lastInsightsLifetimeHours = lifetimeHours;
        _lastInsightsMediaMode = mediaMode;
        var animeMode = mediaMode == Nf10.Core.Models.AppMediaMode.Anime;
        var lightNovelMode = mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel;

        if (InsightsTimeEquivalentsGrid is null || InsightsTimeEquivalentsSubtitleText is null)
        {
            return;
        }

        var hours = Math.Max(0.1, lifetimeHours);
        InsightsTimeEquivalentsSubtitleText.Text = animeMode
            ? $"Fun comparisons based on your {hours:0.#} hours of watching"
            : lightNovelMode
                ? $"Fun comparisons based on your {hours:0.#} hours of reading light novels"
                : $"Fun comparisons based on your {hours:0.#} hours of reading";

        var allCandidates = new List<InsightsTimeEquivalentCandidate>();


        var books = hours / 5.0;
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "LITERATURE",
            AmountText: books >= 1.95 ? $"{books:0.#} Books" : (books >= 0.8 ? "1 Full Book" : $"{Math.Max(1, (int)(books * 300))} Pages"),
            Description: books >= 0.8
                ? $"Read {(books >= 1.95 ? $"{books:0.#}" : "1")} full-length novel{(books >= 1.95 ? "s" : "")} from cover to cover."
                : $"Read {Math.Max(1, (int)(books * 300))} pages of a classic novel."));


        var km = hours * 4.8;
        var miles = km * 0.621371;
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "OUTDOORS",
            AmountText: $"{km:0.#} km",
            Description: $"Touched grass and walked {km:0.#} km ({miles:0.#} mi) in the fresh air."));


        var cups = Math.Max(1, (int)Math.Round(hours / 0.08));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "COFFEE",
            AmountText: $"{cups:N0} Cups",
            Description: $"Brewed and enjoyed {cups:N0} cups of artisanal pour-over coffee."));


        var lotr = hours / 11.4;
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "CINEMA",
            AmountText: lotr >= 1.0 ? $"{lotr:0.##}x LOTR" : $"{lotr * 100:0}% LOTR",
            Description: lotr >= 1.0
                ? $"Watched the entire Extended Edition Lord of the Rings trilogy {lotr:0.#} times."
                : $"Watched {lotr * 100:0}% of the Extended Edition Lord of the Rings trilogy.",
            MinHours: 1.5));


        var loaves = Math.Max(1, (int)Math.Round(hours / 1.5));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "BAKING",
            AmountText: $"{loaves} Loaves",
            Description: $"Baked {loaves} golden, crusty loaves of artisan sourdough from scratch.",
            MinHours: 0.8));


        var flightKm = Math.Round(hours * 850);
        var destination = hours >= 12 ? "from Tokyo to London" : (hours >= 7 ? "from New York to London" : (hours >= 3 ? "across the continent" : "to a neighboring country"));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "TRAVEL",
            AmountText: $"{flightKm:N0} km",
            Description: $"Flown {flightKm:N0} km on a commercial flight {destination}.",
            MinHours: 0.8));


        var lessons = Math.Max(1, (int)Math.Round(hours / 0.0833));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "LANGUAGES",
            AmountText: $"{lessons:N0} Lessons",
            Description: $"Completed {lessons:N0} foreign language lessons on Duolingo."));


        var workouts = Math.Max(1, (int)Math.Round(hours / 1.0));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "FITNESS",
            AmountText: $"{workouts} Workouts",
            Description: $"Crushed {workouts} full-body workout sessions at the gym.",
            MinHours: 0.5));


        var pizzas = Math.Max(1, (int)Math.Round(hours / 0.33));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "CULINARY",
            AmountText: $"{pizzas} Pizzas",
            Description: $"Hand-tossed and baked {pizzas} homemade woodfired pizzas."));


        var songs = Math.Max(1, (int)Math.Round(hours / 2.5));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "MUSIC",
            AmountText: $"{songs} Songs",
            Description: $"Learned and mastered {songs} full songs on acoustic guitar.",
            MinHours: 1.5));


        var orbits = hours / 1.53;
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "SPACE",
            AmountText: $"{orbits:0.#} Orbits",
            Description: $"Circled planet Earth aboard the Space Station {orbits:0.#} times.",
            MinHours: 0.8));


        var naps = Math.Max(1, (int)Math.Round(hours / 0.33));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "WELLNESS",
            AmountText: $"{naps} Naps",
            Description: $"Recharged with {naps} 20-minute power naps.",
            MinHours: 0.2));


        var podcasts = Math.Max(1, (int)Math.Round(hours / 0.75));
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "PODCASTS",
            AmountText: $"{podcasts} Episodes",
            Description: $"Listened to {podcasts} full episodes of deep-dive podcasts.",
            MinHours: 0.5));


        var climbs = hours / 6.0;
        allCandidates.Add(new InsightsTimeEquivalentCandidate(
            Category: "ADVENTURE",
            AmountText: climbs >= 1.0 ? $"{climbs:0.##}x Fuji" : $"{climbs * 100:0}% Fuji",
            Description: climbs >= 1.0
                ? $"Summited Mount Fuji in Japan from base to peak {climbs:0.#} times."
                : $"Hiked {climbs * 100:0}% of the way up Mount Fuji in Japan.",
            MinHours: 1.5));


        if (animeMode)
        {
            var chaps = Math.Max(1, (int)Math.Round(hours * 7.5));
            allCandidates.Add(new InsightsTimeEquivalentCandidate(
                Category: "MANGA",
                AmountText: $"{chaps:N0} Chapters",
                Description: $"Read {chaps:N0} chapters across top manhwa & manga series."));
        }
        else if (lightNovelMode)
        {
            var volumes = hours / 6.0;
            var novelChapters = Math.Max(1, (int)Math.Round(hours * 8));
            allCandidates.Add(new InsightsTimeEquivalentCandidate(
                Category: "NOVELS",
                AmountText: volumes >= 1.0 ? $"{volumes:0.#} Volumes" : $"{novelChapters:N0} Chapters",
                Description: volumes >= 1.0
                    ? $"Finished {volumes:0.#} light novel volumes at a few evenings each."
                    : $"Read {novelChapters:N0} light novel chapters.",
                MinHours: 0.4));
        }
        else
        {
            var seasons = hours / 4.4;
            allCandidates.Add(new InsightsTimeEquivalentCandidate(
                Category: "ANIME",
                AmountText: seasons >= 1.0 ? $"{seasons:0.#} Seasons" : $"{Math.Max(1, (int)(hours * 2.7))} Episodes",
                Description: seasons >= 1.0
                    ? $"Watched {seasons:0.#} full 12-episode anime seasons."
                    : $"Streamed {Math.Max(1, (int)(hours * 2.7))} standard 24-minute anime episodes.",
                MinHours: 0.8));
        }

        var eligible = allCandidates.Where(c => hours >= c.MinHours).ToList();
        if (eligible.Count == 0)
        {
            eligible = allCandidates;
        }

        var count = Math.Min(4, eligible.Count);
        var selected = new List<InsightsTimeEquivalentCandidate>();
        var startIndex = (_insightsTimeComparisonSeedOffset * 4) % eligible.Count;
        for (var i = 0; i < count; i++)
        {
            selected.Add(eligible[(startIndex + i) % eligible.Count]);
        }

        InsightsTimeEquivalentsGrid.Children.Clear();
        for (var i = 0; i < selected.Count; i++)
        {
            var item = selected[i];
            var rightMargin = (i < selected.Count - 1) ? 10.0 : 0.0;
            var card = new Border
            {
                Background = (Brush)FindResource("ThemeSurface141414Brush"),
                BorderBrush = (Brush)FindResource("ThemeBorder232323Brush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                MinHeight = 96,
                Margin = new Thickness(0, 0, rightMargin, 0),
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var categoryText = new TextBlock
            {
                Text = item.Category,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6),
                VerticalAlignment = VerticalAlignment.Center,
            };
            categoryText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            Grid.SetRow(categoryText, 0);
            grid.Children.Add(categoryText);

            var metricText = new TextBlock
            {
                Text = item.AmountText,
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 4),
            };
            metricText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
            Grid.SetRow(metricText, 1);
            grid.Children.Add(metricText);

            var descText = new TextBlock
            {
                Text = item.Description,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Top,
            };
            descText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
            Grid.SetRow(descText, 2);
            grid.Children.Add(descText);

            card.Child = grid;
            InsightsTimeEquivalentsGrid.Children.Add(card);
        }
    }
}
