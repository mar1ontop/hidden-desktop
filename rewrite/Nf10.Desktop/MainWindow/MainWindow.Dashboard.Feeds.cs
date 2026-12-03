using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
using System.Diagnostics.CodeAnalysis;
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
    private CancellationTokenSource CreateDashboardDeferredRenderCts()
    {
        if (_sourceRefreshCts is { IsCancellationRequested: false })
        {
            return CancellationTokenSource.CreateLinkedTokenSource(_sourceRefreshCts.Token);
        }

        return new CancellationTokenSource();
    }

    private void CancelPendingDashboardDeferredRenders()
    {

        UiCts.CancelAndClear(ref _dashboardDeferredRenderCts);
        UiCts.CancelAndClear(ref _dashboardDeferredLatestCts);
        UiCts.CancelAndClear(ref _dashboardDeferredPopularCts);
    }

    private void InvalidatePendingHomeFeedLoads()
    {
        ++_loadVersion;
        BumpCoverCacheEpoch();
        CancelPendingDashboardDeferredRenders();


        UiCts.CancelAndClear(ref _sourceRefreshCts);
        UiCts.CancelAndClear(ref _latestLoadMoreCts);
        _latestLoadMoreInProgress = false;
        try { _populateLatestChapterLabelsCts?.Cancel(); } catch { }
        try { _animeSeasonLabelEnrichmentCts?.Cancel(); } catch { }
    }


    private sealed class LatestItemsCollection : ObservableCollection<UIElement>
    {
        public void InsertRange(int index, IList<UIElement> items)
        {
            if (items.Count == 0)
            {
                return;
            }

            if (index < 0)
            {
                index = 0;
            }

            if (index > Count)
            {
                index = Count;
            }

            if (items.Count == 1)
            {
                Insert(index, items[0]);
                return;
            }

            CheckReentrancy();
            for (var i = 0; i < items.Count; i++)
            {
                Items.Insert(index + i, items[i]);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private static void BumpCoverCacheEpoch() => Interlocked.Increment(ref _coverCacheEpoch);

    private bool IsHomeDashboardFeedContext()
    {
        return _dashboardSection == DashboardSectionMode.Home &&
               !_isBookmarksDashboardActive &&
               !_isSearchModeActive &&
               SeriesScrollViewer.Visibility != Visibility.Visible;
    }

    private CancellationToken ResolveHomeLoadCancellationToken(
        CancellationToken cancellationToken,
        out CancellationTokenSource? linkedCts)
    {
        linkedCts = null;
        if (_sourceRefreshCts is not { IsCancellationRequested: false } sourceRefreshCts)
        {
            return cancellationToken;
        }

        linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sourceRefreshCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(sourceRefreshCts.Token);
        return linkedCts.Token;
    }

private async Task LoadHomeAsync(
        bool showSkeleton = true,
        bool forceLatestRefresh = false,
        CancellationToken cancellationToken = default,
        bool claimLoadVersion = true,
        bool isBackgroundRefresh = false,
        bool? knownOnlineState = null)
    {


        if (!isBackgroundRefresh)
        {
            _dashboardSection = DashboardSectionMode.Home;
            if (_isBookmarksDashboardActive)
            {
                _bookmarkRenderVersion++;
                SetDashboardBookmarkMode(false);
            }

            CancelActiveSearch();
            SetSearchModeLayout(active: false);
            RestorePopularSection();
            CancelPendingDashboardDeferredRenders();


            BumpCoverCacheEpoch();
            if (!showSkeleton)
            {
                _latestItems.Clear();
                _popularItems.Clear();
                HeroRailPanel.Children.Clear();
            }
        }

        var effectiveCancellationToken = ResolveHomeLoadCancellationToken(cancellationToken, out var linkedHomeLoadCts);
        using (linkedHomeLoadCts)
        {


        bool online;
        if (knownOnlineState.HasValue)
        {
            online = knownOnlineState.Value;
        }
        else
        {
            try
            {
                online = await ConnectivityService.Instance.IsInternetAvailableAsync();
            }
            catch (OperationCanceledException)
            {
                online = false;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("dashboard.feeds", $"Connectivity check failed: {ex.Message}");
                online = false;
            }
        }

        if (!online)
        {

            if (!isBackgroundRefresh && _dashboardSection == DashboardSectionMode.Home)
            {
                await PopulateDownloadedMode();
            }
            return;
        }

        var siteAtStart = _currentSite;
        var thisLoadVersion = claimLoadVersion ? ++_loadVersion : _loadVersion;


        var homeDeadline = string.Equals(siteAtStart, "all", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(55)
            : TimeSpan.FromSeconds(32);
        using var homeDeadlineCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCancellationToken);
        if (!isBackgroundRefresh)
        {
            homeDeadlineCts.CancelAfter(homeDeadline);
        }

        var loadToken = homeDeadlineCts.Token;

        if (!isBackgroundRefresh)
        {
            if (showSkeleton)
            {
                SetLoadingState(true);
                await PopulateDashboardLoadingSkeletonsPhasedAsync();
            }
            else
            {
                TopLoadingBar.Visibility = Visibility.Visible;
            }
        }

        try
        {
            if (forceLatestRefresh && !string.Equals(siteAtStart, "all", StringComparison.OrdinalIgnoreCase))
            {
                PythonScraperService.InvalidateSiteChapterLabelCaches(siteAtStart);
                PruneChapterLabelCachesForSite(siteAtStart);
            }

            if (!isBackgroundRefresh)
            {
                StatusTextBlock.Text = $"Loading homepage for {SiteNameHelper.FormatDisplayName(siteAtStart)}...";
            }


            HomePayload? cachedHome = null;
            bool useWarmHome = !forceLatestRefresh && !isBackgroundRefresh 
                && TryGetWarmSourcePayload(siteAtStart, out cachedHome) 
                && cachedHome != null 
                && (cachedHome.Updated.Count + cachedHome.Popular.Count > 0);

            HomePayload homePayload;
            Task<LatestBatchResult>? latestPrefetchTask = null;
            LatestBatchResult? prefetchedLatestBatch = null;
            var latestPrefetchAttempted = false;
            if (useWarmHome && cachedHome != null)
            {
                homePayload = cachedHome;
            }
            else
            {
                var homeTask = TrackSourceOperationAsync(
                    siteAtStart,
                    token => _scraperService.GetHomeAsync(siteAtStart, token, forceRefresh: false),
                    loadToken);
                if (!string.Equals(siteAtStart, "all", StringComparison.OrdinalIgnoreCase))
                {
                    bool hasFreshLatestState = !forceLatestRefresh &&
                        _latestFeedStates.TryGetValue(siteAtStart, out var warmState) &&
                        warmState.Cards.Count > 0 &&
                        DateTime.UtcNow - warmState.LastUpdatedUtc <= LatestFeedReuseTtl;
                    if (!hasFreshLatestState)
                    {
                        latestPrefetchAttempted = true;
                        latestPrefetchTask = TrackSourceOperationAsync(
                            siteAtStart,
                            token => _scraperService.GetLatestBatchAsync(siteAtStart, 0, LatestBatchSize, token, forceLatestRefresh),
                            loadToken);
                    }
                }
                if (latestPrefetchTask is not null)
                {
                    homePayload = await homeTask;
                    try
                    {
                        prefetchedLatestBatch = await latestPrefetchTask;
                    }
                    catch (OperationCanceledException) when (effectiveCancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn(
                            "dashboard.feeds",
                            $"Latest-page prefetch failed for {SiteNameHelper.FormatDisplayName(siteAtStart)}; rendering the available home feed instead: {ex.Message}");
                    }
                }
                else
                {
                    homePayload = await homeTask;
                }
                if (homePayload is null) homePayload = new HomePayload();
            }

            var payload = FilterHomePayloadForEnabledSources(
                await ApplyLatestFeedStateAsync(
                    homePayload,
                    forceLatestRefresh,
                    loadToken,
                    siteAtStart,
                    prefetchedLatestBatch,
                    latestPrefetchAttempted),
                siteAtStart);

            if (!TryResolveHomeRenderContext(
                    siteAtStart,
                    thisLoadVersion,
                    claimLoadVersion,
                    loadToken,
                    isBackgroundRefresh,
                    out var renderVersion))
            {
                RememberSourcePayload(siteAtStart, payload);
                return;
            }

            if (isBackgroundRefresh && payload.Updated.Count + payload.Popular.Count == 0)
            {
                return;
            }

            RememberSourcePayload(siteAtStart, payload);
            if (string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase))
            {
                _homePayload = payload;
                _currentPayload = payload;
            }

            if (isBackgroundRefresh && !ShouldApplyHomeDashboardRefresh())
            {
                return;
            }

            var hasCards = payload.Updated.Count + payload.Popular.Count > 0;
            if (hasCards)
            {


                KickoffDashboardCoverPrefetch(payload);
            }
            await PopulateDashboardAsync(
                payload,
                renderVersion,
                hasCards ? DashboardPopulateMode.Content : DashboardPopulateMode.EmptyState,
                showLoadingSkeletons: showSkeleton && !isBackgroundRefresh);

            if (!isBackgroundRefresh)
            {
                var displayName = SiteNameHelper.FormatDisplayName(_currentSite);
                if (!hasCards)
                {
                    StatusTextBlock.Text = ResolveEmptyHomeStatus(displayName, payload);
                }
                else if (payload.HasPartialSourceFailures)
                {
                    StatusTextBlock.Text =
                        $"{UiCopy.HomeFeedPartialFailureDetail(payload.HomeSourcesFailed, payload.HomeSourcesAttempted)} " +
                        $"Loaded {payload.Updated.Count + payload.Popular.Count} titles.";
                }
                else
                {
                    StatusTextBlock.Text = $"Loaded {payload.Updated.Count + payload.Popular.Count} titles from {displayName}.";
                }
            }
        }
        catch (OperationCanceledException) when (
            !isBackgroundRefresh
            && homeDeadlineCts.IsCancellationRequested
            && !effectiveCancellationToken.IsCancellationRequested)
        {


            await PresentHomeLoadFailureAsync(
                siteAtStart,
                thisLoadVersion,
                claimLoadVersion,
                CancellationToken.None,
                isBackgroundRefresh,
                failure: new TimeoutException($"Home load exceeded {homeDeadline.TotalSeconds:0}s."));
        }
        catch (OperationCanceledException)
        {

            if (!isBackgroundRefresh
                && thisLoadVersion == _loadVersion
                && CanTouchUi()
                && StatusTextBlock is not null
                && (StatusTextBlock.Text?.StartsWith("Loading homepage", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                StatusTextBlock.Text = "Homepage load was canceled.";
            }
        }
        catch (Exception ex)
        {
            if (isBackgroundRefresh)
            {
                return;
            }

            await PresentHomeLoadFailureAsync(
                siteAtStart,
                thisLoadVersion,
                claimLoadVersion,
                CancellationToken.None,
                isBackgroundRefresh,
                failure: ex);
        }
        finally
        {


            if (!isBackgroundRefresh && thisLoadVersion == _loadVersion)
            {
                if (showSkeleton)
                {
                    SetLoadingState(false);
                }
                else if (!_searchInProgress)
                {
                    TopLoadingBar.Visibility = Visibility.Collapsed;
                }
            }
        }
        }
    }

    private async Task PresentHomeLoadFailureAsync(
        string siteAtStart,
        int thisLoadVersion,
        bool claimLoadVersion,
        CancellationToken loadToken,
        bool isBackgroundRefresh,
        Exception failure)
    {
        if (isBackgroundRefresh)
        {
            return;
        }

        if (!TryResolveHomeRenderContext(
                siteAtStart,
                thisLoadVersion,
                claimLoadVersion,
                loadToken,
                isBackgroundRefresh,
                out var errorRenderVersion))
        {

            return;
        }

        if (UiCopy.LooksLikeCloudflareFailure(failure)
            && !string.Equals(siteAtStart, "all", StringComparison.OrdinalIgnoreCase))
        {
            var clearanceSaved = await TryAutomaticCloudflareClearanceAsync(siteAtStart);
            if (clearanceSaved
                && CanTouchUi()
                && CloudflareChallengeWindow.HasSavedClearance(siteAtStart))
            {
                await LoadHomeAsync(showSkeleton: true, forceLatestRefresh: true);
                return;
            }
        }

        var displayName = SiteNameHelper.FormatDisplayName(siteAtStart);
        StatusTextBlock.Text = UiCopy.FormatSourceLoadFailure(displayName, failure);
        if (!string.Equals(siteAtStart, "all", StringComparison.OrdinalIgnoreCase))
        {
            _latestFeedStates.Remove(siteAtStart);
            _sourceHomePayloadCache.Remove(siteAtStart);
        }

        await PopulateDashboardAsync(null, errorRenderVersion, DashboardPopulateMode.EmptyState);
    }

    private string ResolveEmptyHomeStatus(string displayName, HomePayload payload)
    {
        if (payload.HasPartialSourceFailures && payload.HomeSourcesAttempted > 0
            && payload.HomeSourcesFailed >= payload.HomeSourcesAttempted)
        {
            return UiCopy.SourceLoadTimeout(displayName);
        }

        if (SourceProfiles.IsCloudflareProne(_currentSite)
            || _sourceHealthService.GetSnapshot(_currentSite).CloudflareLikelyRequired)
        {
            return UiCopy.SourceCloudflareBlocked(displayName);
        }

        return UiCopy.HomeFeedEmptyDetail(displayName);
    }

    private bool ShouldApplyHomeDashboardRefresh()
    {
        return IsHomeDashboardFeedContext();
    }

    internal static HomePayload FilterHomePayloadForEnabledSources(HomePayload payload, string site)
    {
        var isAll = string.Equals(site, "all", StringComparison.OrdinalIgnoreCase);
        var isPulse = string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase);
        if (!isAll && !isPulse)
        {
            return payload;
        }

        var prefs = UserPreferencesService.Instance;
        var mode = prefs.AppMediaMode;
        bool IsCardAllowedForFeed(MangaCard card)
        {
            if (isPulse)
            {
                if (!SiteNameHelper.TryNormalizeSite(card.Source, out var normalizedCardSite)
                    || string.Equals(normalizedCardSite, "all", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedCardSite, "community_pulse", StringComparison.OrdinalIgnoreCase)
                    || !SiteNameHelper.SiteBelongsToMode(normalizedCardSite, mode))
                {
                    return false;
                }
            }

            return prefs.IsSourceEnabled(card.Source);
        }

        var updated = payload.Updated.Where(IsCardAllowedForFeed).ToList();
        var popular = payload.Popular.Where(IsCardAllowedForFeed).ToList();
        if (updated.Count == payload.Updated.Count && popular.Count == payload.Popular.Count)
        {
            return payload;
        }

        return new HomePayload
        {
            Updated = updated,
            Popular = popular,
        };
    }

    private bool TryResolveHomeRenderContext(
        string siteAtStart,
        int thisLoadVersion,
        bool claimLoadVersion,
        CancellationToken cancellationToken,
        bool isBackgroundRefresh,
        out int renderVersion)
    {
        renderVersion = thisLoadVersion;

        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (!string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!isBackgroundRefresh && !IsHomeDashboardFeedContext())
        {
            return false;
        }

        if (claimLoadVersion)
        {
            if (thisLoadVersion != _loadVersion)
            {
                return false;
            }

            renderVersion = thisLoadVersion;
            return true;
        }

        if (!IsHomeDashboardFeedContext())
        {
            return false;
        }


        if (isBackgroundRefresh)
        {
            renderVersion = _loadVersion;
            return true;
        }

        renderVersion = ++_loadVersion;
        return true;
    }

private async Task<T> TrackSourceOperationAsync<T>(
        string site,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        try
        {
            var result = await operation(cancellationToken);
            _sourceHealthService.RecordSuccess(site, started.Elapsed);
            return result;
        }
        catch (OperationCanceledException)
        {
            _sourceHealthService.RecordCancellation(site, started.Elapsed);
            throw;
        }
        catch (Exception ex)
        {
            _sourceHealthService.RecordFailure(site, started.Elapsed, ex);
            throw;
        }
        finally
        {
            ScheduleSourceHealthUiRefresh();
        }
    }

    private void ScheduleSourceHealthUiRefresh()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(ScheduleSourceHealthUiRefresh), DispatcherPriority.Background);
            return;
        }

        if (!IsLoaded)
        {
            return;
        }

        if (_sourceHealthUiRefreshQueued)
        {
            return;
        }

        _sourceHealthUiRefreshQueued = true;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            _sourceHealthUiRefreshQueued = false;
            UpdateSourceHealthPanel();
        }), DispatcherPriority.Background);
    }


    private static void InvalidateSourceHealthBrushCache()
    {
    }

    private void UpdateSourceHealthPanel()
    {
        if (!UserPreferencesService.Instance.ShowSourceHealthPanel)
        {
            SourceHealthPanel.Visibility = Visibility.Collapsed;
            ProjectStatusBorder.Visibility = Visibility.Collapsed;
            return;
        }


        if (_isBookmarksDashboardActive || _dashboardSection != DashboardSectionMode.Home)
        {
            SourceHealthPanel.Visibility = Visibility.Collapsed;
            ProjectStatusBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var snapshot = _sourceHealthService.GetSnapshot(_currentSite);

        SourceHealthPanel.Visibility = Visibility.Visible;
        ProjectStatusBorder.Visibility = Visibility.Visible;
        SourceHealthTitleText.Text = snapshot.SampleCount == 0
            ? $"Source health: {SiteNameHelper.FormatDisplayName(_currentSite)} ({snapshot.SourceClassLabel})"
            : $"Source health: {SiteNameHelper.FormatDisplayName(_currentSite)} ({snapshot.SourceClassLabel}) n={snapshot.SampleCount}";
        SourceHealthLatencyText.Text = snapshot.SampleCount == 0
            ? "Latency --"
            : $"Lat {snapshot.AverageLatencyMs:0} (last {snapshot.LastLatencyMs:0} p95 {snapshot.P95LatencyMs:0})";
        SourceHealthErrorText.Text = snapshot.SampleCount == 0
            ? "Error --"
            : $"Err {snapshot.ErrorRatePercent:0}% ({snapshot.SuccessCount}/{snapshot.SampleCount})";
        SourceHealthCfText.Text = snapshot.CloudflareLikelyRequired ? "CF likely" : "CF low";


        SourceHealthStateDot.SetResourceReference(
            Border.BackgroundProperty,
            snapshot.IsDegraded ? "ThemeStatusErrorBrush" : "ThemeStatusOkBrush");
    }

    private async Task<HomePayload> ApplyLatestFeedStateAsync(
        HomePayload payload,
        bool forceRefresh,
        CancellationToken cancellationToken,
        string? site = null,
        LatestBatchResult? prefetchedBatch = null,
        bool latestPrefetchAttempted = false)
    {
        var resolvedSite = string.IsNullOrWhiteSpace(site) ? _currentSite : site;
        if (_isSearchModeActive || string.Equals(resolvedSite, "all", StringComparison.OrdinalIgnoreCase))
        {
            return payload;
        }

        if (!forceRefresh &&
            _latestFeedStates.TryGetValue(resolvedSite, out var warmState) &&
            warmState.Cards.Count > 0 &&
            DateTime.UtcNow - warmState.LastUpdatedUtc <= LatestFeedReuseTtl)
        {
            if (!warmState.PaginationInitialized)
            {
                _ = EnsureLatestFeedPaginationInitializedAsync(resolvedSite);
            }

            return new HomePayload
            {
                Updated = warmState.Cards,
                Popular = payload.Popular,
            };
        }

        try
        {
            if (latestPrefetchAttempted && prefetchedBatch is null)
            {
                return payload;
            }

            LatestBatchResult batch;
            if (prefetchedBatch is not null && !forceRefresh)
            {
                batch = prefetchedBatch;
            }
            else
            {
                batch = await TrackSourceOperationAsync(
                    resolvedSite,
                    token => _scraperService.GetLatestBatchAsync(resolvedSite, 0, LatestBatchSize, token, forceRefresh),
                    cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return payload;
            }

            if (batch.Cards.Count == 0)
            {
                _latestFeedStates.Remove(resolvedSite);
                return payload;
            }

            var state = new LatestFeedState();


            state.TryAddCards(batch.Cards);
            state.NextOffset = batch.NextOffset;
            state.HasMore = batch.HasMore;
            state.PaginationInitialized = true;
            state.LastUpdatedUtc = DateTime.UtcNow;
            _latestFeedStates[resolvedSite] = state;

            return new HomePayload
            {
                Updated = state.Cards,
                Popular = payload.Popular,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _latestFeedStates.Remove(resolvedSite);
            return payload;
        }
    }

    private async Task EnsureLatestFeedPaginationInitializedAsync(string site)
    {
        if (string.IsNullOrWhiteSpace(site)
            || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase)
            || !_latestFeedStates.TryGetValue(site, out var state)
            || state.PaginationInitialized
            || !_latestPaginationInitInFlight.Add(site))
        {
            return;
        }

        var loadVersionAtStart = _loadVersion;
        var siteAtStart = site;
        try
        {
            var ct = _sourceRefreshCts?.Token ?? CancellationToken.None;
            var batch = await _scraperService.GetLatestBatchAsync(site, 0, LatestBatchSize, ct);
            if (ct.IsCancellationRequested
                || loadVersionAtStart != _loadVersion
                || !string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase)
                || !_latestFeedStates.TryGetValue(site, out state))
            {
                return;
            }


            if (batch.Cards.Count > 0)
            {
                var confirmedState = new LatestFeedState();
                confirmedState.TryAddCards(batch.Cards);
                confirmedState.NextOffset = batch.NextOffset;
                confirmedState.HasMore = batch.HasMore;
                confirmedState.PaginationInitialized = true;
                confirmedState.LastUpdatedUtc = DateTime.UtcNow;
                _latestFeedStates[site] = confirmedState;
                state = confirmedState;
            }
            else
            {
                state.NextOffset = 0;
                state.HasMore = false;
                state.PaginationInitialized = true;
                state.LastUpdatedUtc = DateTime.UtcNow;
            }

            if (string.Equals(site, _currentSite, StringComparison.OrdinalIgnoreCase)
                && !_isSearchModeActive
                && !_isBookmarksDashboardActive)
            {
                _currentPayload = new HomePayload
                {
                    Updated = state.Cards,
                    Popular = _currentPayload?.Popular ?? [],
                };
                _homePayload = _currentPayload;
                RememberCurrentSourcePayload(_currentPayload);


                if (!DoRenderedLatestKeysMatch(state.Cards))
                {
                    await RenderLatestCardsAsync(state.Cards, loadVersionAtStart, append: false, animateRows: false);
                }

                if (loadVersionAtStart != _loadVersion
                    || !string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                RefreshLatestLoadMoreButton();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("mainwindow", $"EnsureLatestFeedPaginationInitializedAsync failed for {site}: {ex.Message}");
        }
        finally
        {
            _latestPaginationInitInFlight.Remove(site);
        }
    }


    private bool DoRenderedLatestKeysMatch(IReadOnlyList<MangaCard> cards)
    {
        var renderedKeys = new List<string>(cards.Count + 4);
        foreach (var item in _latestItems)
        {
            if (item is not Grid row || !IsLatestHomeCardRow(row))
            {
                continue;
            }

            foreach (UIElement child in row.Children)
            {
                if (child is FrameworkElement { Tag: MangaCard card })
                {
                    renderedKeys.Add(BuildCardKey(card));
                }
            }
        }

        if (renderedKeys.Count != cards.Count)
        {
            return false;
        }

        for (var i = 0; i < cards.Count; i++)
        {
            if (!string.Equals(renderedKeys[i], BuildCardKey(cards[i]), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private async void OnLatestLoadMoreClick(object sender, RoutedEventArgs e)
    {
        try { await LoadMoreLatestBatchAsync(); }
        catch (Exception ex) { AppLogger.Error("mainwindow", "OnLatestLoadMoreClick failed.", ex); }
    }

    private void OnLatestListLoaded(object sender, RoutedEventArgs e)
    {
        AttachLatestPanelScrollViewer();
        LatestPanel.ItemContainerGenerator.StatusChanged -= OnLatestPanelContainerStatusChanged;
        LatestPanel.ItemContainerGenerator.StatusChanged += OnLatestPanelContainerStatusChanged;
    }

    private void OnPopularListLoaded(object sender, RoutedEventArgs e)
    {
        AttachPopularPanelScrollViewer();
        PopularPanel.ItemContainerGenerator.StatusChanged -= OnPopularPanelContainerStatusChanged;
        PopularPanel.ItemContainerGenerator.StatusChanged += OnPopularPanelContainerStatusChanged;
    }

    private void OnLatestPanelContainerStatusChanged(object? sender, EventArgs e)
    {
        if (!IsHomeDashboardFeedContext())
        {
            return;
        }


        if (IsLatestScrollActive())
        {
            return;
        }

        if (LatestPanel.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated)
        {
            return;
        }

        ApplyLabelsToRealizedDashboardCardsFast(LatestPanel, BuildVisibleDashboardLabelsMap(LatestPanel, _latestPanelScrollViewer));
    }

    private void OnPopularPanelContainerStatusChanged(object? sender, EventArgs e)
    {
        if (!IsHomeDashboardFeedContext())
        {
            return;
        }


        if (IsPopularScrollActive())
        {
            return;
        }

        if (PopularPanel.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated)
        {
            return;
        }

        ApplyLabelsToRealizedDashboardCardsFast(PopularPanel, BuildVisibleDashboardLabelsMap(PopularPanel, _popularPanelScrollViewer));
    }


    private void ApplyLabelsToRealizedDashboardCardsFast(ListBox listBox, IReadOnlyDictionary<string, string> labels)
    {
        if (labels.Count == 0 || listBox.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated)
        {
            return;
        }


        var host = SmoothScroll.FindDescendant<VirtualizingStackPanel>(listBox)
                   ?? SmoothScroll.FindDescendant<Panel>(listBox);
        if (host is null)
        {
            return;
        }

        foreach (UIElement child in host.Children)
        {
            if (child is not ListBoxItem { IsVisible: true } container)
            {
                continue;
            }

            var index = listBox.ItemContainerGenerator.IndexFromContainer(container);
            if (index < 0)
            {
                continue;
            }

            ApplyLabelForListBoxIndex(listBox, index, labels);
        }
    }

    private void ApplyLabelForListBoxIndex(ListBox listBox, int index, IReadOnlyDictionary<string, string> labels)
    {
        if (index < 0 || index >= listBox.Items.Count)
        {
            return;
        }

        var feedPrefix = ReferenceEquals(listBox, PopularPanel) ? "popular|" : "latest|";
        var item = listBox.Items[index];
        if (item is Grid rowGrid)
        {
            foreach (var child in rowGrid.Children)
            {
                if (child is Button { Tag: MangaCard card } button)
                {
                    ApplyCachedLatestChapterLabel(card, button, labels, feedPrefix);
                }
            }
        }
        else if (item is Button { Tag: MangaCard popularCard } popularButton)
        {
            ApplyCachedLatestChapterLabel(popularCard, popularButton, labels, feedPrefix);
        }
    }

    private void ApplyCachedLatestChapterLabel(
        MangaCard card,
        DependencyObject cardRoot,
        IReadOnlyDictionary<string, string> labels,
        string feedPrefix)
    {
        var key = BuildCardKey(card);
        if (!labels.TryGetValue(key, out var label))
        {
            return;
        }

        var formatted = FormatDashboardChapterLabel(label);

        if (!TryGetLatestChapterTextBlock(key, out var textBlock)
            || !IsVisualDescendantOf(textBlock, LatestPanel, PopularPanel))
        {


            textBlock = ReregisterRealizedChapterTextBlock(feedPrefix + key, cardRoot);
            if (textBlock is null)
            {
                return;
            }
        }

        textBlock.Text = formatted;
    }

    private bool TryGetLatestChapterTextBlock(string cardKey, [NotNullWhen(true)] out TextBlock? textBlock)
    {
        return _latestChapterTextBlocks.TryGetValue("latest|" + cardKey, out textBlock)
            || _latestChapterTextBlocks.TryGetValue("popular|" + cardKey, out textBlock);
    }

    private TextBlock? ReregisterRealizedChapterTextBlock(string dictKey, DependencyObject cardRoot)
    {
        if (_latestChapterTextBlocks.TryGetValue(dictKey, out var existing)
            && IsVisualDescendantOf(existing, LatestPanel, PopularPanel))
        {
            return existing;
        }

        var label = FindChapterLabelTextBlock(cardRoot);
        if (label is null)
        {
            return null;
        }

        _latestChapterTextBlocks[dictKey] = label;
        return label;
    }

    private static TextBlock? FindChapterLabelTextBlock(DependencyObject root)
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            if (current is TextBlock candidate
                && string.Equals(candidate.Tag as string, DashboardCardFactory.LatestChapterLabelTag, StringComparison.Ordinal))
            {
                return candidate;
            }

            var childCount = VisualTreeHelper.GetChildrenCount(current);
            for (var i = 0; i < childCount; i++)
            {
                pending.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
        }

        return null;
    }

    private void OnSeriesChapterListLoaded(object sender, RoutedEventArgs e)
    {
        AttachSeriesChapterScrollViewer();
    }


    private void OnSeriesChapterSkeletonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border border || border.Child is not Grid contentGrid)
        {
            return;
        }


        if (contentGrid.Tag is string tag && string.Equals(tag, "nf10-chapter-shimmer", StringComparison.Ordinal))
        {
            return;
        }

        contentGrid.Tag = "nf10-chapter-shimmer";
        contentGrid.ClipToBounds = true;

        var estimatedWidth = border.ActualWidth > 1 ? border.ActualWidth : 520;
        var shimmer = SkeletonShimmerAnimator.CreateSlidingOverlay(
            new CornerRadius(10), estimatedWidth, opacity: 0.50);
        Grid.SetColumnSpan(shimmer, Math.Max(1, contentGrid.ColumnDefinitions.Count));
        Grid.SetRowSpan(shimmer, Math.Max(1, contentGrid.RowDefinitions.Count));
        contentGrid.Children.Add(shimmer);
    }

    private int _latestScrollAttachRetryCount;
    private bool _latestScrollAttachRetryQueued;

    private void AttachLatestPanelScrollViewer()
    {
        if (_latestPanelScrollViewer is not null)
        {
            _latestPanelScrollViewer.ScrollChanged -= OnLatestScrollChanged;
            _latestPanelScrollViewer = null;
        }

        _latestPanelScrollViewer = SmoothScroll.FindDescendant<ScrollViewer>(LatestPanel);
        if (_latestPanelScrollViewer is null)
        {


            ScheduleLatestPanelScrollAttachRetry();
            return;
        }

        _latestScrollAttachRetryCount = 0;
        _latestPanelScrollViewer.ScrollChanged += OnLatestScrollChanged;
    }

    private void ScheduleLatestPanelScrollAttachRetry()
    {
        if (_latestScrollAttachRetryQueued || _latestScrollAttachRetryCount >= 6)
        {
            return;
        }

        _latestScrollAttachRetryQueued = true;
        _latestScrollAttachRetryCount++;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _latestScrollAttachRetryQueued = false;
            if (_latestPanelScrollViewer is not null)
            {
                _latestScrollAttachRetryCount = 0;
                return;
            }

            AttachLatestPanelScrollViewer();
        }), DispatcherPriority.ContextIdle);
    }

    private void AttachPopularPanelScrollViewer()
    {
        if (_popularPanelScrollViewer is not null)
        {
            _popularPanelScrollViewer.ScrollChanged -= OnPopularScrollChanged;
            _popularPanelScrollViewer = null;
        }

        _popularPanelScrollViewer = SmoothScroll.FindDescendant<ScrollViewer>(PopularPanel);
        if (_popularPanelScrollViewer is null)
        {

            return;
        }

        _popularPanelScrollViewer.ScrollChanged += OnPopularScrollChanged;
    }

    private void AttachSeriesChapterScrollViewer()
    {
        var previous = _seriesChapterScrollViewer;
        _seriesChapterScrollViewer = SmoothScroll.FindDescendant<ScrollViewer>(SeriesChapterListBox);
        if (_seriesChapterScrollViewer is null)
        {
            return;
        }


        if (!SmoothScroll.GetIsEnabled(_seriesChapterScrollViewer))
        {
            SmoothScroll.SetIsEnabled(_seriesChapterScrollViewer, true);
        }


        if (!ReferenceEquals(previous, _seriesChapterScrollViewer))
        {
            _seriesChapterScrollViewer.Focusable = true;
        }
    }

    private async Task LoadMoreLatestBatchAsync()
    {
        if (_latestLoadMoreInProgress)
        {
            return;
        }

        if (!IsHomeDashboardFeedContext())
        {
            return;
        }

        if (string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))
        {

            if (CanTouchUi())
            {
                StatusTextBlock.Text =
                    "Load more is available when a single source is selected (not All Sources).";
            }

            RefreshLatestLoadMoreButton();
            return;
        }

        if (!_latestFeedStates.TryGetValue(_currentSite, out var state) || !state.HasMore)
        {
            if (CanTouchUi())
            {
                StatusTextBlock.Text =
                    $"No more latest updates for {SiteNameHelper.FormatDisplayName(_currentSite)}.";
            }

            RefreshLatestLoadMoreButton();
            return;
        }

        if (state.Cards.Count >= MaxLatestFeedCards)
        {
            state.HasMore = false;
            RefreshLatestLoadMoreButton();
            return;
        }

        var siteAtStart = _currentSite;
        var loadVersionAtStart = _loadVersion;
        var offsetAtStart = state.NextOffset;

        _latestLoadMoreInProgress = true;
        RefreshLatestLoadMoreButton();
        StatusTextBlock.Text = $"Loading more latest updates from {SiteNameHelper.FormatDisplayName(siteAtStart)}...";

        var loadMoreCts = new CancellationTokenSource();
        UiCts.CancelAndReplace(ref _latestLoadMoreCts, loadMoreCts);
        var linkedTokens = new List<CancellationToken> { loadMoreCts.Token };
        if (_sourceRefreshCts is { IsCancellationRequested: false } sourceRefreshCts)
        {
            linkedTokens.Add(sourceRefreshCts.Token);
        }

        using var linkedLoadCts = CancellationTokenSource.CreateLinkedTokenSource(linkedTokens.ToArray());
        var loadMoreToken = linkedLoadCts.Token;

        var loadMoreSkeletons = InsertLatestLoadMoreSkeletonRows(3);

        try
        {
            var batch = await TrackSourceOperationAsync(
                siteAtStart,
                token => _scraperService.GetLatestBatchAsync(siteAtStart, offsetAtStart, LatestBatchSize, token),
                loadMoreToken);
            if (loadVersionAtStart != _loadVersion || !string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!_latestFeedStates.TryGetValue(siteAtStart, out state))
            {
                return;
            }

            var appended = new List<MangaCard>();
            foreach (var card in batch.Cards)
            {
                if (state.TryAddCard(card))
                {
                    appended.Add(card);
                }
            }

            var progressedOffset = batch.NextOffset > offsetAtStart
                ? batch.NextOffset
                : offsetAtStart + batch.Cards.Count;
            state.NextOffset = Math.Max(progressedOffset, offsetAtStart);

            var progressed = state.NextOffset > offsetAtStart;
            state.HasMore = batch.HasMore && progressed && state.Cards.Count < MaxLatestFeedCards;
            state.PaginationInitialized = true;
            state.LastUpdatedUtc = DateTime.UtcNow;

            if (appended.Count > 0)
            {

                KickoffAppendedCoverPrefetch(appended);
                await RenderLatestCardsAsync(appended, loadVersionAtStart, append: true, animateRows: false);
                if (loadVersionAtStart != _loadVersion || !string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                StatusTextBlock.Text = $"Loaded {appended.Count} more titles from {SiteNameHelper.FormatDisplayName(siteAtStart)}.";

                _currentPayload = new HomePayload
                {
                    Updated = state.Cards,
                    Popular = _currentPayload?.Popular ?? [],
                };
                _homePayload = _currentPayload;
                RememberCurrentSourcePayload(_currentPayload);
                ScheduleScrollCoverPrefetch();
            }
            else if (!state.HasMore)
            {
                StatusTextBlock.Text = $"No more latest updates available for {SiteNameHelper.FormatDisplayName(siteAtStart)}.";
            }
            else
            {
                StatusTextBlock.Text = $"No new titles in this batch from {SiteNameHelper.FormatDisplayName(siteAtStart)}. Scroll down and try again.";
            }
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            if (loadVersionAtStart == _loadVersion
                && string.Equals(siteAtStart, _currentSite, StringComparison.OrdinalIgnoreCase)
                && IsHomeDashboardFeedContext())
            {
                AppLogger.Error("dashboard.feeds", "Load more failed.", ex);
                StatusTextBlock.Text = $"Load more failed: {UiCopy.SanitizeDetail(ex.Message)}";
            }
        }
        finally
        {
            if (CanTouchUi())
            {
                foreach (var skeleton in loadMoreSkeletons)
                {
                    if (skeleton is UIElement uie) _latestItems.Remove(uie);
                }

                if (ReferenceEquals(_latestLoadMoreCts, loadMoreCts))
                {
                    _latestLoadMoreInProgress = false;
                    UiCts.CancelAndClear(ref _latestLoadMoreCts);
                    RefreshLatestLoadMoreButton();
                }
                ScheduleLatestScrollUiRefresh();
            }
        }
    }

    private List<object> InsertLatestLoadMoreSkeletonRows(int skeletonCount)
    {
        var columns = DashboardRenderer.GetLatestColumnCount(_isSearchModeActive);
        var rows = (skeletonCount + columns - 1) / columns;
        var created = new List<object>(rows);
        var insertIndex = _latestLoadMoreButton is not null
            ? _latestItems.IndexOf(_latestLoadMoreButton)
            : _latestItems.Count;
        if (insertIndex < 0)
        {
            insertIndex = _latestItems.Count;
        }

        for (var rowIndex = 0; rowIndex < rows; rowIndex++)
        {
            var row = DashboardCardFactory.CreateLatestRowGrid(columns);
            row.Tag = LatestSkeletonRowTag;

            for (var c = 0; c < columns; c++)
            {
                var skeletonIndex = (rowIndex * columns) + c;
                if (skeletonIndex >= skeletonCount)
                {
                    break;
                }

                var skeleton = DashboardCardFactory.CreateLatestSkeleton();
                Grid.SetColumn(skeleton, c * 2);
                row.Children.Add(skeleton);
            }

            _latestItems.Insert(insertIndex + rowIndex, row);
            created.Add(row);
        }

        return created;
    }


    private const double LatestRowContainerVerticalMargin = 4;

    private double GetLatestRowTrimmedLayoutHeight(Grid row)
    {


        if (LatestPanel.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement container
            && container.ActualHeight > 0)
        {
            return container.ActualHeight + container.Margin.Top + container.Margin.Bottom;
        }


        if (row.ActualHeight > 0)
        {
            return row.ActualHeight + row.Margin.Top + row.Margin.Bottom + LatestRowContainerVerticalMargin;
        }

        const double latestRowContentHeight = 104;
        return latestRowContentHeight + row.Margin.Top + row.Margin.Bottom + LatestRowContainerVerticalMargin;
    }

    private static bool IsLatestHomeCardRow(object item)
    {
        if (item is not Grid row)
        {
            return false;
        }

        if (row.Tag is string tag && string.Equals(tag, LatestSkeletonRowTag, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var child in row.Children)
        {
            if (child is FrameworkElement { Tag: MangaCard })
            {
                return true;
            }
        }

        return false;
    }

    private int CountLatestHomeCardRows()
    {
        var count = 0;
        foreach (var item in _latestItems)
        {
            if (IsLatestHomeCardRow(item))
            {
                count++;
            }
        }

        return count;
    }

    private static void CollectCardKeysFromLatestRow(Grid row, ICollection<string> keys)
    {
        foreach (var child in row.Children)
        {
            if (child is FrameworkElement { Tag: MangaCard card })
            {
                keys.Add(BuildCardKey(card));
            }
        }
    }

    private static void ReleaseCoverSourcesInElement(DependencyObject root)
    {
        if (root is Image image && image.Source is not null)
        {
            image.Source = null;
        }

        var childCount = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < childCount; i++)
        {
            ReleaseCoverSourcesInElement(VisualTreeHelper.GetChild(root, i));
        }
    }

    private static void ReleaseCoverSourcesInLatestRow(Grid row)
    {
        foreach (var child in row.Children)
        {
            if (child is DependencyObject dep)
            {
                ReleaseCoverSourcesInElement(dep);
            }
        }
    }

    private void PruneDetachedLatestRowLabelCaches(IEnumerable<string> cardKeys)
    {
        foreach (var key in cardKeys)
        {
            _latestChapterTextBlocks.Remove("latest|" + key);
        }
    }

    private void RemoveDashboardChapterTextBlocksWithPrefix(string prefix)
    {
        var staleKeys = _latestChapterTextBlocks.Keys
            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in staleKeys)
        {
            _latestChapterTextBlocks.Remove(key);
        }
    }

    private void TrimExcessLatestPanelRowsIfNeeded()
    {
        if (!IsHomeDashboardFeedContext() || _isSearchModeActive)
        {
            return;
        }

        var scrollViewer = _latestPanelScrollViewer ?? SmoothScroll.FindDescendant<ScrollViewer>(LatestPanel);
        if (scrollViewer is null)
        {
            return;
        }


        if (scrollViewer.VerticalOffset < scrollViewer.ViewportHeight * 1.5)
        {
            return;
        }

        var cardRowCount = CountLatestHomeCardRows();
        if (cardRowCount <= MaxLatestRenderedRows)
        {
            return;
        }

        var rowsToTrim = Math.Min(LatestPanelTrimBatchRows, cardRowCount - MaxLatestRenderedRows);
        var trimmedScrollHeight = 0.0;
        var trimmedKeys = new List<string>(rowsToTrim * 2);

        for (var i = 0; i < _latestItems.Count && rowsToTrim > 0;)
        {
            var item = _latestItems[i];
            if (!IsLatestHomeCardRow(item))
            {
                i++;
                continue;
            }

            if (item is Grid row)
            {
                CollectCardKeysFromLatestRow(row, trimmedKeys);
                ReleaseCoverSourcesInLatestRow(row);
                trimmedScrollHeight += GetLatestRowTrimmedLayoutHeight(row);
            }

            _latestItems.RemoveAt(i);
            rowsToTrim--;
            _latestRenderedRowCount = Math.Max(0, _latestRenderedRowCount - 1);
        }

        if (trimmedKeys.Count > 0)
        {
            PruneDetachedLatestRowLabelCaches(trimmedKeys);
        }

        if (trimmedScrollHeight > 0)
        {
            var newOffset = Math.Max(0, scrollViewer.VerticalOffset - trimmedScrollHeight);
            SmoothScroll.ForceOffset(scrollViewer, newOffset);
        }
    }

    private bool _latestTrimQueued;
    private DateTime _latestLastScrollChangeUtc = DateTime.MinValue;
    private DateTime _popularLastScrollChangeUtc = DateTime.MinValue;
    private DispatcherTimer? _latestScrollSettleTimer;
    private DispatcherTimer? _popularScrollSettleTimer;

    private bool IsLatestScrollActive()
    {
        if (_latestPanelScrollViewer is not null && SmoothScroll.IsAnimating(_latestPanelScrollViewer))
        {
            return true;
        }

        return (DateTime.UtcNow - _latestLastScrollChangeUtc).TotalMilliseconds < 180;
    }

    private bool IsPopularScrollActive()
    {
        if (_popularPanelScrollViewer is not null && SmoothScroll.IsAnimating(_popularPanelScrollViewer))
        {
            return true;
        }

        return (DateTime.UtcNow - _popularLastScrollChangeUtc).TotalMilliseconds < 180;
    }

    private bool IsDashboardScrollActive() => IsLatestScrollActive() || IsPopularScrollActive();

    private void ArmLatestScrollSettleTimer()
    {
        if (_latestScrollSettleTimer is null)
        {
            _latestScrollSettleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(180),
            };
            _latestScrollSettleTimer.Tick += OnLatestScrollSettleTick;
        }

        _latestScrollSettleTimer.Stop();
        _latestScrollSettleTimer.Start();
    }

    private void ArmPopularScrollSettleTimer()
    {
        if (_popularScrollSettleTimer is null)
        {
            _popularScrollSettleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(180),
            };
            _popularScrollSettleTimer.Tick += OnPopularScrollSettleTick;
        }

        _popularScrollSettleTimer.Stop();
        _popularScrollSettleTimer.Start();
    }


    private Dictionary<string, string> BuildVisibleDashboardLabelsMap(ListBox listBox, ScrollViewer? scrollViewer)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_latestChapterByCardKey.IsEmpty
            || listBox.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated)
        {
            return map;
        }

        var host = SmoothScroll.FindDescendant<VirtualizingStackPanel>(listBox)
            ?? SmoothScroll.FindDescendant<Panel>(listBox);
        if (host is null)
        {
            return map;
        }

        foreach (UIElement child in host.Children)
        {
            if (child is not ListBoxItem { IsVisible: true } container)
            {
                continue;
            }

            if (!IsContainerWithinViewport(container, scrollViewer))
            {
                continue;
            }

            var index = listBox.ItemContainerGenerator.IndexFromContainer(container);
            if (index < 0 || index >= listBox.Items.Count)
            {
                continue;
            }

            CollectVisibleDashboardLabels(listBox.Items[index], map);
        }

        return map;
    }

    private static bool IsContainerWithinViewport(ListBoxItem container, ScrollViewer? scrollViewer)
    {
        if (scrollViewer is null)
        {
            return true;
        }

        try
        {
            var height = container.RenderSize.Height > 0 ? container.RenderSize.Height : container.ActualHeight;
            if (height <= 0)
            {
                return true;
            }

            var top = container.TransformToAncestor(scrollViewer).Transform(new Point(0, 0)).Y;
            return top + height >= 0 && top <= scrollViewer.ViewportHeight;
        }
        catch
        {
            return true;
        }
    }

    private void CollectVisibleDashboardLabels(object item, Dictionary<string, string> map)
    {
        if (item is Grid rowGrid)
        {
            foreach (var child in rowGrid.Children)
            {
                if (child is Button { Tag: MangaCard card })
                {
                    AddVisibleDashboardLabel(card, map);
                }
            }
        }
        else if (item is Button { Tag: MangaCard popularCard })
        {
            AddVisibleDashboardLabel(popularCard, map);
        }
    }

    private void AddVisibleDashboardLabel(MangaCard card, Dictionary<string, string> map)
    {
        var key = BuildCardKey(card);
        if (_latestChapterByCardKey.TryGetValue(key, out var label))
        {
            map[key] = label;
        }
    }

    private void OnLatestScrollSettleTick(object? sender, EventArgs e)
    {
        _latestScrollSettleTimer?.Stop();
        if (_isWindowClosed)
        {
            return;
        }

        if (IsLatestScrollActive())
        {
            ArmLatestScrollSettleTimer();
            return;
        }

        if (_latestShimmersPausedForScroll)
        {
            SkeletonShimmerAnimator.ResumeAllActiveShimmers();
            _latestShimmersPausedForScroll = false;
        }

        if (IsHomeDashboardFeedContext())
        {
            ApplyLabelsToRealizedDashboardCardsFast(LatestPanel, BuildVisibleDashboardLabelsMap(LatestPanel, _latestPanelScrollViewer));
        }

        ScheduleLatestPanelTrim();
    }

    private void OnPopularScrollSettleTick(object? sender, EventArgs e)
    {
        _popularScrollSettleTimer?.Stop();
        if (_isWindowClosed)
        {
            return;
        }

        if (IsPopularScrollActive())
        {
            ArmPopularScrollSettleTimer();
            return;
        }

        if (_popularShimmersPausedForScroll)
        {
            SkeletonShimmerAnimator.ResumeAllActiveShimmers();
            _popularShimmersPausedForScroll = false;
        }

        if (IsHomeDashboardFeedContext())
        {
            ApplyLabelsToRealizedDashboardCardsFast(PopularPanel, BuildVisibleDashboardLabelsMap(PopularPanel, _popularPanelScrollViewer));
        }
    }

    private void ScheduleLatestPanelTrim()
    {
        if (_latestTrimQueued || _latestLoadMoreInProgress)
        {
            return;
        }

        if (_latestPanelScrollViewer is not null && SmoothScroll.IsAnimating(_latestPanelScrollViewer))
        {
            return;
        }

        _latestTrimQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _latestTrimQueued = false;
            TrimExcessLatestPanelRowsIfNeeded();
        }, DispatcherPriority.ContextIdle);
    }

    private void OnLatestScrollChanged(object sender, ScrollChangedEventArgs e)
    {


        if (Math.Abs(e.VerticalChange) > 0.5)
        {
            _latestLastScrollChangeUtc = DateTime.UtcNow;
            if (!_latestShimmersPausedForScroll)
            {
                SkeletonShimmerAnimator.PauseAllActiveShimmers();
                _latestShimmersPausedForScroll = true;
            }

            ArmLatestScrollSettleTimer();
        }

        ScheduleLatestScrollUiRefresh();
        if (Math.Abs(e.VerticalChange) > 12.0 || Math.Abs(e.ExtentHeightChange) > 12.0)
        {
            ScheduleScrollCoverPrefetch();
        }

    }

    private void OnPopularScrollChanged(object sender, ScrollChangedEventArgs e)
    {


        if (Math.Abs(e.VerticalChange) > 0.5)
        {
            _popularLastScrollChangeUtc = DateTime.UtcNow;
            if (!_popularShimmersPausedForScroll)
            {
                SkeletonShimmerAnimator.PauseAllActiveShimmers();
                _popularShimmersPausedForScroll = true;
            }

            ArmPopularScrollSettleTimer();
        }

        SchedulePopularScrollUiRefresh();
        if (Math.Abs(e.VerticalChange) > 12.0 || Math.Abs(e.ExtentHeightChange) > 12.0)
        {
            ScheduleScrollCoverPrefetch();
        }
    }

    private void ScheduleLatestScrollUiRefresh()
    {


        if (!IsHomeDashboardFeedContext() && !_isSearchModeActive)
        {
            return;
        }

        if (_latestScrollUiRefreshQueued)
        {
            return;
        }

        _latestScrollUiRefreshQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _latestScrollUiRefreshQueued = false;
            UpdateLatestScrollProgressIndicator();
            UpdateLatestBackToTopButtonVisibility();
            if (IsHomeDashboardFeedContext())
            {
                UpdateLatestLoadMoreButtonBottomHint();

            }
        }), DispatcherPriority.Background);
    }

    private void SchedulePopularScrollUiRefresh()
    {
        if (PopularSectionBorder.Visibility != Visibility.Visible)
        {
            return;
        }

        if (_popularScrollUiRefreshQueued)
        {
            return;
        }

        _popularScrollUiRefreshQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _popularScrollUiRefreshQueued = false;
            UpdatePopularScrollProgressIndicator();
        }), DispatcherPriority.Background);
    }

    private void UpdateLatestScrollProgressIndicator()
    {
        UpdateScrollProgressIndicator(_latestPanelScrollViewer, LatestScrollProgressTrack, LatestScrollProgressFill);
    }

    private void UpdatePopularScrollProgressIndicator()
    {
        UpdateScrollProgressIndicator(_popularPanelScrollViewer, PopularScrollProgressTrack, PopularScrollProgressFill);
    }

    private static void UpdateScrollProgressIndicator(ScrollViewer? scrollViewer, FrameworkElement? track, FrameworkElement? fill)
    {
        if (track is null || fill is null)
        {
            return;
        }

        var ratio = 0.0;
        if (scrollViewer is not null)
        {
            var extent = scrollViewer.ExtentHeight;
            var viewport = scrollViewer.ViewportHeight;
            if (extent <= viewport)
            {
                ratio = 1.0;
            }
            else
            {
                var scrollable = extent - viewport;
                var minimumRatio = track.ActualWidth > 0
                    ? Math.Min(1.0, 18.0 / track.ActualWidth)
                    : 0.0;
                ratio = Math.Max(minimumRatio, Math.Clamp(scrollViewer.VerticalOffset / scrollable, 0, 1));
            }
        }


        if (!double.IsNaN(fill.Width))
        {
            fill.BeginAnimation(FrameworkElement.WidthProperty, null);
            fill.Width = double.NaN;
        }

        fill.HorizontalAlignment = HorizontalAlignment.Stretch;
        fill.RenderTransformOrigin = new Point(0, 0.5);
        if (fill.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            fill.RenderTransform = scale;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.ScaleX = ratio;
        scale.ScaleY = 1;
    }

    private bool ShouldShowLatestBackToTopButton()
    {
        if (_isBookmarksDashboardActive
            || _isSearchModeActive
            || _dashboardSection != DashboardSectionMode.Home
            || SeriesScrollViewer.Visibility == Visibility.Visible
            || DashboardGrid.Visibility != Visibility.Visible)
        {
            return false;
        }

        return (_latestPanelScrollViewer?.VerticalOffset ?? 0) > 320;
    }

    private void UpdateLatestBackToTopButtonVisibility()
    {
        var shouldShow = ShouldShowLatestBackToTopButton();

        var (scale, translate) = EnsureScaleAndTranslateTransform(LatestBackToTopButton);

        if (shouldShow == _latestBackToTopTargetVisible)
        {
            return;
        }

        _latestBackToTopTargetVisible = shouldShow;
        var animationVersion = ++_latestBackToTopAnimationVersion;
        var animate = ShouldRunDecorativeAnimations;
        var wasVisible = LatestBackToTopButton.Visibility == Visibility.Visible;


        var currentOpacity = LatestBackToTopButton.Opacity;
        var currentScale = scale.ScaleX;
        var currentTranslateY = translate.Y;
        LatestBackToTopButton.BeginAnimation(OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        LatestBackToTopButton.Opacity = currentOpacity;
        scale.ScaleX = currentScale;
        scale.ScaleY = currentScale;
        translate.Y = currentTranslateY;

        if (shouldShow)
        {
            LatestBackToTopButton.IsHitTestVisible = true;
            LatestBackToTopButton.Visibility = Visibility.Visible;

            if (!animate)
            {
                LatestBackToTopButton.Opacity = 1;
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                translate.Y = 0;
                return;
            }

            var fromOpacity = wasVisible ? currentOpacity : 0;
            var fromScale = wasVisible ? currentScale : 0.9;
            var fromTranslateY = wasVisible ? currentTranslateY : 8;
            LatestBackToTopButton.Opacity = fromOpacity;
            scale.ScaleX = fromScale;
            scale.ScaleY = fromScale;
            translate.Y = fromTranslateY;

            var show = new DoubleAnimation(fromOpacity, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            var pop = new DoubleAnimation(fromScale, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            var slide = new DoubleAnimation(fromTranslateY, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            LatestBackToTopButton.BeginAnimation(UIElement.OpacityProperty, show, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop.Clone(), HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            LatestBackToTopButton.IsHitTestVisible = false;

            if (!animate)
            {
                LatestBackToTopButton.Opacity = 0;
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                translate.Y = 0;
                LatestBackToTopButton.Visibility = Visibility.Collapsed;
                return;
            }

            var hide = new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            var shrink = new DoubleAnimation(currentScale, 0.92, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            var slide = new DoubleAnimation(currentTranslateY, 8, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            hide.Completed += (_, _) =>
            {
                if (animationVersion != _latestBackToTopAnimationVersion)
                {
                    return;
                }

                LatestBackToTopButton.Visibility = Visibility.Collapsed;
            };
            LatestBackToTopButton.BeginAnimation(UIElement.OpacityProperty, hide, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink.Clone(), HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private ScrollViewer? ResolveLatestPanelScrollViewer()
    {
        if (_latestPanelScrollViewer is not null)
        {
            return _latestPanelScrollViewer;
        }

        AttachLatestPanelScrollViewer();
        return _latestPanelScrollViewer;
    }

    private void OnLatestBackToTopClick(object sender, RoutedEventArgs e)
    {
        var scrollViewer = ResolveLatestPanelScrollViewer();
        if (scrollViewer is null)
        {
            return;
        }

        AnimateLatestBackToTopButtonClick();
        ScrollToVerticalOffsetImmediate(scrollViewer, 0);
    }

    private static void ScrollToVerticalOffsetImmediate(ScrollViewer scrollViewer, double targetOffset)
    {
        SmoothScroll.ForceOffset(scrollViewer, targetOffset);
    }

    private static void ScrollToHorizontalOffsetImmediate(ScrollViewer scrollViewer, double targetOffset)
    {
        SmoothScroll.ForceOffset(scrollViewer, scrollViewer.VerticalOffset, targetOffset);
    }


    private async Task RenderHeroCardsAsync(
        IReadOnlyList<MangaCard> cards,
        int expectedVersion,
        int visualIndexStart,
        bool animate,
        CancellationToken cancellationToken = default,
        bool clearExisting = true)
    {
        if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (clearExisting)
        {
            HeroRailPanel.Children.Clear();
        }

        var yieldInterval = animate ? HeroRenderYieldIntervalAnimated : HeroRenderYieldIntervalInitial;
        BeginHeroRailPopulate();
        try
        {
            for (var i = 0; i < cards.Count; i++)
            {
                if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var heroItem = _dashboardRenderer.CreateHeroItem(
                    cards[i],
                    CreateHeroPosterImage,
                    OpenSeriesAsync,
                    SetHeroBackdrop,
                    static (el, scale) => AttachHoverScaleAnimation(el, scale, enableHoverShadow: false),
                    PrefetchSeriesDataForCard);

                HeroRailPanel.Children.Add(heroItem);
                if (animate)
                {
                    AnimateHeroItemEntry(heroItem, visualIndexStart + i);
                }

                if ((i + 1) % yieldInterval == 0)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            EndHeroRailPopulate();
        }
    }

    private async Task RenderPopularCardsAsync(
        IReadOnlyList<MangaCard> cards,
        int expectedVersion,
        int startingRank,
        int visualIndexStart,
        bool animate,
        CancellationToken cancellationToken = default,
        bool clearExisting = true,
        bool hydrateLatestLabels = true)
    {
        if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (clearExisting)
        {
            _popularItems.Clear();


            RemoveDashboardChapterTextBlocksWithPrefix("popular|");
            ScrollViewer.SetVerticalScrollBarVisibility(PopularPanel, ScrollBarVisibility.Auto);
        }

        var cardsForLabels = new List<MangaCard>();

        for (var i = 0; i < cards.Count; i++)
        {
            if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var card = cards[i];
            var cardKey = BuildCardKey(card);
            _latestChapterByCardKey.TryGetValue(cardKey, out var pCachedChapter);

            var popularItem = _dashboardRenderer.CreatePopularItem(
                startingRank + i,
                card,
                SiteNameHelper.FormatDisplayName(card.Source),
                pCachedChapter,
                CreateListThumbPosterImage,
                OpenSeriesAsync,
                static (el, scale) => AttachHoverScaleAnimation(el, scale, enableHoverShadow: false),
                AttachButtonRipple,
                CreateSweepOverlay,
                AttachOverlaySweep,
                tb =>
                {
                    if (!string.IsNullOrWhiteSpace(pCachedChapter))
                    {
                        tb.Text = FormatDashboardChapterLabel(pCachedChapter);
                    }
                    _latestChapterTextBlocks["popular|" + cardKey] = tb;
                },
                PrefetchSeriesDataForCard);

            cardsForLabels.Add(card);
            _popularItems.Add(popularItem);
            if (animate)
            {
                AnimatePopularItemEntry(popularItem, visualIndexStart + i);
            }

            if ((i + 1) % DashboardRenderYieldInterval == 0)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        if (cancellationToken.IsCancellationRequested || expectedVersion != _loadVersion)
        {
            return;
        }


        if (hydrateLatestLabels && cardsForLabels.Count > 0
            && !TryAccumulateDashboardLabelCards(cardsForLabels, expectedVersion))
        {
            _ = PopulateLatestChapterLabelsAsync(cardsForLabels, expectedVersion);
        }

        if (animate && cards.Count > 0 && expectedVersion == _loadVersion)
        {
            AnimatePopularHeaderUnderlineSweep();
        }

        if (_currentAnimeAudioFilter != AnimeAudioFilter.All)
        {
            ApplyCurrentAnimeAudioFilter();
        }
    }

    private async Task RenderLatestCardsAsync(
        IReadOnlyList<MangaCard> cards,
        int expectedVersion,
        bool append,
        IReadOnlyList<DashboardLatestRowPlan>? prebuiltRows = null,
        bool animateRows = true,
        bool hydrateLatestLabels = true,
        CancellationToken cancellationToken = default)
    {
        if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        double? prevMaxForAdjust = null;
        if (append && _latestPanelScrollViewer != null)
        {
            prevMaxForAdjust = _latestPanelScrollViewer.ScrollableHeight;
        }

        if (!append)
        {
            RemoveLatestLoadMoreButton();
            if (_latestItems.Count > 0)
            {


                _latestItems.Clear();
            }


            RemoveDashboardChapterTextBlocksWithPrefix("latest|");
            _latestRenderedRowCount = 0;
            ScrollViewer.SetVerticalScrollBarVisibility(LatestPanel, ScrollBarVisibility.Auto);
        }


        var insertAt = ResolveLatestCardInsertIndex();

        var firstRowIndex = append ? _latestRenderedRowCount : 0;
        var cardsForLabels = new List<MangaCard>();
        var cols = DashboardRenderer.GetLatestColumnCount(_isSearchModeActive);
        var continueMap = GetDashboardContinueMapForRender(cards, expectedVersion);

        var cardsToRender = cards.ToList();
        if (append && insertAt > 0 && _latestItems[insertAt - 1] is Grid existingRow && IsLatestHomeCardRow(existingRow))
        {
            var existingCardsCount = 0;
            foreach (UIElement child in existingRow.Children)
            {
                if (child is FrameworkElement { Tag: MangaCard })
                {
                    existingCardsCount++;
                }
            }

            while (existingCardsCount < cols && cardsToRender.Count > 0)
            {
                var card = cardsToRender[0];
                cardsToRender.RemoveAt(0);
                var cardKey = BuildCardKey(card);
                _latestChapterByCardKey.TryGetValue(cardKey, out var cachedChapter);
                string? continueLabel = null;
                var hasReadProgress = continueMap is not null && continueMap.TryGetValue(cardKey, out continueLabel);

                existingRow.Children.Add(_dashboardRenderer.CreateLatestCard(
                    card,
                    existingCardsCount * 2,
                    _isSearchModeActive,
                    SiteNameHelper.FormatDisplayName(card.Source),
                    hasReadProgress,
                    continueLabel,
                    cachedChapter,
                    CreateLatestThumbPosterImage,
                    c => OpenSeriesAsync(c),
                    static (el, scale) => AttachHoverScaleAnimation(el, scale, enableHoverShadow: false),
                    AttachButtonRipple,
                    CreateSweepOverlay,
                    AttachOverlaySweep,
                    textBlock =>
                    {
                        _latestChapterTextBlocks["latest|" + cardKey] = textBlock;
                    },
                    PrefetchSeriesDataForCard));

                cardsForLabels.Add(card);
                existingCardsCount++;
            }
        }

        var rowPlans = prebuiltRows ?? _dashboardRenderer.BuildLatestRows(cardsToRender, _isSearchModeActive);
        var shouldAnimateRows = animateRows && (!append || rowPlans.Count <= 8);

        var builtRows = new List<UIElement>(rowPlans.Count);

        for (var rowIndex = 0; rowIndex < rowPlans.Count; rowIndex++)
        {
            if (expectedVersion != _loadVersion || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var row = DashboardCardFactory.CreateLatestRowGrid(cols);

            for (var c = 0; c < cols; c++)
            {
                if (c < rowPlans[rowIndex].Cards.Count)
                {
                    var card = rowPlans[rowIndex].Cards[c];
                    var cardKey = BuildCardKey(card);
                    _latestChapterByCardKey.TryGetValue(cardKey, out var cachedChapter);
                    string? continueLabel = null;
                    var hasReadProgress = continueMap is not null && continueMap.TryGetValue(cardKey, out continueLabel);

                    var latestCard = _dashboardRenderer.CreateLatestCard(
                        card,
                        c * 2,
                        _isSearchModeActive,
                        SiteNameHelper.FormatDisplayName(card.Source),
                        hasReadProgress,
                        continueLabel,
                        cachedChapter,
                        CreateLatestThumbPosterImage,
                        c => OpenSeriesAsync(c),
                        static (el, scale) => AttachHoverScaleAnimation(el, scale, enableHoverShadow: false),
                        AttachButtonRipple,
                        CreateSweepOverlay,
                        AttachOverlaySweep,
                        textBlock =>
                        {
                            _latestChapterTextBlocks["latest|" + cardKey] = textBlock;
                        },
                        PrefetchSeriesDataForCard);

                    row.Children.Add(latestCard);

                    cardsForLabels.Add(card);
                }
            }

            builtRows.Add(row);

            if ((rowIndex + 1) % DashboardRenderYieldInterval == 0)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (cancellationToken.IsCancellationRequested || expectedVersion != _loadVersion)
                {
                    return;
                }
            }
        }

        if (cancellationToken.IsCancellationRequested || expectedVersion != _loadVersion)
        {
            return;
        }


        if (append)
        {
            for (var insertIndex = 0; insertIndex < builtRows.Count; insertIndex++)
            {
                _latestItems.Insert(insertAt + insertIndex, builtRows[insertIndex]);
            }
        }
        else
        {
            _latestItems.InsertRange(insertAt, builtRows);
        }
        for (var animateIndex = 0; animateIndex < builtRows.Count; animateIndex++)
        {
            if (shouldAnimateRows)
            {
                AnimateLatestRowEntry(builtRows[animateIndex], firstRowIndex + animateIndex);
            }
            else
            {
                builtRows[animateIndex].Opacity = 1;
            }
        }

        if (append && prevMaxForAdjust.HasValue && _latestPanelScrollViewer != null)
        {
            var sv = _latestPanelScrollViewer;
            var oldMax = prevMaxForAdjust.Value;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                try
                {
                    if (_isWindowClosed || sv is null)
                    {
                        return;
                    }

                    SmoothScroll.AdjustTargetForExtentGrowth(sv, oldMax, sv.ScrollableHeight);
                }
                catch { }
            });
        }

        _latestRenderedRowCount = firstRowIndex + rowPlans.Count;


        if (hydrateLatestLabels && cardsForLabels.Count > 0
            && !TryAccumulateDashboardLabelCards(cardsForLabels, expectedVersion))
        {
            _ = PopulateLatestChapterLabelsAsync(cardsForLabels, expectedVersion);
        }

        ResolveLatestPanelScrollViewer();

        RefreshLatestLoadMoreButton();

        if (_currentAnimeAudioFilter != AnimeAudioFilter.All)
        {
            ApplyCurrentAnimeAudioFilter();
        }
    }


    private int ResolveLatestCardInsertIndex()
    {
        if (_latestLoadMoreButton is null)
        {
            return _latestItems.Count;
        }

        var idx = _latestItems.IndexOf(_latestLoadMoreButton);
        return idx >= 0 ? idx : _latestItems.Count;
    }

    private void RefreshLatestLoadMoreButton()
    {
        if (_isSearchModeActive || _isBookmarksDashboardActive || string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))
        {
            RemoveLatestLoadMoreButton();
            return;
        }


        var hasState = _latestFeedStates.TryGetValue(_currentSite, out var state);
        var atCap = hasState && state!.Cards.Count >= MaxLatestFeedCards;


        var paginationPending = hasState && !state!.PaginationInitialized;
        var exhausted = hasState && state!.PaginationInitialized && !state.HasMore;
        var hasVisibleLatest = CountLatestHomeCardRows() > 0
            || (hasState && state!.Cards.Count > 0);

        if (!hasVisibleLatest || paginationPending || exhausted || atCap)
        {
            RemoveLatestLoadMoreButton();
            return;
        }

        if (_latestLoadMoreButton is not null)
        {

            var currentIndex = _latestItems.IndexOf(_latestLoadMoreButton);
            if (currentIndex >= 0 && currentIndex != _latestItems.Count - 1)
            {
                _latestItems.Move(currentIndex, _latestItems.Count - 1);
            }

            UpdateLatestLoadMoreButtonState(_latestLoadMoreButton);
            return;
        }

        var loadMoreButton = new Button
        {
            Style = (Style)FindResource("LatestAuxActionButtonStyle"),
            Content = BuildLatestLoadMoreButtonContent(_latestLoadMoreInProgress),
            Margin = new Thickness(0, 14, 0, 24),
            Height = _latestLoadMoreInProgress ? 44 : 40,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = !_latestLoadMoreInProgress,
            Cursor = Cursors.Hand,
            ToolTip = "Load more latest updates",
        };

        if (_latestLoadMoreInProgress)
        {
            loadMoreButton.Opacity = 0.9;
        }

        AttachHoverScaleAnimation(loadMoreButton, 1.012);
        if (!_latestLoadMoreInProgress)
        {
            AttachButtonRipple(loadMoreButton);
        }
        loadMoreButton.Click += OnLatestLoadMoreClick;

        _latestLoadMoreButton = loadMoreButton;
        _latestItems.Add(loadMoreButton);
        AnimateLatestLoadMoreButtonEntry(loadMoreButton);
        UpdateLatestLoadMoreButtonBottomHint();
    }

    private void RemoveLatestLoadMoreButton()
    {
        if (_latestLoadMoreButton is not null)
        {
            _latestLoadMoreButton.Click -= OnLatestLoadMoreClick;
            _latestItems.Remove(_latestLoadMoreButton);
            _latestLoadMoreButton = null;
        }

        _latestLoadMoreBottomHintShown = false;
    }

    private void UpdateLatestLoadMoreButtonState(Button button)
    {
        button.Content = BuildLatestLoadMoreButtonContent(_latestLoadMoreInProgress);
        button.Height = _latestLoadMoreInProgress ? 42 : 38;
        button.IsEnabled = !_latestLoadMoreInProgress;
        button.Opacity = _latestLoadMoreInProgress ? 0.9 : 1.0;
        UpdateLatestLoadMoreButtonBottomHint();
    }

    private static object BuildLatestLoadMoreButtonContent(bool loading)
    {
        if (!loading)
        {
            var readyRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var loadMoreText = new TextBlock
            {
                Text = "Load More",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            loadMoreText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
            readyRow.Children.Add(loadMoreText);

            var arrowText = new TextBlock
            {
                Text = "  ↓",
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };
            arrowText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextC7C7C7Brush");
            readyRow.Children.Add(arrowText);

            return readyRow;
        }

        var loadingRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var loadingText = new TextBlock
        {
            Text = "Loading more",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        loadingText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        loadingRow.Children.Add(loadingText);

        var runDecorativeMotion = MainWindow.ShouldRunDecorativeAnimations;
        var progress = new ProgressBar
        {
            Width = 38,
            Height = 4,
            IsIndeterminate = runDecorativeMotion,
            Value = runDecorativeMotion ? 0 : 50,
            Opacity = runDecorativeMotion ? 1 : 0.65,
            VerticalAlignment = VerticalAlignment.Center,
        };
        progress.SetResourceReference(ProgressBar.ForegroundProperty, "ThemeTextC7C7C7Brush");
        progress.SetResourceReference(ProgressBar.BackgroundProperty, "ThemeBorder232323Brush");
        loadingRow.Children.Add(progress);

        return loadingRow;
    }

    private static void AnimateLatestLoadMoreButtonEntry(Button button)
    {
        button.BeginAnimation(OpacityProperty, null);
        if (!MainWindow.ShouldRunDecorativeAnimations)
        {
            button.Opacity = 1;
            return;
        }


        button.Opacity = 1;
        button.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void UpdateLatestLoadMoreButtonBottomHint()
    {
        var scrollViewer = _latestPanelScrollViewer;
        var loadMoreButton = _latestLoadMoreButton;

        if (scrollViewer is null || loadMoreButton is null || _latestLoadMoreInProgress)
        {
            _latestLoadMoreBottomHintShown = false;
            return;
        }

        if (!_latestFeedStates.TryGetValue(_currentSite, out var state) || !state.HasMore)
        {
            _latestLoadMoreBottomHintShown = false;
            return;
        }

        var remaining = scrollViewer.ScrollableHeight - scrollViewer.VerticalOffset;
        var threshold = Math.Max(140.0, scrollViewer.ViewportHeight * 0.25);
        var nearBottom = remaining <= threshold;

        if (nearBottom)
        {
            if (_latestLoadMoreBottomHintShown)
            {
                return;
            }

            _latestLoadMoreBottomHintShown = true;
            AnimateLatestLoadMoreBottomNudge(loadMoreButton);
            return;
        }

        if (remaining > threshold * 1.8)
        {
            _latestLoadMoreBottomHintShown = false;
        }
    }

    private static void AnimateLatestLoadMoreBottomNudge(Button button)
    {
        if (button.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            button.RenderTransformOrigin = new Point(0.5, 0.5);
            button.RenderTransform = scale;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        button.BeginAnimation(OpacityProperty, null);

        var pulse = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(280),
        };
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero), new CubicEase { EasingMode = EasingMode.EaseOut }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.025, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(280)), new CubicEase { EasingMode = EasingMode.EaseOut }));

        var opacityPulse = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(250),
        };
        opacityPulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opacityPulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.90, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opacityPulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250)), new CubicEase { EasingMode = EasingMode.EaseOut }));

        MainWindow.SafeBeginAnimation(scale, ScaleTransform.ScaleXProperty, pulse);
        MainWindow.SafeBeginAnimation(scale, ScaleTransform.ScaleYProperty, pulse.Clone());
        MainWindow.SafeBeginAnimation(button, UIElement.OpacityProperty, opacityPulse);
    }

    private UIElement CreateHeroPosterImage(string? imageUrl) =>
        CreatePosterVisual(
            imageUrl,
            includeGradientOverlay: false,
            fontSize: 10,
            decodePixelWidth: DashboardCardFactory.HeroCoverDecodePixelWidth);

    private UIElement CreatePosterImage(string? imageUrl, int? decodePixelWidth = null, bool includeGradientOverlay = true) =>
        CreatePosterVisual(
            imageUrl,
            includeGradientOverlay,
            fontSize: 10,
            decodePixelWidth: decodePixelWidth ?? DashboardCardFactory.CardCoverDecodePixelWidth);

    private UIElement CreateListThumbPosterImage(string? imageUrl) =>
        CreatePosterVisual(
            imageUrl,
            includeGradientOverlay: false,
            fontSize: 10,
            decodePixelWidth: DashboardCardFactory.ListThumbCoverDecodePixelWidth);

    private UIElement CreateLatestThumbPosterImage(string? imageUrl) =>
        CreatePosterVisual(
            imageUrl,
            includeGradientOverlay: false,
            fontSize: 10,
            decodePixelWidth: DashboardCardFactory.LatestThumbCoverDecodePixelWidth);

    private UIElement CreateCoverThumbnail(string? imageUrl) =>
        CreatePosterVisual(
            imageUrl,
            includeGradientOverlay: false,
            fontSize: 9,
            decodePixelWidth: DashboardCardFactory.ListThumbCoverDecodePixelWidth);

    private CancellationToken ResolveActiveCoverLoadToken()
    {
        if (_sourceRefreshCts is { IsCancellationRequested: false })
        {
            return _sourceRefreshCts.Token;
        }


        return CancellationToken.None;
    }

    private UIElement CreatePosterVisual(
        string? imageUrl,
        bool includeGradientOverlay,
        double fontSize,
        int? decodePixelWidth = null,
        CancellationToken ct = default)
    {
        var normalizedImageUrl = NormalizeCoverUrl(imageUrl);
        var missingCover = string.IsNullOrWhiteSpace(normalizedImageUrl);
        var grid = new Grid
        {
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            ClipToBounds = true,
        };
        grid.SetResourceReference(Panel.BackgroundProperty, "ThemeSurface141414Brush");

        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Fant);
        // Fant resamples on every scroll frame unless the scaled bitmap is kept.
        // Dashboard cards move many of these covers while the list is scrolling.
        RenderOptions.SetCachingHint(image, CachingHint.Cache);


        if (!missingCover && !string.IsNullOrWhiteSpace(normalizedImageUrl))
        {
            image.Tag = new CoverImageLoadState(normalizedImageUrl, decodePixelWidth, fontSize);
        }

        image.Unloaded += static (sender, _) =>
        {
            if (sender is not Image img)
            {
                return;
            }


            if (img.Tag is CoverImageLoadState state)
            {
                state.BumpGeneration();
            }
        };
        image.Loaded += OnPosterCoverImageLoaded;
        grid.Children.Add(image);

        if (includeGradientOverlay && !missingCover)
        {
            grid.Children.Add(CreatePosterGradientOverlay());
        }

        if (missingCover)
        {
            grid.Children.Add(CreateNoCoverLabel(fontSize));
            return grid;
        }

        if (TryGetCachedCoverBitmapCompatible(normalizedImageUrl, decodePixelWidth, out var warmBitmap)
            && warmBitmap is not null)
        {
            image.Source = warmBitmap;
            return grid;
        }


        image.Source = null;

        var coverEstimate = decodePixelWidth switch
        {
            <= 160 => 60,
            <= 320 => 96,
            <= 640 => DashboardCardFactory.HeroCardWidth,
            _ => 140,
        };
        grid.Children.Add(SkeletonShimmerAnimator.CreateCoverLoadingShimmer(coverEstimate));

        var loadToken = ct.CanBeCanceled ? ct : ResolveActiveCoverLoadToken();


        ScheduleCoverBitmapLoad(
            normalizedImageUrl,
            image,
            decodePixelWidth,
            grid,
            fontSize,
            loadToken,
            preferVisiblePriority: false);
        return grid;
    }

    private sealed class CoverImageLoadState
    {
        public string Url { get; }
        public int? DecodePixelWidth { get; }
        public double MissingCoverFontSize { get; }


        public int Generation { get; private set; }

        private int _scheduledGeneration = -1;

        public CoverImageLoadState(string url, int? decodePixelWidth, double missingCoverFontSize)
        {
            Url = url;
            DecodePixelWidth = decodePixelWidth;
            MissingCoverFontSize = missingCoverFontSize;
        }

        public void BumpGeneration() => Generation++;


        public bool TryMarkScheduled()
        {
            if (_scheduledGeneration == Generation)
            {
                return false;
            }

            _scheduledGeneration = Generation;
            return true;
        }


        public void ClearScheduled()
        {
            if (_scheduledGeneration == Generation)
            {
                _scheduledGeneration = Generation - 1;
            }
        }
    }

    private void OnPosterCoverImageLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image img)
        {
            return;
        }


        if (img.Source is not null || img.Tag is not CoverImageLoadState state)
        {
            return;
        }

        if (img.Parent is not Panel host || host.Parent is null || _isWindowClosed)
        {
            return;
        }


        if (TryGetCachedCoverBitmapCompatible(state.Url, state.DecodePixelWidth, out var warmBitmap)
            && warmBitmap is not null)
        {
            img.Source = warmBitmap;
            SkeletonShimmerAnimator.RemoveCoverLoadingShimmer(host);
            return;
        }

        if (!SkeletonShimmerAnimator.HostHasCoverShimmer(host))
        {
            var estimate = state.DecodePixelWidth is <= 160 ? 60
                : state.DecodePixelWidth is <= 320 ? 96
                : DashboardCardFactory.HeroCardWidth;
            host.Children.Add(SkeletonShimmerAnimator.CreateCoverLoadingShimmer(estimate));
            SkeletonShimmerAnimator.EnsureCoverShimmerRunning(host);
        }


        var preferVisible = state.Generation > 0;
        ScheduleCoverBitmapLoad(
            state.Url,
            img,
            state.DecodePixelWidth,
            host,
            state.MissingCoverFontSize,
            ResolveActiveCoverLoadToken(),
            preferVisiblePriority: preferVisible);
    }


    private void ScheduleCoverBitmapLoad(
        string normalizedImageUrl,
        Image targetImage,
        int? decodePixelWidth,
        Panel host,
        double missingCoverFontSize,
        CancellationToken loadToken,
        bool preferVisiblePriority = false)
    {
        if (targetImage.Tag is CoverImageLoadState state && !state.TryMarkScheduled())
        {
            return;
        }

        var priority = preferVisiblePriority
            ? DispatcherPriority.Loaded
            : DispatcherPriority.Background;
        var started = 0;

        void StartLoad()
        {


            if (Interlocked.Exchange(ref started, 1) != 0 || _isWindowClosed)
            {
                return;
            }

            try { SkeletonShimmerAnimator.EnsureCoverShimmerRunning(host); } catch { }

            _ = LoadCoverBitmapAsync(normalizedImageUrl, targetImage, decodePixelWidth, host, missingCoverFontSize, loadToken);
        }

        if (!host.IsLoaded)
        {
            RoutedEventHandler? onLoaded = null;
            RoutedEventHandler? onUnloaded = null;
            onLoaded = (_, _) =>
            {
                host.Loaded -= onLoaded!;
                if (onUnloaded is not null)
                {
                    host.Unloaded -= onUnloaded;
                }

                try { SkeletonShimmerAnimator.EnsureCoverShimmerRunning(host); } catch { }
                StartLoad();
            };
            onUnloaded = (_, _) =>
            {
                host.Loaded -= onLoaded!;
                host.Unloaded -= onUnloaded!;

                if (targetImage.Tag is CoverImageLoadState cancelled)
                {
                    cancelled.ClearScheduled();
                }
            };
            host.Loaded += onLoaded;
            host.Unloaded += onUnloaded;


            host.Dispatcher.BeginInvoke(StartLoad, priority);
            return;
        }

        host.Dispatcher.BeginInvoke(StartLoad, priority);
    }

    private static TextBlock CreateNoCoverLabel(double fontSize)
    {
        var tb = new TextBlock
        {
            Text = "NO COVER",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = fontSize,
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        return tb;
    }

    private static void ShowPosterMissingCoverLabel(Panel host, double fontSize)
    {
        if (host.Parent is null)
        {
            return;
        }

        SkeletonShimmerAnimator.RemoveCoverLoadingShimmer(host);

        foreach (var child in host.Children)
        {
            if (child is TextBlock textBlock &&
                string.Equals(textBlock.Text, "NO COVER", StringComparison.Ordinal))
            {
                return;
            }
        }

        host.Children.Add(CreateNoCoverLabel(fontSize));
    }

    private static string NormalizeCoverUrl(string? imageUrl)
    {
        var raw = (imageUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw) || ScraperBridgeJson.IsPlaceholderCoverUrl(raw))
        {
            return string.Empty;
        }

        if (raw.StartsWith("//", StringComparison.Ordinal))
        {
            raw = $"https:{raw}";
        }

        raw = UpgradeCoverUrl(raw) ?? raw;
        raw = ImageCacheService.NormalizeImageUrl(raw);
        return ScraperBridgeJson.IsPlaceholderCoverUrl(raw) ? string.Empty : raw;
    }


    private static int? NormalizeCoverDecodeWidth(int? decodePixelWidth)
    {
        if (decodePixelWidth is null or <= 0)
        {
            return null;
        }

        return ImageCacheService.SnapDecodePixelWidth(decodePixelWidth.Value);
    }

    private static string BuildCoverBitmapCacheKey(string imageUrl, int? decodePixelWidth = null)
    {
        var normalized = NormalizeCoverUrl(imageUrl);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        var width = NormalizeCoverDecodeWidth(decodePixelWidth);
        var widthKey = width is > 0
            ? width.Value.ToString(CultureInfo.InvariantCulture)
            : "full";
        return $"{normalized}|{widthKey}";
    }


    private static readonly int[] CoverDecodeWidthLadder = [320, 640, 768];

    private static Border CreatePosterGradientOverlay()
    {
        var overlay = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 50,
        };
        overlay.SetResourceReference(Border.BackgroundProperty, "ThemeCoverScrimBottom140Brush");
        return overlay;
    }

    private Brush ThemeBrush(string resourceKey)
    {
        if (TryFindResource(resourceKey) is Brush b)
            return b;

        return TryFindResource("ThemeSurface141414Brush") as Brush
            ?? new SolidColorBrush((Color?)TryFindResource("ThemeSurface141414Color") ?? Colors.Transparent);
    }

    private void KickoffDashboardCoverPrefetch(HomePayload? payload)
    {
        if (payload is null || ShouldPauseGpuRendering()) return;


        var urls = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        if (payload.Popular != null)
        {
            int added = 0;
            foreach (var c in payload.Popular)
            {
                if (added >= 15) break;
                var u = NormalizeCoverUrl(c?.ImageUrl);
                if (!string.IsNullOrWhiteSpace(u)) { urls.Add(u); added++; }
            }
        }
        if (payload.Updated != null)
        {
            int added = 0;
            foreach (var c in payload.Updated)
            {
                if (added >= 40) break;
                var u = NormalizeCoverUrl(c?.ImageUrl);
                if (!string.IsNullOrWhiteSpace(u)) { urls.Add(u); added++; }
            }
        }

        if (urls.Count == 0) return;

        var pressure = ImageCacheService.GetMemoryPressureLevel();
        if (pressure >= MemoryPressureLevel.High)
        {
            return;
        }

        var maxPrefetchUrls = pressure >= MemoryPressureLevel.Moderate ? 24 : 52;
        var toPrefetch = new System.Collections.Generic.List<string>(urls);
        if (toPrefetch.Count > maxPrefetchUrls)
        {
            toPrefetch = toPrefetch.GetRange(0, maxPrefetchUrls);
        }

        StartCoverDiskPrefetch(toPrefetch);
    }


    private void ScheduleScrollCoverPrefetch()
    {
        if (_isWindowClosed || !IsHomeDashboardFeedContext())
        {
            return;
        }

        if (ShouldPauseGpuRendering() ||
            ImageCacheService.GetMemoryPressureLevel() >= MemoryPressureLevel.High)
        {
            return;
        }


        if (_scrollCoverPrefetchDebounce is null)
        {
            _scrollCoverPrefetchDebounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(ScrollCoverPrefetchDebounceMs)
            };
            _scrollCoverPrefetchDebounce.Tick += OnScrollCoverPrefetchDebounceTick;
        }

        _scrollCoverPrefetchDebounce.Stop();
        _scrollCoverPrefetchDebounce.Start();
    }

    private void OnScrollCoverPrefetchDebounceTick(object? sender, EventArgs e)
    {
        _scrollCoverPrefetchDebounce?.Stop();
        try
        {
            KickoffScrollCoverPrefetch();
        }
        catch
        {

        }
    }

    private void KickoffScrollCoverPrefetch()
    {
        if (_isWindowClosed || !IsHomeDashboardFeedContext() || ShouldPauseGpuRendering())
        {
            return;
        }


        if (IsDashboardScrollActive())
        {
            ScheduleScrollCoverPrefetch();
            return;
        }

        var pressure = ImageCacheService.GetMemoryPressureLevel();
        if (pressure >= MemoryPressureLevel.High)
        {
            return;
        }

        var maxUrls = pressure >= MemoryPressureLevel.Moderate
            ? ScrollCoverPrefetchModerateBatchSize
            : ScrollCoverPrefetchBatchSize;
        var urls = new List<string>(maxUrls);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (urls.Count >= maxUrls)
            {
                return;
            }

            var u = NormalizeCoverUrl(raw);
            if (string.IsNullOrWhiteSpace(u) || !seen.Add(u))
            {
                return;
            }


            urls.Add(u);
        }


        if (_latestFeedStates.TryGetValue(_currentSite, out var latestState) && latestState.Cards.Count > 0)
        {
            var cols = Math.Max(1, DashboardRenderer.GetLatestColumnCount(_isSearchModeActive));
            var startIndex = 0;
            var sv = _latestPanelScrollViewer;
            if (sv is not null && sv.ViewportHeight > 1)
            {
                var rowH = Math.Max(64.0, LatestSkeletonRowHeight);
                var firstVisibleRow = (int)Math.Floor(sv.VerticalOffset / rowH);
                var visibleRows = (int)Math.Ceiling(sv.ViewportHeight / rowH) + 1;

                startIndex = Math.Max(0, (firstVisibleRow + visibleRows) * cols);
            }
            else
            {
                startIndex = Math.Max(0, _latestRenderedRowCount * cols / 2);
            }

            for (var i = startIndex; i < latestState.Cards.Count && urls.Count < maxUrls; i++)
            {
                TryAdd(latestState.Cards[i].ImageUrl);
            }
        }


        var popular = _currentPayload?.Popular ?? _homePayload?.Popular;
        if (popular is { Count: > 0 })
        {
            var popularStart = Math.Min(popular.Count, Math.Max(6, popular.Count / 3));
            for (var i = popularStart; i < popular.Count && urls.Count < maxUrls; i++)
            {
                TryAdd(popular[i].ImageUrl);
            }
        }

        if (urls.Count == 0)
        {
            return;
        }

        var prefetchSnapshot = urls.ToArray();
        var prefetchSite = _currentSite;
        var prefetchEpoch = Volatile.Read(ref _coverCacheEpoch);
        _ = Task.Run(() =>
        {
            var missing = prefetchSnapshot
                .Where(url => !ImageCacheService.Instance.IsCached(url))
                .Take(maxUrls)
                .ToArray();
            if (missing.Length == 0)
            {
                return;
            }

            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_isWindowClosed
                    || prefetchEpoch != Volatile.Read(ref _coverCacheEpoch)
                    || !string.Equals(prefetchSite, _currentSite, StringComparison.OrdinalIgnoreCase)
                    || !IsHomeDashboardFeedContext())
                {
                    return;
                }

                StartCoverDiskPrefetch(missing);
            }));
        });
    }

    private void StartCoverDiskPrefetch(IReadOnlyList<string> urls)
    {
        if (urls.Count == 0)
        {
            return;
        }

        var snapshot = urls is List<string> list ? list : urls.ToList();

        var siteHint = NormalizeSiteTag(_currentSite);
        if (string.Equals(siteHint, "all", StringComparison.OrdinalIgnoreCase))
        {
            siteHint = null;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ImageCacheService.Instance.PrefetchAsync(snapshot, siteHint);
            }
            catch
            {

            }
        });
    }

    private void KickoffAppendedCoverPrefetch(IReadOnlyList<MangaCard> cards)
    {
        if (cards.Count == 0 || ShouldPauseGpuRendering())
        {
            return;
        }

        if (ImageCacheService.GetMemoryPressureLevel() >= MemoryPressureLevel.High)
        {
            return;
        }

        var urls = new List<string>(cards.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            var u = NormalizeCoverUrl(card.ImageUrl);
            if (string.IsNullOrWhiteSpace(u) || !seen.Add(u))
            {
                continue;
            }

            urls.Add(u);
        }

        StartCoverDiskPrefetch(urls);
    }


    private void ScheduleCoverRehydrateAfterRestore()
    {
        if (_isWindowClosed)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                RehydrateDetachedCoverImages();
            }
            catch
            {

            }
        }, DispatcherPriority.Loaded);
    }

    private void RehydrateDetachedCoverImages()
    {
        if (_isWindowClosed)
        {
            return;
        }

        RehydrateCoverImagesInTree(HeroRailPanel);
        RehydrateCoverImagesInTree(LatestPanel);
        RehydrateCoverImagesInTree(PopularPanel);
        if (BookmarksDashboardGrid.Visibility == Visibility.Visible)
        {
            RehydrateCoverImagesInTree(BookmarksDashboardGrid);
        }
    }

    private void RehydrateCoverImagesInTree(DependencyObject? root)
    {
        if (root is null)
        {
            return;
        }

        if (root is Image img &&
            img.Source is null &&
            img.Tag is CoverImageLoadState state &&
            img.Parent is Panel host &&
            host.Parent is not null)
        {

            if (TryGetCachedCoverBitmapCompatible(state.Url, state.DecodePixelWidth, out var cached) &&
                cached is not null)
            {
                SkeletonShimmerAnimator.RemoveCoverLoadingShimmer(host);
                img.Source = cached;
            }
            else
            {
                if (!SkeletonShimmerAnimator.HostHasCoverShimmer(host))
                {
                    var estimate = state.DecodePixelWidth is <= 160 ? 60
                        : state.DecodePixelWidth is <= 320 ? 96
                        : DashboardCardFactory.HeroCardWidth;
                    host.Children.Add(SkeletonShimmerAnimator.CreateCoverLoadingShimmer(estimate));
                }
                SkeletonShimmerAnimator.EnsureCoverShimmerRunning(host);
                ScheduleCoverBitmapLoad(
                    state.Url,
                    img,
                    state.DecodePixelWidth,
                    host,
                    state.MissingCoverFontSize,
                    ResolveActiveCoverLoadToken());
            }
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            RehydrateCoverImagesInTree(VisualTreeHelper.GetChild(root, i));
        }
    }

    private async Task LoadCoverBitmapAsync(
        string imageUrl,
        Image targetImage,
        int? decodePixelWidth = null,
        Panel? placeholderHost = null,
        double missingCoverFontSize = 10,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var cachedBitmap = await GetOrLoadCoverBitmapAsync(imageUrl, decodePixelWidth, ct);
            if (cachedBitmap is null)
            {
                if (placeholderHost is not null && CanTouchUi())
                {
                    await UiDispatcher.TryInvokeAsync(
                        Dispatcher,
                        () => ShowPosterMissingCoverLabel(placeholderHost, missingCoverFontSize),
                        DispatcherPriority.Background);
                }

                return;
            }

            await ApplyCoverBitmapToTargetAsync(targetImage, placeholderHost, cachedBitmap, imageUrl);
        }
        catch (OperationCanceledException)
        {
            if (placeholderHost is not null && CanTouchUi())
            {
                await UiDispatcher.TryInvokeAsync(
                    Dispatcher,
                    () => RestartVisibleCoverLoadAfterCancellation(
                        imageUrl,
                        targetImage,
                        decodePixelWidth,
                        placeholderHost,
                        missingCoverFontSize),
                    DispatcherPriority.Background);
            }
            return;
        }
        catch
        {
            if (placeholderHost is not null && CanTouchUi())
            {
                await UiDispatcher.TryInvokeAsync(
                    Dispatcher,
                    () => ShowPosterMissingCoverLabel(placeholderHost, missingCoverFontSize),
                    DispatcherPriority.Background);
            }
        }
    }

    private void RestartVisibleCoverLoadAfterCancellation(
        string imageUrl,
        Image targetImage,
        int? decodePixelWidth,
        Panel placeholderHost,
        double missingCoverFontSize)
    {
        if (_isWindowClosed
            || !placeholderHost.IsLoaded
            || !placeholderHost.IsVisible
            || !CanApplyCoverBitmapToTarget(targetImage, placeholderHost, imageUrl))
        {
            return;
        }

        if (targetImage.Tag is CoverImageLoadState state)
        {
            state.ClearScheduled();
        }

        if (!SkeletonShimmerAnimator.HostHasCoverShimmer(placeholderHost))
        {
            var estimate = decodePixelWidth is <= 160 ? 60
                : decodePixelWidth is <= 320 ? 96
                : DashboardCardFactory.HeroCardWidth;
            placeholderHost.Children.Add(SkeletonShimmerAnimator.CreateCoverLoadingShimmer(estimate));
        }

        SkeletonShimmerAnimator.EnsureCoverShimmerRunning(placeholderHost);
        ScheduleCoverBitmapLoad(
            imageUrl,
            targetImage,
            decodePixelWidth,
            placeholderHost,
            missingCoverFontSize,
            ResolveActiveCoverLoadToken(),
            preferVisiblePriority: true);
    }

    private static async Task<BitmapSource?> GetOrLoadCoverBitmapAsync(string imageUrl, int? decodePixelWidth = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalizedWidth = NormalizeCoverDecodeWidth(decodePixelWidth);
        var cacheKey = BuildCoverBitmapCacheKey(imageUrl, normalizedWidth);
        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            return null;
        }

        if (TryGetCachedCoverBitmapCompatible(imageUrl, normalizedWidth, out var cachedBitmap) &&
            cachedBitmap is not null)
        {
            PerfTelemetry.Record("image.decode.cache_hit.ms", 0);
            return cachedBitmap;
        }

        var loadTask = GetOrAddCoverBitmapLoadTask(cacheKey, imageUrl, normalizedWidth);
        return await loadTask.WaitAsync(ct);
    }


    private static bool TryGetCachedCoverBitmapCompatible(string imageUrl, int? decodePixelWidth, out BitmapSource? bitmap)
    {
        bitmap = null;
        var normalizedUrl = NormalizeCoverUrl(imageUrl);
        if (string.IsNullOrWhiteSpace(normalizedUrl))
        {
            return false;
        }

        var requested = NormalizeCoverDecodeWidth(decodePixelWidth);
        if (requested is null or <= 0)
        {
            var fullKey = BuildCoverBitmapCacheKey(normalizedUrl, null);
            return !string.IsNullOrWhiteSpace(fullKey) && TryGetCachedCoverBitmap(fullKey, out bitmap);
        }

        var exactKey = BuildCoverBitmapCacheKey(normalizedUrl, requested);
        if (!string.IsNullOrWhiteSpace(exactKey) && TryGetCachedCoverBitmap(exactKey, out bitmap))
        {
            return true;
        }

        foreach (var step in CoverDecodeWidthLadder)
        {
            if (step < requested.Value)
            {
                continue;
            }

            var key = BuildCoverBitmapCacheKey(normalizedUrl, step);
            if (!string.IsNullOrWhiteSpace(key) && TryGetCachedCoverBitmap(key, out bitmap))
            {
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    private static void PruneCompletedCoverBitmapInFlight()
    {
        if (_coverBitmapInFlight.Count <= MaxCoverBitmapInFlightEntries)
        {
            return;
        }

        foreach (var pair in _coverBitmapInFlight)
        {
            if (pair.Value.IsCompleted)
            {
                _coverBitmapInFlight.TryRemove(pair.Key, out _);
                _coverBitmapCreationLocks.TryRemove(pair.Key, out _);
            }
        }
    }

    private static Task<BitmapSource?> GetOrAddCoverBitmapLoadTask(string cacheKey, string imageUrl, int? decodePixelWidth)
    {
        PruneCompletedCoverBitmapInFlight();

        if (_coverBitmapInFlight.TryGetValue(cacheKey, out var existing))
        {

            if (existing.IsCanceled || existing.IsFaulted)
            {
                _coverBitmapInFlight.TryRemove(cacheKey, out _);
            }
            else
            {
                return existing;
            }
        }

        var creationLock = _coverBitmapCreationLocks.GetOrAdd(cacheKey, static _ => new object());
        lock (creationLock)
        {
            if (_coverBitmapInFlight.TryGetValue(cacheKey, out existing))
            {
                if (existing.IsCanceled || existing.IsFaulted)
                {
                    _coverBitmapInFlight.TryRemove(cacheKey, out _);
                }
                else
                {
                    return existing;
                }
            }

            Task<BitmapSource?> loadTask;
            try
            {


                loadTask = Task.Run(() => LoadAndCacheCoverBitmapAsync(
                    cacheKey, imageUrl, decodePixelWidth, CancellationToken.None));
            }
            catch
            {
                _coverBitmapCreationLocks.TryRemove(cacheKey, out _);
                throw;
            }

            _coverBitmapInFlight[cacheKey] = loadTask;
            _ = loadTask.ContinueWith(
                static (completedTask, state) =>
                {
                    var resolvedKey = (string)state!;
                    _coverBitmapInFlight.TryRemove(new KeyValuePair<string, Task<BitmapSource?>>(resolvedKey, completedTask));
                    _coverBitmapCreationLocks.TryRemove(resolvedKey, out _);
                },
                cacheKey,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return loadTask;
        }
    }

    private static bool CanApplyCoverBitmapToTarget(Image targetImage, Panel? placeholderHost, string? expectedUrl)
    {
        if (targetImage.Parent is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedUrl) && targetImage.Tag is CoverImageLoadState state)
        {
            if (!string.Equals(state.Url, expectedUrl, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private Task ApplyCoverBitmapToTargetAsync(
        Image targetImage,
        Panel? placeholderHost,
        BitmapSource cachedBitmap,
        string? expectedUrl)
    {
        void Apply()
        {
            if (!CanApplyCoverBitmapToTarget(targetImage, placeholderHost, expectedUrl))
            {
                return;
            }

            if (placeholderHost is not null)
            {
                SkeletonShimmerAnimator.RemoveCoverLoadingShimmer(placeholderHost);
            }
            else if (targetImage.Parent is Panel parentPanel)
            {
                SkeletonShimmerAnimator.RemoveCoverLoadingShimmer(parentPanel);
            }

            targetImage.Source = cachedBitmap;
        }

        if (placeholderHost is not null && !placeholderHost.IsLoaded)
        {
            RoutedEventHandler? onLoaded = null;
            RoutedEventHandler? onUnloaded = null;
            onLoaded = (_, _) =>
            {
                placeholderHost.Loaded -= onLoaded;
                if (onUnloaded is not null)
                {
                    placeholderHost.Unloaded -= onUnloaded;
                }

                Apply();
            };
            onUnloaded = (_, _) =>
            {
                placeholderHost.Loaded -= onLoaded;
                placeholderHost.Unloaded -= onUnloaded;
            };
            placeholderHost.Loaded += onLoaded;
            placeholderHost.Unloaded += onUnloaded;
            return Task.CompletedTask;
        }

        if (Dispatcher.CheckAccess())
        {
            Apply();
            return Task.CompletedTask;
        }

        return UiDispatcher.TryInvokeAsync(Dispatcher, Apply, DispatcherPriority.Loaded);
    }

    private static async Task<BitmapSource?> LoadAndCacheCoverBitmapAsync(string cacheKey, string imageUrl, int? decodePixelWidth, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var epochAtStart = Volatile.Read(ref _coverCacheEpoch);
        try
        {


            using var decodeLease = await AcquireCoverDecodeLeaseAsync(ct);
            using var imageDecodeMetric = PerfTelemetry.Track("image.decode.ms");


            var bitmap = await ImageCacheService.Instance.GetBitmapAsync(imageUrl, decodePixelWidth, ct);
            if (bitmap is not null && Volatile.Read(ref _coverCacheEpoch) == epochAtStart)
            {
                CacheCoverBitmap(cacheKey, bitmap);
            }

            return bitmap;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<CoverDecodeLease> AcquireCoverDecodeLeaseAsync(CancellationToken ct)
    {
        var spin = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var limit = Math.Min(MaxParallelCoverDecodeLoads, ImageCacheService.GetRecommendedCoverDecodeConcurrency());
            if (Interlocked.Increment(ref _activeCoverDecodeLoads) <= limit)
            {
                return new CoverDecodeLease();
            }

            Interlocked.Decrement(ref _activeCoverDecodeLoads);
            spin++;
            if (spin < 16)
            {
                await Task.Yield();
                continue;
            }

            await Task.Delay(Math.Min(80, 8 + spin), ct);
        }
    }

    private readonly struct CoverDecodeLease : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref _activeCoverDecodeLoads);
    }

    internal static void TrimCoverBitmapCacheUnderPressure(MemoryPressureLevel pressure)
    {
        var targetWeak = pressure switch
        {
            MemoryPressureLevel.Critical => 32,
            MemoryPressureLevel.High => 64,
            MemoryPressureLevel.Moderate => 96,
            _ => MaxCoverBitmapCacheEntries,
        };
        var targetStrong = pressure switch
        {
            MemoryPressureLevel.Critical => 16,
            MemoryPressureLevel.High => 28,
            MemoryPressureLevel.Moderate => 48,
            _ => MaxStrongCoverBitmapCacheEntries,
        };

        lock (_coverBitmapCacheLock)
        {
            PruneDeadCoverCacheEntriesLocked();
            TrimStrongCoverCacheLocked(targetStrong, GetStrongCoverBitmapCacheBudgetBytes(pressure));

            while (_coverBitmapCache.Count > targetWeak && _coverBitmapLru.Last is not null)
            {
                var evictKey = _coverBitmapLru.Last.Value;
                _coverBitmapLru.RemoveLast();
                _coverBitmapCacheNodes.Remove(evictKey);
                _coverBitmapCache.Remove(evictKey);
            }
        }
    }

    private static void PruneDeadCoverCacheEntriesLocked()
    {
        var deadKeys = new System.Collections.Generic.List<string>();
        foreach (var pair in _coverBitmapCache)
        {
            if (!pair.Value.TryGetTarget(out _))
            {
                deadKeys.Add(pair.Key);
            }
        }

        foreach (var deadKey in deadKeys)
        {
            _coverBitmapCache.Remove(deadKey);
            if (_coverBitmapCacheNodes.TryGetValue(deadKey, out var deadNode))
            {
                _coverBitmapCacheNodes.Remove(deadKey);
                try { _coverBitmapLru.Remove(deadNode); } catch { }
            }
        }
    }

    private static bool TryGetCachedCoverBitmap(string cacheKey, out BitmapSource? bitmap)
    {
        lock (_coverBitmapCacheLock)
        {
            if (_coverBitmapStrongCache.TryGetValue(cacheKey, out var strong))
            {
                bitmap = strong;
                TouchCoverCacheNodeLocked(cacheKey);
                TouchStrongCoverCacheNodeLocked(cacheKey);
                return true;
            }

            if (_coverBitmapCache.TryGetValue(cacheKey, out var weak) && weak.TryGetTarget(out var target))
            {
                bitmap = target;

                PinStrongCoverBitmapLocked(cacheKey, target);
                TouchCoverCacheNodeLocked(cacheKey);
                return true;
            }


            _coverBitmapCache.Remove(cacheKey);
            if (_coverBitmapCacheNodes.TryGetValue(cacheKey, out var deadNode))
            {
                _coverBitmapCacheNodes.Remove(cacheKey);
                try { _coverBitmapLru.Remove(deadNode); } catch { }
            }
            bitmap = null;
            return false;
        }
    }

    public static void PrimeCoverBitmapCache(string imageUrl, BitmapSource bitmap, int? decodePixelWidth = null)
    {
        if (string.IsNullOrWhiteSpace(imageUrl) || bitmap is null)
        {
            return;
        }

        var cacheKey = BuildCoverBitmapCacheKey(imageUrl, decodePixelWidth);
        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            return;
        }

        CacheCoverBitmap(cacheKey, bitmap);
    }

    private static void CacheCoverBitmap(string cacheKey, BitmapSource bitmap)
    {
        lock (_coverBitmapCacheLock)
        {


            if (_coverBitmapCache.TryGetValue(cacheKey, out var prior) && !prior.TryGetTarget(out _))
            {
                if (_coverBitmapCacheNodes.TryGetValue(cacheKey, out var deadNode))
                {
                    _coverBitmapLru.Remove(deadNode);
                    _coverBitmapCacheNodes.Remove(cacheKey);
                }
                _coverBitmapCache.Remove(cacheKey);
            }

            _coverBitmapCache[cacheKey] = new WeakReference<BitmapSource>(bitmap);
            TouchCoverCacheNodeLocked(cacheKey);
            PinStrongCoverBitmapLocked(cacheKey, bitmap);
            PruneDeadCoverCacheEntriesLocked();

            var cacheCap = ImageCacheService.GetMemoryPressureLevel() switch
            {
                MemoryPressureLevel.Critical => 48,
                MemoryPressureLevel.High => 80,
                MemoryPressureLevel.Moderate => 112,
                _ => MaxCoverBitmapCacheEntries,
            };

            while (_coverBitmapCache.Count > cacheCap && _coverBitmapLru.Last is not null)
            {
                var evictKey = _coverBitmapLru.Last.Value;
                _coverBitmapLru.RemoveLast();
                _coverBitmapCacheNodes.Remove(evictKey);
                _coverBitmapCache.Remove(evictKey);
            }
        }
    }

    private static void PinStrongCoverBitmapLocked(string cacheKey, BitmapSource bitmap)
    {
        if (_coverBitmapStrongCacheBytes.TryGetValue(cacheKey, out var previousBytes))
        {
            _coverBitmapStrongBytes = Math.Max(0, _coverBitmapStrongBytes - previousBytes);
        }

        _coverBitmapStrongCache[cacheKey] = bitmap;
        var estimatedBytes = EstimateCoverBitmapMemoryBytes(bitmap);
        _coverBitmapStrongCacheBytes[cacheKey] = estimatedBytes;
        _coverBitmapStrongBytes = estimatedBytes >= long.MaxValue - _coverBitmapStrongBytes
            ? long.MaxValue
            : _coverBitmapStrongBytes + estimatedBytes;
        TouchStrongCoverCacheNodeLocked(cacheKey);

        var pressure = ImageCacheService.GetMemoryPressureLevel();
        var strongCap = pressure switch
        {
            MemoryPressureLevel.Critical => 16,
            MemoryPressureLevel.High => 28,
            MemoryPressureLevel.Moderate => 48,
            _ => MaxStrongCoverBitmapCacheEntries,
        };
        TrimStrongCoverCacheLocked(strongCap, GetStrongCoverBitmapCacheBudgetBytes(pressure));
    }

    private static long GetStrongCoverBitmapCacheBudgetBytes(MemoryPressureLevel pressure) => pressure switch
    {
        MemoryPressureLevel.Critical => 24L * 1024 * 1024,
        MemoryPressureLevel.High => 48L * 1024 * 1024,
        MemoryPressureLevel.Moderate => 80L * 1024 * 1024,
        _ => MaxStrongCoverBitmapCacheBytes,
    };

    private static long EstimateCoverBitmapMemoryBytes(BitmapSource bitmap)
    {
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
        {
            return 0;
        }

        try
        {
            var bitsPerPixel = bitmap.Format.BitsPerPixel > 0 ? bitmap.Format.BitsPerPixel : 32;
            return checked(((long)bitmap.PixelWidth * bitsPerPixel + 7) / 8 * bitmap.PixelHeight);
        }
        catch (OverflowException)
        {
            return long.MaxValue;
        }
    }

    private static void TrimStrongCoverCacheLocked(int targetEntries, long byteBudget)
    {
        byteBudget = Math.Max(1, byteBudget);
        while ((_coverBitmapStrongCache.Count > targetEntries || _coverBitmapStrongBytes > byteBudget)
               && _coverBitmapStrongCache.Count > 1
               && _coverBitmapStrongLru.Last is not null)
        {
            var evictKey = _coverBitmapStrongLru.Last.Value;
            _coverBitmapStrongLru.RemoveLast();
            _coverBitmapStrongNodes.Remove(evictKey);
            _coverBitmapStrongCache.Remove(evictKey);
            if (_coverBitmapStrongCacheBytes.Remove(evictKey, out var bytes))
            {
                _coverBitmapStrongBytes = Math.Max(0, _coverBitmapStrongBytes - bytes);
            }
        }
    }

    private static void TouchCoverCacheNodeLocked(string imageUrl)
    {
        if (_coverBitmapCacheNodes.TryGetValue(imageUrl, out var existingNode))
        {
            _coverBitmapLru.Remove(existingNode);
            _coverBitmapLru.AddFirst(existingNode);
            return;
        }

        var node = new LinkedListNode<string>(imageUrl);
        _coverBitmapLru.AddFirst(node);
        _coverBitmapCacheNodes[imageUrl] = node;
    }

    private static void TouchStrongCoverCacheNodeLocked(string cacheKey)
    {
        if (_coverBitmapStrongNodes.TryGetValue(cacheKey, out var existingNode))
        {
            _coverBitmapStrongLru.Remove(existingNode);
            _coverBitmapStrongLru.AddFirst(existingNode);
            return;
        }

        var node = new LinkedListNode<string>(cacheKey);
        _coverBitmapStrongLru.AddFirst(node);
        _coverBitmapStrongNodes[cacheKey] = node;
    }

    public void ApplyCurrentAnimeAudioFilter()
    {
        if (!CanTouchUi()) return;

        if (UserPreferencesService.Instance.AppMediaMode != Nf10.Core.Models.AppMediaMode.Anime)
        {
            return;
        }

        var filter = _currentAnimeAudioFilter;

        if (_isSearchModeActive)
        {


            if (IsRenderedSearchSnapshotUnchanged())
            {
                return;
            }

            ResetSearchSnapshotRenderCache();
            _ = RenderSearchSnapshotAsync(_loadVersion, keepSkeleton: false);
            return;
        }


        foreach (var item in _latestItems)
        {
            if (item is Grid grid)
            {
                var anyVisible = false;
                foreach (UIElement child in grid.Children)
                {
                    if (child is FrameworkElement { Tag: MangaCard card } fe)
                    {
                        var visible = AnimeFilterHelper.MatchesAudioFilter(card.Title, card.LatestChapterHint, filter);
                        fe.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                        if (visible) anyVisible = true;
                    }
                }
                grid.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (item is FrameworkElement { Tag: MangaCard card } fe)
            {
                fe.Visibility = AnimeFilterHelper.MatchesAudioFilter(card.Title, card.LatestChapterHint, filter)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }


        foreach (var item in _popularItems)
        {
            if (item is FrameworkElement { Tag: MangaCard card } fe)
            {
                fe.Visibility = AnimeFilterHelper.MatchesAudioFilter(card.Title, card.LatestChapterHint, filter)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }


        if (HeroRailPanel != null)
        {
            foreach (UIElement child in HeroRailPanel.Children)
            {
                if (child is FrameworkElement { Tag: MangaCard card } fe)
                {
                    fe.Visibility = AnimeFilterHelper.MatchesAudioFilter(card.Title, card.LatestChapterHint, filter)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            }
        }
    }
}
