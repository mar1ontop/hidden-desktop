using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using System.IO;
using System.Text.RegularExpressions;
using System.Text.Json;
using Nf10.Core.Bridge;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop;

namespace Nf10.Desktop.Services;

public sealed class PythonScraperService : IScraperService, IDisposable
{
    private static readonly Regex ChapterLabelInTitleRegex = new(
        @"(?:^|[\s|\-–—])(?:chapter|ch\.?)\s*(\d+(?:\.\d+)?(?:\s*(?:v|vol\.?)\s*\d+)?[^\|]*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SearchTokenRegex = new("[a-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CacheFileIdSanitizeRegex = new(@"[^a-zA-Z0-9._-]", RegexOptions.Compiled);
    private static readonly HashSet<string> SearchStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "in", "and", "to", "for", "is", "on", "at",
    };
    private volatile string _pythonExecutable = string.Empty;
    private volatile string _bridgeScript = string.Empty;
    private volatile string _bridgeWorkingDirectory = string.Empty;
    private static readonly string HomeCacheDir = Path.Combine(
        AppDataPaths.LocalApplicationData, "NF10", "home_cache");
    private static readonly TimeSpan HomeCacheMaxAge = TimeSpan.FromHours(2);
    private static readonly TimeSpan HomeCacheStaleFallbackMaxAge = TimeSpan.FromHours(18);
    private static readonly TimeSpan HomeBackgroundRefreshThrottle = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan HomeBackgroundRefreshTimeout = TimeSpan.FromSeconds(24);
    private const string HomeCacheSchemaVersion = "v2";
    internal static readonly TimeSpan HomeUiReuseTtl = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan HomeMemoryCacheTtl = HomeUiReuseTtl;
    private static readonly TimeSpan LatestBatchMemoryCacheTtl = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan DetailsMemoryCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DetailsDiskCacheTtl = TimeSpan.FromHours(18);
    private static readonly TimeSpan DetailsDiskStaleFallbackMaxAge = TimeSpan.FromDays(3);
    private static readonly TimeSpan ChaptersMemoryCacheTtl = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan ChaptersDiskCacheTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan ChaptersDiskStaleFallbackMaxAge = TimeSpan.FromDays(3);
    private static readonly TimeSpan ChaptersMemoryCacheSoftTtl = TimeSpan.FromMinutes(18);


    private static readonly TimeSpan EpisodeVariantsMemoryCacheTtl = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan ChapterContentMemoryCacheTtl = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan SearchMemoryCacheTtl = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan LatestChapterLabelsMemoryCacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan LatestChapterLabelsDiskCacheTtl = TimeSpan.FromHours(6);
    private static readonly string LatestChapterLabelsCacheDir = Path.Combine(
        AppDataPaths.LocalApplicationData, "NF10", "latest_chapter_labels");
    private static readonly string DetailsCacheDir = Path.Combine(
        AppDataPaths.LocalApplicationData, "NF10", "manga_details_cache");
    private static readonly string ChaptersCacheDir = Path.Combine(
        AppDataPaths.LocalApplicationData, "NF10", "manga_chapters_cache");
    private const string DetailsCacheSchemaVersion = "v1";


    private const string ChaptersCacheSchemaVersion = "v2";
    private const int MaxLatestChapterLabelsMemoryCacheEntries = 4000;
    private static readonly TimeSpan BridgeInteractiveCommandTimeout = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan AllSourcesPerSiteHomeTimeout = TimeSpan.FromSeconds(14);

    private static readonly TimeSpan AllSourcesHomeOverallTimeout = TimeSpan.FromSeconds(48);
    private static readonly TimeSpan BridgeLatestChapterLabelsMaxTimeout = TimeSpan.FromSeconds(60);
    private const int AllSourcesSearchConcurrency = 6;
    private const int AllSourcesHomeConcurrency = 8;
    private const int MaxHomeMemoryCacheEntries = 24;
    private const int MaxLatestBatchMemoryCacheEntries = 320;
    private const int MaxDetailsMemoryCacheEntries = 800;
    private const int MaxChaptersMemoryCacheEntries = 1200;
    private const int MaxEpisodeVariantsMemoryCacheEntries = 400;
    private const int MaxChapterContentMemoryCacheEntries = 1200;
    private const int MaxSearchMemoryCacheEntries = 1400;
    private const int CacheTrimStride = 48;
    private static readonly int BridgeInteractivePoolSize = PythonProcessEnvironment.ResolveBridgeInteractivePoolSize();
    private static readonly TimeSpan BridgeWorkerIdleTtl = TimeSpan.FromMinutes(3);


    private const int MaxBridgeImageBase64Chars = 14_000_000;
    private const int MaxBridgeImageDownloadBytes = 12 * 1024 * 1024;
    private const int MaxBridgeResponseLineChars = 16_000_000;
    private const int MaxBridgeStderrChars = 64_000;


    internal const int MaxDiskCachePayloadBytes = MaxBridgeResponseLineChars;
    private static readonly TimeSpan BridgeImageDownloadTimeout = TimeSpan.FromSeconds(45);
    private static readonly Lazy<PythonScraperService> SharedBridge = new(() => new PythonScraperService());


    public static PythonScraperService SharedInstance => SharedBridge.Value;
    private static readonly JsonSerializerOptions SharedJsonOptions = ScraperBridgeJson.DeserializeOptions;
    private static readonly ConcurrentDictionary<string, TimedValue<HomePayload>> HomeMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<LatestBatchResult>> LatestBatchMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<MangaDetails>> DetailsMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<IReadOnlyList<ChapterItem>>> ChaptersMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<EpisodeVariantSet>> EpisodeVariantsMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<ChapterContent>> ChapterContentMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<IReadOnlyList<MangaCard>>> SearchMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SearchCacheEpochMarker> SearchCacheEpochMarkers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, TimedValue<string>> LatestChapterLabelsMemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> HomeBackgroundRefreshMarkers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<HomePayload>> HomeInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<LatestBatchResult>> LatestBatchInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<MangaDetails>> DetailsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<ChapterItem>>> ChaptersInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<EpisodeVariantSet>> EpisodeVariantsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<ChapterContent>> ChapterContentInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<MangaCard>>> SearchInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyDictionary<string, string>>> LatestChapterLabelsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, object> InFlightCreationLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> PooledInteractiveCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_sources",
        "get_home_page_sections",
        "get_latest_batch",
        "search_manga",
        "get_manga_details",
        "get_chapters",
        "get_episode_variants",
        "get_latest_chapter_labels",
        "get_chapter_details",
        "download_image",
    };
    private static readonly InteractiveBridgeWorker[] BridgeInteractiveWorkers = CreateBridgeWorkers();


    private static readonly ConcurrentDictionary<Process, byte> ActiveOneshotBridgeProcesses = new();
    private static int _bridgeInteractiveWorkerCursor = -1;
    private static int _bridgeShutdownRequested;
    private static int _cacheTrimTick;

    static PythonScraperService()
    {
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => ShutdownSharedBridge();
    }
    private static long _globalCacheEpoch;
    private static readonly ConcurrentDictionary<string, long> CacheEpochs = new(StringComparer.OrdinalIgnoreCase);


    private static readonly object DiskCacheMutationGate = new();

    private readonly record struct CacheEpochSnapshot(long GlobalEpoch, long ScopeEpoch);

    private readonly record struct SearchCacheEpochMarker(
        CacheEpochSnapshot? ScopeEpoch,
        string? ScopeEpochKey,
        long? GlobalEpoch);

    private static CacheEpochSnapshot CaptureCacheEpoch(string scopeKey)
    {
        return new CacheEpochSnapshot(
            Volatile.Read(ref _globalCacheEpoch),
            CacheEpochs.TryGetValue(scopeKey, out var scopeEpoch) ? scopeEpoch : 0);
    }

    private static bool IsCacheEpochCurrent(CacheEpochSnapshot snapshot, string scopeKey)
    {
        if (snapshot.GlobalEpoch != Volatile.Read(ref _globalCacheEpoch))
        {
            return false;
        }

        return !CacheEpochs.TryGetValue(scopeKey, out var scopeEpoch) || scopeEpoch == snapshot.ScopeEpoch;
    }

    private static void BumpCacheEpoch(string scopeKey)
    {
        CacheEpochs.AddOrUpdate(scopeKey, 1, static (_, value) => value + 1);
    }

    private static void BumpGlobalCacheEpoch()
    {
        Interlocked.Increment(ref _globalCacheEpoch);
    }

    private static long CaptureGlobalCacheEpoch() => Volatile.Read(ref _globalCacheEpoch);

    private static bool IsGlobalCacheEpochCurrent(long snapshot) =>
        snapshot == Volatile.Read(ref _globalCacheEpoch);

    private static bool IsDiskCacheEpochValid(string scopeKey, long fileEpoch)
    {
        if (CacheEpochs.TryGetValue(scopeKey, out var currentEpoch))
        {


            return fileEpoch == currentEpoch;
        }
        return true;
    }

    private static string HomeEpochKey(string site) => $"home:{NormalizeSite(site)}";
    private static string LatestSiteEpochKey(string site) => $"latest:{NormalizeSite(site)}";
    private static string LatestLabelSiteEpochKey(string site) => $"label:{NormalizeSite(site)}";
    private static string SeriesSiteEpochKey(string site) => $"series:{NormalizeSite(site)}";
    private static string ChapterContentEpochKey(string site, string mangaId, string chapterId) =>
        $"chapter:{NormalizeSite(site)}|{(mangaId ?? string.Empty).Trim()}|{(chapterId ?? string.Empty).Trim()}";

