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
private async Task TryRestoreSessionAsync()
    {
        if (!UserPreferencesService.Instance.EnableSessionResume)
        {
            return;
        }

        var state = SessionResumeService.Instance.LoadState();
        if (state is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(state.SearchQuery))
        {
            SearchTextBox.Text = state.SearchQuery;
            SearchWatermark.Visibility = Visibility.Collapsed;
        }
        else
        {
            SearchWatermark.Visibility = Visibility.Visible;
        }

        var targetSite = NormalizeSiteTag(state.CurrentSite);
        if (string.IsNullOrWhiteSpace(targetSite))
        {
            targetSite = SiteNameHelper.GetDefaultSite();
        }

        var siteChanged = !string.Equals(targetSite, _currentSite, StringComparison.OrdinalIgnoreCase);
        if (siteChanged)
        {
            InvalidatePendingHomeFeedLoads();
            SyncSourceSelectionUi(targetSite);
            UpdateCloudflareStateUi();


            UpdateSourceHeader(announce: false);
            var restoringHomeView = string.Equals(state.ViewMode, "home", StringComparison.OrdinalIgnoreCase);
            if (restoringHomeView &&
                (!state.IsSearchModeActive || string.IsNullOrWhiteSpace(state.SearchQuery)))
            {
                await LoadHomeAsync(showSkeleton: false, forceLatestRefresh: false);
            }
        }

        if (state.IsSearchModeActive &&
            !string.IsNullOrWhiteSpace(state.SearchQuery) &&
            string.Equals(state.ViewMode, "home", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePendingHomeFeedLoads();
            if (SearchAllSourcesToggle is not null)
            {
                SearchAllSourcesToggle.IsChecked = state.SearchAllSourcesEnabled;
            }

            _searchSourceFilter = string.IsNullOrWhiteSpace(state.SearchSourceFilter)
                ? "all"
                : NormalizeSearchSourceKey(state.SearchSourceFilter);
            UpdateSearchScopeToggleTooltip();
            _dashboardSection = DashboardSectionMode.Home;
            ShowDashboardMode(animate: false);
            UpdateTopNavActivePill(immediate: true);
            await SearchAsync();
            await RestoreDashboardScrollOffsetsAsync(
                state,
                restorePopularScroll: true,
                () => _dashboardSection == DashboardSectionMode.Home
                      && !_isBookmarksDashboardActive
                      && _isSearchModeActive);
            return;
        }

        if (string.Equals(state.ViewMode, "series", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePendingHomeFeedLoads();
            var restoredSeries = await TryRestoreSeriesSessionAsync(state);
            if (restoredSeries)
            {
                StatusTextBlock.Text = $"Restored previous session for {_activeSeriesDetails?.Title}.";
                return;
            }


            _dashboardSection = DashboardSectionMode.Home;
            ShowDashboardMode(animate: false);
            UpdateTopNavActivePill(immediate: true);
            if (_homePayload is null)
            {
                await LoadHomeAsync(showSkeleton: true);
            }
            else
            {
                _currentPayload = _homePayload;
                await PopulateDashboardAsync(
                    _currentPayload,
                    ++_loadVersion,
                    DashboardPopulateMode.Content,
                    showLoadingSkeletons: false);
            }
            return;
        }

        if (string.Equals(state.ViewMode, "bookmarks", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePendingHomeFeedLoads();
            await LoadBookmarksDashboardAsync(forceReload: false);
            await RestoreBookmarkScrollOffsetAsync(
                state,
                () => _dashboardSection == DashboardSectionMode.Bookmarks);
            return;
        }

        if (string.Equals(state.ViewMode, "history", StringComparison.OrdinalIgnoreCase))
        {
            InvalidatePendingHomeFeedLoads();
            await LoadHistoryDashboardAsync(forceRefresh: false);
            await RestoreDashboardScrollOffsetsAsync(
                state,
                restorePopularScroll: false,
                () => _dashboardSection == DashboardSectionMode.History);
            return;
        }

        if (string.Equals(state.ViewMode, "insights", StringComparison.OrdinalIgnoreCase) &&
            UserPreferencesService.Instance.EnableReadingInsights)
        {
            InvalidatePendingHomeFeedLoads();
            _dashboardSection = DashboardSectionMode.Insights;
            PopulateInsightsView();
            ShowInsightsMode(animate: false);
            UpdateTopNavActivePill(immediate: true);
            return;
        }

        _dashboardSection = DashboardSectionMode.Home;
        SetDashboardBookmarkMode(false);
        ShowDashboardMode(animate: false);
        UpdateTopNavActivePill(immediate: true);
        await RestoreDashboardScrollOffsetsAsync(
            state,
            restorePopularScroll: true,
            () => _dashboardSection == DashboardSectionMode.Home
                  && !_isBookmarksDashboardActive
                  && !_isSearchModeActive
                  && SeriesScrollViewer.Visibility != Visibility.Visible);
    }

    private async Task RestoreDashboardScrollOffsetsAsync(
        SessionResumeService.SessionState state,
        bool restorePopularScroll,
        Func<bool>? stillValid = null)
    {
        stillValid ??= static () => true;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(120);
            if (!stillValid())
            {
                return;
            }

            AttachLatestPanelScrollViewer();
            if (restorePopularScroll)
            {
                AttachPopularPanelScrollViewer();
            }

            if (_latestPanelScrollViewer is not null)
            {
                SmoothScroll.ForceOffset(_latestPanelScrollViewer, state.LatestScrollOffset);
            }

            if (restorePopularScroll)
            {
                if (_popularPanelScrollViewer is not null)
                {
                    SmoothScroll.ForceOffset(_popularPanelScrollViewer, state.PopularScrollOffset);
                }
                UpdatePopularScrollProgressIndicator();
            }

            UpdateLatestScrollProgressIndicator();

            if (_latestPanelScrollViewer is not null
                && (!restorePopularScroll || _popularPanelScrollViewer is not null)
                && IsScrollOffsetRestored(_latestPanelScrollViewer, state.LatestScrollOffset)
                && (!restorePopularScroll || IsScrollOffsetRestored(_popularPanelScrollViewer, state.PopularScrollOffset)))
            {
                return;
            }
        }
    }

    private static bool IsScrollOffsetRestored(ScrollViewer? scrollViewer, double targetOffset)
    {
        if (scrollViewer is null)
        {
            return targetOffset <= 0;
        }

        return ScrollRestoreHelper.IsOffsetRestored(
            scrollViewer.ExtentHeight,
            scrollViewer.ViewportHeight,
            scrollViewer.VerticalOffset,
            targetOffset);
    }

    private async Task RestoreBookmarkScrollOffsetAsync(
        SessionResumeService.SessionState state,
        Func<bool>? stillValid = null)
    {
        stillValid ??= static () => true;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(120);
            if (!stillValid())
            {
                return;
            }

            if (BookmarkCardsScrollViewer is null)
            {
                continue;
            }

            SmoothScroll.ForceOffset(BookmarkCardsScrollViewer, state.BookmarkScrollOffset);
            if (IsScrollOffsetRestored(BookmarkCardsScrollViewer, state.BookmarkScrollOffset))
            {
                return;
            }
        }
    }

    private async Task RestoreSeriesChapterScrollOffsetAsync(double targetOffset, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(120, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            AttachSeriesChapterScrollViewer();
            if (_seriesChapterScrollViewer is not null)
            {
                SmoothScroll.ForceOffset(_seriesChapterScrollViewer, targetOffset);
            }
            if (IsScrollOffsetRestored(_seriesChapterScrollViewer, targetOffset))
            {
                return;
            }
        }
    }

    private async Task<bool> TryRestoreSeriesSessionAsync(SessionResumeService.SessionState state)
    {
        if (string.IsNullOrWhiteSpace(state.ActiveSeriesSite) || string.IsNullOrWhiteSpace(state.ActiveSeriesId))
        {
            return false;
        }

        var site = NormalizeSiteTag(state.ActiveSeriesSite);
        if (string.IsNullOrWhiteSpace(site))
        {
            site = _currentSite;
        }

        var restoreVersion = ++_seriesLoadVersion;


        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        UiCts.CancelAndReplace(ref _seriesLoadCts, cts);
        var restoreToken = cts.Token;

        try
        {
            SetLoadingState(true);


            var chaptersTask = TrackSourceOperationAsync(
                site,
                token => _scraperService.GetChaptersAsync(site, state.ActiveSeriesId, token),
                restoreToken);
            var detailsTask = TrackSourceOperationAsync(
                site,
                token => _scraperService.GetMangaDetailsAsync(site, state.ActiveSeriesId, token),
                restoreToken);

            var chapters = await chaptersTask;

            if (restoreVersion != _seriesLoadVersion || restoreToken.IsCancellationRequested)
            {
                return false;
            }

            MangaDetails? details;
            try
            {
                details = await detailsTask;
            }
            catch
            {
                details = new MangaDetails
                {
                    Id = state.ActiveSeriesId,
                    Title = state.ActiveSeriesId,
                    Description = string.Empty,
                    ImageUrl = string.Empty,
                    Source = site,
                };
            }

            if (details is null || restoreVersion != _seriesLoadVersion || restoreToken.IsCancellationRequested)
            {
                return false;
            }

            details = EnsureSeriesDetailsSource(details, site);
            _activeSeriesSite = site;
            _activeSeriesDetails = details;
            _activeSeriesChapters = chapters;

            await PopulateSeriesViewAsync(details, chapters);
            if (restoreVersion != _seriesLoadVersion || restoreToken.IsCancellationRequested)
            {
                return false;
            }

            ShowSeriesMode(animate: false);
            SetHeroBackdrop(details.ImageUrl);

            await RestoreSeriesChapterScrollOffsetAsync(state.SeriesChapterScrollOffset, restoreToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            var isActiveRestore = restoreVersion == _seriesLoadVersion && ReferenceEquals(_seriesLoadCts, cts);
            if (ReferenceEquals(_seriesLoadCts, cts))
            {

                UiCts.CancelAndClear(ref _seriesLoadCts);
            }
            else
            {
                try { cts.Cancel(); } catch { }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(2000).ConfigureAwait(false);
                        cts.Dispose();
                    }
                    catch
                    {

                    }
                });
            }

            if (isActiveRestore)
            {
                SetLoadingState(false);
            }
        }
    }
}
