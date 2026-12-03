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
    private sealed class SearchResultsSnapshot
    {
        public required string SourceFilter { get; init; }
        public required Dictionary<string, IReadOnlyList<MangaCard>> ResultsBySource { get; init; }
    }

    private bool _searchUiRefreshInFlight;
    private int _lastRenderedSearchSnapshotCount = -1;
    private string? _lastRenderedSearchSnapshotFilter;
    private string? _lastRenderedSearchSnapshotSignature;
    private int _lastSearchSourceStatusLayoutBucket = -1;

    private bool CanUseSearchUiRefreshDebounce =>
        !_isWindowClosed && !Dispatcher.HasShutdownStarted;

    private void RestartSearchUiRefreshDebounce()
    {
        if (!CanUseSearchUiRefreshDebounce)
        {
            return;
        }

        try
        {
            _searchUiRefreshDebounce.Stop();
            _searchUiRefreshDebounce.Start();
        }
        catch (InvalidOperationException)
        {

        }
    }

    private void StopSearchUiRefreshDebounce()
    {
        if (!CanUseSearchUiRefreshDebounce)
        {
            return;
        }

        try
        {
            _searchUiRefreshDebounce.Stop();
        }
        catch (InvalidOperationException)
        {

        }
    }

    private async Task SearchAsync()
    {
        if (_searchInProgress)
        {
            _pendingSearchRestart = true;
            CancelPendingSearchUiRefresh();
            CancelActiveSearch("Stopping search...");
            return;
        }

        var query = SearchTextBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query))
        {

            if (_isSearchModeActive || _searchInProgress)
            {
                CancelActiveSearch();
                SetSearchModeLayout(active: false, animate: false);
                StatusTextBlock.Text = "Search cleared. Showing home feed.";
                await LoadHomeAsync(showSkeleton: false);
            }
            else
            {
                StatusTextBlock.Text = UiCopy.SearchEmptyDetail(string.Empty);
            }

            return;
        }

        if (_isBookmarksDashboardActive)
        {
            SetDashboardBookmarkMode(false);
        }


        if (OfflineSessionPolicy.IsOffline || !OfflineSessionPolicy.CanScrapeOnline)
        {
            if (_searchInProgress)
            {
                CancelActiveSearch(UiCopy.OfflineSearchStatus);
            }
            else
            {
                SetSearchStatusText(UiCopy.OfflineSearchStatus);
            }

            return;
        }

        if (!IsSearchAllSourcesEnabled() &&
            string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))
        {
            SetSearchStatusText("Select a specific source, or enable the globe icon to search all sources.");
            return;
        }


        EnsureDashboardVisibleForSearch();

        SetSearchModeLayout(active: true);
        var searchSite = IsSearchAllSourcesEnabled()
            ? "all"
            : _currentSite;
        var searchLabel = string.Equals(searchSite, "all", StringComparison.OrdinalIgnoreCase)
            ? "all sources"
            : SiteNameHelper.FormatDisplayName(searchSite);
        var searchProfile = SourceProfiles.GetSearchProfile(searchSite);
        ActivityTrackingService.Instance.Record(
            ActivityTrackingService.BucketForMode(UserPreferencesService.Instance.AppMediaMode),
            ActivityTrackingService.EventSearch,
            site: searchSite,
            detail: query);

        var thisLoadVersion = ++_loadVersion;
        _bookmarkRenderVersion++;
        var cts = new CancellationTokenSource(searchProfile.Timeout);

        UiCts.CancelAndReplace(ref _searchCts, cts);
        _manualSearchCancelRequested = false;
        _searchInProgress = true;
        UpdateSearchProgressIndicator();
        SetLoadingState(true);
        ScheduleSearchSkeletonsAfterLayout(thisLoadVersion);
        _searchHasRenderedResults = false;
        _lastSearchGridRenderUtc = DateTime.MinValue;
        ResetSearchSnapshotRenderCache();
        try
        {
            if (string.Equals(searchSite, "all", StringComparison.OrdinalIgnoreCase))
            {
                var sources = GetSearchSourcesForAggregateSearch();
                BeginProgressiveSearchSession(sources);

                SetSearchStatusText(
                    $"Searching {sources.Count} sources ({searchProfile.TierLabel}, up to {searchProfile.Timeout.TotalSeconds:0}s). Click a source chip as results arrive.");

                if (sources.Count == 0)
                {
                    CancelPendingSearchUiRefresh();
                    await RenderSearchSnapshotAsync(thisLoadVersion, keepSkeleton: false);
                    SetSearchStatusText("No enabled sources are available for searching.");
                    return;
                }

                await SearchAcrossSourcesProgressivelyAsync(query, sources, thisLoadVersion, cts.Token);
                if (thisLoadVersion != _loadVersion || !_isSearchModeActive)
                {
                    return;
                }

                CancelPendingSearchUiRefresh();
                await RenderSearchSnapshotAsync(thisLoadVersion, keepSkeleton: false);

                if (cts.IsCancellationRequested)
                {
                    if (_manualSearchCancelRequested)
                    {
                        SetSearchStatusText(BuildAggregateSearchStatusMessage(
                            $"Search canceled after {_searchCompletedSources}/{_searchTotalSources} sources. {_searchTotalResults} results loaded.",
                            $"Search canceled after {_searchCompletedSources}/{_searchTotalSources} sources. Showing {CountVisibleSearchResults(_searchSourceFilter)} results from {SiteNameHelper.FormatDisplayName(_searchSourceFilter)}."));
                    }
                    else
                    {
                        SetSearchStatusText(BuildAggregateSearchStatusMessage(
                            $"Search timed out after {searchProfile.Timeout.TotalSeconds:0}s. {_searchTotalResults} results loaded from {_searchCompletedSources}/{_searchTotalSources} sources.",
                            $"Search timed out after {searchProfile.Timeout.TotalSeconds:0}s. Showing {CountVisibleSearchResults(_searchSourceFilter)} results from {SiteNameHelper.FormatDisplayName(_searchSourceFilter)}."));
                    }
                }
                else
                {
                    SetSearchStatusText(BuildAggregateSearchStatusMessage(
                        _searchTotalResults > 0
                            ? $"Found {_searchTotalResults} matches across {_searchTotalSources} sources. Click a source chip to filter."
                            : UiCopy.SearchStatusNoResults(query, $"{_searchTotalSources} sources"),
                        BuildFilteredSearchCompletionMessage(query)));
                }
            }
            else
            {
                ClearSearchSessionState();
                HideSearchSourceStatusUi();

                SetSearchStatusText($"Searching {searchLabel} ({searchProfile.TierLabel}, up to {searchProfile.Timeout.TotalSeconds:0}s). Press Stop to cancel...");

                var cards = (await TrackSourceOperationAsync(
                    searchSite,
                    token => _scraperService.SearchAsync(searchSite, query, token),
                    cts.Token)).ToList();

                if (thisLoadVersion != _loadVersion || !_isSearchModeActive)
                {
                    return;
                }

                var normalizedSearchSite = NormalizeSearchSourceKey(searchSite);
                lock (_searchDataGate)
                {
                    _searchResultsBySource[normalizedSearchSite] = cards;
                    _searchTotalResults = CountVisibleSearchResults("all");
                }

                CancelPendingSearchUiRefresh();
                await RenderSearchSnapshotAsync(thisLoadVersion, keepSkeleton: false);

                SetSearchStatusText(cards.Count > 0
                    ? $"Found {cards.Count} matching titles on {searchLabel}."
                    : UiCopy.SearchStatusNoResults(query, searchLabel));
            }
        }
        catch (OperationCanceledException)
        {
            if (thisLoadVersion == _loadVersion && _isSearchModeActive)
            {
                if (_manualSearchCancelRequested)
                {
                    SetSearchStatusText($"Search canceled on {searchLabel}.");
                }
                else
                {
                    SetSearchStatusText($"Search timed out after {searchProfile.Timeout.TotalSeconds:0}s on {searchLabel}. Try narrowing the query.");
                }
            }
        }
        catch (Exception ex)
        {
            if (thisLoadVersion == _loadVersion && _isSearchModeActive)
            {
                AppLogger.Error("search", $"Search failed on {searchSite}", ex);
                SetSearchStatusText(UiCopy.SearchFailed(ex.Message));
            }
        }
        finally
        {
            _searchInProgress = false;
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
            }
            cts.Dispose();
            _manualSearchCancelRequested = false;
            UpdateSearchProgressIndicator();
            if (thisLoadVersion == _loadVersion)
            {
                SetLoadingState(false);
            }

            var pendingRestart = _pendingSearchRestart;
            _pendingSearchRestart = false;
            if (!pendingRestart
                && thisLoadVersion == _loadVersion
                && _isSearchModeActive
                && IsLatestPanelShowingSkeletonRows())
            {
                ShowSearchResultsEmptyState(UiCopy.SearchEmptyTitle, UiCopy.SearchEmptyDetail(query));
            }

            if (pendingRestart && thisLoadVersion == _loadVersion)
            {
                _ = SearchAsync();
            }
        }
    }

    private List<string> GetSearchSourcesForAggregateSearch()
    {
        var prefs = UserPreferencesService.Instance;
        IEnumerable<string> candidates;


        if (_catalogSources.Count > 0)
        {
            candidates = _catalogSources;
        }
        else if (_adapterSources.Count > 0)
        {
            candidates = _adapterSources;
        }
        else
        {
            candidates = SiteNameHelper.GetBrowsableSitesForMode(prefs.AppMediaMode, prefs.EnableAdultSources);
        }

        var mode = prefs.AppMediaMode;
        return candidates
            .Select(NormalizeSearchSourceKey)
            .Where(site => !string.IsNullOrWhiteSpace(site) && !string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))
            .Where(prefs.IsSourceEnabled)
            .Where(site => mode == Nf10.Core.Models.AppMediaMode.LightNovel
                ? SiteNameHelper.IsLightNovelSite(site)
                : SiteNameHelper.IsBrowsableSite(site, prefs.EnableAdultSources)
                    && SiteNameHelper.SiteBelongsToMode(site, mode))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(GetSourceOrder)
            .ThenBy(site => site, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private bool IsSearchAllSourcesEnabled()
    {
        return SearchAllSourcesToggle?.IsChecked != false;
    }

    private string BuildAggregateSearchStatusMessage(string allSourcesMessage, string filteredMessage)
    {
        return string.Equals(_searchSourceFilter, "all", StringComparison.OrdinalIgnoreCase)
            ? allSourcesMessage
            : filteredMessage;
    }

    private string BuildFilteredSearchCompletionMessage(string query)
    {
        var visibleCount = CountVisibleSearchResults(_searchSourceFilter);
        var sourceName = SiteNameHelper.FormatDisplayName(_searchSourceFilter);
        return visibleCount > 0
            ? $"Showing {visibleCount} results from {sourceName}."
            : UiCopy.SearchFilteredEmptyDetail(query, sourceName);
    }

    private void UpdateSearchScopeToggleTooltip()
    {
        if (SearchAllSourcesToggle is null)
        {
            return;
        }

        SearchAllSourcesToggle.ToolTip = IsSearchAllSourcesEnabled()
            ? "Search all enabled sources"
            : $"Search only {SiteNameHelper.FormatDisplayName(_currentSite)}";
    }

    private void BeginProgressiveSearchSession(IReadOnlyList<string> sources)
    {
        lock (_searchDataGate)
        {
            _searchResultsBySource.Clear();
            _searchSourceStates.Clear();
            _searchSourceFilter = "all";
            _searchCompletedSources = 0;
            _searchTotalSources = sources.Count;
            _searchTotalResults = 0;
            _searchHasRenderedResults = false;
            ResetSearchSnapshotRenderCache();

            foreach (var source in sources)
            {
                var normalizedSource = NormalizeSearchSourceKey(source);
                _searchResultsBySource[normalizedSource] = [];
                _searchSourceStates[normalizedSource] = new SearchSourceResultState
                {
                    Site = normalizedSource,
                    State = SearchSourceProgress.Pending,
                    ResultCount = 0,
                    Elapsed = TimeSpan.Zero,
                };
            }
        }

        RenderSearchSourceStatusPanel();
    }

    private void QueueSearchUiRefresh(int expectedVersion, bool keepSkeletonWhenEmpty)
    {
        if (expectedVersion != _loadVersion || !CanUseSearchUiRefreshDebounce)
        {
            return;
        }

        if (_searchUiRefreshPending && _searchUiExpectedVersion == expectedVersion)
        {
            if (keepSkeletonWhenEmpty)
            {
                _searchUiKeepSkeletonWhenEmpty = true;
            }

            RestartSearchUiRefreshDebounce();
            return;
        }

        _searchUiExpectedVersion = expectedVersion;
        _searchUiRefreshPending = true;
        _searchUiKeepSkeletonWhenEmpty = keepSkeletonWhenEmpty;

        RestartSearchUiRefreshDebounce();
    }

    private void CancelPendingSearchUiRefresh()
    {
        _searchUiRefreshPending = false;
        _searchUiKeepSkeletonWhenEmpty = false;
        StopSearchUiRefreshDebounce();
        CancelSearchSnapshotBuild();
    }

    private void CancelSearchSnapshotBuild()
    {
        UiCts.CancelAndClear(ref _searchSnapshotBuildCts);
    }

    private bool ShouldRefreshSearchGridNow(bool keepSkeletonWhenEmpty, bool forceRefresh = false)
    {
        if (forceRefresh || !_searchInProgress)
        {
            return true;
        }

        if (!_searchHasRenderedResults && keepSkeletonWhenEmpty)
        {
            return true;
        }

        return (DateTime.UtcNow - _lastSearchGridRenderUtc).TotalMilliseconds >= SearchGridRefreshMinIntervalMs;
    }

    private bool HasSearchSessionState()
    {
        lock (_searchDataGate)
        {
            return _searchInProgress
                   || _searchHasRenderedResults
                   || _searchResultsBySource.Count > 0
                   || _searchSourceStates.Count > 0
                   || _searchCompletedSources > 0
                   || _searchTotalSources > 0
                   || _searchTotalResults > 0
                   || _searchUiRefreshPending;
        }
    }

    private void ResetSearchSnapshotRenderCache()
    {
        _lastRenderedSearchSnapshotCount = -1;
        _lastRenderedSearchSnapshotFilter = null;
        _lastRenderedSearchSnapshotSignature = null;
        _lastSearchSourceStatusLayoutBucket = -1;
        _lastRenderedSearchSourceStatusSignature = null;
    }

    private void ClearSearchSessionState()
    {
        lock (_searchDataGate)
        {
            _searchSourceFilter = "all";
            _searchCompletedSources = 0;
            _searchTotalSources = 0;
            _searchTotalResults = 0;
            _searchHasRenderedResults = false;
            _searchResultsBySource.Clear();
            _searchSourceStates.Clear();
            CancelPendingSearchUiRefresh();
            ResetSearchSnapshotRenderCache();
        }
    }

    private bool IsSearchSourceStatusUiVisible()
    {
        return SearchSourceStatusScrollViewer.Visibility == Visibility.Visible
               || SearchStatusTextBlock.Visibility == Visibility.Visible;
    }

    private async void OnSearchUiRefreshDebounceTick(object? sender, EventArgs e)
    {
        StopSearchUiRefreshDebounce();

        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            _searchUiRefreshPending = false;
            return;
        }

        if (!_searchUiRefreshPending)
        {
            return;
        }

        if (_searchUiRefreshInFlight)
        {
            RestartSearchUiRefreshDebounce();
            return;
        }

        _searchUiRefreshInFlight = true;
        try
        {
            var expectedVersion = _searchUiExpectedVersion;
            var keepSkeletonWhenEmpty = _searchUiKeepSkeletonWhenEmpty;
            _searchUiRefreshPending = false;
            _searchUiKeepSkeletonWhenEmpty = false;

            if (expectedVersion != _loadVersion)
            {
                return;
            }

            await RenderSearchSourceStatusPanelAsync();
            UpdateSearchProgressIndicator();

            var refreshGrid = ShouldRefreshSearchGridNow(keepSkeletonWhenEmpty);
            if (refreshGrid)
            {
                await RenderSearchSnapshotAsync(expectedVersion, keepSkeletonWhenEmpty);
                _lastSearchGridRenderUtc = DateTime.UtcNow;
            }
            else if (_searchInProgress && expectedVersion == _loadVersion && _isSearchModeActive)
            {
                _searchUiRefreshPending = true;
                _searchUiKeepSkeletonWhenEmpty = keepSkeletonWhenEmpty;
                RestartSearchUiRefreshDebounce();
            }

            if (_isWindowClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (expectedVersion != _loadVersion || !_isSearchModeActive)
            {
                return;
            }

            if (!_searchInProgress)
            {
                return;
            }

            if (string.Equals(_searchSourceFilter, "all", StringComparison.OrdinalIgnoreCase))
            {
                SetSearchStatusText($"Searching... {_searchCompletedSources}/{_searchTotalSources} sources checked. {_searchTotalResults} total matches so far.");
            }
            else
            {
                var visibleCount = CountVisibleSearchResults(_searchSourceFilter);
                SetSearchStatusText($"Searching... {_searchCompletedSources}/{_searchTotalSources} sources checked. Showing {visibleCount} results from {SiteNameHelper.FormatDisplayName(_searchSourceFilter)}.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.search", "Unhandled exception in search debounce tick.", ex);
        }
        finally
        {
            _searchUiRefreshInFlight = false;
            if (_searchUiRefreshPending)
            {
                RestartSearchUiRefreshDebounce();
            }
        }
    }

    private async Task SearchAcrossSourcesProgressivelyAsync(
        string query,
        IReadOnlyList<string> sources,
        int expectedVersion,
        CancellationToken cancellationToken)
    {
        var parallelism = Math.Clamp(AggregateSearchConcurrency, 1, sources.Count);
        using var gate = new SemaphoreSlim(parallelism, parallelism);
        var tasks = sources.Select(async site =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                await SearchSingleSourceProgressiveAsync(site, query, expectedVersion, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks);
    }

    private async Task SearchSingleSourceProgressiveAsync(
        string site,
        string query,
        int expectedVersion,
        CancellationToken cancellationToken)
    {
        if (expectedVersion != _loadVersion || !_isSearchModeActive)
        {
            return;
        }

        var normalizedSite = NormalizeSearchSourceKey(site);
        if (_searchSourceStates.TryGetValue(normalizedSite, out var runningState))
        {
            runningState.State = SearchSourceProgress.Running;
            runningState.Elapsed = TimeSpan.Zero;
            runningState.ErrorMessage = null;
            runningState.ResultCount = 0;
        }

        QueueSearchUiRefresh(expectedVersion, keepSkeletonWhenEmpty: true);

        var started = Stopwatch.StartNew();
        try
        {
            var cards = (await TrackSourceOperationAsync(
                site,
                token => _scraperService.SearchAsync(site, query, token),
                cancellationToken)).ToList();

            started.Stop();
            RecordSearchSourceResult(
                site,
                cards,
                SearchSourceProgress.Completed,
                started.Elapsed,
                null,
                expectedVersion,
                keepSkeletonWhenEmpty: true);
        }
        catch (OperationCanceledException)
        {
            started.Stop();
            RecordSearchSourceResult(
                site,
                [],
                _manualSearchCancelRequested ? SearchSourceProgress.Canceled : SearchSourceProgress.Timeout,
                started.Elapsed,
                null,
                expectedVersion,
                keepSkeletonWhenEmpty: true);
        }
        catch (Exception ex)
        {
            started.Stop();
            var state = IsCloudflareLikelyFailure(ex)
                ? SearchSourceProgress.Skipped
                : SearchSourceProgress.Failed;
            RecordSearchSourceResult(
                site,
                [],
                state,
                started.Elapsed,
                ex.Message,
                expectedVersion,
                keepSkeletonWhenEmpty: true);
        }
    }

    private static bool IsCloudflareLikelyFailure(Exception ex)
    {
        if (ex is System.Net.Http.HttpRequestException httpEx && httpEx.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            return true;
        }

        var text = ex.Message?.ToLowerInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Contains("cloudflare", StringComparison.Ordinal) ||
               text.Contains("captcha", StringComparison.Ordinal) ||
               text.Contains("challenge", StringComparison.Ordinal) ||
               text.Contains("browser check", StringComparison.Ordinal) ||
               text.Contains("forbidden", StringComparison.Ordinal) ||
               text.Contains("403", StringComparison.Ordinal) ||
               text.Contains("503", StringComparison.Ordinal) ||
               text.Contains("just a moment", StringComparison.Ordinal) ||
               text.Contains("turnstile", StringComparison.Ordinal);
    }

    private void RecordSearchSourceResult(
        string site,
        IReadOnlyList<MangaCard> cards,
        SearchSourceProgress state,
        TimeSpan elapsed,
        string? errorMessage,
        int expectedVersion,
        bool keepSkeletonWhenEmpty)
    {
        if (expectedVersion != _loadVersion || !_isSearchModeActive)
        {
            return;
        }

        var normalizedSite = NormalizeSearchSourceKey(site);
        lock (_searchDataGate)
        {
            if (!_searchSourceStates.TryGetValue(normalizedSite, out var sourceState))
            {
                return;
            }

            sourceState.State = state;
            sourceState.Elapsed = elapsed;
            sourceState.ErrorMessage = errorMessage;
            sourceState.ResultCount = cards.Count;

            var previousUniqueCount = _searchResultsBySource.TryGetValue(normalizedSite, out var previousCards)
                ? CountUniqueSearchCardsInList(previousCards)
                : 0;
            _searchResultsBySource[normalizedSite] = cards.ToList();
            _searchTotalResults = Math.Max(0, _searchTotalResults - previousUniqueCount + CountUniqueSearchCardsInList(cards));

            _searchCompletedSources = _searchSourceStates.Values.Count(s =>
                s.State is SearchSourceProgress.Completed or SearchSourceProgress.Failed or SearchSourceProgress.Canceled or SearchSourceProgress.Timeout or SearchSourceProgress.Skipped);
        }
        UpdateSearchProgressIndicator();

        QueueSearchUiRefresh(expectedVersion, keepSkeletonWhenEmpty);
    }

    private async Task RenderSearchSnapshotAsync(int expectedVersion, bool keepSkeleton)
    {
        if (expectedVersion != _loadVersion || !_isSearchModeActive)
        {
            return;
        }

        CancelSearchSnapshotBuild();
        var snapshotCts = new CancellationTokenSource();
        _searchSnapshotBuildCts = snapshotCts;

        try
        {
        List<MangaCard> cards;
        try
        {
            var builtCards = await BuildSearchSnapshotCardsAsync(expectedVersion, snapshotCts.Token);
            if (builtCards is null || expectedVersion != _loadVersion || !_isSearchModeActive)
            {
                return;
            }

            cards = builtCards;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var isFilteredView = !string.Equals(_searchSourceFilter, "all", StringComparison.OrdinalIgnoreCase);
        if (cards.Count == 0 && keepSkeleton && _searchCompletedSources < _searchTotalSources && !_searchHasRenderedResults)
        {
            return;
        }

        if (cards.Count == 0 && isFilteredView && TryGetFilteredSourceState(out var filteredState))
        {
            if (filteredState.State is SearchSourceProgress.Pending or SearchSourceProgress.Running)
            {
                _searchHasRenderedResults = false;
                _lastRenderedSearchSnapshotCount = -1;
                _lastRenderedSearchSnapshotSignature = null;
                _currentPayload = new HomePayload { Updated = [], Popular = [] };
                ShowSearchSkeletons();
                ScheduleLatestScrollUiRefresh();
                return;
            }

            if (filteredState.State is SearchSourceProgress.Completed
                or SearchSourceProgress.Failed
                or SearchSourceProgress.Timeout
                or SearchSourceProgress.Canceled
                or SearchSourceProgress.Skipped)
            {
                _searchHasRenderedResults = false;
                _lastRenderedSearchSnapshotCount = -1;
                _lastRenderedSearchSnapshotSignature = null;
                _searchTotalResults = CountVisibleSearchResults("all");
                _currentPayload = new HomePayload { Updated = [], Popular = [] };
                var query = SearchTextBox.Text?.Trim() ?? string.Empty;
                var sourceName = SiteNameHelper.FormatDisplayName(_searchSourceFilter);
                ShowSearchResultsEmptyState(UiCopy.SearchFilteredEmptyTitle, UiCopy.SearchFilteredEmptyDetail(query, sourceName));
                ScheduleLatestScrollUiRefresh();
                return;
            }
        }

        // Single-source search leaves _searchTotalSources at 0, so a zero-card snapshot is finished.
        var searchComplete = !_searchInProgress
                             || _searchTotalSources <= 0
                             || _searchCompletedSources >= _searchTotalSources;
        if (cards.Count == 0 && searchComplete)
        {
            _searchHasRenderedResults = false;
            _lastRenderedSearchSnapshotCount = -1;
            _lastRenderedSearchSnapshotSignature = null;
            _searchTotalResults = CountVisibleSearchResults("all");
            _currentPayload = new HomePayload { Updated = [], Popular = [] };
            var query = SearchTextBox.Text?.Trim() ?? string.Empty;
            if (isFilteredView)
            {
                var sourceName = SiteNameHelper.FormatDisplayName(_searchSourceFilter);
                ShowSearchResultsEmptyState(UiCopy.SearchFilteredEmptyTitle, UiCopy.SearchFilteredEmptyDetail(query, sourceName));
            }
            else
            {
                ShowSearchResultsEmptyState(UiCopy.SearchEmptyTitle, UiCopy.SearchEmptyDetail(query));
            }

            ScheduleLatestScrollUiRefresh();
            return;
        }

        _searchHasRenderedResults = cards.Count > 0;
        _searchTotalResults = CountVisibleSearchResults("all");
        _currentPayload = new HomePayload { Updated = cards, Popular = [] };


        var snapshotSignature = BuildSearchSnapshotRenderSignature(cards);
        var snapshotUnchanged = _searchInProgress
                                && cards.Count > 0
                                && cards.Count == _lastRenderedSearchSnapshotCount
                                && string.Equals(
                                    _searchSourceFilter,
                                    _lastRenderedSearchSnapshotFilter,
                                    StringComparison.OrdinalIgnoreCase)
                                && string.Equals(
                                    snapshotSignature,
                                    _lastRenderedSearchSnapshotSignature,
                                    StringComparison.Ordinal);
        if (snapshotUnchanged)
        {
            ScheduleLatestScrollUiRefresh();
            return;
        }

        _lastRenderedSearchSnapshotCount = cards.Count;
        _lastRenderedSearchSnapshotFilter = _searchSourceFilter;
        _lastRenderedSearchSnapshotSignature = snapshotSignature;

        IReadOnlyList<DashboardLatestRowPlan>? prebuiltRows = null;
        if (cards.Count > 0)
        {
            try
            {
                prebuiltRows = await Task.Run(
                    () => _dashboardRenderer.BuildLatestRows(cards, _isSearchModeActive),
                    snapshotCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (expectedVersion != _loadVersion || !_isSearchModeActive)
            {
                return;
            }
        }

        await RenderLatestCardsAsync(
            cards,
            expectedVersion,
            append: false,
            prebuiltRows: prebuiltRows,
            animateRows: false,
            hydrateLatestLabels: false);
        if (expectedVersion != _loadVersion || !_isSearchModeActive)
        {
            return;
        }

        if (cards.Count > 0 && _searchInProgress && _searchCompletedSources < _searchTotalSources)
        {
            AppendLatestTailSkeletonRows(SearchProgressTailSkeletonRowCount);
        }

        ScheduleLatestScrollUiRefresh();
        }
        finally
        {
            if (ReferenceEquals(_searchSnapshotBuildCts, snapshotCts))
            {
                _searchSnapshotBuildCts = null;
            }

            snapshotCts.Dispose();
        }
    }

    private bool TryGetFilteredSourceState(out SearchSourceResultState state)
    {
        state = null!;
        if (string.Equals(_searchSourceFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryResolveSearchSourceKey(_searchSourceFilter, out var resolvedSource))
        {
            return false;
        }

        lock (_searchDataGate)
        {
            return _searchSourceStates.TryGetValue(resolvedSource, out state!);
        }
    }

    private SearchResultsSnapshot CaptureSearchResultsSnapshot(string? sourceFilter = null)
    {
        lock (_searchDataGate)
        {
            return new SearchResultsSnapshot
            {
                SourceFilter = string.IsNullOrWhiteSpace(sourceFilter) ? _searchSourceFilter : sourceFilter,
                ResultsBySource = _searchResultsBySource.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => (IReadOnlyList<MangaCard>)kvp.Value.ToList(),
                    StringComparer.OrdinalIgnoreCase),
            };
        }
    }

    private async Task<List<MangaCard>?> BuildSearchSnapshotCardsAsync(int expectedVersion, CancellationToken cancellationToken)
    {
        if (expectedVersion != _loadVersion || !_isSearchModeActive || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var snapshot = CaptureSearchResultsSnapshot();
        try
        {
            return await Task.Run(
                () => BuildSearchSnapshotCardsFromSnapshot(snapshot),
                cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private List<MangaCard> BuildSearchSnapshotCards(string? sourceFilter = null)
    {
        return BuildSearchSnapshotCardsFromSnapshot(CaptureSearchResultsSnapshot(sourceFilter));
    }

    private List<MangaCard> BuildSearchSnapshotCardsFromSnapshot(SearchResultsSnapshot snapshot)
    {
        var activeFilter = snapshot.SourceFilter;
        var result = new List<MangaCard>();
        var showAllSources = string.Equals(activeFilter, "all", StringComparison.OrdinalIgnoreCase);

        IEnumerable<string> sourceOrder;
        if (showAllSources)
        {
            sourceOrder = snapshot.ResultsBySource.Keys
                .OrderBy(GetSourceOrder)
                .ThenBy(site => site, StringComparer.OrdinalIgnoreCase);
        }
        else if (!TryResolveSearchSourceKeyInSnapshot(snapshot.ResultsBySource, activeFilter, out var resolvedSource))
        {
            return result;
        }
        else
        {
            sourceOrder = [resolvedSource];
        }

        foreach (var source in sourceOrder)
        {
            if (!snapshot.ResultsBySource.TryGetValue(source, out var sourceCards))
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var card in sourceCards)
            {
                if (UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime
                    && !AnimeFilterHelper.MatchesAudioFilter(card.Title, card.LatestChapterHint, _currentAnimeAudioFilter))
                {
                    continue;
                }

                if (seen.Add(BuildSearchCardKey(card)))
                {
                    result.Add(card);
                }
            }
        }

        return result;
    }

    private static bool TryResolveSearchSourceKeyInSnapshot(
        IReadOnlyDictionary<string, IReadOnlyList<MangaCard>> resultsBySource,
        string? site,
        out string resolvedSource)
    {
        resolvedSource = NormalizeSearchSourceKey(site);
        if (string.Equals(resolvedSource, "all", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (resultsBySource.ContainsKey(resolvedSource))
        {
            return true;
        }

        foreach (var key in resultsBySource.Keys)
        {
            if (string.Equals(NormalizeSearchSourceKey(key), resolvedSource, StringComparison.OrdinalIgnoreCase))
            {
                resolvedSource = key;
                return true;
            }
        }

        return false;
    }

    private int CountVisibleSearchResults(string? sourceFilter = null)
    {
        return BuildSearchSnapshotCards(sourceFilter).Count;
    }

    private int CountRawSearchResults()
    {
        lock (_searchDataGate)
        {
            return _searchResultsBySource.Values.Sum(list => list.Count);
        }
    }

    private static string NormalizeSearchSourceKey(string? site)
    {
        if (string.IsNullOrWhiteSpace(site) || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))
        {
            return "all";
        }

        return NormalizeSiteTag(site);
    }

    private bool TryResolveSearchSourceKey(string? site, out string resolvedSource)
    {
        resolvedSource = NormalizeSearchSourceKey(site);
        if (string.Equals(resolvedSource, "all", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (_searchDataGate)
        {
            if (_searchResultsBySource.ContainsKey(resolvedSource))
            {
                return true;
            }

            foreach (var key in _searchResultsBySource.Keys)
            {
                if (string.Equals(NormalizeSearchSourceKey(key), resolvedSource, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedSource = key;
                    return true;
                }
            }
        }

        return false;
    }

    private static string BuildSearchCardKey(MangaCard card)
    {
        var source = NormalizeSearchSourceKey(card.Source);
        var id = (card.Id ?? string.Empty).Trim();
        return $"{source}|{id}";
    }


    private bool IsRenderedSearchSnapshotUnchanged()
    {
        if (!_searchHasRenderedResults
            || _lastRenderedSearchSnapshotSignature is null
            || _lastRenderedSearchSnapshotCount < 0
            || !string.Equals(
                _searchSourceFilter,
                _lastRenderedSearchSnapshotFilter,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var currentCards = BuildSearchSnapshotCards();
        return currentCards.Count == _lastRenderedSearchSnapshotCount
            && string.Equals(
                BuildSearchSnapshotRenderSignature(currentCards),
                _lastRenderedSearchSnapshotSignature,
                StringComparison.Ordinal);
    }

    private static string BuildSearchSnapshotRenderSignature(IReadOnlyList<MangaCard> cards)
    {
        if (cards.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(cards.Count, 64) * 24);
        sb.Append(cards.Count).Append('|');

        const int headSample = 32;
        var headCount = Math.Min(cards.Count, headSample);
        for (var i = 0; i < headCount; i++)
        {
            sb.Append(BuildSearchCardKey(cards[i])).Append(';');
        }

        if (cards.Count > headSample)
        {
            const int tailSample = 8;
            var tailStart = Math.Max(headSample, cards.Count - tailSample);
            sb.Append("…|");
            for (var i = tailStart; i < cards.Count; i++)
            {
                sb.Append(BuildSearchCardKey(cards[i])).Append(';');
            }
        }

        return sb.ToString();
    }

    private static int CountUniqueSearchCardsInList(IReadOnlyList<MangaCard> cards)
    {
        if (cards.Count == 0)
        {
            return 0;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            seen.Add(BuildSearchCardKey(card));
        }

        return seen.Count;
    }

    private static int GetSearchSourceStatusLayoutBucket(double viewportWidth)
    {
        return viewportWidth switch
        {
            <= 0 => 0,
            < 620 => 1,
            < 920 => 2,
            < 1060 => 3,
            < 1260 => 4,
            _ => 5,
        };
    }

    private static bool IsSearchSourceFilterSelected(string? source, string? activeFilter)
    {
        if (string.Equals(activeFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(source, "all", StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(
            NormalizeSearchSourceKey(source),
            NormalizeSearchSourceKey(activeFilter),
            StringComparison.OrdinalIgnoreCase);
    }

    private string BuildSearchSourceStatusSignature(double viewportWidth, int layoutBucket)
    {
        var sb = new StringBuilder(256);
        sb.Append(_searchSourceFilter).Append('|');
        sb.Append(_searchTotalResults).Append('|');
        sb.Append(_searchCompletedSources).Append('|');
        sb.Append(_searchTotalSources).Append('|');
        sb.Append(layoutBucket).Append('|');
        sb.Append(viewportWidth.ToString("0", CultureInfo.InvariantCulture)).Append('|');

        foreach (var source in _searchSourceStates.Keys.OrderBy(GetSourceOrder).ThenBy(site => site, StringComparer.OrdinalIgnoreCase))
        {
            var state = _searchSourceStates[source];
            sb.Append(source)
                .Append(':')
                .Append((int)state.State)
                .Append(':')
                .Append(state.ResultCount)
                .Append(':')
                .Append(state.ErrorMessage ?? string.Empty)
                .Append(';');
        }

        return sb.ToString();
    }

    private void RenderSearchSourceStatusPanel()
    {
        _ = RenderSearchSourceStatusPanelAsync();
    }

    private Task RenderSearchSourceStatusPanelAsync()
    {
        if (!CanShowSearchSourceStatusUi() || _searchSourceStates.Count == 0)
        {
            HideSearchSourceStatusUi();
            _lastRenderedSearchSourceStatusSignature = null;
            _searchSourceChipStructure = null;
            return Task.CompletedTask;
        }

        var viewportWidth = SearchSourceStatusScrollViewer.ViewportWidth;
        if (viewportWidth <= 0)
        {
            viewportWidth = SearchSourceStatusScrollViewer.ActualWidth;
        }

        var layoutBucket = GetSearchSourceStatusLayoutBucket(viewportWidth);
        var signature = BuildSearchSourceStatusSignature(viewportWidth, layoutBucket);
        if (string.Equals(signature, _lastRenderedSearchSourceStatusSignature, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        var compactMode = viewportWidth > 0 && viewportWidth < 1060;
        var chipMaxWidth = compactMode ? 160.0 : 220.0;
        var orderedSources = _searchSourceStates.Keys
            .OrderBy(GetSourceOrder)
            .ThenBy(site => site, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var structure = layoutBucket + "|" + compactMode + "|" + string.Join("|", orderedSources);
        if (string.Equals(structure, _searchSourceChipStructure, StringComparison.Ordinal)
            && SearchSourceStatusPanel.Children.Count == orderedSources.Count + 1)
        {
            UpdateSearchSourceChipButton(SearchSourceStatusPanel.Children[0] as Button, compactMode, chipMaxWidth, "all", null);
            for (var index = 0; index < orderedSources.Count; index++)
            {
                var source = orderedSources[index];
                UpdateSearchSourceChipButton(
                    SearchSourceStatusPanel.Children[index + 1] as Button,
                    compactMode,
                    chipMaxWidth,
                    source,
                    _searchSourceStates[source]);
            }

            _lastRenderedSearchSourceStatusSignature = signature;
            _lastSearchSourceStatusLayoutBucket = layoutBucket;
            return Task.CompletedTask;
        }

        _lastRenderedSearchSourceStatusSignature = signature;
        _lastSearchSourceStatusLayoutBucket = layoutBucket;
        _searchSourceChipStructure = structure;

        SearchSourceStatusPanel.Children.Clear();
        SearchSourceStatusScrollViewer.Visibility = Visibility.Visible;
        if (viewportWidth > 0)
        {
            SearchSourceStatusPanel.Width = viewportWidth;
        }

        SearchSourceStatusPanel.Children.Add(CreateSearchSourceChipButton(compactMode, chipMaxWidth, "all", null));
        foreach (var source in orderedSources)
        {
            SearchSourceStatusPanel.Children.Add(
                CreateSearchSourceChipButton(compactMode, chipMaxWidth, source, _searchSourceStates[source]));
        }

        return Task.CompletedTask;
    }

    private Button CreateSearchSourceChipButton(
        bool compactMode,
        double chipMaxWidth,
        string source,
        SearchSourceResultState? state)
    {
        var button = new Button
        {
            Style = (TryFindResource("SearchSourceChipButtonStyle") as Style) ?? (Style)FindResource("SearchSourceChipButtonStyle"),
            Tag = source,
            MinWidth = compactMode ? 112 : 138,
            MaxWidth = chipMaxWidth,
        };
        button.Click += OnSearchSourceChipClick;
        UpdateSearchSourceChipButton(button, compactMode, chipMaxWidth, source, state);
        return button;
    }

    private void UpdateSearchSourceChipButton(
        Button? button,
        bool compactMode,
        double chipMaxWidth,
        string source,
        SearchSourceResultState? state)
    {
        if (button is null)
        {
            return;
        }

        var isAll = string.Equals(source, "all", StringComparison.OrdinalIgnoreCase);
        var label = isAll
            ? (compactMode ? $"All • {_searchTotalResults}" : $"All Sources • {_searchTotalResults}")
            : BuildSearchSourceChipLabel(state!, compactMode);
        if (button.Content is TextBlock text)
        {
            text.Text = label;
            text.MaxWidth = Math.Max(80, chipMaxWidth - 22);
        }
        else
        {
            button.Content = CreateSearchSourceChipText(label, chipMaxWidth);
        }

        button.MinWidth = compactMode ? 112 : 138;
        button.MaxWidth = chipMaxWidth;
        button.ToolTip = state is null || string.IsNullOrWhiteSpace(state.ErrorMessage)
            ? (isAll ? "All sources" : $"{SiteNameHelper.FormatDisplayName(source)} search status")
            : state.ErrorMessage;
        var progress = isAll
            ? (_searchCompletedSources >= _searchTotalSources
                ? SearchSourceProgress.Completed
                : SearchSourceProgress.Running)
            : state?.State ?? SearchSourceProgress.Pending;
        ApplySearchSourceChipTheme(button, progress, IsSearchSourceFilterSelected(source, _searchSourceFilter));
    }

    private static TextBlock CreateSearchSourceChipText(string text, double maxWidth)
    {
        return new TextBlock
        {
            Text = text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = Math.Max(80, maxWidth - 22),
        };
    }

    private void ApplySearchSourceChipTheme(Button button, SearchSourceProgress state, bool selected)
    {

        var (bgKey, borderKey, fgKey) = state switch
        {
            SearchSourceProgress.Pending => ("ThemeSurface141414Brush", "ThemeBorder292929Brush", "ThemeTextA9A9A9Brush"),
            SearchSourceProgress.Running => ("ThemeSurface151515Brush", "ThemeBorder3A3A3ABrush", "ThemeTextF2F2F2Brush"),
            SearchSourceProgress.Completed => ("ThemeSurface141414Brush", "ThemeBorder333333Brush", "ThemeTextF2F2F2Brush"),
            SearchSourceProgress.Timeout => ("ThemeSurface0D0D0DBrush", "ThemeBorder292929Brush", "ThemeText7A7A7ABrush"),
            SearchSourceProgress.Canceled => ("ThemeSurface0D0D0DBrush", "ThemeBorder232323Brush", "ThemeText7A7A7ABrush"),
            SearchSourceProgress.Failed => ("ThemeSurface0A0A0ABrush", "ThemeBorder232323Brush", "ThemeTextA9A9A9Brush"),
            SearchSourceProgress.Skipped => ("ThemeSurface0A0A0ABrush", "ThemeBorder232323Brush", "ThemeText7A7A7ABrush"),
            _ => ("ThemeSurface111111Brush", "ThemeBorder232323Brush", "ThemeTextA9A9A9Brush"),
        };

        if (selected)
        {
            (bgKey, borderKey, fgKey) = state switch
            {
                SearchSourceProgress.Completed => ("ThemeSurface202020Brush", "ThemeBorder5F5F5FBrush", "ThemeTextF2F2F2Brush"),
                SearchSourceProgress.Running => ("ThemeSurface181818Brush", "ThemeBorder4A4A4ABrush", "ThemeTextF2F2F2Brush"),
                SearchSourceProgress.Timeout => ("ThemeSurface141414Brush", "ThemeBorder333333Brush", "ThemeTextF2F2F2Brush"),
                SearchSourceProgress.Failed => ("ThemeSurface111111Brush", "ThemeBorder292929Brush", "ThemeTextF2F2F2Brush"),
                SearchSourceProgress.Skipped => ("ThemeSurface111111Brush", "ThemeBorder292929Brush", "ThemeTextF2F2F2Brush"),
                _ => ("ThemeSurface202020Brush", "ThemeBorder4A4A4ABrush", "ThemeTextF2F2F2Brush"),
            };
        }

        button.SetResourceReference(Control.BackgroundProperty, bgKey);
        button.SetResourceReference(Control.BorderBrushProperty, borderKey);
        button.SetResourceReference(Control.ForegroundProperty, fgKey);
        button.FontWeight = selected ? FontWeights.Bold : FontWeights.SemiBold;
    }

    private async void OnSearchSourceChipClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button button || button.Tag is not string tag)
            {
                return;
            }

            var normalizedTag = NormalizeSearchSourceKey(tag);
            if (string.IsNullOrWhiteSpace(normalizedTag))
            {
                return;
            }

            if (IsSearchSourceFilterSelected(normalizedTag, _searchSourceFilter))
            {
                if (string.Equals(normalizedTag, "all", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                normalizedTag = "all";
            }
            else if (!string.Equals(normalizedTag, "all", StringComparison.OrdinalIgnoreCase)
                     && !TryResolveSearchSourceKey(normalizedTag, out normalizedTag))
            {
                SetSearchStatusText($"No search bucket is available for {SiteNameHelper.FormatDisplayName(tag)}.");
                return;
            }

            var previousSourceFilter = _searchSourceFilter ?? string.Empty;
            _searchSourceFilter = normalizedTag;
            if (!string.Equals(previousSourceFilter, normalizedTag, StringComparison.OrdinalIgnoreCase))
            {
                ActivityTrackingService.Instance.Record(
                    ActivityTrackingService.BucketForMode(UserPreferencesService.Instance.AppMediaMode),
                    ActivityTrackingService.EventSourceSwitch,
                    site: normalizedTag,
                    detail: previousSourceFilter + ">" + normalizedTag);
            }
            _lastRenderedSearchSnapshotCount = -1;
            _lastRenderedSearchSnapshotFilter = null;
            _lastRenderedSearchSnapshotSignature = null;
            _lastRenderedSearchSourceStatusSignature = null;
            await RenderSearchSourceStatusPanelAsync();

            var expectedVersion = _loadVersion;
            await RenderSearchSnapshotAsync(expectedVersion, keepSkeleton: false);

            if (expectedVersion != _loadVersion || !_isSearchModeActive)
            {
                return;
            }

            var visibleCount = _currentPayload?.Updated.Count ?? 0;
            if (string.Equals(_searchSourceFilter, "all", StringComparison.OrdinalIgnoreCase))
            {
                SetSearchStatusText($"Showing all sources. {visibleCount} results visible.");
            }
            else
            {
                SetSearchStatusText($"Showing {visibleCount} results from {SiteNameHelper.FormatDisplayName(_searchSourceFilter)}.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.search", "Unhandled exception in search source chip click.", ex);
            SetSearchStatusText(UiCopy.CouldNotLoad("search filter", ex.Message));
        }
    }

    private static string BuildSearchSourceChipLabel(SearchSourceResultState state, bool compactMode)
    {
        var sourceName = SiteNameHelper.FormatDisplayName(state.Site);
        if (compactMode)
        {
            return state.State switch
            {
                SearchSourceProgress.Pending => $"{sourceName} • queued",
                SearchSourceProgress.Running => $"{sourceName} • loading",
                SearchSourceProgress.Completed => $"{sourceName} • {state.ResultCount}",
                SearchSourceProgress.Timeout => $"{sourceName} • timeout",
                SearchSourceProgress.Canceled => $"{sourceName} • canceled",
                SearchSourceProgress.Failed => $"{sourceName} • error",
                SearchSourceProgress.Skipped => $"{sourceName} • skipped",
                _ => sourceName,
            };
        }

        return state.State switch
        {
            SearchSourceProgress.Pending => $"{sourceName} • queued",
            SearchSourceProgress.Running => $"{sourceName} • searching...",
            SearchSourceProgress.Completed => state.ResultCount > 0
                ? $"{sourceName} • {state.ResultCount} • {FormatDurationCompact(state.Elapsed)}"
                : $"{sourceName} • 0",
            SearchSourceProgress.Timeout => $"{sourceName} • timed out",
            SearchSourceProgress.Canceled => $"{sourceName} • canceled",
            SearchSourceProgress.Failed => $"{sourceName} • error",
            SearchSourceProgress.Skipped => $"{sourceName} • skipped",
            _ => sourceName,
        };
    }

    private static string FormatDurationCompact(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds >= 1)
        {
            return $"{elapsed.TotalSeconds:0.0}s";
        }

        return $"{Math.Max(1, elapsed.TotalMilliseconds):0}ms";
    }

    private void HideSearchSourceStatusUi()
    {
        SearchSourceStatusPanel.Children.Clear();
        SearchSourceStatusPanel.Width = double.NaN;
        SearchSourceStatusScrollViewer.Visibility = Visibility.Collapsed;
        SearchStatusTextBlock.Visibility = Visibility.Collapsed;
        SearchStatusTextBlock.Text = string.Empty;
        _lastRenderedSearchSourceStatusSignature = null;
    }

    private void OnSearchSourceStatusHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!CanShowSearchSourceStatusUi() || SearchSourceStatusScrollViewer.Visibility != Visibility.Visible || _searchSourceStates.Count == 0)
        {
            return;
        }

        var layoutBucket = GetSearchSourceStatusLayoutBucket(e.NewSize.Width);
        if (layoutBucket == _lastSearchSourceStatusLayoutBucket && e.PreviousSize.Width > 0)
        {
            return;
        }

        _lastSearchSourceStatusLayoutBucket = layoutBucket;
        _lastRenderedSearchSourceStatusSignature = null;
        RenderSearchSourceStatusPanel();
    }

    private void CancelActiveSearch(string? statusMessage = null)
    {
        if (!_searchInProgress)
        {
            return;
        }

        _manualSearchCancelRequested = true;
        CancelPendingSearchUiRefresh();
        try
        {
            _searchCts?.Cancel();
        }
        catch
        {

        }

        var message = statusMessage;
        if (string.IsNullOrWhiteSpace(message))
        {
            var profile = SourceProfiles.GetSearchProfile(_currentSite);
            message = $"Stopping {profile.TierLabel} search...";
        }

        SetSearchStatusText(message);
    }


    private void EnsureDashboardVisibleForSearch()
    {
        try
        {
            var leaveOverlay = IsSeriesViewActive()
                || IsInsightsViewActive()
                || IsProfileViewActive()
                || (SeriesScrollViewer is not null && SeriesScrollViewer.Visibility == Visibility.Visible)
                || (DashboardGrid is not null && DashboardGrid.Visibility != Visibility.Visible);

            if (!leaveOverlay)
            {
                return;
            }

            PrepareLeavingSeriesForDashboardNavigation();
            _dashboardSection = DashboardSectionMode.Home;
            try { UpdateTopNavActivePill(immediate: true); } catch { }

            ShowDashboardMode(animate: false);
            SetDashboardBookmarkMode(false);
            try { LatestSectionTitle.Text = "Search Results"; } catch { }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("search", $"EnsureDashboardVisibleForSearch failed: {ex.Message}");
        }
    }

    private void SetSearchModeLayout(bool active, bool animate = true)
    {
        if (_isSearchModeActive == active)
        {
            if (!active && (HasSearchSessionState() || IsSearchSourceStatusUiVisible()))
            {
                ClearSearchSessionState();
                HideSearchSourceStatusUi();
            }


            if (active)
            {
                EnsureDashboardVisibleForSearch();
            }

            RefreshLatestLoadMoreButton();
            ScheduleLatestScrollUiRefresh();
            SchedulePopularScrollUiRefresh();
            return;
        }

        _isSearchModeActive = active;
        animate = ShouldAnimateViewTransition(animate);

        if (active)
        {
            _lastDashboardRenderSignature = null;
            _lastDashboardLayoutFingerprint = DashboardRenderer.BuildLayoutFingerprint(isSearchModeActive: true);
            HeroRailContainer.Visibility = Visibility.Collapsed;
            StopHeroAutoScroll();
            _heroManualScrollTimer?.Stop();
            _heroManualScrollTimer = null;
            LatestSectionTitle.Text = "Search Results";

            if (animate && LatestContentGrid != null)
            {
                if (LatestContentGrid.RenderTransform is not TranslateTransform) LatestContentGrid.RenderTransform = new TranslateTransform();
                var bounceAnim = new DoubleAnimation(-12, 0, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                LatestContentGrid.RenderTransform.BeginAnimation(TranslateTransform.YProperty, bounceAnim);
            }


            ++_searchPopularSectionTransitionVersion;
            HidePopularSectionChrome();
            HideHeroRailInstant();
            StopHeroAutoScroll();
            DashboardPopularColumn.Width = new GridLength(0);
            DashboardGapColumn.Width = new GridLength(0);
            DashboardMainColumn.Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            ++_searchPopularSectionTransitionVersion;


            if (ShouldShowHomeDashboardChrome())
            {
                LatestSectionTitle.Text = "Latest Updates";
            }


            try
            {
                PopularSectionBorder.BeginAnimation(OpacityProperty, null);
            }
            catch { }

            SyncDashboardChromeForCurrentSection();


            if (ShouldShowHomeDashboardChrome()
                && PopularSectionBorder is not null
                && PopularSectionBorder.Visibility == Visibility.Visible
                && PopularSectionBorder.Opacity < 0.99)
            {
                ShowPopularSectionChrome();
            }
        }

        SearchStatusTextBlock.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (!active)
        {
            ClearSearchSessionState();
            HideSearchSourceStatusUi();
            if (_dashboardSection == DashboardSectionMode.Home && !_isBookmarksDashboardActive)
            {
                _ = RestoreHomeFeedAfterSearch();
            }
        }

        RefreshLatestLoadMoreButton();
        ScheduleLatestScrollUiRefresh();
        SchedulePopularScrollUiRefresh();
    }

    private bool CanShowSearchSourceStatusUi()
    {
        return _isSearchModeActive &&
               _dashboardSection == DashboardSectionMode.Home &&
               !_isBookmarksDashboardActive;
    }

    private void RestorePopularSection()
    {
        if (!IsLoaded) return;


        SyncDashboardChromeForCurrentSection();
        if (ShouldShowHomeDashboardChrome())
        {
            ShowPopularSectionChrome();
        }
    }

    private void SetSearchStatusText(string text)
    {
        var safe = text ?? string.Empty;
        SearchStatusTextBlock.Text = safe;
        SearchStatusTextBlock.Visibility = CanShowSearchSourceStatusUi()
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_isSearchModeActive)
        {
            StatusTextBlock.Text = safe;
        }
    }

    private async Task RestoreHomeFeedAfterSearch()
    {
        if (_dashboardSection != DashboardSectionMode.Home || _isBookmarksDashboardActive)
        {
            return;
        }

        if (_homePayload is null || (_homePayload.Updated.Count == 0 && _homePayload.Popular.Count == 0))
        {
            return;
        }

        _currentPayload = _homePayload;
        PurgeNonHomeLatestPanelContent();

        if (HasValidCachedHomeDashboardPanels())
        {
            EnsureHeroAutoScrollRunning();
            return;
        }

        _lastDashboardRenderSignature = null;
        _lastDashboardLayoutFingerprint = null;
        var homeVersion = ++_loadVersion;
        await PopulateDashboardAsync(_currentPayload, homeVersion, DashboardPopulateMode.Content, showLoadingSkeletons: false);
        EnsureHeroAutoScrollRunning();
    }
}
