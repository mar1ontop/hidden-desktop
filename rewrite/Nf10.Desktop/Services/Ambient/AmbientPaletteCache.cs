using System.Collections.Concurrent;
using Nf10.Desktop;

namespace Nf10.Desktop.Services.Ambient;

internal sealed class AmbientPaletteCache : IDisposable
{
    private readonly ConcurrentDictionary<string, AmbientPalette> _pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastAccessTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, InFlightRequest> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _storeGeneration = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _chapterPinnedUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _extractionGate = new(1, 1);
    private readonly object _pinLock = new();
    private int _disposed;
    private long _cacheEpoch;
    private long _nextInFlightRequestId;
    private int _extractSuccessCount;
    private int _extractMissCount;

    private const int MaxEntries = 128;
    private const int PrefetchAheadCount = 10;
    private const int UrgentPrefetchCount = 8;
    private const int UrgentNoDelayCount = 2;
    private const int UrgentPrefetchDelayMs = 12;
    private const int BackgroundPrefetchDelayMs = 40;
    private const int TailPrefetchDelayMs = 30;
    private const int AheadPrefetchDelayMs = 50;
    private const int InFlightWaitIterations = 40;
    private const int InFlightWaitMs = 25;

    private sealed record InFlightRequest(long Epoch, long Id, TaskCompletionSource<bool> Completion);

    public bool HasPage(string? pageUrl)
        => TryGetPagePalette(pageUrl, out _);

    public bool HasSlice(string? pageUrl, PanelSubRegion slice)
        => IsValidKey(pageUrl)
           && _pageCache.TryGetValue(GetCacheKey(pageUrl!, slice), out var palette)
           && IsStorablePalette(palette);

    public bool IsPageInFlight(string? pageUrl)
        => IsValidKey(pageUrl) && _inFlight.ContainsKey(pageUrl!);

    public bool TryGetPagePalette(string? pageUrl, out AmbientPalette palette)
    {
        palette = AmbientPalette.Neutral;
        if (!IsValidKey(pageUrl))
            return false;

        if (!_pageCache.TryGetValue(pageUrl!, out var cached) || !IsStorablePalette(cached))
            return false;

        palette = cached;
        Touch(pageUrl!);
        return true;
    }

    public bool TryGetSlicePalette(string? pageUrl, PanelSubRegion slice, out AmbientPalette palette)
    {
        if (TryGetExactSlicePalette(pageUrl, slice, out palette))
            return true;

        if (slice == PanelSubRegion.Full)
        {
            palette = AmbientPalette.Neutral;
            return false;
        }

        return TryGetPagePalette(pageUrl, out palette);
    }

    // An edge slice must be that slice alone. A full-page palette is a different
    // colour, and standing in with it until the real slice arrives reads as a cut.
    public bool TryGetExactSlicePalette(string? pageUrl, PanelSubRegion slice, out AmbientPalette palette)
    {
        palette = AmbientPalette.Neutral;
        if (!IsValidKey(pageUrl))
            return false;

        var key = GetCacheKey(pageUrl!, slice);
        if (!_pageCache.TryGetValue(key, out var cached) || !IsStorablePalette(cached))
            return false;

        palette = cached;
        Touch(key);
        return true;
    }

    public AmbientPalette GetSlicePalette(string? pageUrl, PanelSubRegion slice)
        => TryGetSlicePalette(pageUrl, slice, out var palette) ? palette : AmbientPalette.Neutral;

    public bool TryGetRegionPalette(VisiblePanelRegion region, out AmbientPalette palette)
    {
        palette = AmbientPalette.Neutral;
        if (!IsValidKey(region.PageUrl))
            return false;

        // At most three slice entries; keep this per-frame lookup off the pool.
        Span<(AmbientPalette Palette, double Weight)> entries = stackalloc (AmbientPalette Palette, double Weight)[3];
        var count = 0;
        TryAddSliceEntry(region, PanelSubRegion.Top, entries, ref count);
        TryAddSliceEntry(region, PanelSubRegion.Center, entries, ref count);
        TryAddSliceEntry(region, PanelSubRegion.Bottom, entries, ref count);
        if (count == 0)
            return TryGetPagePalette(region.PageUrl, out palette);

        palette = AmbientPalette.BlendWeighted(entries[..count]);
        return IsStorablePalette(palette);
    }

    public void StoreSlice(string pageUrl, PanelSubRegion slice, AmbientPalette palette)
    {
        if (!IsValidKey(pageUrl) || !IsStorablePalette(palette))
            return;

        var key = GetCacheKey(pageUrl, slice);
        _pageCache[key] = palette;
        Touch(key);
        TrimIfNeeded();
    }