    public PythonScraperService()
    {
        AppLogger.Info("bridge", $"Interactive worker pool size={BridgeInteractivePoolSize}");
        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        _pythonExecutable = ResolvePython(root) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_pythonExecutable) || !IsTrustedPythonExecutable(_pythonExecutable))
        {
            AppLogger.Warn("bridge", $"No trusted Python executable found ({(string.IsNullOrEmpty(_pythonExecutable) ? "null" : _pythonExecutable)}). Scraper features will be unavailable until setup completes.");
            _pythonExecutable = string.Empty;
        }

        _bridgeScript = ProjectPaths.BridgeScriptPath(root);
        _bridgeWorkingDirectory = Path.GetDirectoryName(_bridgeScript) ?? root;
        if (!File.Exists(_bridgeScript))
        {
            AppLogger.Warn("bridge", $"Bridge script not located at {_bridgeScript}. Scraper will fail until present.");

        }
    }


    public void ReinitializePython()
    {
        var root = ProjectPaths.ResolveRepoRoot();
        var python = ResolvePython(root);
        if (!string.IsNullOrWhiteSpace(python) && IsTrustedPythonExecutable(python))
        {
            var pythonChanged = !string.Equals(_pythonExecutable, python, StringComparison.OrdinalIgnoreCase);
            var bridgeScript = ProjectPaths.BridgeScriptPath(root);
            var bridgeScriptChanged = !string.Equals(_bridgeScript, bridgeScript, StringComparison.OrdinalIgnoreCase);

            _pythonExecutable = python;
            _bridgeScript = bridgeScript;
            _bridgeWorkingDirectory = Path.GetDirectoryName(_bridgeScript) ?? root;


            if (pythonChanged || bridgeScriptChanged)
            {
                RecycleIdleInteractiveBridgeWorkers();
            }

            AppLogger.Info("bridge", $"Python re-initialized after bootstrap: {python}");
        }
        else
        {
            AppLogger.Warn("bridge", $"ReinitializePython: still no trusted executable found ({python ?? "null"}).");
        }
    }

    public async Task<IReadOnlyList<string>> GetAvailableSourcesAsync(CancellationToken cancellationToken = default)
    {
        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var bridgeToken = bridgeTimeout.Token;
        try
        {
            var output = await RunBridgeCommandAsync(
                "list_sources",
                new Dictionary<string, object?>(),
                bridgeToken);
            if (!ScraperBridgeJson.TryDeserialize(output, out BridgeSourceListPayloadDto? payload))
            {
                AppLogger.Warn("bridge.parse", "command=list_sources status=parse-null");
            }

            var rawSources = payload?.ResolveSources();
            if (rawSources is { Count: > 0 })
            {
                SiteNameHelper.SyncAvailableSites(rawSources);
            }

            var sources = (rawSources ?? [])
                .Select(static source => SiteNameHelper.TryNormalizeSite(source, out var normalized)
                    ? normalized
                    : null)
                .OfType<string>()
                .Where(s => SiteNameHelper.IsBrowsableSite(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return sources is { Count: > 0 }
                ? sources
                : SiteNameHelper.SupportedSites;
        }
        catch (OperationCanceledException) when (bridgeTimeout.IsTimeout && !cancellationToken.IsCancellationRequested)
        {
            AppLogger.Warn("bridge", "command=list_sources status=outer-timeout");
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return SiteNameHelper.SupportedSites;
        }
    }

    public async Task<HomePayload> GetHomeAsync(string site, CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        var normalized = NormalizeSite(site);
        if (normalized == "community_pulse")
        {
            return await GetHomeForCommunityPulseAsync(cancellationToken, forceRefresh).ConfigureAwait(false);
        }
        if (normalized != "all")
        {
            return await GetHomeForSiteAsync(normalized, cancellationToken, forceRefresh);
        }

        var enabledSites = ResolveEnabledHomeFeedSites();
        if (enabledSites.Count == 0)
        {
            return new HomePayload { Updated = [], Popular = [] };
        }


        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(AllSourcesHomeOverallTimeout);
        var overallToken = overallCts.Token;

        var gate = new SemaphoreSlim(AllSourcesHomeConcurrency, AllSourcesHomeConcurrency);
        try
        {
            var tasks = enabledSites.Select(async feedSite =>
            {
                var acquired = false;
                try
                {
                    await gate.WaitAsync(overallToken).ConfigureAwait(false);
                    acquired = true;


                    using var siteCts = CancellationTokenSource.CreateLinkedTokenSource(overallToken);
                    siteCts.CancelAfter(AllSourcesPerSiteHomeTimeout);
                    return await GetHomeForSiteSafeAsync(feedSite, siteCts.Token, cancellationToken, forceRefresh).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {

                    return new HomeSiteFetchResult(new HomePayload { Updated = [], Popular = [] }, Failed: true);
                }
                finally
                {
                    if (acquired)
                    {
                        try { gate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            }).ToArray();


            HomeSiteFetchResult[] results;
            try
            {
                results = await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ObserveFanOutTasksAsync(tasks).ConfigureAwait(false);
                throw;
            }
            catch
            {
                await ObserveFanOutTasksAsync(tasks).ConfigureAwait(false);
                throw;
            }

            var failedSources = results.Count(r => r.Failed);

            var updated = DedupeCardsBySourceId(results.Select(r => r.Payload).SelectMany(p => p.Updated));

            var popular = DedupeCardsBySourceId(results.Select(r => r.Payload).SelectMany(p => p.Popular));

            return new HomePayload
            {
                Updated = updated,
                Popular = popular,
                HomeSourcesAttempted = enabledSites.Count,
                HomeSourcesFailed = failedSources,
            };
        }
        finally
        {
            gate.Dispose();
        }
    }

    public async Task<LatestBatchResult> GetLatestBatchAsync(
        string site,
        int offset,
        int limit,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        var normalized = NormalizeSite(site);
        if (normalized == "all")
        {
            return new LatestBatchResult { Cards = [], HasMore = false, NextOffset = 0 };
        }

        if (normalized == "community_pulse")
        {
            var home = await GetHomeForCommunityPulseAsync(cancellationToken, forceRefresh).ConfigureAwait(false);
            var safeOffsetCommunity = Math.Max(0, offset);
            var safeLimitCommunity = Math.Clamp(limit, 1, 200);
            var slice = home.Updated.Skip(safeOffsetCommunity).Take(safeLimitCommunity).ToList();
            return new LatestBatchResult
            {
                Cards = slice,
                HasMore = safeOffsetCommunity + safeLimitCommunity < home.Updated.Count,
                NextOffset = safeOffsetCommunity + slice.Count,
            };
        }

        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 200);
        var latestCacheKey = $"{normalized}|{safeOffset}|{safeLimit}";
        if (forceRefresh)
        {
            InvalidateSiteLatestBatchCaches(normalized);
        }
        else if (TryGetCachedLatestBatch(latestCacheKey, out var cachedBatch))
        {
            return cachedBatch!;
        }

        var inFlight = GetOrAddInFlightTask(
            LatestBatchInFlight,
            latestCacheKey,
            () => FetchLatestBatchAsync(normalized, safeOffset, safeLimit, CancellationToken.None));
        return await inFlight.WaitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MangaCard>> SearchAsync(string site, string query, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeSite(site);
        var normalizedQuery = NormalizeSearchText(query);
        var mediaMode = UserPreferencesService.Instance.AppMediaMode;
        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            return [];
        }

        if (normalized == "community_pulse")
        {
            return await SearchAsync("all", query, cancellationToken).ConfigureAwait(false);
        }

        if (normalized != "all")
        {
            var searchKey = $"{normalized}|{normalizedQuery}";
            if (TryGetCachedSearch(searchKey, out var cachedResults))
            {
                return cachedResults!;
            }


            return await WaitSharedInFlightWithRetryAsync(
                SearchInFlight,
                searchKey,
                () => SearchForSiteAsync(normalized, query, CancellationToken.None),
                ct => SearchForSiteAsync(normalized, query, ct),
                cancellationToken);
        }

        var allSearchKey = $"all|{mediaMode}|{normalizedQuery}";
        if (TryGetCachedSearch(allSearchKey, out var cachedAllResults))
        {
            return cachedAllResults!;
        }


        return await WaitSharedInFlightWithRetryAsync(
            SearchInFlight,
            allSearchKey,
            () => SearchAllSitesAsync(query, mediaMode, CancellationToken.None),
            ct => SearchAllSitesAsync(query, mediaMode, ct),
            cancellationToken);
    }

    public async Task<MangaDetails> GetMangaDetailsAsync(
        string site,
        string mangaId,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        var normalizedSite = NormalizeSite(site);
        var cacheKey = BuildSeriesCacheKey(normalizedSite, mangaId);
        if (!forceRefresh && TryGetCachedDetails(cacheKey, out var cachedDetails))
        {
            return cachedDetails!;
        }


        if (forceRefresh
            && DetailsInFlight.TryGetValue(cacheKey, out var normalInFlight)
            && !normalInFlight.IsCanceled
            && !normalInFlight.IsFaulted)
        {
            return await normalInFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var inFlightKey = forceRefresh ? $"{cacheKey}|refresh" : cacheKey;

        return await WaitSharedInFlightWithRetryAsync(
            DetailsInFlight,
            inFlightKey,
            () => FetchMangaDetailsAsync(normalizedSite, mangaId, forceRefresh, CancellationToken.None),
            ct => FetchMangaDetailsAsync(normalizedSite, mangaId, forceRefresh, ct),
            cancellationToken);
    }


    public static bool TryGetWarmMangaDetails(string site, string mangaId, out MangaDetails? details)
    {
        details = null;
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            return false;
        }

        var cacheKey = BuildSeriesCacheKey(NormalizeSite(site), mangaId);
        return TryGetCachedDetails(cacheKey, out details);
    }


    public static void PrefetchSeriesData(string site, string mangaId, bool includeChapters = true)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            return;
        }

        var normalizedSite = NormalizeSite(site);
        var trimmedId = mangaId.Trim();
        var cacheKey = BuildSeriesCacheKey(normalizedSite, trimmedId);
        var detailsWarm = TryGetCachedDetails(cacheKey, out _);
        var chaptersWarm = true;
        var chaptersSoftExpired = false;
        if (includeChapters)
        {
            chaptersWarm = TryGetCachedChapters(cacheKey, out _, out chaptersSoftExpired);
        }

        if (detailsWarm && chaptersWarm && !chaptersSoftExpired)
        {
            return;
        }


        try
        {

            if (!detailsWarm)
            {
                _ = GetOrAddInFlightTask(
                    DetailsInFlight,
                    cacheKey,
                    () => SharedInstance.FetchMangaDetailsAsync(
                        normalizedSite,
                        trimmedId,
                        forceRefresh: false,
                        cancellationToken: CancellationToken.None));
            }

            if (includeChapters && (!chaptersWarm || chaptersSoftExpired))
            {
                _ = GetOrAddInFlightTask(
                    ChaptersInFlight,
                    cacheKey,
                    () => SharedInstance.FetchChaptersAsync(normalizedSite, trimmedId, CancellationToken.None));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("bridge.prefetch", $"Series prefetch skipped site={normalizedSite} id={trimmedId}: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<ChapterItem>> GetChaptersAsync(string site, string mangaId, CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        var normalizedSite = NormalizeSite(site);
        var cacheKey = BuildSeriesCacheKey(normalizedSite, mangaId);
        if (!forceRefresh && TryGetCachedChapters(cacheKey, out var cachedChapters, out var softExpired))
        {
            if (softExpired)
            {

                _ = GetOrAddInFlightTask(
                    ChaptersInFlight,
                    cacheKey,
                    () => FetchChaptersAsync(normalizedSite, mangaId, CancellationToken.None));
            }

            return cachedChapters!;
        }


        if (forceRefresh
            && ChaptersInFlight.TryGetValue(cacheKey, out var normalInFlight)
            && !normalInFlight.IsCanceled
            && !normalInFlight.IsFaulted)
        {
            return await normalInFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var inFlightKey = forceRefresh ? $"{cacheKey}|refresh" : cacheKey;

        return await WaitSharedInFlightWithRetryAsync(
            ChaptersInFlight,
            inFlightKey,
            () => FetchChaptersAsync(normalizedSite, mangaId, CancellationToken.None, forceRefresh),
            ct => FetchChaptersAsync(normalizedSite, mangaId, ct, forceRefresh),
            cancellationToken);
    }

    public async Task<EpisodeVariantSet> GetEpisodeVariantsAsync(
        string site,
        string mangaId,
        CancellationToken cancellationToken = default)
    {
        var normalizedSite = NormalizeSite(site);
        var normalizedId = (mangaId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedId) || !SiteNameHelper.IsAnimeSite(normalizedSite))
        {
            return new EpisodeVariantSet();
        }

        var cacheKey = BuildSeriesCacheKey(normalizedSite, normalizedId);
        if (TryGetCachedEpisodeVariants(cacheKey, out var cached))
        {
            return cached!;
        }

        return await WaitSharedInFlightWithRetryAsync(
            EpisodeVariantsInFlight,
            cacheKey,
            () => FetchEpisodeVariantsAsync(normalizedSite, normalizedId, CancellationToken.None),
            ct => FetchEpisodeVariantsAsync(normalizedSite, normalizedId, ct),
            cancellationToken);
    }

    public IReadOnlyDictionary<string, string> GetCachedLatestChapterLabels(string site, IReadOnlyList<string> mangaIds)
    {
        var normalizedSite = NormalizeSite(site);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawId in mangaIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                continue;
            }

            var mangaId = rawId.Trim();
            if (TryGetCachedLatestChapterLabel(normalizedSite, mangaId, out var label))
            {
                result[mangaId] = label;
            }
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetLatestChapterLabelsAsync(
        string site,
        IReadOnlyList<string> mangaIds,
        CancellationToken cancellationToken = default)
    {
        var normalizedSite = NormalizeSite(site);
        if (normalizedSite == "community_pulse")
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var distinctIds = mangaIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();

        if (distinctIds.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var missingIds = new List<string>();
        foreach (var mangaId in distinctIds)
        {
            if (TryGetCachedLatestChapterLabel(normalizedSite, mangaId, out var cachedLabel))
            {
                merged[mangaId] = cachedLabel;
            }
            else
            {
                missingIds.Add(mangaId);
            }
        }

        if (missingIds.Count == 0)
        {
            return merged;
        }

        var labelEpochKey = LatestLabelSiteEpochKey(normalizedSite);
        var labelEpochAtStart = CaptureCacheEpoch(labelEpochKey);
        const int bridgeBatchSize = 80;
        for (var offset = 0; offset < missingIds.Count; offset += bridgeBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = missingIds.Skip(offset).Take(bridgeBatchSize).ToList();
            var dedupKey = BuildLatestChapterLabelsCacheKey(normalizedSite, batch);
            var inFlight = GetOrAddInFlightTask(
                LatestChapterLabelsInFlight,
                dedupKey,
                () => FetchLatestChapterLabelsAsync(normalizedSite, batch, labelEpochAtStart, labelEpochKey, CancellationToken.None));
            var fetched = await inFlight.WaitAsync(cancellationToken);
            foreach (var pair in fetched)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                {
                    continue;
                }

                merged[pair.Key.Trim()] = pair.Value.Trim();
            }
        }

        return merged;
    }

    private async Task<IReadOnlyDictionary<string, string>> FetchLatestChapterLabelsAsync(
        string normalizedSite,
        IReadOnlyList<string> distinctIds,
        CacheEpochSnapshot epochAtStart,
        string epochKey,
        CancellationToken cancellationToken = default)
    {
        var output = await RunBridgeCommandAsync(
            "get_latest_chapter_labels",
            new Dictionary<string, object?>
            {
                ["site"] = normalizedSite,
                ["manga_ids"] = distinctIds,
            },
            cancellationToken);

        if (!ScraperBridgeJson.TryDeserialize(output, out BridgeLatestChapterLabelsDto? payload) ||
            payload?.Labels is null)
        {
            ThrowIfBridgePayloadInvalid("get_latest_chapter_labels", normalizedSite, output);
        }

        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in payload.Labels)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            var mangaId = pair.Key.Trim();
            var label = pair.Value.Trim();
            SetLatestChapterLabelCache(normalizedSite, mangaId, label, epochAtStart, epochKey);
            labels[mangaId] = label;
        }

        return labels;
    }

    public static Task<byte[]?> DownloadImageViaBridgeAsync(string url, string site, CancellationToken cancellationToken = default)
    {
        return SharedBridge.Value.DownloadImageViaBridgeCoreAsync(url, site, cancellationToken);
    }

    internal async Task<byte[]?> DownloadImageViaBridgeCoreAsync(string url, string site, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(site))
        {
            return null;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {

                var output = await SendBridgeInteractiveCommandAsync(
                    "download_image",
                    new Dictionary<string, object?>
                    {
                        ["site"] = site,
                        ["url"] = url,
                    },
                    cancellationToken);

                if (!ScraperBridgeJson.TryDeserialize(output, out BridgeImageDownloadPayload? payload) ||
                    payload is null ||
                    !payload.Ok ||
                    string.IsNullOrWhiteSpace(payload.Data))
                {
                    if (CloudflareChallengeWindow.HasSavedClearance(site))
                    {
                        var cleared = await ClearedSessionFetcher.FetchImageAsync(site, url, cancellationToken);
                        if (cleared is { Length: > 0 } &&
                            cleared.Length <= MaxBridgeImageDownloadBytes &&
                            !LooksLikeHtmlPayload(cleared))
                        {
                            return cleared;
                        }
                    }

                    return null;
                }

                if (payload.Data.Length > MaxBridgeImageBase64Chars)
                {
                    return null;
                }

                try
                {
                    var bytes = Convert.FromBase64String(payload.Data);
                    if (bytes.Length == 0 ||
                        bytes.Length > MaxBridgeImageDownloadBytes ||
                        LooksLikeHtmlPayload(bytes))
                    {
                        return null;
                    }

                    return bytes;
                }
                catch
                {
                    return null;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                if (attempt == 1)
                {
                    return null;
                }
            }
        }

        return null;
    }

    public async Task<ChapterContent> GetChapterContentAsync(
        string site,
        string mangaId,
        string chapterId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedSite = NormalizeSite(site);
        var cacheKey = BuildChapterContentCacheKey(normalizedSite, mangaId, chapterId);
        if (!forceRefresh && TryGetCachedChapterContent(cacheKey, out var cachedContent))
        {
            return cachedContent!;
        }

        if (forceRefresh)
        {
            InvalidateChapterContentCache(normalizedSite, mangaId, chapterId);
        }

        var inFlightKey = forceRefresh ? $"{cacheKey}|refresh" : cacheKey;
        try
        {
            return await WaitSharedInFlightWithRetryAsync(
                ChapterContentInFlight,
                inFlightKey,
                () => FetchChapterContentAsync(normalizedSite, mangaId, chapterId, forceRefresh, CancellationToken.None),
                ct => FetchChapterContentAsync(normalizedSite, mangaId, chapterId, forceRefresh, ct),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn(
                "chapter.content",
                $"fetch failed site={normalizedSite} manga={mangaId} chapter={chapterId} reason={ex.GetType().Name}");
            return CreateEmptyChapterContent(mangaId, chapterId, ChapterFetchOutcome.Failed);
        }
    }

    private async Task<ChapterContent> FetchChapterContentAsync(
        string normalizedSite,
        string mangaId,
        string chapterId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var epochKey = ChapterContentEpochKey(normalizedSite, mangaId, chapterId);
        var epochAtStart = CaptureCacheEpoch(epochKey);
        var cacheKey = BuildChapterContentCacheKey(normalizedSite, mangaId, chapterId);
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
                var bridgeToken = bridgeTimeout.Token;
                var output = await RunBridgeCommandAsync(
                    "get_chapter_details",
                    new Dictionary<string, object?>
                    {
                        ["site"] = normalizedSite,
                        ["manga_id"] = mangaId,
                        ["chapter_id"] = chapterId,
                    },
                    bridgeToken);
                if (!ScraperBridgeJson.TryDeserialize(output, out BridgeChapterDetailsDto? details) || details is null)
                {
                    LogBridgePayloadInvalid("get_chapter_details", normalizedSite, output);
                    if (pass == 0
                        && await TryCaptureClearedPageAsync(
                            normalizedSite,
                            MadaraChapterPageUrl(normalizedSite, mangaId, chapterId),
                            ClearedPageKind.Chapter,
                            bridgeToken))
                    {
                        continue;
                    }

                    ChapterContentMemoryCache.TryRemove(cacheKey, out _);
                    return CreateEmptyChapterContent(mangaId, chapterId, ChapterFetchOutcome.Failed);
                }

                var content = BridgeModelMapper.ToChapterContent(details, mangaId, chapterId);
                if (content.PageUrls.Count == 0 && string.IsNullOrWhiteSpace(content.Text))
                {
                    AppLogger.Warn("bridge.anomaly", $"command=get_chapter_details site={normalizedSite} status=empty-pages mangaId={mangaId} chapterId={chapterId}");
                    if (pass == 0
                        && await TryCaptureClearedPageAsync(
                            normalizedSite,
                            MadaraChapterPageUrl(normalizedSite, mangaId, chapterId),
                            ClearedPageKind.Chapter,
                            bridgeToken))
                    {
                        continue;
                    }
                }

                content = RetainProseWhenChapterHasNoPages(content);

                if ((content.PageUrls.Count > 0 || !string.IsNullOrWhiteSpace(content.Text))
                    && IsCacheEpochCurrent(epochAtStart, epochKey))
                {
                    ChapterContentMemoryCache[cacheKey] = new TimedValue<ChapterContent>(DateTime.UtcNow, new ChapterContent
                    {
                        ChapterId = content.ChapterId,
                        MangaId = content.MangaId,
                        PageUrls = content.PageUrls.ToList(),
                        Text = content.Text,
                        Outcome = content.Outcome,
                    });
                    MaybeTrimMemoryCaches();
                }
                else
                {
                    ChapterContentMemoryCache.TryRemove(cacheKey, out _);
                }

                return content;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ChapterContentMemoryCache.TryRemove(cacheKey, out _);
                throw;
            }
            catch (OperationCanceledException)
            {
                AppLogger.Warn(
                    "bridge.chapter",
                    $"command=get_chapter_details site={normalizedSite} status=timeout mangaId={mangaId} chapterId={chapterId}");
                ChapterContentMemoryCache.TryRemove(cacheKey, out _);
                return CreateEmptyChapterContent(mangaId, chapterId, ChapterFetchOutcome.Timeout);
            }
            catch (Exception ex)
            {
                if (pass == 0
                    && IsCloudflareBridgeError(ex)
                    && await TryCaptureClearedPageAsync(
                        normalizedSite,
                        MadaraChapterPageUrl(normalizedSite, mangaId, chapterId),
                        ClearedPageKind.Chapter,
                        cancellationToken))
                {
                    continue;
                }

                AppLogger.Warn(
                    "bridge.chapter",
                    $"command=get_chapter_details site={normalizedSite} status=failed mangaId={mangaId} chapterId={chapterId} reason={ex.GetType().Name}");
                ChapterContentMemoryCache.TryRemove(cacheKey, out _);
                return CreateEmptyChapterContent(mangaId, chapterId, ChapterFetchOutcome.Failed);
            }
        }

        return CreateEmptyChapterContent(mangaId, chapterId, ChapterFetchOutcome.Failed);
    }

    public async Task<EpisodePlayInfo> GetEpisodePlayInfoAsync(
        string site,
        string seriesId,
        string episodeId,
        string? episodeTitle = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedSite = NormalizeSite(site);
        try
        {
            using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
            var bridgeToken = bridgeTimeout.Token;
            var output = await RunBridgeCommandAsync(
                "get_chapter_details",
                new Dictionary<string, object?>
                {
                    ["site"] = normalizedSite,
                    ["manga_id"] = seriesId,
                    ["chapter_id"] = episodeId,
                },
                bridgeToken);

            if (ScraperBridgeJson.TryDeserialize(output, out BridgeChapterDetailsDto? details) && details is not null)
            {
                var info = BridgeModelMapper.ToEpisodePlayInfo(
                    details,
                    normalizedSite,
                    seriesId,
                    episodeId,
                    episodeTitle);

                if (string.IsNullOrWhiteSpace(info.PageUrl))
                {

                    var baseUrl = SiteNameHelper.GetBaseUrl(normalizedSite).TrimEnd('/');
                    var slug = episodeId.Trim().Trim('/');
                    if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(slug))
                    {
                        info = new EpisodePlayInfo
                        {
                            Site = info.Site,
                            SeriesId = info.SeriesId,
                            EpisodeId = info.EpisodeId,
                            Title = info.Title,
                            PageUrl = ResolveEpisodePageUrl(baseUrl, slug),
                            EmbedUrl = info.EmbedUrl,
                            StreamUrl = info.StreamUrl,
                            StreamReferer = info.StreamReferer,
                            HasSubtitles = info.HasSubtitles,
                            SubtitleLanguage = info.SubtitleLanguage,
                            SubtitleTracks = info.SubtitleTracks,
                        };
                    }
                }

                AppLogger.Info(
                    "bridge.episode",
                    $"playinfo site={normalizedSite} ep={episodeId} hasStream={!string.IsNullOrWhiteSpace(info.StreamUrl)} hasEmbed={!string.IsNullOrWhiteSpace(info.EmbedUrl)} streamHost={DescribeMediaEndpointForDiagnostics(info.StreamUrl)}");
                return info;
            }

            AppLogger.Warn(
                "bridge.episode",
                $"command=get_chapter_details site={normalizedSite} status=invalid-payload series={seriesId} episode={episodeId}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn(
                "bridge.episode",
                $"GetEpisodePlayInfo failed site={normalizedSite} series={seriesId} episode={episodeId} reason={ex.GetType().Name}");
        }

        return new EpisodePlayInfo
        {
            Site = normalizedSite,
            SeriesId = seriesId ?? string.Empty,
            EpisodeId = episodeId ?? string.Empty,
            Title = string.IsNullOrWhiteSpace(episodeTitle) ? (episodeId ?? "Episode") : episodeTitle.Trim(),
            PageUrl = string.Empty,
            EmbedUrl = null,
            StreamUrl = null,
            StreamReferer = null,
            HasSubtitles = false,
            SubtitleLanguage = "en",
        };
    }

    private static string ResolveEpisodePageUrl(string baseUrl, string slug)
    {
        if (slug.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return IsValidEpisodeHttpUrl(slug) ? slug : string.Empty;
        }

        return !string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(slug)
            ? $"{baseUrl}/{slug}/"
            : string.Empty;
    }

    private static bool IsValidEpisodeHttpUrl(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 2048)
            return false;

        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host) || host.Contains(' ') || host.Contains('\t'))
            return false;

        return true;
    }


    internal static string DescribeMediaEndpointForDiagnostics(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)
            || !Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return "-";
        }

        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.Host}"
            : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
    }

    private async Task<LatestBatchResult> FetchLatestBatchAsync(
        string normalizedSite,
        int safeOffset,
        int safeLimit,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(normalizedSite, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            var home = await GetHomeForCommunityPulseAsync(cancellationToken).ConfigureAwait(false);
            var slice = home.Updated.Skip(safeOffset).Take(safeLimit).ToList();
            return new LatestBatchResult
            {
                Cards = slice,
                HasMore = safeOffset + safeLimit < home.Updated.Count,
                NextOffset = safeOffset + slice.Count,
            };
        }

        var latestCacheKey = $"{normalizedSite}|{safeOffset}|{safeLimit}";
        var epochKey = LatestSiteEpochKey(normalizedSite);
        var epochAtStart = CaptureCacheEpoch(epochKey);

        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var bridgeToken = bridgeTimeout.Token;
        var output = await RunBridgeCommandAsync(
            "get_latest_batch",
            new Dictionary<string, object?>
            {
                ["site"] = normalizedSite,
                ["offset"] = safeOffset,
                ["limit"] = safeLimit,
            },
            bridgeToken);

        if (!ScraperBridgeJson.TryDeserialize(output, out BridgeLatestBatchPayloadDto? payload))
        {
            AppLogger.Warn("bridge.parse", $"command=get_latest_batch site={normalizedSite} status=parse-null offset={safeOffset} limit={safeLimit}");
        }

        var result = BridgeModelMapper.ToLatestBatchResult(
            payload,
            normalizedSite,
            safeOffset,
            safeLimit,
            ToMangaCard);
        var cards = result.Cards;

        if (cards.Count == 0)
        {
            AppLogger.Warn("bridge.anomaly", $"command=get_latest_batch site={normalizedSite} status=empty-cards offset={safeOffset} limit={safeLimit}");
            if (IsCacheEpochCurrent(epochAtStart, epochKey))
            {
                LatestBatchMemoryCache.TryRemove(latestCacheKey, out _);
            }
        }
        else if (IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            LatestBatchMemoryCache[latestCacheKey] = new TimedValue<LatestBatchResult>(DateTime.UtcNow, result);
            MaybeTrimMemoryCaches();
        }

        return result;
    }

    public sealed record SourceCommentItem(string Key, string ParentKey, string Author, string Text, int Likes);

    public sealed record SourceCommentPage(bool Supported, bool HasMore, IReadOnlyList<SourceCommentItem> Comments);

    public async Task<SourceCommentPage?> GetSeriesCommentsAsync(
        string site,
        string mangaId,
        int offset,
        CancellationToken cancellationToken = default)
    {
        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var output = await RunBridgeCommandAsync(
            "get_series_comments",
            new Dictionary<string, object?>
            {
                ["site"] = site,
                ["manga_id"] = mangaId,
                ["offset"] = offset,
                ["limit"] = 30,
            },
            bridgeTimeout.Token);
        if (ScraperBridgeJson.TryGetBridgeErrorWithDetail(output, out _, out _, out _))
            return null;
        if (!ScraperBridgeJson.TryDeserialize(output, out JsonElement payload))
            return null;

        var comments = new List<SourceCommentItem>();
        if (payload.TryGetProperty("comments", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var key = row.TryGetProperty("key", out var keyEl) ? keyEl.GetString() ?? "" : "";
                var text = row.TryGetProperty("text", out var textEl) ? textEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(text))
                    continue;
                comments.Add(new SourceCommentItem(
                    key,
                    row.TryGetProperty("parent_key", out var parentEl) ? parentEl.GetString() ?? "" : "",
                    row.TryGetProperty("author", out var authorEl) ? authorEl.GetString() ?? "Reader" : "Reader",
                    text,
                    row.TryGetProperty("likes", out var likesEl) && likesEl.TryGetInt32(out var likes) ? likes : 0));
            }
        }

        return new SourceCommentPage(
            payload.TryGetProperty("supported", out var supported) && supported.ValueKind == JsonValueKind.True,
            payload.TryGetProperty("has_more", out var hasMore) && hasMore.ValueKind == JsonValueKind.True,
            comments);
    }

    private async Task<MangaDetails> FetchMangaDetailsAsync(
        string normalizedSite,
        string mangaId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var epochKey = SeriesSiteEpochKey(normalizedSite);
        var epochAtStart = CaptureCacheEpoch(epochKey);
        var cacheKey = BuildSeriesCacheKey(normalizedSite, mangaId);


        if (!forceRefresh
            && TryReadDetailsDiskCache(normalizedSite, mangaId, DetailsDiskCacheTtl, out var diskDetails)
            && diskDetails is not null
            && ShouldCacheMangaDetails(diskDetails)
            && IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            DetailsMemoryCache[cacheKey] = new TimedValue<MangaDetails>(DateTime.UtcNow, diskDetails);
            MaybeTrimMemoryCaches();
            return diskDetails;
        }

        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var bridgeToken = bridgeTimeout.Token;
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                var output = await RunBridgeCommandAsync(
                    "get_manga_details",
                    new Dictionary<string, object?>
                    {
                        ["site"] = normalizedSite,
                        ["manga_id"] = mangaId,
                    },
                    bridgeToken);
                if (!ScraperBridgeJson.TryDeserialize(output, out BridgeMangaDetailsDto? details))
                {
                    ThrowIfBridgePayloadInvalid("get_manga_details", normalizedSite, output);
                }

                var result = BridgeModelMapper.ToMangaDetails(
                    details,
                    normalizedSite,
                    mangaId,
                    url => NormalizeImageUrl(url, normalizedSite));

                if (pass == 0
                    && !ShouldCacheMangaDetails(result)
                    && await TryCaptureClearedPageAsync(
                        normalizedSite,
                        MadaraSeriesPageUrl(normalizedSite, mangaId),
                        ClearedPageKind.Series,
                        bridgeToken))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(result.ImageUrl) && string.IsNullOrWhiteSpace(result.Description))
                {
                    AppLogger.Warn("bridge.anomaly", $"command=get_manga_details site={normalizedSite} status=minimal-details mangaId={mangaId}");
                }

                if (IsCacheEpochCurrent(epochAtStart, epochKey) && ShouldCacheMangaDetails(result))
                {
                    SetDetailsCache(cacheKey, normalizedSite, mangaId, result, epochAtStart, epochKey);
                }
                else
                {
                    DetailsMemoryCache.TryRemove(cacheKey, out _);
                }

                return result;
            }
            catch (OperationCanceledException) when (bridgeTimeout.IsTimeout && !cancellationToken.IsCancellationRequested)
            {
                AppLogger.Warn("bridge", $"command=get_manga_details site={normalizedSite} status=outer-timeout mangaId={mangaId}");
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (pass == 0
                    && IsCloudflareBridgeError(ex)
                    && await TryCaptureClearedPageAsync(
                        normalizedSite,
                        MadaraSeriesPageUrl(normalizedSite, mangaId),
                        ClearedPageKind.Series,
                        bridgeToken))
                {
                    continue;
                }

                if (!forceRefresh
                    && TryReadDetailsDiskCache(normalizedSite, mangaId, DetailsDiskStaleFallbackMaxAge, out var stale)
                    && stale is not null
                    && ShouldCacheMangaDetails(stale))
                {
                    if (IsCacheEpochCurrent(epochAtStart, epochKey))
                    {
                        DetailsMemoryCache[cacheKey] = new TimedValue<MangaDetails>(DateTime.UtcNow, stale);
                        MaybeTrimMemoryCaches();
                    }

                    AppLogger.Warn(
                        "bridge.cache",
                        $"command=get_manga_details site={normalizedSite} status=stale-disk-fallback mangaId={mangaId} err={ex.Message}");
                    return stale;
                }

                throw;
            }
        }

        throw new InvalidOperationException("Series details were not loaded.");
    }

    private async Task<IReadOnlyList<ChapterItem>> FetchChaptersAsync(
        string normalizedSite,
        string mangaId,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        var epochKey = SeriesSiteEpochKey(normalizedSite);
        var epochAtStart = CaptureCacheEpoch(epochKey);
        var labelEpochAtStart = CaptureCacheEpoch(LatestLabelSiteEpochKey(normalizedSite));
        var cacheKey = BuildSeriesCacheKey(normalizedSite, mangaId);


        if (!forceRefresh
            && TryReadChaptersDiskCache(normalizedSite, mangaId, ChaptersDiskCacheTtl, out var diskChapters, out var fetchedUtc)
            && diskChapters is { Count: > 0 }
            && IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            ChaptersMemoryCache[cacheKey] = new TimedValue<IReadOnlyList<ChapterItem>>(fetchedUtc, diskChapters);
            SeedLatestChapterLabelFromChapters(
                normalizedSite,
                mangaId,
                diskChapters,
                epochAtStart,
                labelEpochAtStart);
            MaybeTrimMemoryCaches();


            if (DateTime.UtcNow - fetchedUtc > ChaptersMemoryCacheSoftTtl)
            {
                _ = GetOrAddInFlightTask(
                    ChaptersInFlight,
                    cacheKey,
                    () => FetchChaptersFromNetworkAsync(
                        normalizedSite,
                        mangaId,
                        epochAtStart,
                        epochKey,
                        labelEpochAtStart,
                        cacheKey,
                        CancellationToken.None));
            }

            return diskChapters;
        }

        return await FetchChaptersFromNetworkAsync(
            normalizedSite,
            mangaId,
            epochAtStart,
            epochKey,
            labelEpochAtStart,
            cacheKey,
            cancellationToken,
            forceRefresh);
    }

    private async Task<EpisodeVariantSet> FetchEpisodeVariantsAsync(
        string normalizedSite,
        string mangaId,
        CancellationToken cancellationToken)
    {
        var cacheKey = BuildSeriesCacheKey(normalizedSite, mangaId);
        try
        {
            using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
            var bridgeToken = bridgeTimeout.Token;
            var output = await RunBridgeCommandAsync(
                "get_episode_variants",
                new Dictionary<string, object?>
                {
                    ["site"] = normalizedSite,
                    ["manga_id"] = mangaId,
                },
                bridgeToken);

            if (!ScraperBridgeJson.TryDeserialize(output, out BridgeEpisodeVariantSetDto? payload) || payload is null)
            {
                ThrowIfBridgePayloadInvalid("get_episode_variants", normalizedSite, output);
            }

            var result = BridgeModelMapper.ToEpisodeVariantSet(payload!);
            if (result.Variants.Count > 0)
            {
                EpisodeVariantsMemoryCache[cacheKey] = new TimedValue<EpisodeVariantSet>(DateTime.UtcNow, result);
                MaybeTrimMemoryCaches();
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {


            AppLogger.Warn(
                "bridge.episode_variant",
                $"command=get_episode_variants site={normalizedSite} status=unavailable mangaId={mangaId} reason={ex.GetType().Name}");
            EpisodeVariantsMemoryCache.TryRemove(cacheKey, out _);
            return new EpisodeVariantSet();
        }
    }

    private async Task<IReadOnlyList<ChapterItem>> FetchChaptersFromNetworkAsync(
        string normalizedSite,
        string mangaId,
        CacheEpochSnapshot epochAtStart,
        string epochKey,
        CacheEpochSnapshot labelEpochAtStart,
        string cacheKey,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var bridgeToken = bridgeTimeout.Token;
        for (var pass = 0; pass < 2; pass++)
        {
            try
            {
                var output = await RunBridgeCommandAsync(
                    "get_chapters",
                    new Dictionary<string, object?>
                    {
                        ["site"] = normalizedSite,
                        ["manga_id"] = mangaId,
                    },
                    bridgeToken);
                if (!ScraperBridgeJson.TryDeserialize(output, out List<BridgeChapterDto>? chapters))
                {
                    ThrowIfBridgePayloadInvalid("get_chapters", normalizedSite, output);
                }

                var result = BridgeModelMapper.MapChapterItems(chapters);

                if (pass == 0
                    && result.Count == 0
                    && await TryCaptureClearedPageAsync(
                        normalizedSite,
                        MadaraSeriesPageUrl(normalizedSite, mangaId),
                        ClearedPageKind.Series,
                        bridgeToken))
                {
                    continue;
                }

                if (result.Count == 0)
                {
                    AppLogger.Warn("bridge.anomaly", $"command=get_chapters site={normalizedSite} status=empty-chapters mangaId={mangaId}");
                    ChaptersMemoryCache.TryRemove(cacheKey, out _);
                }
                else if (IsCacheEpochCurrent(epochAtStart, epochKey))
                {
                    var now = DateTime.UtcNow;
                    ChaptersMemoryCache[cacheKey] = new TimedValue<IReadOnlyList<ChapterItem>>(now, result);
                    SeedLatestChapterLabelFromChapters(
                        normalizedSite,
                        mangaId,
                        result,
                        epochAtStart,
                        labelEpochAtStart);
                    MaybeTrimMemoryCaches();
                    _ = Task.Run(() => WriteChaptersDiskCache(normalizedSite, mangaId, result, now, epochAtStart, epochKey))
                        .ContinueWith(
                            t =>
                            {
                                if (t.IsFaulted)
                                {
                                    AppLogger.Error("bridge.cache", "Chapters disk cache write faulted.", t.Exception?.GetBaseException());
                                }
                            },
                            TaskContinuationOptions.OnlyOnFaulted);
                }

                return result;
            }
            catch (OperationCanceledException) when (bridgeTimeout.IsTimeout && !cancellationToken.IsCancellationRequested)
            {
                AppLogger.Warn("bridge", $"command=get_chapters site={normalizedSite} status=outer-timeout mangaId={mangaId}");
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (pass == 0
                    && IsCloudflareBridgeError(ex)
                    && await TryCaptureClearedPageAsync(
                        normalizedSite,
                        MadaraSeriesPageUrl(normalizedSite, mangaId),
                        ClearedPageKind.Series,
                        bridgeToken))
                {
                    continue;
                }

                if (!forceRefresh
                    && TryReadChaptersDiskCache(normalizedSite, mangaId, ChaptersDiskStaleFallbackMaxAge, out var stale)
                    && stale is { Count: > 0 })
                {
                    if (IsCacheEpochCurrent(epochAtStart, epochKey))
                    {
                        ChaptersMemoryCache[cacheKey] = new TimedValue<IReadOnlyList<ChapterItem>>(DateTime.UtcNow, stale);
                        MaybeTrimMemoryCaches();
                    }

                    AppLogger.Warn(
                        "bridge.cache",
                        $"command=get_chapters site={normalizedSite} status=stale-disk-fallback mangaId={mangaId} err={ex.Message}");
                    return stale;
                }

                throw;
            }
        }

        throw new InvalidOperationException("Chapters were not loaded.");
    }

    private static void SeedLatestChapterLabelFromChapters(
        string normalizedSite,
        string mangaId,
        IReadOnlyList<ChapterItem> chapters,
        CacheEpochSnapshot seriesEpochAtStart,
        CacheEpochSnapshot labelEpochAtStart)
    {
        if (chapters is null || chapters.Count == 0 || string.IsNullOrWhiteSpace(mangaId))
        {
            return;
        }

        var seriesEpochKey = SeriesSiteEpochKey(normalizedSite);
        var labelEpochKey = LatestLabelSiteEpochKey(normalizedSite);
        if (!IsCacheEpochCurrent(seriesEpochAtStart, seriesEpochKey)
            || !IsCacheEpochCurrent(labelEpochAtStart, labelEpochKey))
        {
            return;
        }


        ChapterItem? best = null;
        var bestScore = double.NegativeInfinity;
        foreach (var chapter in chapters)
        {
            if (chapter is null || string.IsNullOrWhiteSpace(chapter.Name))
            {
                continue;
            }

            var score = -1.0;
            if (!string.IsNullOrWhiteSpace(chapter.Id) &&
                double.TryParse(
                    chapter.Id.Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var idScore))
            {
                score = idScore;
            }

            if (best is null || score > bestScore)
            {
                best = chapter;
                bestScore = score;
            }
        }

        var label = best?.Name?.Trim();
        if (string.IsNullOrWhiteSpace(label))
        {
            return;
        }

        if (!IsCacheEpochCurrent(seriesEpochAtStart, seriesEpochKey)
            || !IsCacheEpochCurrent(labelEpochAtStart, labelEpochKey))
        {
            return;
        }

        SetLatestChapterLabelCache(normalizedSite, mangaId, label, labelEpochAtStart, labelEpochKey);
    }

    private async Task<string> RunBridgeCommandAsync(
        string command,
        IReadOnlyDictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        ThrowIfBridgeShutdownRequested();
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(_pythonExecutable) || !File.Exists(_bridgeScript))
        {
            throw new InvalidOperationException("Scraper bridge unavailable: Python runtime or bridge script is missing.");
        }

        using var perf = PerfTelemetry.Track($"bridge.{command}.ms");
        var siteTag = GetRequestSiteTag(request);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var interactiveResult = await RunBridgeInteractiveAsync(command, request, cancellationToken);
            LogBridgeTelemetry(BridgeTelemetryLevel.Info, command, siteTag, "interactive", "ok", stopwatch.ElapsedMilliseconds);
            return interactiveResult;
        }
        catch (OperationCanceledException)
        {
            LogBridgeTelemetry(BridgeTelemetryLevel.Warn, command, siteTag, "interactive", "canceled", stopwatch.ElapsedMilliseconds);
            throw;
        }
        catch (Exception interactiveEx) when (IsBridgeTransportError(interactiveEx))
        {
            LogBridgeTelemetry(BridgeTelemetryLevel.Warn, command, siteTag, "interactive", "fallback", stopwatch.ElapsedMilliseconds, interactiveEx.GetType().Name);

            if (Volatile.Read(ref _bridgeShutdownRequested) != 0)
            {
                throw new ObjectDisposedException(nameof(PythonScraperService), "Scraper bridge is shutting down.");
            }
        }
        catch (Exception interactiveEx)
        {
            LogBridgeTelemetry(BridgeTelemetryLevel.Warn, command, siteTag, "interactive", "failed", stopwatch.ElapsedMilliseconds, interactiveEx.GetType().Name);
            throw;
        }

        try
        {
            var fallbackResult = await RunBridgeProcessAsync(command, request, cancellationToken);
            LogBridgeTelemetry(BridgeTelemetryLevel.Info, command, siteTag, "oneshot", "ok", stopwatch.ElapsedMilliseconds);
            return fallbackResult;
        }
        catch (OperationCanceledException)
        {
            LogBridgeTelemetry(BridgeTelemetryLevel.Warn, command, siteTag, "oneshot", "canceled", stopwatch.ElapsedMilliseconds);
            throw;
        }
        catch
        {
            LogBridgeTelemetry(BridgeTelemetryLevel.Error, command, siteTag, "oneshot", "failed", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    private enum BridgeTelemetryLevel
    {
        Info,
        Warn,
        Error,
    }

    private static void LogBridgeTelemetry(
        BridgeTelemetryLevel level,
        string command,
        string siteTag,
        string mode,
        string status,
        long durationMs,
        string? reason = null)
    {
        var message = reason is null
            ? $"command={command} site={siteTag} mode={mode} status={status} durationMs={durationMs}"
            : $"command={command} site={siteTag} mode={mode} status={status} durationMs={durationMs} reason={reason}";
        switch (level)
        {
            case BridgeTelemetryLevel.Info:
                AppLogger.Info("bridge.telemetry", message);
                break;
            case BridgeTelemetryLevel.Error:
                AppLogger.Error("bridge.telemetry", message);
                break;
            default:
                AppLogger.Warn("bridge.telemetry", message);
                break;
        }
    }

    private static async Task<string?> ReadBoundedBridgeLineAsync(
        BoundedUtf8LineReader reader,
        CancellationToken cancellationToken)
    {
        var result = await reader
            .ReadLineAsync(MaxBridgeResponseLineChars, throwOnLimit: true, cancellationToken)
            .ConfigureAwait(false);
        return result.Line;
    }


    internal static async Task<string?> ReadBoundedBridgeLineForTestAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var reader = new BoundedUtf8LineReader(stream);
        var result = await reader
            .ReadLineAsync(maxBytes, throwOnLimit: true, cancellationToken)
            .ConfigureAwait(false);
        return result.Line;
    }

    private static async Task<string> ReadBoundedStderrAsync(
        BoundedUtf8LineReader reader,
        CancellationToken cancellationToken)
    {
        var builder = new System.Text.StringBuilder();
        var limitReached = false;

        while (true)
        {
            var lineResult = await reader
                .ReadLineAsync(MaxBridgeStderrChars, throwOnLimit: false, cancellationToken)
                .ConfigureAwait(false);
            var line = lineResult.Line;
            if (line is null && !lineResult.WasTruncated)
            {
                break;
            }

            if (lineResult.WasTruncated)
            {
                if (!limitReached)
                {
                    const string marker = "[stderr line exceeded safety limit]";
                    if (builder.Length + marker.Length <= MaxBridgeStderrChars)
                    {
                        builder.Append(marker);
                    }
                    limitReached = true;
                }


                continue;
            }

            if (line is null)
            {
                continue;
            }

            if (limitReached)
            {

                continue;
            }

            if (builder.Length > 0)
            {
                if (builder.Length + 1 >= MaxBridgeStderrChars)
                {
                    limitReached = true;
                    continue;
                }

                builder.AppendLine();
            }

            if (builder.Length + line.Length > MaxBridgeStderrChars)
            {
                builder.Append(line.AsSpan(0, MaxBridgeStderrChars - builder.Length));
                limitReached = true;
                continue;
            }

            builder.Append(line);
        }

        return builder.ToString();
    }

    private static async Task DrainInteractiveStderrAsync(BoundedUtf8LineReader reader)
    {
        try
        {
            while (true)
            {
                var result = await reader
                    .ReadLineAsync(MaxBridgeStderrChars, throwOnLimit: false, CancellationToken.None)
                    .ConfigureAwait(false);
                if (result.Line is null && !result.WasTruncated)
                {
                    return;
                }

                var message = result.WasTruncated
                    ? "[stderr line exceeded safety limit]"
                    : result.Line;
                if (string.IsNullOrWhiteSpace(message))
                {
                    continue;
                }

                var redacted = AppLogger.Redact(message);
                if (redacted.Length > 500)
                {
                    redacted = redacted[..500].Trim() + "...";
                }

                AppLogger.Debug("bridge.stderr", redacted);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {


        }
        catch (Exception ex)
        {
            AppLogger.Debug("bridge.stderr", $"stderr drain stopped: {ex.GetType().Name}");
        }
    }

    private async Task<string> RunBridgeInteractiveAsync(
        string command,
        IReadOnlyDictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        var responseLine = await SendBridgeInteractiveCommandAsync(command, request, cancellationToken);

        if (ScraperBridgeJson.TryGetBridgeErrorWithDetail(responseLine, out var message, out var errorCode, out _))
        {
            var sanitizedMessage = string.IsNullOrWhiteSpace(message) ? "unknown bridge error" : TruncateWithEllipsis(message);

            throw new BridgeErrorException($"Scraper bridge failed: {sanitizedMessage}", errorCode);
        }

        return responseLine;
    }

    private async Task<string> SendBridgeInteractiveCommandAsync(
        string command,
        IReadOnlyDictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        ThrowIfBridgeShutdownRequested();

        using var timeoutCts = new CancellationTokenSource(ResolveBridgeIoTimeout(command, request));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var bridgeToken = linkedCts.Token;

        var worker = GetInteractiveWorker(command, request);


        var gateAcquired = false;
        try
        {
            await worker.Gate.WaitAsync(bridgeToken).ConfigureAwait(false);
            gateAcquired = true;

            ThrowIfBridgeShutdownRequested();
            EnsureInteractiveBridgeProcess(worker);

            if (worker.Input is null || worker.Output is null)
            {
                throw new InvalidOperationException("Interactive scraper bridge is unavailable.");
            }

            // ReadAsync on the bridge pipe does not always observe cancellation until the
            // process exits. Kill the process this command started so a stalled scraper
            // cannot hold the worker past the deadline.
            var watchedProcess = worker.Process;
            using var killHungBridge = bridgeToken.Register(static state =>
            {
                PythonProcessEnvironment.KillProcessTreeBestEffort(state as Process);
            }, watchedProcess);

            var payload = new Dictionary<string, object?>(request, StringComparer.OrdinalIgnoreCase)
            {
                ["command"] = command,
            };

            var requestJson = JsonSerializer.Serialize(payload, SharedJsonOptions);
            await worker.Input.WriteLineAsync(requestJson.AsMemory(), bridgeToken).ConfigureAwait(false);
            await worker.Input.FlushAsync(bridgeToken).ConfigureAwait(false);

            var responseLine = await ReadBoundedBridgeLineAsync(worker.Output, bridgeToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(responseLine))
            {
                ResetInteractiveBridgeProcess(worker);
                throw new InvalidOperationException("Interactive scraper bridge returned empty payload.");
            }

            var trimmedLine = responseLine.TrimStart();
            if (!trimmedLine.StartsWith('{') && !trimmedLine.StartsWith('['))
            {
                ResetInteractiveBridgeProcess(worker);
                throw new InvalidOperationException($"Interactive scraper bridge returned non-JSON payload: {responseLine[..Math.Min(100, responseLine.Length)]}");
            }

            worker.LastActivityUtc = DateTime.UtcNow;
            return responseLine;
        }
        catch (OperationCanceledException)
        {


            if (gateAcquired)
            {
                ResetInteractiveBridgeProcess(worker);
            }


            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Interactive bridge command '{command}' timed out after {ResolveBridgeIoTimeout(command, request).TotalSeconds:0}s.");
            }

            throw;
        }
        catch
        {
            if (gateAcquired)
            {
                ResetInteractiveBridgeProcess(worker);
            }

            throw;
        }
        finally
        {
            if (gateAcquired)
            {
                try
                {
                    worker.Gate.Release();
                }
                catch (ObjectDisposedException)
                {

                }
            }
        }
    }

    private void EnsureInteractiveBridgeProcess(InteractiveBridgeWorker worker)
    {
        if (worker.Process is { HasExited: false } &&
            worker.Input is not null &&
            worker.Output is not null)
        {
            if (DateTime.UtcNow - worker.LastActivityUtc < BridgeWorkerIdleTtl)
            {
                return;
            }

            ResetInteractiveBridgeProcess(worker);
        }
        else if (worker.Process is not null)
        {
            ResetInteractiveBridgeProcess(worker);
        }

        ThrowIfBridgeShutdownRequested();

        var psi = new ProcessStartInfo
        {
            FileName = _pythonExecutable,
            WorkingDirectory = _bridgeWorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add(_bridgeScript);
        psi.ArgumentList.Add("interactive");
        PythonProcessEnvironment.Apply(psi, _pythonExecutable);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start interactive scraper bridge.");
        }

        PythonProcessEnvironment.TrackProcess(process);

        worker.Process = process;
        worker.Input = process.StandardInput;
        worker.Output = new BoundedUtf8LineReader(process.StandardOutput.BaseStream);
        worker.StderrDrainTask = DrainInteractiveStderrAsync(
            new BoundedUtf8LineReader(process.StandardError.BaseStream));
        worker.Input.AutoFlush = true;
        worker.LastActivityUtc = DateTime.UtcNow;
    }

    private static void ResetInteractiveBridgeProcess(InteractiveBridgeWorker worker)
    {
        try
        {
            PythonProcessEnvironment.KillProcessTreeBestEffort(worker.Process);
        }
        catch
        {

        }

        try
        {
            worker.Input?.Dispose();
        }
        catch
        {

        }

        try
        {
            worker.Output?.Dispose();
        }
        catch
        {

        }

        if (worker.StderrDrainTask is Task stderrDrain)
        {
            try
            {
                _ = stderrDrain.ContinueWith(
                    static t => AppLogger.Debug("bridge.stderr", $"stderr drain faulted: {t.Exception?.GetBaseException()?.Message}"),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch
            {

            }
        }

        try
        {
            worker.Process?.Dispose();
        }
        catch
        {

        }

        worker.Input = null;
        worker.Output = null;
        worker.StderrDrainTask = null;
        worker.Process = null;
    }

    private static InteractiveBridgeWorker[] CreateBridgeWorkers()
    {
        var workers = new InteractiveBridgeWorker[BridgeInteractivePoolSize];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = new InteractiveBridgeWorker();
        }

        return workers;
    }

    private static InteractiveBridgeWorker GetInteractiveWorker(
        string command,
        IReadOnlyDictionary<string, object?> request)
    {
        if (!PooledInteractiveCommands.Contains(command))
        {
            var fallbackIndex = Interlocked.Increment(ref _bridgeInteractiveWorkerCursor) & int.MaxValue;
            return BridgeInteractiveWorkers[fallbackIndex % BridgeInteractiveWorkers.Length];
        }

        var affinityKey = BuildInteractiveAffinityKey(command, request);
        if (!string.IsNullOrWhiteSpace(affinityKey))
        {
            var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(affinityKey) & int.MaxValue;
            return BridgeInteractiveWorkers[hash % BridgeInteractiveWorkers.Length];
        }

        var index = Interlocked.Increment(ref _bridgeInteractiveWorkerCursor) & int.MaxValue;
        return BridgeInteractiveWorkers[index % BridgeInteractiveWorkers.Length];
    }

    private static string BuildInteractiveAffinityKey(string command, IReadOnlyDictionary<string, object?> request)
    {
        var site = request.TryGetValue("site", out var siteValue)
            ? siteValue?.ToString()?.Trim()
            : null;

        if (string.IsNullOrWhiteSpace(site))
        {
            return string.Empty;
        }

        if (string.Equals(command, "get_manga_details", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "get_chapters", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "get_episode_variants", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(command, "get_chapter_details", StringComparison.OrdinalIgnoreCase))
        {
            var mangaId = request.TryGetValue("manga_id", out var mangaValue)
                ? mangaValue?.ToString()?.Trim()
                : null;

            if (!string.IsNullOrWhiteSpace(mangaId))
            {
                return $"{site}|{mangaId}";
            }
        }

        return site;
    }


    private static void ResetInteractiveBridgeProcesses()
    {
        foreach (var worker in BridgeInteractiveWorkers)
        {
            if (Volatile.Read(ref _bridgeShutdownRequested) != 0)
            {
                return;
            }

            var acquired = false;
            try
            {


                acquired = worker.Gate.Wait(0);
                if (!acquired)
                {
                    continue;
                }

                ResetInteractiveBridgeProcess(worker);
            }
            catch (ObjectDisposedException)
            {

            }
            finally
            {
                if (acquired)
                {
                    try
                    {
                        worker.Gate.Release();
                    }
                    catch (ObjectDisposedException)
                    {

                    }
                }
            }
        }
    }


    private static void RecycleIdleInteractiveBridgeWorkers()
    {
        foreach (var worker in BridgeInteractiveWorkers)
        {
            if (!worker.Gate.Wait(0))
            {
                continue;
            }

            try
            {
                ResetInteractiveBridgeProcess(worker);
            }
            finally
            {
                try
                {
                    worker.Gate.Release();
                }
                catch (ObjectDisposedException)
                {

                }
            }
        }
    }

    private static void DisposeInteractiveBridgeWorkers()
    {


        foreach (var worker in BridgeInteractiveWorkers)
        {
            var acquired = false;
            try
            {
                try
                {
                    acquired = worker.Gate.Wait(TimeSpan.FromSeconds(2));
                }
                catch (ObjectDisposedException)
                {
                }

                ResetInteractiveBridgeProcess(worker);
            }
            finally
            {
                if (acquired)
                {
                    try { worker.Gate.Release(); } catch { }
                }
                try { worker.Gate.Dispose(); } catch { }
            }
        }
    }

    private async Task<string> RunBridgeProcessAsync(
        string command,
        IReadOnlyDictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        ThrowIfBridgeShutdownRequested();
        cancellationToken.ThrowIfCancellationRequested();


        var ioTimeout = ResolveBridgeIoTimeout(command, request);
        using var timeoutCts = new CancellationTokenSource(ioTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var bridgeToken = linkedCts.Token;

        var psi = new ProcessStartInfo
        {
            FileName = _pythonExecutable,
            WorkingDirectory = _bridgeWorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        PopulateOneshotArgumentList(psi.ArgumentList, command, request);
        PythonProcessEnvironment.Apply(psi, _pythonExecutable);

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start scraper bridge process.");
        }

        PythonProcessEnvironment.TrackProcess(process);
        ActiveOneshotBridgeProcesses[process] = 0;
        try
        {
            var output = new BoundedUtf8LineReader(process.StandardOutput.BaseStream);
            var stderrReader = new BoundedUtf8LineReader(process.StandardError.BaseStream);
            var stderrTask = ReadBoundedStderrAsync(stderrReader, bridgeToken);
            string? payloadLine = null;

            try
            {
                while (true)
                {
                    var line = await ReadBoundedBridgeLineAsync(output, bridgeToken);
                    if (line is null)
                    {
                        break;
                    }

                    var trimmed = line.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                    {


                        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                        {
                            payloadLine = trimmed;
                        }
                        else if (payloadLine is null)
                        {
                            payloadLine = trimmed;
                        }
                    }
                }

                await process.WaitForExitAsync(bridgeToken);
            }
            catch (Exception)
            {
                PythonProcessEnvironment.KillProcessTreeBestEffort(process);

                _ = stderrTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"One-shot bridge command '{command}' timed out after {ioTimeout.TotalSeconds:0}s.");
                }

                throw;
            }

            var stderr = await stderrTask;

            if (process.ExitCode != 0)
            {
                var sanitizedStderr = TruncateWithEllipsis(stderr);
                AppLogger.Warn("bridge.fallback", sanitizedStderr);

                if (!string.IsNullOrWhiteSpace(payloadLine))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(payloadLine);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty("error", out var errorNode)
                            && errorNode.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null)
                        {
                            var message = errorNode.ToString();
                            var sanitizedMessage = TruncateWithEllipsis(message);
                            throw new InvalidOperationException($"Scraper bridge failed: {sanitizedMessage}");
                        }
                    }
                    catch (JsonException)
                    {

                    }
                }

                throw new InvalidOperationException("Scraper bridge failed. Check logs for details.");
            }

            if (string.IsNullOrWhiteSpace(payloadLine))
            {
                throw new InvalidOperationException("Scraper bridge returned empty payload.");
            }

            return payloadLine;
        }
        finally
        {
            ActiveOneshotBridgeProcesses.TryRemove(process, out _);
        }
    }

    private static void ThrowIfBridgeShutdownRequested()
    {
        if (Volatile.Read(ref _bridgeShutdownRequested) != 0)
        {
            throw new OperationCanceledException("Scraper bridge shutdown requested.");
        }
    }

    private static void KillActiveOneshotBridgeProcesses()
    {
        foreach (var entry in ActiveOneshotBridgeProcesses.ToArray())
        {
            try
            {
                PythonProcessEnvironment.KillProcessTreeBestEffort(entry.Key);
            }
            catch
            {

            }
        }

        ActiveOneshotBridgeProcesses.Clear();
    }

    private static string? ResolvePython(string repoRoot)
    {
        return ProjectPaths.ResolvePythonExecutable(repoRoot);
    }


    private static bool IsTrustedPythonExecutable(string pythonPath)
    {
        try
        {
            return PythonRequirementsService.IsTrustedPythonExecutable(pythonPath, ProjectPaths.ResolveRepoRoot());
        }
        catch
        {
            return false;
        }
    }

    private void PopulateOneshotArgumentList(
        ICollection<string> argumentList,
        string command,
        IReadOnlyDictionary<string, object?> request)
    {
        argumentList.Add(_bridgeScript);
        argumentList.Add(command);

        if (TryGetRequestString(request, "site", out var site))
        {
            argumentList.Add("--site");
            argumentList.Add(site);
        }

        if (TryGetRequestString(request, "manga_id", out var mangaId))
        {
            argumentList.Add("--manga-id");
            argumentList.Add(mangaId);
        }

        if (TryGetRequestString(request, "chapter_id", out var chapterId))
        {
            argumentList.Add("--chapter-id");
            argumentList.Add(chapterId);
        }

        if (TryGetRequestString(request, "query", out var query))
        {
            argumentList.Add("--query");
            argumentList.Add(query);
        }

        if (TryGetRequestString(request, "url", out var url))
        {
            argumentList.Add("--url");
            argumentList.Add(url);
        }

        if (request.TryGetValue("offset", out var offsetValue) &&
            offsetValue is not null &&
            int.TryParse(Convert.ToString(offsetValue, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
        {
            argumentList.Add("--offset");
            argumentList.Add(offset.ToString(CultureInfo.InvariantCulture));
        }

        if (request.TryGetValue("limit", out var limitValue) &&
            limitValue is not null &&
            int.TryParse(Convert.ToString(limitValue, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit))
        {
            argumentList.Add("--limit");
            argumentList.Add(limit.ToString(CultureInfo.InvariantCulture));
        }

        if (request.TryGetValue("manga_ids", out var mangaIdsValue) && mangaIdsValue is not null)
        {
            var mangaIds = mangaIdsValue switch
            {
                string singleId when !string.IsNullOrWhiteSpace(singleId) => new[] { singleId.Trim() },
                System.Collections.IEnumerable ids => ids
                    .Cast<object?>()
                    .Select(id => id?.ToString()?.Trim())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .ToArray(),
                _ => Array.Empty<string>(),
            };

            if (mangaIds.Length > 0)
            {
                argumentList.Add("--manga-ids");
                foreach (var id in mangaIds)
                {
                    argumentList.Add(id);
                }
            }
        }
    }

    private static bool TryGetRequestString(IReadOnlyDictionary<string, object?> request, string key, out string value)
    {
        value = string.Empty;
        if (!request.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        var text = raw.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    private static string GetRequestSiteTag(IReadOnlyDictionary<string, object?> request)
    {
        if (request.TryGetValue("site", out var siteValue) && siteValue is not null)
        {
            var normalized = siteValue.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return "n/a";
    }

    private static string NormalizeSite(string site)
    {
        return SiteNameHelper.NormalizeSupportedSite(site);
    }

    internal static string ResolveCommunityPulseFallbackSite(AppMediaMode mediaMode)
    {
        var prefs = UserPreferencesService.Instance;
        var modeSites = SiteNameHelper.GetBrowsableSitesForMode(mediaMode, prefs.EnableAdultSources)
            .Where(site => !string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
            .Where(prefs.IsSourceEnabled)
            .ToArray();

        var defaultForMode = SiteNameHelper.GetDefaultSiteForMode(mediaMode);
        if (modeSites.Contains(defaultForMode, StringComparer.OrdinalIgnoreCase))
        {
            return defaultForMode;
        }

        return modeSites.FirstOrDefault() ?? defaultForMode;
    }

    internal static HomePayload BuildCommunityPulsePayloadFromFeed(
        IReadOnlyList<SupabaseApiService.CommunityFeedItem> feedItems,
        AppMediaMode mediaMode,
        Func<string, bool>? isSourceEnabled = null)
    {
        var includeAdult = UserPreferencesService.Instance.EnableAdultSources;
        var modeFiltered = SupabaseApiService.FilterCommunityFeedItemsForMode(feedItems, mediaMode, includeAdult);
        if (modeFiltered.Count == 0)
        {
            return new HomePayload { Updated = [], Popular = [] };
        }

        var enabledFiltered = isSourceEnabled is null
            ? modeFiltered
            : modeFiltered.Where(item => isSourceEnabled(item.Site)).ToList();
        var activeItems = enabledFiltered.Count > 0 ? enabledFiltered : modeFiltered;

        static string FormatEngagementHint(SupabaseApiService.CommunityFeedItem item, AppMediaMode mode)
        {
            if (item.ReaderCount > 0)
            {
                var noun = mode == AppMediaMode.Anime ? "viewer" : "reader";
                return item.ReaderCount == 1 ? $"1 {noun}" : $"{item.ReaderCount} {noun}s";
            }

            if (item.BookmarkCount > 0)
            {
                return item.BookmarkCount == 1 ? "1 bookmark" : $"{item.BookmarkCount} bookmarks";
            }

            return "Trending";
        }

        MangaCard ToCard(SupabaseApiService.CommunityFeedItem item) => new()
        {
            Id = item.MangaId,
            Title = item.Title,
            ImageUrl = item.ImageUrl,
            Source = item.Site,
            LatestChapterHint = FormatEngagementHint(item, mediaMode),
        };

        // Updated reflects most recently active series; Popular ranks by overall score.
        var updatedCards = activeItems
            .OrderByDescending(item => item.LastActive ?? DateTime.MinValue)
            .ThenByDescending(item => item.Score)
            .ThenByDescending(item => item.ReaderCount)
            .Select(ToCard)
            .ToList();

        var popularCards = activeItems
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.ReaderCount + item.BookmarkCount)
            .ThenByDescending(item => item.LastActive ?? DateTime.MinValue)
            .Take(24)
            .Select(ToCard)
            .ToList();

        return new HomePayload
        {
            Updated = updatedCards,
            Popular = popularCards,
        };
    }

    private static string CommunityPulseCacheKey(AppMediaMode mediaMode) => $"community_pulse|{mediaMode}";

    private async Task<HomePayload> GetHomeForCommunityPulseAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        var mediaMode = UserPreferencesService.Instance.AppMediaMode;
        var cacheKey = CommunityPulseCacheKey(mediaMode);
        if (forceRefresh)
        {
            HomeMemoryCache.TryRemove(cacheKey, out _);
        }
        else if (TryGetCachedHome(cacheKey, out var cachedHome) && cachedHome is not null)
        {
            return cachedHome;
        }

        var inFlightKey = forceRefresh ? $"{cacheKey}|refresh" : cacheKey;
        return await WaitSharedInFlightWithRetryAsync(
            HomeInFlight,
            inFlightKey,
            () => FetchHomeForCommunityPulseUncachedAsync(mediaMode, CancellationToken.None),
            ct => FetchHomeForCommunityPulseUncachedAsync(mediaMode, ct),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<HomePayload> FetchHomeForCommunityPulseUncachedAsync(
        AppMediaMode mediaMode,
        CancellationToken cancellationToken)
    {
        var cacheKey = CommunityPulseCacheKey(mediaMode);
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return await GetHomeForSiteAsync(ResolveCommunityPulseFallbackSite(mediaMode), cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var feedItems = await SupabaseApiService.Instance
                .GetCommunityFeedAsync(limit: 100, timeframeDays: 30, mediaMode, cancellationToken)
                .ConfigureAwait(false);
            var payload = BuildCommunityPulsePayloadFromFeed(
                feedItems,
                mediaMode,
                UserPreferencesService.Instance.IsSourceEnabled);
            if (payload.Updated.Count == 0)
            {
                return await GetHomeForSiteAsync(ResolveCommunityPulseFallbackSite(mediaMode), cancellationToken).ConfigureAwait(false);
            }

            payload = await BackfillMissingCommunityPulseCoversAsync(payload, cancellationToken).ConfigureAwait(false);
            HomeMemoryCache[cacheKey] = new TimedValue<HomePayload>(DateTime.UtcNow, payload);
            MaybeTrimMemoryCaches();
            return payload;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Error("scraper.service", $"GetHomeForCommunityPulseAsync failed mode={mediaMode}.", ex);
            try
            {
                return await GetHomeForSiteAsync(ResolveCommunityPulseFallbackSite(mediaMode), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return new HomePayload { Updated = [], Popular = [] };
            }
        }
    }

    private async Task<HomePayload> BackfillMissingCommunityPulseCoversAsync(
        HomePayload payload,
        CancellationToken cancellationToken)
    {
        var missingByKey = new Dictionary<string, MangaCard>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in payload.Updated.Concat(payload.Popular))
        {
            if (string.IsNullOrWhiteSpace(card.ImageUrl))
            {
                missingByKey.TryAdd($"{card.Source}|{card.Id}", card);
            }
        }

        if (missingByKey.Count == 0)
        {
            return payload;
        }

        using var coverSlots = new SemaphoreSlim(4, 4);
        var resolvedCovers = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var coverTasks = missingByKey.Values.Take(6).Select(async card =>
        {
            await coverSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var details = await GetMangaDetailsAsync(card.Source, card.Id, cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(1.5), cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(details.ImageUrl))
                {
                    resolvedCovers[$"{card.Source}|{card.Id}"] = details.ImageUrl;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch { }
            finally { coverSlots.Release(); }
        });
        await Task.WhenAll(coverTasks).ConfigureAwait(false);

        if (resolvedCovers.IsEmpty)
        {
            return payload;
        }

        MangaCard ApplyCover(MangaCard card)
        {
            if (!string.IsNullOrWhiteSpace(card.ImageUrl)
                || !resolvedCovers.TryGetValue($"{card.Source}|{card.Id}", out var cover))
            {
                return card;
            }

            return new MangaCard
            {
                Id = card.Id,
                Title = card.Title,
                ImageUrl = cover,
                Source = card.Source,
                LatestChapterHint = card.LatestChapterHint,
            };
        }

        return new HomePayload
        {
            Updated = payload.Updated.Select(ApplyCover).ToList(),
            Popular = payload.Popular.Select(ApplyCover).ToList(),
        };
    }

    private async Task<HomePayload> GetHomeForSiteAsync(string site, CancellationToken cancellationToken, bool forceRefresh = false)
    {
        site = NormalizeSite(site);
        if (string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            return await GetHomeForCommunityPulseAsync(cancellationToken, forceRefresh).ConfigureAwait(false);
        }

        if (forceRefresh)
        {
            InvalidateSiteHomeCaches(site, includeDisk: true);
        }

        if (!forceRefresh && TryGetCachedHome(site, out var memoryCached))
        {
            return memoryCached!;
        }

        var inFlightKey = forceRefresh ? $"{site}|refresh" : site;
        return await WaitSharedInFlightWithRetryAsync(
            HomeInFlight,
            inFlightKey,
            () => FetchHomeForSiteUncachedAsync(site, CancellationToken.None, forceRefresh),
            ct => FetchHomeForSiteUncachedAsync(site, ct, forceRefresh),
            cancellationToken);
    }

    private async Task<HomePayload> FetchHomeForSiteUncachedAsync(string site, CancellationToken cancellationToken, bool forceRefresh = false)
    {
        site = NormalizeSite(site);
        if (string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            return await GetHomeForCommunityPulseAsync(cancellationToken, forceRefresh).ConfigureAwait(false);
        }
        var epochKey = HomeEpochKey(site);
        var epochAtStart = CaptureCacheEpoch(epochKey);
        if (!forceRefresh && TryGetCachedHome(site, out var memoryCached))
        {
            return memoryCached!;
        }


        var cached = forceRefresh
            ? null
            : await TryReadHomeDiskCacheAsync(site, HomeCacheMaxAge);
        if (cached is not null && IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            HomeMemoryCache[site] = new TimedValue<HomePayload>(DateTime.UtcNow, cached);
            MaybeTrimMemoryCaches();
            MaybeScheduleHomeBackgroundRefresh(site, epochAtStart, epochKey);
            return cached;
        }


        try
        {
            return await FetchHomeForSiteFromNetworkAsync(site, cancellationToken, epochAtStart, epochKey);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            var staleFallback = await TryReadHomeDiskCacheAsync(site, HomeCacheStaleFallbackMaxAge);
            if (staleFallback is not null)
            {
                if (IsCacheEpochCurrent(epochAtStart, epochKey))
                {
                    HomeMemoryCache[site] = new TimedValue<HomePayload>(DateTime.UtcNow, staleFallback);
                    MaybeTrimMemoryCaches();
                    MaybeScheduleHomeBackgroundRefresh(site, epochAtStart, epochKey);
                }

                return staleFallback;
            }

            throw;
        }
    }

    private async Task<HomePayload> FetchHomeForSiteFromNetworkAsync(
        string site,
        CancellationToken cancellationToken,
        CacheEpochSnapshot? epochAtStart = null,
        string? epochKey = null)
    {
        var homeEpochKey = epochKey ?? HomeEpochKey(site);
        var homeEpochAtStart = epochAtStart ?? CaptureCacheEpoch(homeEpochKey);
        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var bridgeToken = bridgeTimeout.Token;
        var output = await RunBridgeCommandAsync(
            "get_home_page_sections",
            new Dictionary<string, object?>
            {
                ["site"] = site,
            },
            bridgeToken);
        if (!ScraperBridgeJson.TryDeserialize(output, out BridgeHomePayloadDto? payload))
        {
            AppLogger.Warn("bridge.parse", $"command=get_home_page_sections site={site} status=parse-null");
        }

        var result = BridgeModelMapper.ToHomePayload(payload, site, ToMangaCard);
        var updated = result.Updated;
        var popular = result.Popular;

        if (!ShouldCacheHomePayload(result))
        {
            AppLogger.Warn("bridge.anomaly", $"command=get_home_page_sections site={site} status=empty-home");
            if (IsCacheEpochCurrent(homeEpochAtStart, homeEpochKey))
            {
                HomeMemoryCache.TryRemove(site, out _);
            }

            return result;
        }

        if (IsCacheEpochCurrent(homeEpochAtStart, homeEpochKey))
        {
            HomeMemoryCache[site] = new TimedValue<HomePayload>(DateTime.UtcNow, result);
            MaybeTrimMemoryCaches();
            var capturedEpoch = homeEpochAtStart;
            var capturedKey = homeEpochKey;
            _ = Task.Run(() => WriteHomeDiskCache(site, output, capturedEpoch, capturedKey), CancellationToken.None)
                .ContinueWith(static t =>
                {
                    if (t.IsFaulted)
                    {
                        AppLogger.Error("bridge.cache", "Home disk cache write faulted.", t.Exception?.GetBaseException());
                    }
                }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        return result;
    }

    private void MaybeScheduleHomeBackgroundRefresh(string site, CacheEpochSnapshot epochAtStart, string epochKey)
    {
        if (!TryAcquireHomeBackgroundRefreshSlot(site))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(HomeBackgroundRefreshTimeout);
                _ = await FetchHomeForSiteFromNetworkAsync(site, timeoutCts.Token, epochAtStart, epochKey);
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {
                AppLogger.Warn("scraper.service", $"Home background refresh failed for '{site}': {ex.Message}");
            }
        }).ContinueWith(static t => { if (t.IsFaulted) _ = t.Exception; }, TaskContinuationOptions.ExecuteSynchronously);
    }

    private static bool TryAcquireHomeBackgroundRefreshSlot(string site)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            if (HomeBackgroundRefreshMarkers.TryGetValue(site, out var lastAttemptUtc))
            {
                if (now - lastAttemptUtc < HomeBackgroundRefreshThrottle)
                {
                    return false;
                }

                if (HomeBackgroundRefreshMarkers.TryUpdate(site, now, lastAttemptUtc))
                {
                    return true;
                }

                continue;
            }

            if (HomeBackgroundRefreshMarkers.TryAdd(site, now))
            {
                return true;
            }
        }
    }

    private sealed record HomeSiteFetchResult(HomePayload Payload, bool Failed);

    private async Task<HomeSiteFetchResult> GetHomeForSiteSafeAsync(string site, CancellationToken siteToken, CancellationToken callerToken, bool forceRefresh = false)
    {
        try
        {
            var payload = await GetHomeForSiteAsync(site, siteToken, forceRefresh);
            return new HomeSiteFetchResult(payload, Failed: false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {


            AppLogger.Warn("bridge.home", $"site={site} status=canceled_or_timeout");
            return new HomeSiteFetchResult(new HomePayload { Updated = [], Popular = [] }, Failed: true);
        }
        catch (TimeoutException ex)
        {
            AppLogger.Warn("bridge.home", $"site={site} status=timeout reason={ex.Message}");
            return new HomeSiteFetchResult(new HomePayload { Updated = [], Popular = [] }, Failed: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bridge.home", $"site={site} status=failed reason={ex.GetType().Name}");
            return new HomeSiteFetchResult(new HomePayload { Updated = [], Popular = [] }, Failed: true);
        }
    }

    public static bool TryGetWarmHomePayload(string site, out HomePayload? payload)
    {
        var normalized = NormalizeSite(site);
        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            payload = null;
            return false;
        }

        return TryGetCachedHome(normalized, out payload);
    }

    public static void InvalidateSiteChapterLabelCaches(string site)
    {
        InvalidateSiteLatestChapterLabelCaches(NormalizeSite(site), includeDisk: true);
    }

    public static void InvalidateChapterContent(string site, string mangaId, string chapterId)
    {
        InvalidateChapterContentCache(NormalizeSite(site), mangaId, chapterId);
    }

    public static void InvalidateSiteCaches(string site, bool includeDisk = true)
    {
        var normalized = NormalizeSite(site);
        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        InvalidateSiteHomeCaches(normalized, includeDisk);
        InvalidateSiteLatestBatchCaches(normalized);
        InvalidateSiteLatestChapterLabelCaches(normalized, includeDisk);
        InvalidateSiteSeriesCaches(normalized);
    }

    public static void InvalidateAllCaches(bool includeDisk = true)
    {
        BumpGlobalCacheEpoch();
        CacheEpochs.Clear();
        HomeMemoryCache.Clear();
        LatestBatchMemoryCache.Clear();
        DetailsMemoryCache.Clear();
        ChaptersMemoryCache.Clear();
        EpisodeVariantsMemoryCache.Clear();
        ChapterContentMemoryCache.Clear();
        SearchMemoryCache.Clear();
        SearchCacheEpochMarkers.Clear();
        LatestChapterLabelsMemoryCache.Clear();
        HomeBackgroundRefreshMarkers.Clear();
        HomeInFlight.Clear();
        LatestBatchInFlight.Clear();
        DetailsInFlight.Clear();
        ChaptersInFlight.Clear();
        EpisodeVariantsInFlight.Clear();
        ChapterContentInFlight.Clear();
        SearchInFlight.Clear();
        LatestChapterLabelsInFlight.Clear();
        ResetInteractiveBridgeProcesses();

        if (!includeDisk)
        {
            return;
        }

        var retiredDirectories = new List<string>();
        lock (DiskCacheMutationGate)
        {
            foreach (var directory in new[]
            {
                HomeCacheDir,
                LatestChapterLabelsCacheDir,
                DetailsCacheDir,
                ChaptersCacheDir,
            })
            {
                var retiredDirectory = DetachDirectoryForAsyncDeletion(directory);
                if (!string.IsNullOrWhiteSpace(retiredDirectory))
                {
                    retiredDirectories.Add(retiredDirectory);
                }
                else
                {


                    TryDeleteDirectoryContents(directory);
                }
            }
        }

        foreach (var retiredDirectory in retiredDirectories)
        {
            QueueRetiredDirectoryCleanup(retiredDirectory);
        }
    }

    internal static void InvalidateSiteHomeCaches(string site, bool includeDisk = true)
    {
        var normalized = NormalizeSite(site);
        BumpCacheEpoch(HomeEpochKey(normalized));
        if (string.Equals(normalized, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            foreach (AppMediaMode mode in Enum.GetValues<AppMediaMode>())
            {
                var modeKey = CommunityPulseCacheKey(mode);
                HomeMemoryCache.TryRemove(modeKey, out _);
                ClearSiteHomeInFlight(modeKey);
            }
        }
        HomeMemoryCache.TryRemove(normalized, out _);
        HomeBackgroundRefreshMarkers.TryRemove(normalized, out _);
        ClearSiteHomeInFlight(normalized);

        if (!includeDisk)
        {
            return;
        }

        try
        {
            lock (DiskCacheMutationGate)
            {
                var path = GetHomeCachePath(normalized);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch
        {

        }
    }

    private static void InvalidateSiteLatestBatchCaches(string site)
    {
        var normalized = NormalizeSite(site);
        BumpCacheEpoch(LatestSiteEpochKey(normalized));
        var prefix = $"{normalized}|";
        RemoveMemoryCacheKeysByPrefix(LatestBatchMemoryCache, prefix);
        RemoveInFlightKeys(LatestBatchInFlight, key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static void InvalidateSiteLatestChapterLabelCaches(string site, bool includeDisk)
    {
        var normalized = NormalizeSite(site);
        BumpCacheEpoch(LatestLabelSiteEpochKey(normalized));
        var prefix = $"{normalized}|";
        RemoveMemoryCacheKeysByPrefix(LatestChapterLabelsMemoryCache, prefix);
        RemoveInFlightKeys(LatestChapterLabelsInFlight, key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        if (!includeDisk)
        {
            return;
        }

        DetachCacheDirectoryForInvalidation(Path.Combine(LatestChapterLabelsCacheDir, normalized));
    }

    private static void InvalidateChapterContentCache(string site, string mangaId, string chapterId)
    {
        var cacheKey = BuildChapterContentCacheKey(site, mangaId, chapterId);
        BumpCacheEpoch(ChapterContentEpochKey(site, mangaId, chapterId));
        ChapterContentMemoryCache.TryRemove(cacheKey, out _);
        ChapterContentInFlight.TryRemove(cacheKey, out _);
        ChapterContentInFlight.TryRemove($"{cacheKey}|refresh", out _);
    }

    private static void InvalidateSiteSeriesCaches(string site)
    {
        var normalized = NormalizeSite(site);
        BumpCacheEpoch(SeriesSiteEpochKey(normalized));


        BumpGlobalCacheEpoch();
        var prefix = $"{normalized}|";
        RemoveMemoryCacheKeysByPrefix(DetailsMemoryCache, prefix);
        RemoveMemoryCacheKeysByPrefix(ChaptersMemoryCache, prefix);
        RemoveMemoryCacheKeysByPrefix(EpisodeVariantsMemoryCache, prefix);
        RemoveMemoryCacheKeysByPrefix(ChapterContentMemoryCache, prefix);
        RemoveSearchCacheKeysByPrefix(prefix);
        RemoveSearchCacheKeysByPrefix("all|");
        RemoveInFlightKeys(DetailsInFlight, key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        RemoveInFlightKeys(ChaptersInFlight, key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        RemoveInFlightKeys(EpisodeVariantsInFlight, key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        RemoveInFlightKeys(ChapterContentInFlight, key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        RemoveInFlightKeys(
            SearchInFlight,
            key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("all|", StringComparison.OrdinalIgnoreCase));

        DetachCacheDirectoryForInvalidation(Path.Combine(DetailsCacheDir, normalized));
        DetachCacheDirectoryForInvalidation(Path.Combine(ChaptersCacheDir, normalized));
    }

    private static void ClearSiteHomeInFlight(string site)
    {
        HomeInFlight.TryRemove(site, out _);
        HomeInFlight.TryRemove($"{site}|refresh", out _);
    }

    private static void DetachCacheDirectoryForInvalidation(string directoryPath)
    {
        string? retiredDirectory = null;
        lock (DiskCacheMutationGate)
        {
            retiredDirectory = DetachDirectoryForAsyncDeletion(directoryPath);
            if (string.IsNullOrWhiteSpace(retiredDirectory))
            {
                TryDeleteDirectoryContents(directoryPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(retiredDirectory))
        {
            QueueRetiredDirectoryCleanup(retiredDirectory);
        }
    }

    private static void RemoveMemoryCacheKeysByPrefix<TValue>(
        ConcurrentDictionary<string, TimedValue<TValue>> cache,
        string prefix)
    {
        foreach (var key in cache.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            cache.TryRemove(key, out _);
        }
    }

    private static void RemoveSearchCacheKeysByPrefix(string prefix)
    {
        foreach (var key in SearchMemoryCache.Keys
                     .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            SearchMemoryCache.TryRemove(key, out _);
            SearchCacheEpochMarkers.TryRemove(key, out _);
        }
    }

    private static void RemoveInFlightKeys<T>(
        ConcurrentDictionary<string, Task<T>> inFlight,
        Func<string, bool> predicate)
    {
        foreach (var key in inFlight.Keys.Where(predicate).ToList())
        {
            inFlight.TryRemove(key, out _);
        }
    }

    private static void TryDeleteDirectoryContents(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directoryPath))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {

                }
            }

            foreach (var directory in Directory.EnumerateDirectories(directoryPath))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch
                {

                }
            }
        }
        catch
        {

        }
    }

    internal static string? DetachDirectoryForAsyncDeletion(string directoryPath)
    {
        try
        {
            var liveDirectory = Path.GetFullPath(directoryPath);
            var parentDirectory = Path.GetDirectoryName(liveDirectory);
            var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(liveDirectory));
            if (string.IsNullOrWhiteSpace(parentDirectory) || string.IsNullOrWhiteSpace(directoryName))
            {
                return null;
            }

            Directory.CreateDirectory(parentDirectory);
            if (!Directory.Exists(liveDirectory))
            {
                Directory.CreateDirectory(liveDirectory);
                return null;
            }

            var retiredDirectory = Path.Combine(parentDirectory, $".{directoryName}.retired-{Guid.NewGuid():N}");
            Directory.Move(liveDirectory, retiredDirectory);
            Directory.CreateDirectory(liveDirectory);
            return retiredDirectory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppLogger.Warn("bridge.cache", $"Could not detach scraper cache generation: {ex.GetType().Name}.");
            return null;
        }
    }

    private static void QueueRetiredDirectoryCleanup(string retiredDirectory)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(retiredDirectory))
                {
                    Directory.Delete(retiredDirectory, recursive: true);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("bridge.cache", $"Retired scraper cache cleanup failed: {ex.GetType().Name}.");
            }
        }, CancellationToken.None);
    }

    internal static bool IsDiskCacheFileSizeWithinLimit(long length) =>
        length is >= 0 and <= MaxDiskCachePayloadBytes;


    private static bool TryReadDiskCachePayload(string path, TimeSpan maxAge, out string json, out FileInfo info)
    {
        json = string.Empty;
        info = new FileInfo(path);
        if (!info.Exists)
        {
            return false;
        }

        if (maxAge > TimeSpan.Zero && DateTime.UtcNow - info.LastWriteTimeUtc > maxAge)
        {
            return false;
        }

        if (!IsDiskCacheFileSizeWithinLimit(info.Length))
        {
            return false;
        }

        return BoundedFileReader.TryReadUtf8Text(path, MaxDiskCachePayloadBytes, out json);
    }

    private static void WriteDiskCachePayloadGuarded(
        string path,
        string payload,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        lock (DiskCacheMutationGate)
        {
            if (!IsCacheEpochCurrent(epochAtStart, epochKey))
            {
                return;
            }

            AtomicFileWriter.WriteTextAtomic(
                path,
                payload,
                ScraperBridgeJson.Utf8NoBom,
                createBackup: false);
        }
    }

    private static async Task<HomePayload?> TryReadHomeDiskCacheAsync(string site, TimeSpan maxAge)
    {
        try
        {
            var path = GetHomeCachePath(site);
            if (!File.Exists(path)) return null;

            var info = new FileInfo(path);
            if (maxAge > TimeSpan.Zero && DateTime.UtcNow - info.LastWriteTimeUtc > maxAge) return null;
            if (!IsDiskCacheFileSizeWithinLimit(info.Length)) return null;

            var json = await Task.Run(() =>
                BoundedFileReader.TryReadUtf8Text(path, MaxDiskCachePayloadBytes, out var content)
                    ? content
                    : string.Empty).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            if (!ScraperBridgeJson.TryDeserialize(json, out BridgeHomePayloadDto? payload))
            {
                return null;
            }

            var cached = BridgeModelMapper.ToHomePayload(payload, site, ToMangaCard);
            return ShouldCacheHomePayload(cached) ? cached : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteHomeDiskCache(
        string site,
        string rawJson,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (!IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            return;
        }

        try
        {
            var normalizedJson = ScraperBridgeJson.NormalizePayload(rawJson);
            if (!ShouldCacheHomeJson(normalizedJson))
            {
                return;
            }

            var path = GetHomeCachePath(site);
            WriteDiskCachePayloadGuarded(path, normalizedJson, epochAtStart, epochKey);
        }
        catch
        {

        }
    }

    private static string GetHomeCachePath(string site)
    {
        var normalizedSite = NormalizeSite(site);
        var candidate = Path.GetFullPath(Path.Combine(
            HomeCacheDir,
            $"home_{HomeCacheSchemaVersion}_{normalizedSite}.json"));
        if (!IsPathUnderRoot(candidate, HomeCacheDir))
        {
            throw new InvalidOperationException($"Home cache path escapes cache root for site '{normalizedSite}'.");
        }

        return candidate;
    }

    private static bool IsPathUnderRoot(string fullPath, string rootPath)
    {
        var normalizedRoot = Path.GetFullPath(rootPath);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedRoot += Path.DirectorySeparatorChar;
        }

        var normalizedPath = Path.GetFullPath(fullPath);
        return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyList<MangaCard>> SearchForSiteAsync(string site, string query, CancellationToken cancellationToken)
    {
        var epochKey = SeriesSiteEpochKey(site);
        var epochAtStart = CaptureCacheEpoch(epochKey);
        using var bridgeTimeout = new BridgeTimeoutScope(cancellationToken);
        var bridgeToken = bridgeTimeout.Token;
        var output = await RunBridgeCommandAsync(
            "search_manga",
            new Dictionary<string, object?>
            {
                ["site"] = site,
                ["query"] = query,
            },
            bridgeToken);
        if (!ScraperBridgeJson.TryDeserialize(output, out List<BridgeMangaCardDto>? payload))
        {
            AppLogger.Warn("bridge.parse", $"command=search_manga site={site} status=parse-null query={NormalizeSearchText(query)}");
        }

        var cards = BridgeModelMapper.MapCards(payload, site, ToMangaCard);

        if (cards.Count == 0)
        {
            AppLogger.Warn("bridge.anomaly", $"command=search_manga site={site} status=empty-results query={NormalizeSearchText(query)}");
        }

        var ranked = RankSearchResults(cards, query);
        var searchKey = $"{NormalizeSite(site)}|{NormalizeSearchText(query)}";
        SetSearchCache(searchKey, ranked, epochAtStart, epochKey);
        return ranked;
    }

    private async Task<IReadOnlyList<MangaCard>> SearchForSiteSafeAsync(string site, string query, CancellationToken cancellationToken)
    {
        try
        {
            return await SearchForSiteAsync(site, query, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("search.aggregate", $"Source '{site}' failed for '{NormalizeSearchText(query)}'; continuing with partial results: {ex.Message}");
            return [];
        }
    }

    private async Task<IReadOnlyList<MangaCard>> SearchAllSitesAsync(
        string query,
        AppMediaMode mediaMode,
        CancellationToken cancellationToken)
    {
        var globalEpochAtStart = CaptureGlobalCacheEpoch();
        var normalizedQuery = NormalizeSearchText(query);
        var prefs = UserPreferencesService.Instance;
        var sites = SiteNameHelper.GetBrowsableSitesForMode(mediaMode, prefs.EnableAdultSources)
            .Where(prefs.IsSourceEnabled)
            .ToArray();
        if (sites.Length == 0)
        {
            return [];
        }

        var parallelism = Math.Clamp(AllSourcesSearchConcurrency, 1, sites.Length);
        var gate = new SemaphoreSlim(parallelism, parallelism);
        try
        {
            var tasks = sites.Select(async site =>
            {
                var acquired = false;
                try
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    acquired = true;


                    return await SearchForSiteSafeAsync(site, query, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (acquired)
                    {
                        try { gate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            }).ToArray();


            IReadOnlyList<MangaCard>[] allResults;
            try
            {
                allResults = await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                await ObserveFanOutTasksAsync(tasks).ConfigureAwait(false);
                throw;
            }

            var mergedResults = RankSearchResults(
                DedupeCardsBySourceId(allResults.SelectMany(x => x)),
                query);

            SetSearchCache($"all|{mediaMode}|{normalizedQuery}", mergedResults, globalEpochAtStart);
            return mergedResults;
        }
        finally
        {
            gate.Dispose();
        }
    }

    private static TimeSpan ResolveBridgeIoTimeout(string command, IReadOnlyDictionary<string, object?> request)
    {
        if (string.Equals(command, "download_image", StringComparison.OrdinalIgnoreCase))
        {
            return BridgeImageDownloadTimeout;
        }

        if (string.Equals(command, "get_latest_chapter_labels", StringComparison.OrdinalIgnoreCase) &&
            request.TryGetValue("manga_ids", out var mangaIdsValue) &&
            mangaIdsValue is not null)
        {
            var idCount = mangaIdsValue switch
            {
                string singleId when !string.IsNullOrWhiteSpace(singleId) => 1,
                System.Collections.IEnumerable ids => ids.Cast<object?>().Count(id => id is not null && !string.IsNullOrWhiteSpace(id.ToString())),
                _ => 0,
            };

            return TimeSpan.FromSeconds(Math.Clamp(
                10 + idCount * 2,
                14,
                (int)BridgeLatestChapterLabelsMaxTimeout.TotalSeconds));
        }

        return BridgeInteractiveCommandTimeout;
    }

    private static string BuildSeriesCacheKey(string site, string mangaId)
    {
        return $"{NormalizeSite(site)}|{(mangaId ?? string.Empty).Trim()}";
    }


    private static async Task<T> WaitSharedInFlightWithRetryAsync<T>(
        ConcurrentDictionary<string, Task<T>> inFlight,
        string key,
        Func<Task<T>> sharedFactory,
        Func<CancellationToken, Task<T>> soloFactory,
        CancellationToken cancellationToken)
    {
        var shared = GetOrAddInFlightTask(inFlight, key, sharedFactory);
        try
        {
            return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {


            inFlight.TryRemove(new KeyValuePair<string, Task<T>>(key, shared));
            AppLogger.Warn(
                "bridge.inflight",
                $"Shared in-flight {typeof(T).Name} key={key} failed ({ex.GetType().Name}); solo retry.");
            return await soloFactory(cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task<T> GetOrAddInFlightTask<T>(
        ConcurrentDictionary<string, Task<T>> inFlight,
        string key,
        Func<Task<T>> taskFactory)
    {
        if (inFlight.TryGetValue(key, out var existing))
        {

            if (!existing.IsCanceled && !existing.IsFaulted)
            {
                return existing;
            }

            inFlight.TryRemove(new KeyValuePair<string, Task<T>>(key, existing));
        }

        var lockKey = $"{typeof(T).Name}:{key}";
        var creationLock = InFlightCreationLocks.GetOrAdd(lockKey, static _ => new object());
        lock (creationLock)
        {
            if (inFlight.TryGetValue(key, out existing))
            {
                if (!existing.IsCanceled && !existing.IsFaulted)
                {
                    return existing;
                }

                inFlight.TryRemove(new KeyValuePair<string, Task<T>>(key, existing));
            }

            Task<T> created;
            try
            {
                created = taskFactory();
            }
            catch
            {
                InFlightCreationLocks.TryRemove(new KeyValuePair<string, object>(lockKey, creationLock));
                throw;
            }

            inFlight[key] = created;
            _ = created.ContinueWith(
                static (completedTask, state) =>
                {
                    if (completedTask.IsFaulted)
                    {
                        _ = completedTask.Exception;
                    }

                    var ctx = ((ConcurrentDictionary<string, Task<T>> Cache, string CacheKey, string LockKey, object LockObj))state!;
                    ctx.Cache.TryRemove(new KeyValuePair<string, Task<T>>(ctx.CacheKey, completedTask));
                    InFlightCreationLocks.TryRemove(new KeyValuePair<string, object>(ctx.LockKey, ctx.LockObj));
                },
                (inFlight, key, lockKey, creationLock),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return created;
        }
    }

    private static List<MangaCard> DedupeCardsBySourceId(IEnumerable<MangaCard> cards) =>
        cards
            .GroupBy(c => $"{c.Source}|{c.Id}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    private static async Task ObserveFanOutTasksAsync(IEnumerable<Task> tasks)
    {
        try
        {
            await Task.WhenAll(tasks.Select(static t =>
                t.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)))
                .ConfigureAwait(false);
        }
        catch { }
    }

    private static void MaybeTrimMemoryCaches()
    {
        var tick = Interlocked.Increment(ref _cacheTrimTick);
        if (tick % CacheTrimStride != 0)
        {
            return;
        }

        TrimTimedCache(HomeMemoryCache, HomeMemoryCacheTtl, MaxHomeMemoryCacheEntries);
        TrimTimedCache(LatestBatchMemoryCache, LatestBatchMemoryCacheTtl, MaxLatestBatchMemoryCacheEntries);
        TrimTimedCache(DetailsMemoryCache, DetailsMemoryCacheTtl, MaxDetailsMemoryCacheEntries);

        TrimTimedCache(ChaptersMemoryCache, TimeSpan.FromHours(1), MaxChaptersMemoryCacheEntries);
        TrimTimedCache(EpisodeVariantsMemoryCache, EpisodeVariantsMemoryCacheTtl, MaxEpisodeVariantsMemoryCacheEntries);
        TrimTimedCache(ChapterContentMemoryCache, ChapterContentMemoryCacheTtl, MaxChapterContentMemoryCacheEntries);
        TrimTimedCache(SearchMemoryCache, SearchMemoryCacheTtl, MaxSearchMemoryCacheEntries);
        foreach (var key in SearchCacheEpochMarkers.Keys.Where(key => !SearchMemoryCache.ContainsKey(key)).ToList())
        {
            SearchCacheEpochMarkers.TryRemove(key, out _);
        }

        TrimTimedCache(LatestChapterLabelsMemoryCache, LatestChapterLabelsMemoryCacheTtl, MaxLatestChapterLabelsMemoryCacheEntries);
    }

    private static void TrimTimedCache<TValue>(
        ConcurrentDictionary<string, TimedValue<TValue>> cache,
        TimeSpan ttl,
        int maxEntries)
    {
        var now = DateTime.UtcNow;
        foreach (var pair in cache)
        {
            if (now - pair.Value.TimestampUtc > ttl)
            {
                cache.TryRemove(pair.Key, out _);
            }
        }

        var overflow = cache.Count - maxEntries;
        if (overflow > 0)
        {
            var oldestKeys = cache
                .OrderBy(static p => p.Value.TimestampUtc)
                .Take(overflow)
                .Select(static p => p.Key)
                .ToList();

            foreach (var oldestKey in oldestKeys)
            {
                cache.TryRemove(oldestKey, out _);
            }
        }
    }

    private static IReadOnlyList<MangaCard> RankSearchResults(IReadOnlyList<MangaCard> cards, string query)
    {
        if (cards.Count == 0)
        {
            return cards;
        }

        var normalizedQuery = NormalizeSearchText(query);
        var queryTokens = TokenizeSearchText(normalizedQuery);
        if (queryTokens.Count == 0)
        {
            return cards;
        }

        var meaningfulQueryTokens = queryTokens.Where(t => !SearchStopWords.Contains(t) && t.Length > 2).ToList();

        var ranked = cards
            .Select(card =>
            {
                var normalizedTitle = NormalizeSearchText(card.Title);
                var titleTokens = TokenizeSearchText(normalizedTitle);
                var titleTokenSet = titleTokens.ToHashSet(StringComparer.OrdinalIgnoreCase);

                var isExact = string.Equals(normalizedTitle, normalizedQuery, StringComparison.OrdinalIgnoreCase);
                var startsWithPhrase = normalizedTitle.StartsWith(normalizedQuery, StringComparison.OrdinalIgnoreCase);
                var containsPhrase = normalizedTitle.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase);
                var matchedTokenCount = queryTokens.Count(token => titleTokenSet.Contains(token));
                var allTokensMatch = matchedTokenCount == queryTokens.Count;

                var meaningfulMatchedCount = meaningfulQueryTokens.Count(t => titleTokenSet.Contains(t));
                var allMeaningfulMatch = meaningfulQueryTokens.Count > 0 && meaningfulMatchedCount == meaningfulQueryTokens.Count;

                var score = 0;
                if (isExact) score += 5000;
                if (startsWithPhrase) score += 2000;
                if (containsPhrase) score += 1000;
                if (allTokensMatch) score += 500;
                if (allMeaningfulMatch) score += 300;

                score += matchedTokenCount * 50;
                score += meaningfulMatchedCount * 100;
                score -= Math.Abs(normalizedTitle.Length - normalizedQuery.Length);

                bool isStrictMatch = isExact || startsWithPhrase || containsPhrase || allTokensMatch || allMeaningfulMatch;

                if (queryTokens.Count == 1)
                {
                    isStrictMatch = isStrictMatch || matchedTokenCount > 0;
                }

                return new { Card = card, Score = score, IsStrictMatch = isStrictMatch, MatchedTokenCount = matchedTokenCount };
            })
            .Where(r => r.IsStrictMatch)
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.MatchedTokenCount)
            .ThenBy(r => r.Card.Title.Length)
            .ThenBy(r => r.Card.Title, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Card)
            .ToList();

        return ranked;
    }

    private static string NormalizeSearchText(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().ToLowerInvariant();
        var span = normalized.AsSpan();
        var hasSeparator = false;
        foreach (var ch in span)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                hasSeparator = true;
                break;
            }
        }

        if (!hasSeparator)
        {
            return normalized;
        }

        var outputLength = 0;
        var pendingSpace = false;
        var started = false;
        foreach (var ch in span)
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && started)
                {
                    outputLength++;
                }

                pendingSpace = false;
                started = true;
                outputLength++;
            }
            else
            {
                pendingSpace = true;
            }
        }

        return string.Create(outputLength, normalized, static (dest, src) =>
        {
            var count = 0;
            var pending = false;
            foreach (var ch in src)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    if (pending && count > 0)
                    {
                        dest[count++] = ' ';
                    }

                    pending = false;
                    dest[count++] = ch;
                }
                else
                {
                    pending = true;
                }
            }
        });
    }

    private static List<string> TokenizeSearchText(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return [];
        }

        return SearchTokenRegex.Matches(normalized)
            .Select(match => match.Value)
            .Where(token => !string.IsNullOrWhiteSpace(token))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool TryGetCachedDetails(string key, out MangaDetails? details)
    {
        details = null;
        if (DetailsMemoryCache.TryGetValue(key, out var cached))
        {
            if (DateTime.UtcNow - cached.TimestampUtc <= DetailsMemoryCacheTtl && cached.Value is not null)
            {
                details = cached.Value;
                return true;
            }

            DetailsMemoryCache.TryRemove(key, out _);
        }


        var pipe = key.IndexOf('|');
        if (pipe <= 0 || pipe >= key.Length - 1)
        {
            return false;
        }

        var site = key[..pipe];
        var mangaId = key[(pipe + 1)..];
        if (!TryReadDetailsDiskCache(site, mangaId, DetailsDiskCacheTtl, out var diskDetails)
            || diskDetails is null
            || !ShouldCacheMangaDetails(diskDetails))
        {
            return false;
        }

        DetailsMemoryCache[key] = new TimedValue<MangaDetails>(DateTime.UtcNow, diskDetails);
        MaybeTrimMemoryCaches();
        details = diskDetails;
        return true;
    }

    private static void SetDetailsCache(
        string cacheKey,
        string site,
        string mangaId,
        MangaDetails details,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (!IsCacheEpochCurrent(epochAtStart, epochKey) || !ShouldCacheMangaDetails(details))
        {
            return;
        }

        var now = DateTime.UtcNow;
        DetailsMemoryCache[cacheKey] = new TimedValue<MangaDetails>(now, details);
        MaybeTrimMemoryCaches();
        _ = Task.Run(() => WriteDetailsDiskCache(site, mangaId, details, now, epochAtStart, epochKey))
            .ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                    {
                        AppLogger.Error("bridge.cache", "Details disk cache write faulted.", t.Exception?.GetBaseException());
                    }
                },
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private static void WriteDetailsDiskCache(
        string site,
        string mangaId,
        MangaDetails details,
        DateTime fetchedUtc,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (!IsCacheEpochCurrent(epochAtStart, epochKey) || !ShouldCacheMangaDetails(details))
        {
            return;
        }

        try
        {
            var path = GetDetailsCachePath(site, mangaId);
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["schema"] = DetailsCacheSchemaVersion,
                ["site"] = NormalizeSite(site),
                ["id"] = details.Id,
                ["title"] = details.Title,
                ["description"] = details.Description ?? string.Empty,
                ["image"] = details.ImageUrl ?? string.Empty,
                ["source"] = details.Source ?? NormalizeSite(site),
                ["fetchedUtc"] = fetchedUtc.ToString("O"),
                ["cacheEpoch"] = epochAtStart.ScopeEpoch,
            });
            WriteDiskCachePayloadGuarded(path, payload, epochAtStart, epochKey);
        }
        catch
        {

        }
    }

    private static bool TryReadDetailsDiskCache(
        string site,
        string mangaId,
        TimeSpan maxAge,
        out MangaDetails? details)
    {
        details = null;
        try
        {
            var path = GetDetailsCachePath(site, mangaId);
            if (!TryReadDiskCachePayload(path, maxAge, out var json, out var info))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var schema = root.TryGetProperty("schema", out var schemaNode) ? schemaNode.GetString() : null;
            if (!string.Equals(schema, DetailsCacheSchemaVersion, StringComparison.Ordinal))
            {
                return false;
            }
            var storedSite = root.TryGetProperty("site", out var storedSiteNode) ? storedSiteNode.GetString() : null;
            var storedId = root.TryGetProperty("id", out var storedIdNode) ? storedIdNode.GetString() : null;
            if (!string.Equals(storedSite, NormalizeSite(site), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(storedId, mangaId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var fileEpoch = root.TryGetProperty("cacheEpoch", out var epochNode) && epochNode.TryGetInt64(out var parsedEpoch)
                ? parsedEpoch
                : 0L;
            if (!IsDiskCacheEpochValid(SeriesSiteEpochKey(site), fileEpoch))
            {
                return false;
            }

            var fetchedUtc = root.TryGetProperty("fetchedUtc", out var fetchedNode)
                && DateTime.TryParse(fetchedNode.GetString(), null, DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed.ToUniversalTime()
                    : info.LastWriteTimeUtc;
            if (maxAge > TimeSpan.Zero && DateTime.UtcNow - fetchedUtc > maxAge)
            {
                return false;
            }

            var id = root.TryGetProperty("id", out var idNode) ? idNode.GetString() : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                id = mangaId.Trim();
            }

            var title = root.TryGetProperty("title", out var titleNode) ? titleNode.GetString() : null;
            if (string.IsNullOrWhiteSpace(title))
            {
                title = id;
            }

            var description = root.TryGetProperty("description", out var descNode) ? descNode.GetString() ?? string.Empty : string.Empty;
            var image = root.TryGetProperty("image", out var imageNode) ? imageNode.GetString() ?? string.Empty : string.Empty;
            var source = root.TryGetProperty("source", out var sourceNode) ? sourceNode.GetString() : null;
            if (string.IsNullOrWhiteSpace(source))
            {
                source = NormalizeSite(site);
            }

            details = new MangaDetails
            {
                Id = id!,
                Title = title!,
                Description = description,
                ImageUrl = image,
                Source = source!,
            };
            return ShouldCacheMangaDetails(details);
        }
        catch
        {
            details = null;
            return false;
        }
    }


    private static void WriteChaptersDiskCache(
        string site,
        string mangaId,
        IReadOnlyList<ChapterItem> chapters,
        DateTime fetchedUtc,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (!IsCacheEpochCurrent(epochAtStart, epochKey) || chapters is not { Count: > 0 })
        {
            return;
        }

        try
        {
            var path = GetChaptersCachePath(site, mangaId);
            var chapterPayloads = chapters.Select(c => new Dictionary<string, object?>
            {
                ["id"] = c.Id ?? string.Empty,
                ["name"] = c.Name ?? string.Empty,
            }).ToList();

            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["schema"] = ChaptersCacheSchemaVersion,
                ["site"] = NormalizeSite(site),
                ["id"] = (mangaId ?? string.Empty).Trim(),
                ["fetchedUtc"] = fetchedUtc.ToString("O"),
                ["cacheEpoch"] = epochAtStart.ScopeEpoch,
                ["chapters"] = chapterPayloads,
            });
            WriteDiskCachePayloadGuarded(path, payload, epochAtStart, epochKey);
        }
        catch
        {

        }
    }

    private static bool TryReadChaptersDiskCache(
        string site,
        string mangaId,
        TimeSpan maxAge,
        out IReadOnlyList<ChapterItem>? chapters)
    {
        return TryReadChaptersDiskCache(site, mangaId, maxAge, out chapters, out _);
    }

    private static bool TryReadChaptersDiskCache(
        string site,
        string mangaId,
        TimeSpan maxAge,
        out IReadOnlyList<ChapterItem>? chapters,
        out DateTime fetchedUtcOut)
    {
        chapters = null;
        fetchedUtcOut = DateTime.MinValue;
        try
        {
            var path = GetChaptersCachePath(site, mangaId);
            if (!TryReadDiskCachePayload(path, maxAge, out var json, out var info))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var schema = root.TryGetProperty("schema", out var schemaNode) ? schemaNode.GetString() : null;
            if (!string.Equals(schema, ChaptersCacheSchemaVersion, StringComparison.Ordinal))
            {
                return false;
            }
            var storedSite = root.TryGetProperty("site", out var storedSiteNode) ? storedSiteNode.GetString() : null;
            var storedId = root.TryGetProperty("id", out var storedIdNode) ? storedIdNode.GetString() : null;
            if (!string.Equals(storedSite, NormalizeSite(site), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(storedId, mangaId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var fileEpoch = root.TryGetProperty("cacheEpoch", out var epochNode) && epochNode.TryGetInt64(out var parsedEpoch)
                ? parsedEpoch
                : 0L;
            if (!IsDiskCacheEpochValid(SeriesSiteEpochKey(site), fileEpoch))
            {
                return false;
            }

            var fetchedUtc = root.TryGetProperty("fetchedUtc", out var fetchedNode)
                && DateTime.TryParse(fetchedNode.GetString(), null, DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed.ToUniversalTime()
                    : info.LastWriteTimeUtc;
            if (maxAge > TimeSpan.Zero && DateTime.UtcNow - fetchedUtc > maxAge)
            {
                return false;
            }

            if (!root.TryGetProperty("chapters", out var chaptersNode)
                || chaptersNode.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var result = new List<ChapterItem>();
            foreach (var el in chaptersNode.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idNode) ? idNode.GetString() : null;
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var name = el.TryGetProperty("name", out var nameNode) ? nameNode.GetString() : null;
                result.Add(new ChapterItem
                {
                    Id   = id,
                    Name = name ?? id,
                });
            }

            if (result.Count == 0)
            {
                return false;
            }

            chapters = result;
            fetchedUtcOut = fetchedUtc;
            return true;
        }
        catch
        {
            chapters = null;
            fetchedUtcOut = DateTime.MinValue;
            return false;
        }
    }

    private static string SanitizeCacheFileId(string? mangaId) =>
        CacheFileIdSanitizeRegex.Replace((mangaId ?? string.Empty).Trim(), "_");

    private static string GetSeriesCachePath(string cacheDir, string cacheLabel, string site, string? mangaId)
    {
        var normalizedSite = NormalizeSite(site);
        var safeId = SanitizeCacheFileId(mangaId);
        if (string.IsNullOrWhiteSpace(safeId))
        {
            safeId = "unknown";
        }

        var candidate = Path.GetFullPath(Path.Combine(cacheDir, normalizedSite, $"{safeId}.json"));
        if (!IsPathUnderRoot(candidate, cacheDir))
        {
            throw new InvalidOperationException($"{cacheLabel} cache path escapes cache root for site '{normalizedSite}'.");
        }

        return candidate;
    }

    private static string GetChaptersCachePath(string site, string mangaId) =>
        GetSeriesCachePath(ChaptersCacheDir, "Chapters", site, mangaId);


    private static string GetDetailsCachePath(string site, string mangaId) =>
        GetSeriesCachePath(DetailsCacheDir, "Details", site, mangaId);

    private static bool TryGetCachedChapters(string key, out IReadOnlyList<ChapterItem>? chapters, out bool softExpired)
    {
        chapters = null;
        softExpired = false;
        if (!ChaptersMemoryCache.TryGetValue(key, out var cached))
        {
            return false;
        }

        var age = DateTime.UtcNow - cached.TimestampUtc;
        var ttl = ResolveChaptersCacheTtl(cached.Value);
        if (age > ttl)
        {
            ChaptersMemoryCache.TryRemove(key, out _);
            return false;
        }

        chapters = cached.Value;
        if (chapters is null)
        {
            return false;
        }


        softExpired = chapters.Count > 0 && age > ChaptersMemoryCacheSoftTtl;
        return true;
    }

    private static bool TryGetCachedChapters(string key, out IReadOnlyList<ChapterItem>? chapters)
        => TryGetCachedChapters(key, out chapters, out _);


    private static bool TryGetCachedEpisodeVariants(string key, out EpisodeVariantSet? variants) =>
        TryGetTimedCache(EpisodeVariantsMemoryCache, key, EpisodeVariantsMemoryCacheTtl, out variants);


    private static TimeSpan ResolveChaptersCacheTtl(IReadOnlyList<ChapterItem>? chapters)
    {
        var count = chapters?.Count ?? 0;
        if (count >= 200)
        {
            return TimeSpan.FromHours(1);
        }

        if (count >= 50)
        {
            return TimeSpan.FromMinutes(50);
        }

        return ChaptersMemoryCacheTtl;
    }

    private static bool TryGetTimedCache<TValue>(
        ConcurrentDictionary<string, TimedValue<TValue>> cache,
        string key,
        TimeSpan ttl,
        out TValue? value)
        where TValue : class
    {
        value = null;
        if (!cache.TryGetValue(key, out var cached))
        {
            return false;
        }

        if (DateTime.UtcNow - cached.TimestampUtc > ttl)
        {
            cache.TryRemove(key, out _);
            return false;
        }

        if (cached.Value is null)
        {
            return false;
        }

        value = cached.Value;
        return true;
    }

    private static bool TryGetCachedHome(string site, out HomePayload? payload)
    {
        var key = string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase)
            ? CommunityPulseCacheKey(UserPreferencesService.Instance.AppMediaMode)
            : site;
        return TryGetTimedCache(HomeMemoryCache, key, HomeMemoryCacheTtl, out payload);
    }

    private static bool TryGetCachedLatestBatch(string key, out LatestBatchResult? result) =>
        TryGetTimedCache(LatestBatchMemoryCache, key, LatestBatchMemoryCacheTtl, out result);

    private static void SetSearchCache(string key, IReadOnlyList<MangaCard> results, long globalEpochAtStart)
    {
        if (!IsGlobalCacheEpochCurrent(globalEpochAtStart))
        {
            return;
        }

        StoreSearchCacheEntry(
            key,
            results,
            new SearchCacheEpochMarker(null, null, globalEpochAtStart));
    }

    private static void SetSearchCache(
        string key,
        IReadOnlyList<MangaCard> results,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (!IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            return;
        }

        StoreSearchCacheEntry(
            key,
            results,
            new SearchCacheEpochMarker(epochAtStart, epochKey, null));
    }

    private static void StoreSearchCacheEntry(
        string key,
        IReadOnlyList<MangaCard> results,
        SearchCacheEpochMarker epochMarker)
    {
        if (results.Count > 0)
        {
            SearchMemoryCache[key] = new TimedValue<IReadOnlyList<MangaCard>>(DateTime.UtcNow, results.ToList());
            SearchCacheEpochMarkers[key] = epochMarker;
            MaybeTrimMemoryCaches();
        }
        else
        {

            SearchMemoryCache.TryRemove(key, out _);
            SearchCacheEpochMarkers.TryRemove(key, out _);
        }
    }

    private static bool TryGetCachedSearch(string key, out IReadOnlyList<MangaCard>? results)
    {
        results = null;
        if (!SearchMemoryCache.TryGetValue(key, out var cached))
        {
            return false;
        }

        if (DateTime.UtcNow - cached.TimestampUtc > SearchMemoryCacheTtl)
        {
            SearchMemoryCache.TryRemove(key, out _);
            SearchCacheEpochMarkers.TryRemove(key, out _);
            return false;
        }

        if (cached.Value is null)
        {
            return false;
        }

        if (SearchCacheEpochMarkers.TryGetValue(key, out var epochMarker)
            && !IsSearchCacheEpochCurrent(epochMarker))
        {
            SearchMemoryCache.TryRemove(key, out _);
            SearchCacheEpochMarkers.TryRemove(key, out _);
            return false;
        }

        results = cached.Value;
        return true;
    }

    private static bool IsSearchCacheEpochCurrent(SearchCacheEpochMarker marker)
    {
        if (marker.GlobalEpoch.HasValue)
        {
            return IsGlobalCacheEpochCurrent(marker.GlobalEpoch.Value);
        }

        if (marker.ScopeEpochKey is not null && marker.ScopeEpoch.HasValue)
        {
            return IsCacheEpochCurrent(marker.ScopeEpoch.Value, marker.ScopeEpochKey);
        }

        return true;
    }

    private static bool TryGetCachedChapterContent(string key, out ChapterContent? content) =>
        TryGetTimedCache(ChapterContentMemoryCache, key, ChapterContentMemoryCacheTtl, out content);

    private static string BuildChapterContentCacheKey(string site, string mangaId, string chapterId)
    {
        return $"{NormalizeSite(site)}|{(mangaId ?? string.Empty).Trim()}|{(chapterId ?? string.Empty).Trim()}";
    }

    private static string BuildLatestChapterLabelsCacheKey(string site, IReadOnlyList<string> mangaIds)
    {
        var orderedIds = mangaIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase);
        return $"{NormalizeSite(site)}|{string.Join("|", orderedIds)}";
    }

    private static string BuildLatestChapterLabelEntryKey(string site, string mangaId)
    {
        return $"{NormalizeSite(site)}|{mangaId.Trim()}";
    }

    private static bool TryGetCachedLatestChapterLabel(string site, string mangaId, out string label)
    {
        label = string.Empty;
        var entryKey = BuildLatestChapterLabelEntryKey(site, mangaId);
        if (LatestChapterLabelsMemoryCache.TryGetValue(entryKey, out var cached)
            && DateTime.UtcNow - cached.TimestampUtc <= LatestChapterLabelsMemoryCacheTtl
            && !string.IsNullOrWhiteSpace(cached.Value))
        {
            label = cached.Value;
            return true;
        }

        if (TryReadLatestChapterLabelFromDisk(site, mangaId, out var diskLabel, out var diskTimestampUtc))
        {
            label = diskLabel;
            LatestChapterLabelsMemoryCache[entryKey] = new TimedValue<string>(diskTimestampUtc, diskLabel);
            return true;
        }

        return false;
    }

    private static void SetLatestChapterLabelCache(
        string site,
        string mangaId,
        string label,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (string.IsNullOrWhiteSpace(mangaId) || string.IsNullOrWhiteSpace(label))
        {
            return;
        }

        if (!IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var entryKey = BuildLatestChapterLabelEntryKey(site, mangaId);
        LatestChapterLabelsMemoryCache[entryKey] = new TimedValue<string>(now, label);
        WriteLatestChapterLabelToDisk(site, mangaId, label, now, epochAtStart, epochKey);
        MaybeTrimMemoryCaches();
    }

    private static void WriteLatestChapterLabelToDisk(
        string site,
        string mangaId,
        string label,
        DateTime fetchedUtc,
        CacheEpochSnapshot epochAtStart,
        string epochKey)
    {
        if (!IsCacheEpochCurrent(epochAtStart, epochKey))
        {
            return;
        }

        try
        {
            var safeId = SanitizeCacheFileId(mangaId);
            if (string.IsNullOrWhiteSpace(safeId))
            {
                return;
            }

            var siteDir = Path.Combine(LatestChapterLabelsCacheDir, NormalizeSite(site));
            var path = Path.Combine(siteDir, $"{safeId}.json");
            var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["mangaId"] = mangaId.Trim(),
                ["label"] = label,
                ["fetchedUtc"] = fetchedUtc.ToString("O"),
                ["cacheEpoch"] = epochAtStart.ScopeEpoch,
            });
            WriteDiskCachePayloadGuarded(path, payload, epochAtStart, epochKey);
        }
        catch
        {

        }
    }

    private static bool TryReadLatestChapterLabelFromDisk(
        string site,
        string mangaId,
        out string label,
        out DateTime fetchedUtc)
    {
        label = string.Empty;
        fetchedUtc = DateTime.MinValue;
        try
        {
            var safeId = SanitizeCacheFileId(mangaId);
            if (string.IsNullOrWhiteSpace(safeId))
            {
                return false;
            }

            var path = Path.Combine(LatestChapterLabelsCacheDir, NormalizeSite(site), $"{safeId}.json");
            if (!TryReadDiskCachePayload(path, TimeSpan.Zero, out var json, out _))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var storedMangaId = root.TryGetProperty("mangaId", out var storedMangaIdNode) ? storedMangaIdNode.GetString() : null;
            if (!string.Equals(storedMangaId, mangaId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            label = root.TryGetProperty("label", out var labelNode) ? labelNode.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(label))
            {
                return false;
            }

            var fileEpoch = root.TryGetProperty("cacheEpoch", out var epochNode) && epochNode.TryGetInt64(out var parsedEpoch)
                ? parsedEpoch
                : 0L;
            if (!IsDiskCacheEpochValid(LatestLabelSiteEpochKey(site), fileEpoch))
            {
                return false;
            }

            fetchedUtc = root.TryGetProperty("fetchedUtc", out var fetchedNode)
                && DateTime.TryParse(fetchedNode.GetString(), out var parsed)
                    ? parsed.ToUniversalTime()
                    : File.GetLastWriteTimeUtc(path);

            return DateTime.UtcNow - fetchedUtc <= LatestChapterLabelsDiskCacheTtl;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBridgeTransportError(Exception ex)
    {


        if (ex is TimeoutException)
        {
            return false;
        }

        if (ex is InvalidOperationException invalidOperation)
        {
            var message = invalidOperation.Message ?? string.Empty;
            return !message.StartsWith("Scraper bridge failed:", StringComparison.Ordinal);
        }

        return ex is IOException;
    }

    private static MangaCard ToMangaCard(BridgeMangaCardDto card, string site)
    {
        var id = card.ResolveId();
        var title = card.ResolveTitle();

        if (string.IsNullOrWhiteSpace(title) || BridgeCardHeuristics.LooksLikeChapterTitle(title))
        {
            title = HumanizeId(id);
        }

        var latestHint = card.ResolveLatestChapterHint();
        if (string.IsNullOrWhiteSpace(latestHint))
        {
            latestHint = TryExtractLatestChapterFromTitle(title);
        }

        return new MangaCard
        {
            Id = BridgeModelMapper.LimitText(id, BridgeModelMapper.MaxIdentifierLength),
            Title = BridgeModelMapper.LimitText(title, BridgeModelMapper.MaxTitleLength),
            ImageUrl = BridgeModelMapper.LimitUrl(NormalizeImageUrl(card.ResolveImage(), site)),
            Source = site,
            LatestChapterHint = string.IsNullOrWhiteSpace(latestHint) ? null : BridgeModelMapper.LimitText(latestHint, BridgeModelMapper.MaxLatestHintLength),
        };
    }

    private static string? TryExtractLatestChapterFromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var match = ChapterLabelInTitleRegex.Match(title.Trim());
        if (!match.Success)
        {
            return null;
        }

        var chapterPart = match.Groups[1].Value.Trim();
        return string.IsNullOrWhiteSpace(chapterPart) ? null : chapterPart;
    }

    private static IReadOnlyList<string> ResolveEnabledHomeFeedSites()
    {
        var prefs = UserPreferencesService.Instance;
        return SiteNameHelper.GetBrowsableSitesForMode(prefs.AppMediaMode, prefs.EnableAdultSources)
            .Where(site => !string.Equals(site, "community_pulse", StringComparison.OrdinalIgnoreCase))
            .Where(prefs.IsSourceEnabled)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool ShouldCacheHomePayload(HomePayload payload) =>
        payload.Updated.Count + payload.Popular.Count > 0;

    private static bool ShouldCacheHomeJson(string? json)
    {
        if (!ScraperBridgeJson.TryDeserialize(json, out BridgeHomePayloadDto? payload))
        {
            return false;
        }

        var updated = payload.Updated?.Count ?? 0;
        var popular = payload.Popular?.Count ?? 0;
        return updated + popular > 0;
    }

    private static bool ShouldCacheMangaDetails(MangaDetails details) =>
        !string.IsNullOrWhiteSpace(details.ImageUrl) ||
        !string.IsNullOrWhiteSpace(details.Description);

    private static bool IsCloudflareBridgeError(Exception ex) =>
        ex is BridgeErrorException bridge
        && string.Equals(bridge.ErrorCode, "cloudflare_blocked", StringComparison.OrdinalIgnoreCase);

    private static string MadaraContentSlug(string site) =>
        string.Equals(site, "dragontea", StringComparison.OrdinalIgnoreCase) ? "novel"
        : string.Equals(site, "kissmanga", StringComparison.OrdinalIgnoreCase) ? "kissmanga"
        : "manga";

    private static string? MadaraSeriesPageUrl(string site, string mangaId)
    {
        var baseUrl = SiteNameHelper.GetBaseUrl(site).TrimEnd('/');
        var id = (mangaId ?? string.Empty).Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return $"{baseUrl}/{MadaraContentSlug(site)}/{id}/";
    }

    private static string? MadaraChapterPageUrl(string site, string mangaId, string chapterId)
    {
        var series = MadaraSeriesPageUrl(site, mangaId);
        var chapter = (chapterId ?? string.Empty).Trim().Trim('/');
        if (series is null || string.IsNullOrWhiteSpace(chapter))
        {
            return null;
        }

        return series + chapter + "/";
    }

    private async Task<bool> TryCaptureClearedPageAsync(
        string site,
        string? url,
        ClearedPageKind kind,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url) || !CloudflareChallengeWindow.HasSavedClearance(site))
        {
            return false;
        }

        return await ClearedSessionFetcher.CaptureHtmlAsync(site, url, kind, cancellationToken);
    }

    private static string HumanizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "Untitled";
        }

        var text = id.Replace('-', ' ').Replace('_', ' ').Trim();
        if (text.Length == 0)
        {
            return "Untitled";
        }

        return string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(static w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
    }

    private static string NormalizeImageUrl(string? imageUrl, string site)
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

        string candidate;
        if (Uri.TryCreate(raw, UriKind.Absolute, out _))
        {
            candidate = raw;
        }
        else
        {
            var baseUrl = SiteNameHelper.GetBaseUrl(site);
            candidate = !string.IsNullOrWhiteSpace(baseUrl) && Uri.TryCreate(new Uri(baseUrl), raw, out var resolved)
                ? resolved.ToString()
                : raw;
        }

        return ScraperBridgeJson.IsPlaceholderCoverUrl(candidate) ? string.Empty : candidate;
    }

    public static void ShutdownSharedBridge()
    {
        if (Interlocked.Exchange(ref _bridgeShutdownRequested, 1) != 0)
        {
            return;
        }

        KillActiveOneshotBridgeProcesses();
        DisposeInteractiveBridgeWorkers();
    }

    public void Dispose()
    {


        GC.SuppressFinalize(this);
    }

    internal static ChapterContent RetainProseWhenChapterHasNoPages(ChapterContent content)
    {
        if (content.PageUrls.Count > 0 || !string.IsNullOrWhiteSpace(content.Text))
        {
            return content;
        }

        return new ChapterContent
        {
            MangaId = content.MangaId,
            ChapterId = content.ChapterId,
            PageUrls = content.PageUrls,
            Outcome = ChapterFetchOutcome.Empty,
        };
    }

    private static ChapterContent CreateEmptyChapterContent(
        string mangaId,
        string chapterId,
        ChapterFetchOutcome outcome = ChapterFetchOutcome.Empty) =>
        new()
        {
            MangaId = (mangaId ?? string.Empty).Trim(),
            ChapterId = (chapterId ?? string.Empty).Trim(),
            PageUrls = [],
            Outcome = outcome,
        };

    private static void LogBridgePayloadInvalid(string command, string site, string output)
    {
        AppLogger.Warn("bridge.parse", $"command={command} site={site} status=parse-null");

        if (TryGetSanitizedBridgeError(output, out var sanitized) && sanitized is not null)
        {
            AppLogger.Warn("bridge.error", $"command={command} site={site} message={sanitized}");
        }
    }

    [DoesNotReturn]
    private static void ThrowIfBridgePayloadInvalid(string command, string site, string output)
    {
        AppLogger.Warn("bridge.parse", $"command={command} site={site} status=parse-null");


        var isBridgeError = TryGetSanitizedBridgeError(output, out var sanitized);
        if (sanitized is not null)
        {
            AppLogger.Warn("bridge.error", $"command={command} site={site} message={sanitized}");
        }

        if (isBridgeError)
        {
            throw new InvalidOperationException($"Scraper bridge failed: {sanitized ?? "bridge error"}");
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            throw new InvalidOperationException($"Scraper bridge returned empty payload for {command}.");
        }

        throw new InvalidOperationException($"Scraper bridge returned invalid payload for {command} (site={site}).");
    }

    private static string TruncateWithEllipsis(string value, int maxLength = 200)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length > maxLength ? value[..maxLength].Trim() + "..." : value.Trim();
    }

    private static bool TryGetSanitizedBridgeError(string output, out string? sanitized)
    {
        sanitized = null;
        if (!ScraperBridgeJson.TryGetBridgeError(output, out var message))
        {
            return false;
        }

        sanitized = string.IsNullOrWhiteSpace(message)
            ? null
            : TruncateWithEllipsis(message);
        return true;
    }

    private readonly record struct TimedValue<T>(DateTime TimestampUtc, T Value);

    private readonly record struct BoundedBridgeLine(string? Line, bool WasTruncated);


    private sealed class BoundedUtf8LineReader : IDisposable
    {
        private const int ReadBufferSize = 8 * 1024;

        private readonly Stream _stream;
        private readonly byte[] _readBuffer = new byte[ReadBufferSize];
        private int _offset;
        private int _count;
        private bool _firstLine = true;
        private bool _disposed;

        public BoundedUtf8LineReader(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _stream.Dispose(); } catch { }
        }

        public async Task<BoundedBridgeLine> ReadLineAsync(
            int maxBytes,
            bool throwOnLimit,
            CancellationToken cancellationToken)
        {
            if (maxBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            }

            using var retained = new MemoryStream(Math.Min(maxBytes, ReadBufferSize));
            var exceeded = false;
            var sawAnyData = false;

            while (true)
            {
                if (_offset >= _count)
                {
                    _count = await _stream
                        .ReadAsync(_readBuffer.AsMemory(0, _readBuffer.Length), cancellationToken)
                        .ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0)
                    {
                        if (!sawAnyData)
                        {
                            return new BoundedBridgeLine(null, WasTruncated: false);
                        }

                        return Complete(retained, exceeded, throwOnLimit, maxBytes);
                    }
                }

                var segmentStart = _offset;
                var segmentEnd = _count;
                var newlineIndex = -1;
                for (var index = segmentStart; index < segmentEnd; index++)
                {
                    if (_readBuffer[index] == (byte)'\n')
                    {
                        newlineIndex = index;
                        segmentEnd = index;
                        break;
                    }
                }

                var segmentLength = segmentEnd - segmentStart;
                if (segmentLength > 0)
                {
                    sawAnyData = true;
                    if (!exceeded)
                    {
                        if (retained.Length > maxBytes - segmentLength)
                        {
                            exceeded = true;
                        }
                        else
                        {
                            retained.Write(_readBuffer, segmentStart, segmentLength);
                        }
                    }
                }

                _offset = newlineIndex >= 0 ? newlineIndex + 1 : _count;
                if (newlineIndex >= 0)
                {
                    return Complete(retained, exceeded, throwOnLimit, maxBytes);
                }
            }
        }

        private BoundedBridgeLine Complete(
            MemoryStream retained,
            bool exceeded,
            bool throwOnLimit,
            int maxBytes)
        {
            if (exceeded)
            {
                if (throwOnLimit)
                {
                    throw new InvalidOperationException(
                        $"Scraper bridge response exceeded the {maxBytes} byte safety limit.");
                }

                _firstLine = false;
                return new BoundedBridgeLine(null, WasTruncated: true);
            }

            var length = checked((int)retained.Length);
            var buffer = retained.GetBuffer();
            if (length > 0 && buffer[length - 1] == (byte)'\r')
            {
                length--;
            }

            var line = System.Text.Encoding.UTF8.GetString(buffer, 0, length);


            if (_firstLine && line.Length > 0 && line[0] == '\uFEFF')
            {
                line = line[1..];
            }

            _firstLine = false;
            return new BoundedBridgeLine(line, WasTruncated: false);
        }
    }


    private sealed class BridgeTimeoutScope : IDisposable
    {
        private readonly CancellationTokenSource _timeoutCts;
        private readonly CancellationTokenSource? _linkedCts;

        public CancellationToken Token { get; }
        public bool IsTimeout => _timeoutCts.IsCancellationRequested;


        public BridgeTimeoutScope(CancellationToken cancellationToken)
        {
            _timeoutCts = new CancellationTokenSource(BridgeInteractiveCommandTimeout);
            if (cancellationToken.CanBeCanceled)
            {
                _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timeoutCts.Token);
                Token = _linkedCts.Token;
            }
            else
            {
                Token = _timeoutCts.Token;
            }
        }

        public void Dispose()
        {
            _linkedCts?.Dispose();
            _timeoutCts.Dispose();
        }
    }

    private sealed class InteractiveBridgeWorker
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Process? Process { get; set; }
        public StreamWriter? Input { get; set; }
        public BoundedUtf8LineReader? Output { get; set; }
        public Task? StderrDrainTask { get; set; }
        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
    }

    private sealed class BridgeImageDownloadPayload
    {
        public bool Ok { get; set; }
        public string? Data { get; set; }
    }

    private static bool LooksLikeHtmlPayload(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return false;
        }

        var inspectLength = Math.Min(512, bytes.Length);
        var head = System.Text.Encoding.UTF8.GetString(bytes, 0, inspectLength)
            .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

        if (head.Length == 0)
        {
            return false;
        }

        return head.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
               head.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
               head.Contains("<head", StringComparison.OrdinalIgnoreCase) ||
               head.Contains("just a moment", StringComparison.OrdinalIgnoreCase) ||
               head.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase);
    }

}