    public void SetChapterScope(IEnumerable<string> pageUrls)
    {
        lock (_pinLock)
        {
            _chapterPinnedUrls.Clear();
            foreach (var url in pageUrls)
            {
                if (IsValidKey(url))
                    _chapterPinnedUrls.Add(url);
            }
        }
    }

    public (int Cached, int InFlight, int Pinned, int Hits, int Misses) GetStats()
        => (_pageCache.Count, _inFlight.Count, _chapterPinnedUrls.Count, _extractSuccessCount, _extractMissCount);

    public async Task<AmbientPalette> EnsurePageAsync(string? pageUrl, CancellationToken cancellationToken)
    {
        using var ensureScope = PerfTelemetry.Track("ambient.cache.ensure.ms");
        if (Volatile.Read(ref _disposed) != 0 || !IsValidKey(pageUrl))
            return AmbientPalette.Neutral;

        if (TryGetPagePalette(pageUrl, out var existing))
            return existing;

        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            if (TryGetPagePalette(pageUrl, out existing))
                return existing;

            var request = CreateInFlightRequest();
            if (_inFlight.TryAdd(pageUrl!, request))
            {
                // Epoch changed before this request won the slot, so it must not extract for a cleared session.
                if (request.Epoch != Volatile.Read(ref _cacheEpoch))
                {
                    RemoveInFlightIfOwned(pageUrl!, request);
                    continue;
                }

                return await ExtractAndStoreAsync(pageUrl!, request, cancellationToken).ConfigureAwait(false);
            }

            if (await WaitForInFlightCompletionAsync(pageUrl!, cancellationToken).ConfigureAwait(false)
                && TryGetPagePalette(pageUrl, out existing))
                return existing;
        }

        return AmbientPalette.Neutral;
    }

    public void PrefetchAhead(
        string? anchorUrl,
        IReadOnlyList<string> orderedUrls,
        int scrollDirection,
        CancellationToken cancellationToken,
        int maxCount = PrefetchAheadCount)
    {
        if (Volatile.Read(ref _disposed) != 0
            || orderedUrls.Count == 0
            || !IsValidKey(anchorUrl))
            return;

        var anchorIndex = IndexOfUrl(orderedUrls, anchorUrl!);
        if (anchorIndex < 0)
            return;

        var step = scrollDirection >= 0 ? 1 : -1;
        var targetLimit = Math.Clamp(maxCount, 1, PrefetchAheadCount);
        var targets = CollectPrefetchTargets(orderedUrls, anchorIndex, step, targetLimit);
        if (targets.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            using var aheadScope = PerfTelemetry.Track("ambient.cache.prefetch_ahead.ms");
            foreach (var url in targets)
            {
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    return;

                if (!await PrefetchPageAsync(url, AheadPrefetchDelayMs, "Prefetch-ahead", skipIfCached: false, cancellationToken)
                        .ConfigureAwait(false))
                    return;
            }
        }, cancellationToken);
    }

    public void PrefetchUrls(IReadOnlyList<string> urls, CancellationToken cancellationToken)
        => _ = PrefetchUrlsCoreAsync(urls, urgent: false, cancellationToken);

    public Task PrefetchUrlsUrgentAsync(IReadOnlyList<string> urls, CancellationToken cancellationToken)
        => PrefetchUrlsCoreAsync(urls, urgent: true, cancellationToken);

    public void InvalidatePage(string? pageUrl)
    {
        if (!IsValidKey(pageUrl))
            return;

        lock (_pinLock)
        {
            RemovePageEntries(pageUrl!);
            _storeGeneration.AddOrUpdate(pageUrl!, 1, static (_, generation) => generation + 1);
            if (_inFlight.TryRemove(pageUrl!, out var removed))
                removed.Completion.TrySetResult(false);
        }
    }

    public void Clear()
    {
        Interlocked.Increment(ref _cacheEpoch);
        _pageCache.Clear();
        _lastAccessTicks.Clear();
        foreach (var pending in _inFlight.Values)
            pending.Completion.TrySetResult(false);

        _inFlight.Clear();
        _storeGeneration.Clear();
        lock (_pinLock)
        {
            _chapterPinnedUrls.Clear();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Clear();
        _extractionGate.Dispose();
    }

    private Task PrefetchUrlsCoreAsync(
        IReadOnlyList<string> urls,
        bool urgent,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || urls.Count == 0)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var prefetchScope = PerfTelemetry.Track("ambient.cache.prefetch.ms");
            var limit = urgent ? Math.Min(UrgentPrefetchCount, urls.Count) : urls.Count;
            for (var i = 0; i < limit; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                var delayMs = BackgroundPrefetchDelayMs;
                if (urgent)
                    delayMs = i < UrgentNoDelayCount ? 0 : UrgentPrefetchDelayMs;

                if (!await PrefetchPageAsync(urls[i], delayMs, "Prefetch", skipIfCached: true, cancellationToken)
                        .ConfigureAwait(false))
                    return;
            }

            if (!urgent || limit >= urls.Count)
                return;

            for (var i = limit; i < urls.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                if (!await PrefetchPageAsync(urls[i], TailPrefetchDelayMs, "Prefetch", skipIfCached: true, cancellationToken)
                        .ConfigureAwait(false))
                    return;
            }
        }, cancellationToken);
    }

    private async Task<bool> PrefetchPageAsync(
        string? url,
        int delayMs,
        string failureLabel,
        bool skipIfCached,
        CancellationToken cancellationToken)
    {
        if (!IsValidKey(url) || (skipIfCached && HasPage(url)))
            return true;

        try
        {
            await EnsurePageAsync(url, cancellationToken).ConfigureAwait(false);
            if (delayMs > 0)
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Debug(
                "ambient.cache",
                $"{failureLabel} failed for {AmbientTelemetryLogger.SanitizePanelIdentity(url)}: {ex.Message}");
            return true;
        }
    }

    private List<string> CollectPrefetchTargets(
        IReadOnlyList<string> orderedUrls,
        int anchorIndex,
        int step,
        int targetLimit)
    {
        var targets = new List<string>(targetLimit);
        for (var i = anchorIndex + step;
             i >= 0 && i < orderedUrls.Count && targets.Count < targetLimit;
             i += step)
        {
            var url = orderedUrls[i];
            if (!IsValidKey(url))
                continue;
            if (!HasPage(url) && !IsPageInFlight(url))
                targets.Add(url);
        }

        return targets;
    }

    private async Task<bool> WaitForInFlightCompletionAsync(
        string pageUrl,
        CancellationToken cancellationToken)
    {
        if (!_inFlight.TryGetValue(pageUrl, out var request))
            return false;

        using var timeoutCts = new CancellationTokenSource(InFlightWaitIterations * InFlightWaitMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await request.Completion.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Timeout and caller cancellation still report whether the page was stored.
        }

        return HasPage(pageUrl);
    }

    private async Task<AmbientPalette> ExtractAndStoreAsync(
        string pageUrl,
        InFlightRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsExtractionCurrent(request, cancellationToken))
            return AmbientPalette.Neutral;

        await ImageCacheService.Instance
            .GetOrDownloadAsync(pageUrl, cancellationToken)
            .ConfigureAwait(false);

        var gateHeld = false;
        try
        {
            await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;

            if (!IsExtractionCurrent(request, cancellationToken))
                return AmbientPalette.Neutral;

            if (TryGetPagePalette(pageUrl, out var cached))
                return cached;

            var storeGeneration = _storeGeneration.GetOrAdd(pageUrl, 0);
            var sliceMap = await PanelColorExtractor
                .ExtractAllSlicesAsync(pageUrl, cancellationToken)
                .ConfigureAwait(false);

            if (sliceMap is { Count: > 0 }
                && IsExtractionCurrent(request, cancellationToken)
                && TryCommitExtractedSlices(pageUrl, request, storeGeneration, sliceMap, cancellationToken, out var fullPalette))
            {
                return fullPalette;
            }

            Interlocked.Increment(ref _extractMissCount);
            return AmbientPalette.Neutral;
        }
        catch (ObjectDisposedException)
        {
            return AmbientPalette.Neutral;
        }
        finally
        {
            RemoveInFlightIfOwned(pageUrl, request);
            if (gateHeld)
            {
                try { _extractionGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private bool TryCommitExtractedSlices(
        string pageUrl,
        InFlightRequest request,
        int storeGeneration,
        Dictionary<PanelSubRegion, AmbientPalette> sliceMap,
        CancellationToken cancellationToken,
        out AmbientPalette fullPalette)
    {
        fullPalette = AmbientPalette.Neutral;
        lock (_pinLock)
        {
            if (cancellationToken.IsCancellationRequested
                || request.Epoch != Volatile.Read(ref _cacheEpoch)
                || !_storeGeneration.TryGetValue(pageUrl, out var currentGeneration)
                || currentGeneration != storeGeneration)
            {
                return false;
            }

            // StoreSlice below already trims after every insert; no pre-trim needed.
            foreach (var (slice, palette) in sliceMap)
            {
                if (!IsStorablePalette(palette))
                    continue;

                StoreSlice(pageUrl, slice, palette);
                if (slice == PanelSubRegion.Full)
                    fullPalette = palette;
            }

            if (!IsStorablePalette(fullPalette))
                return false;

            Interlocked.Increment(ref _extractSuccessCount);
            return true;
        }
    }

    private void RemoveInFlightIfOwned(string pageUrl, InFlightRequest request)
    {
        // Match key and request together so a stale extraction cannot drop the session that replaced it.
        _ = _inFlight.TryRemove(new KeyValuePair<string, InFlightRequest>(pageUrl, request));
        request.Completion.TrySetResult(true);
    }

    private void TrimIfNeeded()
    {
        if (_pageCache.Count <= MaxEntries)
            return;

        HashSet<string> pinnedSnapshot;
        lock (_pinLock)
        {
            pinnedSnapshot = new HashSet<string>(_chapterPinnedUrls, StringComparer.OrdinalIgnoreCase);
        }

        var toRemove = _pageCache.Keys
            .Where(key => !pinnedSnapshot.Contains(key) && !IsPinnedBaseKey(pinnedSnapshot, key))
            .OrderBy(LastAccessTicks)
            .ToList();

        if (toRemove.Count == 0 && _pageCache.Count > MaxEntries * 2)
        {
            // Chapter pins are exempt until the cache is twice the cap; past that, the oldest entries go anyway.
            toRemove = _pageCache.Keys
                .OrderBy(LastAccessTicks)
                .ToList();
        }

        foreach (var key in toRemove.Take(Math.Max(1, _pageCache.Count - MaxEntries)))
        {
            _pageCache.TryRemove(key, out _);
            _lastAccessTicks.TryRemove(key, out _);
            _storeGeneration.TryRemove(BaseCacheKey(key), out _);
        }
    }

    private void TryAddSliceEntry(
        VisiblePanelRegion region,
        PanelSubRegion slice,
        Span<(AmbientPalette Palette, double Weight)> entries,
        ref int count)
    {
        var overlap = region.GetSliceOverlap(slice);
        if (overlap <= 0.001)
            return;

        if (!TryGetExactSlicePalette(region.PageUrl, slice, out var slicePalette))
            return;

        entries[count++] = (slicePalette, overlap);
    }

    private void RemovePageEntries(string pageUrl)
    {
        foreach (var key in KeysForPage(pageUrl))
        {
            _pageCache.TryRemove(key, out _);
            _lastAccessTicks.TryRemove(key, out _);
        }
    }

    private InFlightRequest CreateInFlightRequest()
        => new(
            Volatile.Read(ref _cacheEpoch),
            Interlocked.Increment(ref _nextInFlightRequestId),
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));

    private bool IsExtractionCurrent(InFlightRequest request, CancellationToken cancellationToken)
        => Volatile.Read(ref _disposed) == 0
           && !cancellationToken.IsCancellationRequested
           && request.Epoch == Volatile.Read(ref _cacheEpoch);

    private long LastAccessTicks(string key)
        => _lastAccessTicks.TryGetValue(key, out var accessed) ? accessed : 0L;

    private void Touch(string key)
        // Ordering only; the monotonic tick count is cheaper than a clock read on this hot path.
        => _lastAccessTicks[key] = Environment.TickCount64;

    private static bool IsValidKey(string? pageUrl)
        => !string.IsNullOrWhiteSpace(pageUrl);

    private static bool IsStorablePalette(AmbientPalette palette)
        => !palette.Equals(AmbientPalette.Transparent)
           && !palette.Equals(AmbientPalette.Neutral);

    private static string GetCacheKey(string pageUrl, PanelSubRegion slice)
        => slice switch
        {
            PanelSubRegion.Top => $"{pageUrl}#top",
            PanelSubRegion.Center => $"{pageUrl}#center",
            PanelSubRegion.Bottom => $"{pageUrl}#bottom",
            _ => pageUrl
        };

    private static string[] KeysForPage(string pageUrl)
        =>
        [
            pageUrl,
            GetCacheKey(pageUrl, PanelSubRegion.Top),
            GetCacheKey(pageUrl, PanelSubRegion.Center),
            GetCacheKey(pageUrl, PanelSubRegion.Bottom),
        ];

    private static string BaseCacheKey(string key)
    {
        var separator = key.IndexOf('#');
        return separator >= 0 ? key[..separator] : key;
    }

    private static bool IsPinnedBaseKey(HashSet<string> pinned, string key)
    {
        // Full-page keys were already looked up directly; only slice keys need a base check.
        var separator = key.IndexOf('#');
        return separator >= 0 && pinned.Contains(key[..separator]);
    }

    private static int IndexOfUrl(IReadOnlyList<string> orderedUrls, string anchorUrl)
    {
        for (var i = 0; i < orderedUrls.Count; i++)
        {
            if (string.Equals(orderedUrls[i], anchorUrl, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }
}
