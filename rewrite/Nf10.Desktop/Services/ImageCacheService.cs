using System;
using System.Diagnostics;
using System.Globalization;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;
using Nf10.Desktop;

namespace Nf10.Desktop.Services;


public enum MemoryPressureLevel
{
    None = 0,
    Moderate = 1,
    High = 2,
    Critical = 3,
}


public sealed class ImageCacheService : IDisposable
{
    private static readonly Lazy<ImageCacheService> _instance = new(() => new ImageCacheService());
    public static ImageCacheService Instance => _instance.Value;

    private readonly string _cacheDir;
    private readonly string _settingsPath;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, DateTime> _accessLog = new();
    private readonly SemaphoreSlim _evictionLock = new(1, 1);


    private static int _activeGlobalDecodes;
    private static int _waitingGlobalDecodes;
    private static long _lastPressureSampleTicksUtc;
    private static int _cachedPressureLevel;
    private readonly ConcurrentDictionary<string, Task<string?>> _downloadInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _downloadGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _downloadCreationLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DownloadAttempt> _downloadAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheMutationGate = new();
    private readonly ConcurrentDictionary<string, Task<BitmapSource?>> _decodeInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _decodeCreationLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CompletedDecodeCacheEntry> _completedDecodeCache = new(StringComparer.Ordinal);
    private readonly object _completedDecodeCacheGate = new();
    private long _completedDecodeCacheBytes;
    private static long _lastGen2CollectionCount;
    private static int _sustainedGen2PressureSamples;
    private static readonly ConcurrentDictionary<string, SourceDimensionProbe> _sourceDimensionCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _sourceDimensionCacheGate = new();
    private static long _sourceDimensionCacheSequence;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _settingsPersistGate = new();

    private long _maxCacheBytes;
    private int _disposed;
    private long _globalClearGeneration;
    private long _cachedSizeEstimate = -1;
    private long _bytesWrittenSinceEvictionCheck;
    private long _lastEvictionCheckTicksUtc;
    private int _evictionWorkerQueued;
    private int _cacheSizeScanQueued;
    private int _metadataPruneQueued;
    private long _lastHungDownloadSweepTicksUtc;
    private Timer? _settingsPersistTimer;
    private bool _settingsPersistPending;
    private const long DefaultMaxCacheBytes = 500L * 1024 * 1024;
    private const long EvictionCheckWriteThresholdBytes = 32L * 1024 * 1024;
    private const int DefaultPrefetchConcurrency = 8;
    private const int SettingsPersistDebounceMs = 350;
    private const long HungDownloadSweepCoalesceTicks = 250L * TimeSpan.TicksPerMillisecond;
    private const string RetiredCacheDirectoryPrefix = ".ImageCache.retired-";
    private const int MaxCacheSettingsFileBytes = 64 * 1024;
    private const int MaxAccessLogFileBytes = 2 * 1024 * 1024;
    private const int MaxPersistedAccessLogEntries = 12_000;
    private static readonly JsonSerializerOptions SettingsJsonOptions = new() { WriteIndented = true };

    private const int FastCdnPrefetchConcurrency = 14;

    private static readonly int[] DecodeWidthLadder =
    [
        320, 384, 512, 640, 768, 1024, 1280, 1536, 2048, 2560, 3072, 4096,
    ];
    private static readonly TimeSpan PressureSampleThrottle = TimeSpan.FromMilliseconds(750);


    private const long MaxCompletedDecodeCacheBytes = 256L * 1024 * 1024;
    private const int MaxCompletedDecodeCacheItems = 32;
    private const int MaxSourceDimensionCacheEntries = 512;
    private const int SourceDimensionCacheTrimTarget = 384;


    private static readonly TimeSpan PrefetchPressureBackoffWindow = TimeSpan.FromSeconds(30);


    private const int SustainedGen2PressureSampleThreshold = 3;


    internal const int MaxDownloadAttemptsPerRequest = 3;

    private sealed class DownloadAttempt
    {
        public DownloadAttempt(long generation, DateTime startedAtUtc, CancellationTokenSource cancellation)
        {
            Generation = generation;
            StartedAtUtc = startedAtUtc;
            Cancellation = cancellation;
        }

        public long Generation { get; }
        public DateTime StartedAtUtc { get; }
        public CancellationTokenSource Cancellation { get; }
    }

    private sealed class CompletedDecodeCacheEntry
    {
        public CompletedDecodeCacheEntry(string sourcePath, BitmapSource bitmap, long bytes, long lastAccessTicksUtc)
        {
            SourcePath = sourcePath;
            Bitmap = bitmap;
            Bytes = bytes;
            LastAccessTicksUtc = lastAccessTicksUtc;
        }

        public string SourcePath { get; }
        public BitmapSource Bitmap { get; }
        public long Bytes { get; }
        public long LastAccessTicksUtc;
    }

    private readonly record struct SourceDimensionProbe(int Width, int Height, long Length, long LastWriteTicksUtc, long Sequence);

    private const int MaxImageDownloadBytes = 12 * 1024 * 1024;
    private const long MaxLocalImageDecodeBytes = 48L * 1024 * 1024;
    private const int MaxImageRedirectHops = 3;
    private const long MaxDecodedPixels = 48_000_000;
    private static readonly TimeSpan HungDownloadTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ImageReadStallTimeout = TimeSpan.FromSeconds(15);
    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".apng", ".img",
    };
    private static readonly TimeSpan EvictionCheckThrottle = TimeSpan.FromSeconds(20);
    private static readonly BridgeImageSiteRule[] BridgeImageSiteRules =
    [
        new("manhuafast.net", "manhuafast", "https://manhuafast.net/", "https://manhuafast.net"),
        new("manhwatop.com", "manhwatop", "https://manhwatop.com/", "https://manhwatop.com"),
        new("manhuaus.com", "manhuaus", "https://manhuaus.com/", "https://manhuaus.com"),
        new("mangabuddy.com", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("mbcdns", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("mbbcdn", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("mbcdnsat.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("mbcdnsau.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("res.mbbcdn.com", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("manhwahub.net", "manhwahub", null, null),
        new("weebcentral.com", "weebcentral", null, null),
        new("omegascans.org", "omegascans", "https://omegascans.org/", "https://omegascans.org"),
        new("qimanhwa.com", "qimanhwa", "https://qimanga.com/", "https://qimanga.com"),
        new("qimanga.com", "qimanhwa", "https://qimanga.com/", "https://qimanga.com"),
        new("api.qimanga.com", "qimanhwa", "https://qimanga.com/", "https://qimanga.com"),
        new("media.qimanga.com", "qimanhwa", "https://qimanga.com/", "https://qimanga.com"),
        new("fanfox.net", "mangafox", "https://fanfox.net/", "https://fanfox.net"),
        new("mangakatana.com", "mangakatana", "https://mangakatana.com/", "https://mangakatana.com"),

        new("kunmanga.co.uk", "kunmanga", "https://www.kunmanga.co.uk/", "https://www.kunmanga.co.uk"),
        new("mangak.io", "boxmanhwa", "https://mangak.io/", "https://mangak.io"),
        new("resmk.org", "boxmanhwa", "https://mangak.io/", "https://mangak.io"),
        new("resmk.webp", "boxmanhwa", "https://mangak.io/", "https://mangak.io"),
        new("media.omegascans.org", "omegascans", "https://omegascans.org/", "https://omegascans.org"),
        new("dynasty-scans.com", "dynastyscans", "https://dynasty-scans.com/", "https://dynasty-scans.com"),
        new("ww3.mangafreak.me", "mangafreak", "https://ww3.mangafreak.me/", "https://ww3.mangafreak.me"),
        new("cdn.asurascans.com", "asurascans", "https://asurascans.com/", "https://asurascans.com"),
        new("api.asurascans.com", "asurascans", "https://asurascans.com/", "https://asurascans.com"),
        new("qvzra.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("qvzrb.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("qvzrc.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("qvzrd.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("qvzre.org", "mangabuddy", "https://mangabuddy.com/", "https://mangabuddy.com"),
        new("mgeko.cc", "mgeko", "https://www.mgeko.cc/", "https://www.mgeko.cc"),
    ];

    public long MaxCacheBytes
    {
        get => Interlocked.Read(ref _maxCacheBytes);
        set
        {
            var normalized = Math.Max(50L * 1024 * 1024, value);
            if (Interlocked.Exchange(ref _maxCacheBytes, normalized) == normalized)
            {
                return;
            }

            ScheduleSettingsPersist();
        }
    }

    public event Action? CacheSizeEstimateUpdated;

    private ImageCacheService()
    {
        _cacheDir = Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10", "ImageCache");
        _settingsPath = Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10", "cache_settings.json");

        Directory.CreateDirectory(_cacheDir);

        var httpHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
                | System.Net.DecompressionMethods.Deflate
                | System.Net.DecompressionMethods.Brotli,
            ConnectCallback = ConnectToValidatedPublicEndpointAsync,
        };
        _httpClient = new HttpClient(httpHandler);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        _httpClient.Timeout = TimeSpan.FromSeconds(30);

        LoadSettings();
        _lastEvictionCheckTicksUtc = DateTime.UtcNow.Ticks;
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            LoadAccessLog();
            QueueAbandonedRetiredCacheDirectoryCleanup();
        }, CancellationToken.None);
        QueueCacheSizeEstimateRefresh();
    }


    public Task<string?> GetOrDownloadAsync(string url, CancellationToken ct = default)
        => GetOrDownloadAsync(url, siteHint: null, ct);

    public async Task<string?> GetOrDownloadAsync(string url, string? siteHint, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(url)) return null;

        SweepHungDownloads();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        ct = linkedCts.Token;


        ct.ThrowIfCancellationRequested();

        if (TryResolveTrustedLocalFilePath(url, out var trustedLocalPath))
        {
            return trustedLocalPath;
        }

        url = NormalizeCacheUrl(url);

        if (!IsAllowedRemoteImageUrl(url))
        {
            return null;
        }

        var hash = HashUtf8(url);
        var ext = GetExtension(url);
        var filePath = Path.Combine(_cacheDir, hash + ext);

        if (TryGetValidCachedFilePath(filePath, hash, out var cachedPath))
        {
            PerfTelemetry.Record("image.disk.cache_hit.ms", 0);
            return cachedPath;
        }

        PerfTelemetry.Record("image.disk.cache_miss.ms", 0);

        ct.ThrowIfCancellationRequested();
        var inFlight = GetOrAddDownloadTask(hash, () => DownloadAndCacheAsync(url, filePath, hash, siteHint, CancellationToken.None));
        var result = await inFlight.WaitAsync(ct).ConfigureAwait(false);
        if (result != null)
        {
            return result;
        }


        if (TryGetValidCachedFilePath(filePath, hash, out cachedPath))
        {
            return cachedPath;
        }

        return null;
    }


    public void InvalidateUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        url = NormalizeCacheUrl(url);
        var hash = HashUtf8(url);
        var ext = GetExtension(url);
        var filePath = Path.Combine(_cacheDir, hash + ext);
        long removedBytes = 0;
        DownloadAttempt? invalidatedAttempt = null;
        lock (_cacheMutationGate)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    removedBytes = new FileInfo(filePath).Length;
                    File.Delete(filePath);
                }
            }
            catch
            {

            }

            if (removedBytes > 0)
            {
                var estimate = Interlocked.Read(ref _cachedSizeEstimate);
                if (estimate >= 0)
                {
                    Interlocked.Exchange(ref _cachedSizeEstimate, Math.Max(0, estimate - removedBytes));
                }
            }

            _accessLog.TryRemove(hash, out _);
            _downloadInFlight.TryRemove(hash, out _);


            _downloadCreationLocks.TryRemove(hash, out _);
            _downloadGenerations.AddOrUpdate(hash, 1, static (_, generation) => generation + 1);
            _downloadAttempts.TryRemove(hash, out invalidatedAttempt);
            EvictCompletedDecodesForPath(filePath);
            _sourceDimensionCache.TryRemove(filePath, out _);
        }


        try { invalidatedAttempt?.Cancellation.Cancel(); } catch { }
    }


    public bool IsCached(string url)
    {
        return TryGetCachedFilePath(url, out _);
    }


    public bool TryGetCachedFilePath(string? url, out string? path)
    {
        path = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (TryResolveTrustedLocalFilePath(url, out var trustedLocalPath))
        {
            if (File.Exists(trustedLocalPath))
            {
                path = trustedLocalPath;
                return true;
            }

            return false;
        }

        url = NormalizeCacheUrl(url);

        if (!IsAllowedRemoteImageUrl(url))
        {
            return false;
        }

        var hash = HashUtf8(url);
        var ext = GetExtension(url);
        var filePath = Path.Combine(_cacheDir, hash + ext);
        return TryGetValidCachedFilePath(filePath, hash, out path);
    }

    private Task<string?> GetOrAddDownloadTask(string key, Func<Task<string?>> taskFactory)
    {
        if (_downloadInFlight.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var creationLock = _downloadCreationLocks.GetOrAdd(key, static _ => new object());
        lock (creationLock)
        {
            if (_downloadInFlight.TryGetValue(key, out existing))
            {
                return existing;
            }

            Task<string?> task;
            try
            {
                task = taskFactory();
            }
            catch
            {
                _downloadCreationLocks.TryRemove(new KeyValuePair<string, object>(key, creationLock));
                throw;
            }

            _downloadInFlight[key] = task;
            _ = task.ContinueWith(
                completedTask =>
                {
                    if (_downloadInFlight.TryRemove(new KeyValuePair<string, Task<string?>>(key, completedTask)))
                    {
                        _downloadCreationLocks.TryRemove(new KeyValuePair<string, object>(key, creationLock));
                    }


                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }
    }

    private async Task<string?> DownloadAndCacheAsync(string url, string filePath, string hash, string? siteHint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var downloadLifetimeCts = new CancellationTokenSource();
        using var hungTimeoutCts = new CancellationTokenSource(HungDownloadTimeout);
        using var effectiveCts = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            downloadLifetimeCts.Token,
            hungTimeoutCts.Token);
        var effectiveCt = effectiveCts.Token;

        var globalGenerationAtStart = Volatile.Read(ref _globalClearGeneration);


        var generation = _downloadGenerations.AddOrUpdate(hash, 1, static (_, g) => g + 1);
        var downloadAttempt = new DownloadAttempt(generation, DateTime.UtcNow, downloadLifetimeCts);
        _downloadAttempts[hash] = downloadAttempt;
        byte[]? bytes = null;

        try
        {
            for (var attempt = 0; attempt < MaxDownloadAttemptsPerRequest; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1)), effectiveCt).ConfigureAwait(false);
                }

                bytes = await TryDownloadBytesOnceAsync(url, siteHint, effectiveCt).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    break;
                }
            }
        }
        finally
        {
            _downloadAttempts.TryRemove(new KeyValuePair<string, DownloadAttempt>(hash, downloadAttempt));
        }

        if (bytes is null || bytes.Length == 0 || !LooksLikeImagePayload(bytes))
        {
            return null;
        }

        if (Volatile.Read(ref _globalClearGeneration) != globalGenerationAtStart
            || !IsCurrentDownloadGeneration(hash, generation))
        {
            return null;
        }

        var tempPath = filePath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, effectiveCt).ConfigureAwait(false);

            lock (_cacheMutationGate)
            {
                if (Volatile.Read(ref _globalClearGeneration) != globalGenerationAtStart
                    || !IsCurrentDownloadGeneration(hash, generation))
                {
                    TryDeleteFileQuietly(tempPath);
                    return null;
                }

                if (File.Exists(filePath))
                {
                    File.Replace(tempPath, filePath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(tempPath, filePath);
                }
            }

            _accessLog[hash] = DateTime.UtcNow;
            var sizeEstimate = Interlocked.Read(ref _cachedSizeEstimate);
            if (sizeEstimate >= 0)
            {
                Interlocked.Add(ref _cachedSizeEstimate, bytes.Length);
            }

            QueueEvictionIfNeeded(bytes.Length);
            return filePath;
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            return null;
        }
    }


    public Task<BitmapSource?> GetBitmapAsync(string url, CancellationToken ct = default, bool callerOwnsRetry = false, double dpiScale = 1.0)
    {

        return GetBitmapAsync(url, decodePixelWidth: 512, siteHint: null, ct, bypassMemoryPressureClamp: false, callerOwnsRetry, dpiScale);
    }

    public Task<BitmapSource?> GetBitmapAsync(string url, int? decodePixelWidth, CancellationToken ct = default, bool callerOwnsRetry = false, double dpiScale = 1.0)
        => GetBitmapAsync(url, decodePixelWidth, siteHint: null, ct, bypassMemoryPressureClamp: false, callerOwnsRetry, dpiScale);


    public async Task<BitmapSource?> GetBitmapAsync(string url, int? decodePixelWidth, string? siteHint, CancellationToken ct = default, bool bypassMemoryPressureClamp = false, bool callerOwnsRetry = false, double dpiScale = 1.0)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }

        var normalizedDecodeWidth = NormalizeDecodePixelWidth(decodePixelWidth, bypassMemoryPressureClamp);

        var localPath = await GetOrDownloadAsync(url, siteHint, ct).ConfigureAwait(false);
        if (localPath == null || !File.Exists(localPath)) return null;

        var decoded = await GetOrDecodeCachedFileAsync(localPath, normalizedDecodeWidth, ct, dpiScale).ConfigureAwait(false);
        if (decoded is not null)
        {
            return decoded;
        }


        InvalidateUrl(url);

        if (callerOwnsRetry)
        {
            return null;
        }

        localPath = await GetOrDownloadAsync(url, siteHint, ct).ConfigureAwait(false);
        if (localPath == null || !File.Exists(localPath)) return null;

        return await GetOrDecodeCachedFileAsync(localPath, normalizedDecodeWidth, ct, dpiScale).ConfigureAwait(false);
    }


    public static int SnapDecodePixelWidth(int decodePixelWidth)
    {
        var clamped = Math.Clamp(decodePixelWidth, 256, 4096);
        foreach (var step in DecodeWidthLadder)
        {
            if (clamped <= step)
            {
                return step;
            }
        }

        return DecodeWidthLadder[^1];
    }


    public static int? NormalizeDecodePixelWidth(int? decodePixelWidth, bool bypassMemoryPressureClamp = false)
    {
        if (decodePixelWidth is null or <= 0)
        {
            return null;
        }

        var snapped = SnapDecodePixelWidth(decodePixelWidth.Value);
        return bypassMemoryPressureClamp ? snapped : ClampDecodePixelWidthForPressure(snapped);
    }

    private async Task<BitmapSource?> GetOrDecodeCachedFileAsync(string localPath, int? decodePixelWidth, CancellationToken ct, double dpiScale = 1.0)
    {
        var sanitizedDpi = ReaderLayoutMetrics.SanitizeDpiScale(dpiScale);


        var completedKey = BuildCompletedDecodeCacheKey(localPath, decodePixelWidth, sanitizedDpi);
        if (completedKey is not null && TryGetCompletedDecode(completedKey, out var completed))
        {
            return completed;
        }

        var decodeKey = BuildDecodeCacheKey(localPath, decodePixelWidth, sanitizedDpi);
        Task<BitmapSource?> task;

        if (_decodeInFlight.TryGetValue(decodeKey, out var existing)
            && !existing.IsCanceled
            && !existing.IsFaulted)
        {
            task = existing;
        }
        else
        {
            var creationLock = _decodeCreationLocks.GetOrAdd(decodeKey, static _ => new object());
            lock (creationLock)
            {
                if (_decodeInFlight.TryGetValue(decodeKey, out existing)
                    && !existing.IsCanceled
                    && !existing.IsFaulted)
                {
                    task = existing;
                }
                else
                {
                    try
                    {

                        task = DecodeCachedFileOffThreadAsync(localPath, decodePixelWidth, CancellationToken.None, sanitizedDpi);
                    }
                    catch
                    {
                        _decodeCreationLocks.TryRemove(decodeKey, out _);
                        throw;
                    }

                    _decodeInFlight[decodeKey] = task;
                    _ = task.ContinueWith(
                        completedTask =>
                        {
                            _decodeInFlight.TryRemove(new KeyValuePair<string, Task<BitmapSource?>>(decodeKey, completedTask));
                            _decodeCreationLocks.TryRemove(decodeKey, out _);
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

        var result = await task.WaitAsync(ct).ConfigureAwait(false);
        if (result is not null && completedKey is not null)
        {
            AddCompletedDecode(completedKey, localPath, result);
        }

        return result;
    }

    private static string BuildDecodeCacheKey(string localPath, int? decodePixelWidth, double dpiScale)
    {
        return $"{localPath}|{BuildDecodeWidthKey(decodePixelWidth)}|{BuildDpiKey(dpiScale)}";
    }

    private static string BuildDecodeWidthKey(int? decodePixelWidth)
    {
        return decodePixelWidth is > 0
            ? decodePixelWidth.Value.ToString(CultureInfo.InvariantCulture)
            : "full";
    }

    private static string BuildDpiKey(double dpiScale)
    {
        return dpiScale.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string? BuildCompletedDecodeCacheKey(string localPath, int? decodePixelWidth, double dpiScale)
    {


        try
        {
            var info = new FileInfo(localPath);
            if (!info.Exists || info.Length <= 0)
            {
                return null;
            }

            var fileHash = ComputeHash($"{localPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            return $"{fileHash}|{BuildDecodeWidthKey(decodePixelWidth)}|{BuildDpiKey(dpiScale)}";
        }
        catch
        {
            return null;
        }
    }

    private bool TryGetCompletedDecode(string completedKey, out BitmapSource? bitmap)
    {
        bitmap = null;
        if (!_completedDecodeCache.TryGetValue(completedKey, out var entry))
        {
            return false;
        }

        Volatile.Write(ref entry.LastAccessTicksUtc, DateTime.UtcNow.Ticks);
        bitmap = entry.Bitmap;
        return true;
    }

    private void AddCompletedDecode(string completedKey, string localPath, BitmapSource bitmap)
    {

        if (!bitmap.IsFrozen)
        {
            return;
        }

        var bytes = EstimateBitmapMemoryBytes(bitmap);
        var entry = new CompletedDecodeCacheEntry(localPath, bitmap, bytes, DateTime.UtcNow.Ticks);
        if (_completedDecodeCache.TryAdd(completedKey, entry))
        {
            Interlocked.Add(ref _completedDecodeCacheBytes, bytes);
            TrimCompletedDecodeCache();
        }
        else if (_completedDecodeCache.TryGetValue(completedKey, out var existing))
        {
            Volatile.Write(ref existing.LastAccessTicksUtc, DateTime.UtcNow.Ticks);
        }
    }

    private void TrimCompletedDecodeCache()
    {
        if (_completedDecodeCache.Count <= MaxCompletedDecodeCacheItems
            && Interlocked.Read(ref _completedDecodeCacheBytes) <= MaxCompletedDecodeCacheBytes)
        {
            return;
        }

        lock (_completedDecodeCacheGate)
        {
            var ordered = _completedDecodeCache.ToArray()
                .OrderBy(static pair => Volatile.Read(ref pair.Value.LastAccessTicksUtc));
            foreach (var pair in ordered)
            {
                if (_completedDecodeCache.Count <= MaxCompletedDecodeCacheItems
                    && Interlocked.Read(ref _completedDecodeCacheBytes) <= MaxCompletedDecodeCacheBytes)
                {
                    break;
                }

                if (_completedDecodeCache.TryRemove(new KeyValuePair<string, CompletedDecodeCacheEntry>(pair.Key, pair.Value)))
                {
                    Interlocked.Add(ref _completedDecodeCacheBytes, -pair.Value.Bytes);
                }
            }
        }
    }

    private void EvictCompletedDecodesForPath(string localPath)
    {
        foreach (var pair in _completedDecodeCache.ToArray())
        {
            if (!string.Equals(pair.Value.SourcePath, localPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_completedDecodeCache.TryRemove(new KeyValuePair<string, CompletedDecodeCacheEntry>(pair.Key, pair.Value)))
            {
                Interlocked.Add(ref _completedDecodeCacheBytes, -pair.Value.Bytes);
            }
        }
    }

    private void ClearCompletedDecodeCache()
    {
        _completedDecodeCache.Clear();
        Interlocked.Exchange(ref _completedDecodeCacheBytes, 0);
    }

    internal static long EstimateBitmapMemoryBytes(BitmapSource bitmap)
    {


        var floor = (long)bitmap.PixelWidth * bitmap.PixelHeight * 4;
        long formatBased = 0;
        try
        {
            var bitsPerPixel = bitmap.Format.BitsPerPixel;
            if (bitsPerPixel > 0)
            {
                var stride = ((long)bitmap.PixelWidth * bitsPerPixel + 7) / 8;
                formatBased = stride * bitmap.PixelHeight;
            }
        }
        catch
        {
        }

        return Math.Max(1, Math.Max(floor, formatBased));
    }


    public Task PrefetchAsync(IEnumerable<string> urls, CancellationToken ct = default)
        => PrefetchAsync(urls, siteHint: null, ct);


    public async Task PrefetchAsync(
        IEnumerable<string> urls,
        string? siteHint,
        CancellationToken ct = default,
        int? maxConcurrencyOverride = null)
    {
        var candidates = CollectPrefetchCandidates(urls);
        if (candidates.Count == 0)
        {
            return;
        }

        var urlList = await Task.Run(() => SelectUncachedUrls(candidates), ct).ConfigureAwait(false);
        if (urlList.Count == 0)
        {
            return;
        }


        var pressure = GetMemoryPressureLevel(forceRefresh: true);
        if (pressure >= MemoryPressureLevel.Critical)
        {


            RecordPrefetchPressureBackoff(urlList.Count);
            return;
        }

        using var prefetchMetric = PerfTelemetry.Track("image.prefetch.batch.ms");
        var maxPrefetchConcurrency = pressure switch
        {
            MemoryPressureLevel.High => 3,
            MemoryPressureLevel.Moderate => 5,
            _ => DefaultPrefetchConcurrency,
        };


        if (pressure < MemoryPressureLevel.Moderate && IsFastCoverCdnBatch(urlList, siteHint))
        {
            maxPrefetchConcurrency = FastCdnPrefetchConcurrency;
        }

        var concurrency = Math.Clamp(maxConcurrencyOverride ?? maxPrefetchConcurrency, 1, urlList.Count);

        await Parallel.ForEachAsync(
            urlList,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = concurrency,
                CancellationToken = ct,
            },
            async (url, token) =>
            {
                var itemTimer = Stopwatch.StartNew();
                try
                {
                    await GetOrDownloadAsync(url, siteHint, token);
                }
                finally
                {
                    PerfTelemetry.Record("image.prefetch.item.ms", itemTimer.Elapsed.TotalMilliseconds);
                }
            });
    }

    private List<string> CollectPrefetchCandidates(IEnumerable<string> urls)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (var raw in urls)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var url = NormalizeCacheUrl(raw);
            if (!IsAllowedRemoteImageUrl(url) && !TryResolveTrustedLocalFilePath(url, out _))
            {
                continue;
            }

            if (seen.Add(url))
            {
                candidates.Add(url);
            }
        }

        return candidates;
    }

    private List<string> SelectUncachedUrls(List<string> candidates)
    {
        var urlList = new List<string>(candidates.Count);
        foreach (var url in candidates)
        {
            if (!TryGetCachedFilePath(url, out _))
            {
                urlList.Add(url);
            }
        }

        return urlList;
    }

    private static bool IsFastCoverCdnBatch(IReadOnlyList<string> urls, string? siteHint)
    {
        if (string.Equals(siteHint, "asurascans", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var sample = Math.Min(urls.Count, 8);
        if (sample == 0)
        {
            return false;
        }

        var asuraHits = 0;
        for (var i = 0; i < sample; i++)
        {
            var url = urls[i];
            // Any URL containing the CDN host also contains the bare domain.
            if (url.Contains("asurascans.com", StringComparison.OrdinalIgnoreCase))
            {
                asuraHits++;
            }
        }

        return asuraHits >= Math.Max(1, sample / 2);
    }


    public long GetCurrentCacheSizeBytes()
    {
        try
        {
            var dir = new DirectoryInfo(_cacheDir);
            if (!dir.Exists)
            {
                var previousEstimate = Interlocked.Exchange(ref _cachedSizeEstimate, 0);
                if (previousEstimate != 0)
                {
                    RaiseCacheSizeEstimateUpdated();
                }

                return 0;
            }
            var size = dir.EnumerateFiles()
                .Where(file => IsCacheImageDataFile(file.Name))
                .Sum(f => f.Length);
            var previous = Interlocked.Exchange(ref _cachedSizeEstimate, size);
            if (previous != size)
            {
                RaiseCacheSizeEstimateUpdated();
            }
            return size;
        }
        catch
        {
            return 0;
        }
    }

    public long GetCachedCacheSizeEstimateBytes()
    {
        var estimate = Interlocked.Read(ref _cachedSizeEstimate);
        if (estimate >= 0)
        {
            return estimate;
        }

        QueueCacheSizeEstimateRefresh();
        return 0;
    }

    private void QueueCacheSizeEstimateRefresh()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _cacheSizeScanQueued, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                GetCurrentCacheSizeBytes();
            }
            finally
            {
                Interlocked.Exchange(ref _cacheSizeScanQueued, 0);
            }
        }, CancellationToken.None);
    }

    private void RaiseCacheSizeEstimateUpdated()
    {
        try
        {
            CacheSizeEstimateUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("imagecache", $"Cache-size listener failed: {ex.GetType().Name}");
        }
    }


    public void ClearCache()
    {
        string? retiredCacheDirectory = null;
        try
        {
            lock (_cacheMutationGate)
            {
                Interlocked.Increment(ref _globalClearGeneration);


                foreach (var pair in _downloadAttempts.ToArray())
                {
                    try { pair.Value.Cancellation.Cancel(); } catch { }
                }


                retiredCacheDirectory = DetachCacheDirectoryForAsyncDeletion(_cacheDir);
                if (retiredCacheDirectory is null)
                {


                    DeleteCurrentCacheFilesUnsafe();
                }


                _accessLog.Clear();
                _downloadInFlight.Clear();
                _downloadCreationLocks.Clear();
                _downloadGenerations.Clear();
                _downloadAttempts.Clear();
                _decodeInFlight.Clear();
                _decodeCreationLocks.Clear();
                ClearCompletedDecodeCache();
                _sourceDimensionCache.Clear();
                Interlocked.Exchange(ref _cachedSizeEstimate, 0);
                Interlocked.Exchange(ref _bytesWrittenSinceEvictionCheck, 0);
            }

            RaiseCacheSizeEstimateUpdated();

            if (retiredCacheDirectory is not null)
            {
                QueueRetiredCacheDirectoryCleanup(retiredCacheDirectory);
            }

            PruneOrphanedMetadata(Array.Empty<string>());
        }
        catch { }
    }


    internal static string? DetachCacheDirectoryForAsyncDeletion(string cacheDirectory)
    {
        try
        {
            var liveDirectory = Path.GetFullPath(cacheDirectory);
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

            var retiredDirectory = Path.Combine(
                parentDirectory,
                $".{directoryName}.retired-{Guid.NewGuid():N}");
            Directory.Move(liveDirectory, retiredDirectory);
            Directory.CreateDirectory(liveDirectory);
            return retiredDirectory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppLogger.Warn("imagecache", $"Could not detach image-cache generation for background deletion: {ex.GetType().Name}.");
            return null;
        }
    }

    private void DeleteCurrentCacheFilesUnsafe()
    {
        try
        {
            var directory = new DirectoryInfo(_cacheDir);
            if (!directory.Exists)
            {
                Directory.CreateDirectory(_cacheDir);
                return;
            }

            foreach (var file in directory.EnumerateFiles())
            {
                try { file.Delete(); } catch { }
            }
        }
        catch { }
    }

    private void QueueAbandonedRetiredCacheDirectoryCleanup()
    {
        try
        {
            var cacheParent = Path.GetDirectoryName(Path.GetFullPath(_cacheDir));
            if (string.IsNullOrWhiteSpace(cacheParent) || !Directory.Exists(cacheParent))
            {
                return;
            }

            foreach (var path in Directory.EnumerateDirectories(cacheParent, RetiredCacheDirectoryPrefix + "*"))
            {
                QueueRetiredCacheDirectoryCleanup(path);
            }
        }
        catch { }
    }

    private static void QueueRetiredCacheDirectoryCleanup(string retiredDirectory)
    {
        _ = Task.Run(() => DeleteRetiredCacheDirectory(retiredDirectory), CancellationToken.None)
            .ContinueWith(static task =>
            {
                if (task.IsFaulted)
                {
                    AppLogger.Warn("imagecache", $"Background cache cleanup failed: {task.Exception?.GetBaseException().GetType().Name}");
                }
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void DeleteRetiredCacheDirectory(string retiredDirectory)
    {
        try
        {
            var fullPath = Path.GetFullPath(retiredDirectory);
            var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
            if (!directoryName.StartsWith(RetiredCacheDirectoryPrefix, StringComparison.Ordinal))
            {
                return;
            }

            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
        }
        catch
        {


        }
    }

    private void QueueEvictionIfNeeded(int bytesWritten)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (bytesWritten > 0)
        {
            Interlocked.Add(ref _bytesWrittenSinceEvictionCheck, bytesWritten);
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        var lastTicks = Interlocked.Read(ref _lastEvictionCheckTicksUtc);
        var elapsed = nowTicks > lastTicks
            ? new TimeSpan(nowTicks - lastTicks)
            : TimeSpan.Zero;
        var pendingBytes = Interlocked.Read(ref _bytesWrittenSinceEvictionCheck);
        var sizeEstimate = Interlocked.Read(ref _cachedSizeEstimate);
        var sizeExceedsLimit = sizeEstimate < 0 || sizeEstimate > MaxCacheBytes;

        var pressure = GetMemoryPressureLevel();
        if (pendingBytes < EvictionCheckWriteThresholdBytes &&
            elapsed < EvictionCheckThrottle &&
            !sizeExceedsLimit &&
            pressure < MemoryPressureLevel.Moderate)
        {
            return;
        }

        if (Interlocked.Exchange(ref _evictionWorkerQueued, 1) == 1)
        {
            return;
        }

        Interlocked.Exchange(ref _lastEvictionCheckTicksUtc, nowTicks);
        Interlocked.Exchange(ref _bytesWrittenSinceEvictionCheck, 0);

        _ = Task.Run(async () =>
        {
            try
            {
                await EvictIfNeededAsync();
            }
            finally
            {
                Interlocked.Exchange(ref _evictionWorkerQueued, 0);
            }
        }, CancellationToken.None).ContinueWith(static t =>
        {
            if (t.IsFaulted)
            {
                AppLogger.Error("imagecache", "Eviction task faulted.", t.Exception?.GetBaseException());
            }
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private async Task EvictIfNeededAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool acquired;
        try
        {
            acquired = await _evictionLock.WaitAsync(100).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!acquired)
        {


            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var dir = new DirectoryInfo(_cacheDir);
            if (!dir.Exists) return;

            var transientFiles = new List<FileInfo>();
            var imageFiles = new List<FileInfo>();
            foreach (var file in dir.EnumerateFiles())
            {
                if (IsTransientCacheFile(file.Name))
                {
                    transientFiles.Add(file);
                }
                else if (IsCacheImageDataFile(file.Name))
                {
                    imageFiles.Add(file);
                }
            }

            foreach (var staleTemp in transientFiles)
            {
                try { staleTemp.Delete(); } catch { }
            }

            var files = imageFiles
                .OrderBy(GetAccessTime)
                .ToList();
            var totalSize = files.Sum(f => f.Length);


            var pressure = GetMemoryPressureLevel(forceRefresh: true);
            var maxCacheBytes = MaxCacheBytes;
            long target = pressure switch
            {
                MemoryPressureLevel.Critical => (long)(maxCacheBytes * 0.35),
                MemoryPressureLevel.High => (long)(maxCacheBytes * 0.5),
                MemoryPressureLevel.Moderate => (long)(maxCacheBytes * 0.75),
                _ => maxCacheBytes,
            };

            // Index walk instead of RemoveAt(0): mass eviction was O(n^2) list shifts.
            var evictIndex = 0;
            while (totalSize > target && evictIndex < files.Count)
            {
                var oldest = files[evictIndex++];
                totalSize -= oldest.Length;
                try { oldest.Delete(); } catch { }

                var hash = Path.GetFileNameWithoutExtension(oldest.Name);
                _accessLog.TryRemove(hash, out _);
            }

            Interlocked.Exchange(ref _cachedSizeEstimate, totalSize);
            PruneOrphanedMetadata(files.Skip(evictIndex).Select(f => Path.GetFileNameWithoutExtension(f.Name)));
        }
        finally
        {
            try { _evictionLock.Release(); }
            catch (ObjectDisposedException) { }
        }
    }


    internal void QueueEvictionCheck() => QueueEvictionIfNeeded(0);


    public static MemoryPressureLevel GetMemoryPressureLevel(bool forceRefresh = false) => SampleMemoryPressureLevel(forceRefresh);


    private static void RecordPrefetchPressureBackoff(int skippedUrlCount)
    {
        PerfTelemetry.Record("image.prefetch.pressure_skipped", skippedUrlCount);
        AppLogger.Warn("imagecache", $"Prefetch deferred {skippedUrlCount} urls under Critical memory pressure; backing off {PrefetchPressureBackoffWindow.TotalSeconds:0}s.");
    }


    public static int ClampDecodePixelWidthForPressure(int requestedWidth)
    {
        if (requestedWidth <= 0)
        {
            return requestedWidth;
        }

        return GetMemoryPressureLevel() switch
        {
            MemoryPressureLevel.Critical => Math.Min(requestedWidth, 384),
            MemoryPressureLevel.High => Math.Min(requestedWidth, 512),
            MemoryPressureLevel.Moderate => Math.Min(requestedWidth, 768),
            _ => requestedWidth,
        };
    }


    public static int GetRecommendedCoverDecodeConcurrency() => GetMemoryPressureLevel() switch
    {
        MemoryPressureLevel.Critical => 2,
        MemoryPressureLevel.High => 3,
        MemoryPressureLevel.Moderate => 5,
        _ => 8,
    };


    internal void RespondToMemoryPressure()
    {
        Interlocked.Exchange(ref _lastEvictionCheckTicksUtc, 0);
        Interlocked.Exchange(ref _bytesWrittenSinceEvictionCheck, long.MaxValue / 2);


        ClearCompletedDecodeCache();
        QueueEvictionIfNeeded(0);
    }


    internal void PruneOrphanedMetadata(IEnumerable<string>? retainedHashes = null)
    {
        if (retainedHashes is null && IsOnUiThread())
        {
            QueueBackgroundMetadataPrune();
            return;
        }

        PruneRetainedMetadata(retainedHashes);
    }

    private void QueueBackgroundMetadataPrune()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _metadataPruneQueued, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                PruneRetainedMetadata(null);
            }
            finally
            {
                Interlocked.Exchange(ref _metadataPruneQueued, 0);
            }
        }, CancellationToken.None);
    }

    private static bool IsOnUiThread()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return dispatcher is not null && dispatcher.CheckAccess();
    }

    private void PruneRetainedMetadata(IEnumerable<string>? retainedHashes)
    {
        HashSet<string> existing;
        if (retainedHashes is not null)
        {
            existing = retainedHashes
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            try
            {
                existing = Directory.EnumerateFiles(_cacheDir)
                    .Where(file => IsCacheImageDataFile(Path.GetFileName(file)))
                    .Select(file => Path.GetFileNameWithoutExtension(file))
                    .Where(hash => !string.IsNullOrWhiteSpace(hash) && !hash.StartsWith('_'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return;
            }
        }

        foreach (var key in _accessLog.Keys)
        {
            if (!existing.Contains(key))
            {
                _accessLog.TryRemove(key, out _);
            }
        }


        foreach (var key in _downloadGenerations.Keys)
        {
            if (!existing.Contains(key)
                && !_downloadInFlight.ContainsKey(key)
                && !_downloadAttempts.ContainsKey(key))
            {
                _downloadGenerations.TryRemove(key, out _);
            }
        }
    }

    private bool IsCurrentDownloadGeneration(string hash, long generation)
        => _downloadGenerations.TryGetValue(hash, out var live) && live == generation;

    private DateTime GetAccessTime(FileInfo file)
    {
        var hash = Path.GetFileNameWithoutExtension(file.Name);
        return _accessLog.TryGetValue(hash, out var time) ? time : file.LastWriteTimeUtc;
    }

    private static MemoryPressureLevel SampleMemoryPressureLevel(bool forceRefresh)
    {
        if (!forceRefresh)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var lastTicks = Volatile.Read(ref _lastPressureSampleTicksUtc);
            if (lastTicks > 0 && nowTicks > lastTicks)
            {
                var elapsed = new TimeSpan(nowTicks - lastTicks);
                if (elapsed < PressureSampleThrottle)
                {
                    return (MemoryPressureLevel)Volatile.Read(ref _cachedPressureLevel);
                }
            }
        }

        var level = ComputeMemoryPressureLevel();
        Volatile.Write(ref _cachedPressureLevel, (int)level);
        Volatile.Write(ref _lastPressureSampleTicksUtc, DateTime.UtcNow.Ticks);
        return level;
    }

    private static MemoryPressureLevel ComputeMemoryPressureLevel()
    {
        try
        {
            var workingSet = Environment.WorkingSet;
            var gcInfo = GC.GetGCMemoryInfo();
            var totalAvailable = Math.Max(512L * 1024 * 1024, gcInfo.TotalAvailableMemoryBytes);
            var workingSetFraction = workingSet / (double)totalAvailable;


            if (workingSet >= 1_600_000_000L || workingSetFraction >= 0.55)
            {
                return MemoryPressureLevel.Critical;
            }

            if (workingSet >= 1_200_000_000L || workingSetFraction >= 0.40)
            {
                return MemoryPressureLevel.High;
            }

            if (workingSet >= 600_000_000L
                || workingSetFraction >= 0.28
                || gcInfo.MemoryLoadBytes >= (long)(gcInfo.HighMemoryLoadThresholdBytes * 0.85))
            {
                return MemoryPressureLevel.Moderate;
            }


            var gen2 = GC.CollectionCount(2);
            var previous = Volatile.Read(ref _lastGen2CollectionCount);
            Volatile.Write(ref _lastGen2CollectionCount, gen2);
            var workingSetElevated = workingSet >= 500_000_000L || GC.GetTotalMemory(false) > 250L * 1024 * 1024;
            if (!workingSetElevated)
            {
                Interlocked.Exchange(ref _sustainedGen2PressureSamples, 0);
                return MemoryPressureLevel.None;
            }


            if (gen2 > previous
                && Interlocked.Increment(ref _sustainedGen2PressureSamples) >= SustainedGen2PressureSampleThreshold)
            {
                return MemoryPressureLevel.Moderate;
            }

            return MemoryPressureLevel.None;
        }
        catch
        {
            return MemoryPressureLevel.None;
        }
    }

    private static int GetGlobalDecodeConcurrencyLimit() => GetMemoryPressureLevel() switch
    {
        MemoryPressureLevel.Critical => 1,
        MemoryPressureLevel.High => 2,
        MemoryPressureLevel.Moderate => 4,
        _ => 8,
    };

    private static async Task<GlobalDecodeLease> AcquireGlobalDecodeLeaseAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _waitingGlobalDecodes);
        try
        {
            var spin = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var limit = GetGlobalDecodeConcurrencyLimit();
                if (Interlocked.Increment(ref _activeGlobalDecodes) <= limit)
                {
                    return new GlobalDecodeLease();
                }

                Interlocked.Decrement(ref _activeGlobalDecodes);
                spin++;
                if (spin < 16)
                {
                    await Task.Yield();
                    continue;
                }

                await Task.Delay(Math.Min(80, 8 + spin), ct);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waitingGlobalDecodes);
        }
    }

    internal static async Task WaitForReaderDecodeIdleAsync(CancellationToken ct)
    {
        while (Volatile.Read(ref _activeGlobalDecodes) > 0
               || Volatile.Read(ref _waitingGlobalDecodes) > 0)
        {
            await Task.Delay(16, ct).ConfigureAwait(false);
        }
    }

    private readonly struct GlobalDecodeLease : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref _activeGlobalDecodes);
    }

    public static string NormalizeImageUrl(string url) => NormalizeCacheUrl(url);

    private static string NormalizeCacheUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var builder = new UriBuilder(uri)
        {
            Host = uri.Host.ToLowerInvariant(),
        };
        return builder.Uri.AbsoluteUri;
    }

    private static string ComputeHash(string url) => HashUtf8(NormalizeCacheUrl(url));

    private static string HashUtf8(string value)
    {
        Span<byte> hash = stackalloc byte[32];
        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount <= 1024)
        {
            Span<byte> utf8 = stackalloc byte[1024];
            var written = Encoding.UTF8.GetBytes(value, utf8[..byteCount]);
            SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            var rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                var written = Encoding.UTF8.GetBytes(value, rented);
                SHA256.HashData(rented.AsSpan(0, written), hash);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return Convert.ToHexStringLower(hash[..16]);
    }

    private static string GetExtension(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return ".img";
        }

        try
        {
            var path = uri.AbsolutePath;
            var ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && AllowedImageExtensions.Contains(ext))
            {
                return ext;
            }
        }
        catch { }

        return ".img";
    }

    private static bool IsAllowedRemoteImageUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (IsBlockedRemoteHost(host))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return !IsPrivateOrReservedIp(ip);
        }

        return true;
    }

    private static async Task<bool> IsAllowedRemoteImageUrlForDownloadAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowedRemoteImageUrl(url))
        {
            return false;
        }

        if (IPAddress.TryParse(uri.Host, out _))
        {
            return true;
        }

        return await IsHostResolvableToPublicAddressesAsync(uri.Host, ct).ConfigureAwait(false);
    }

    private static async Task<bool> IsHostResolvableToPublicAddressesAsync(string host, CancellationToken ct)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                return false;
            }

            return addresses.All(static ip => !IsPrivateOrReservedIp(ip));
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsBlockedRemoteHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized is "localhost" or "0.0.0.0" or "metadata" or "metadata.google" or "metadata.google.internal")
        {
            return true;
        }

        if (normalized.EndsWith(".local", StringComparison.Ordinal)
            || normalized.EndsWith(".internal", StringComparison.Ordinal))
        {
            return true;
        }

        if (normalized.StartsWith("169.254.", StringComparison.Ordinal)
            || normalized.StartsWith("10.", StringComparison.Ordinal)
            || normalized.StartsWith("192.168.", StringComparison.Ordinal)
            || normalized.StartsWith("127.", StringComparison.Ordinal)
            || normalized.StartsWith("224.", StringComparison.Ordinal)
            || normalized.StartsWith("239.", StringComparison.Ordinal))
        {
            return true;
        }

        if (normalized.StartsWith("172.", StringComparison.Ordinal))
        {
            var parts = normalized.Split('.');
            if (parts.Length >= 2
                && int.TryParse(parts[1], out var secondOctet)
                && secondOctet is >= 16 and <= 31)
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask<Stream> ConnectToValidatedPublicEndpointAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsPrivateOrReservedIp(literalIp))
            {
                throw new HttpRequestException("Blocked private or reserved image host.");
            }

            return await OpenTcpStreamAsync(literalIp, port, cancellationToken).ConfigureAwait(false);
        }

        if (IsBlockedRemoteHost(host))
        {
            throw new HttpRequestException("Blocked image host.");
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            throw new HttpRequestException("Image host DNS resolution failed.");
        }

        if (addresses.Length == 0 || addresses.Any(IsPrivateOrReservedIp))
        {
            throw new HttpRequestException("Image host resolved to a blocked address.");
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            try
            {
                return await OpenTcpStreamAsync(address, port, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                lastError = ex;
            }
        }

        throw lastError is not null
            ? new HttpRequestException("Unable to connect to image host.", lastError)
            : new HttpRequestException("Unable to connect to image host.");
    }

    private static async Task<Stream> OpenTcpStreamAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }


    internal static bool IsPrivateOrReservedIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var ipv6Bytes = ip.GetAddressBytes();
            if (ipv6Bytes.Length != 16)
            {
                return true;
            }


            if (ipv6Bytes.All(static value => value == 0)
                || ip.IsIPv6LinkLocal
                || ip.IsIPv6SiteLocal
                || ip.IsIPv6UniqueLocal
                || ipv6Bytes[0] == 0xFF
                || (ipv6Bytes[0] == 0x20 && ipv6Bytes[1] == 0x01 && ipv6Bytes[2] == 0x0D && ipv6Bytes[3] == 0xB8))
            {
                return true;
            }


            var isIpv4Compatible = ipv6Bytes.Take(12).All(static value => value == 0);
            if (isIpv4Compatible)
            {
                return IsPrivateOrReservedIp(new IPAddress(ipv6Bytes[12..]));
            }

            if (ipv6Bytes[0] == 0x20 && ipv6Bytes[1] == 0x02)
            {
                return IsPrivateOrReservedIp(new IPAddress(ipv6Bytes.AsSpan(2, 4)));
            }

            return false;
        }

        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return true;
        }

        return bytes[0] == 0
            || bytes[0] == 10
            || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
            || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0)
            || (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2)
            || (bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99)
            || (bytes[0] == 192 && bytes[1] == 168)
            || (bytes[0] == 169 && bytes[1] == 254)
            || bytes[0] == 127
            || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
            || (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
            || (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
            || bytes[0] >= 224;
    }

    private bool TryResolveTrustedLocalFilePath(string url, out string? localPath)
    {
        localPath = null;
        if (!url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var uri = new Uri(url);
            if (!uri.IsFile)
            {
                return false;
            }

            var candidate = Path.GetFullPath(uri.LocalPath);
            if (!File.Exists(candidate)
                || !IsTrustedLocalFile(candidate)
                || !IsPathUnderTrustedRoots(candidate))
            {
                return false;
            }

            localPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool IsPathUnderTrustedRoots(string fullPath)
    {
        var trustedRoots = GetTrustedLocalRoots();
        foreach (var root in trustedRoots)
        {
            if (IsPathUnderRoot(fullPath, root))
            {
                return true;
            }
        }

        return false;
    }

    private IEnumerable<string> GetTrustedLocalRoots()
    {
        var roots = new List<string> { Path.GetFullPath(_cacheDir) };
        if (App.IsTestMode)
        {


            roots.Add(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Nf10.E2ETests")));
        }
        try
        {
            var repoRoot = ProjectPaths.ResolveRepoRoot();
            roots.Add(Path.GetFullPath(ProjectPaths.OfflineDataDirectory(repoRoot)));
        }
        catch
        {

        }

        return roots;
    }

    private static bool IsTrustedLocalFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        try
        {
            var attributes = File.GetAttributes(filePath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private void SweepHungDownloads()
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var lastTicks = Volatile.Read(ref _lastHungDownloadSweepTicksUtc);
        if (lastTicks > 0
            && nowTicks > lastTicks
            && nowTicks - lastTicks < HungDownloadSweepCoalesceTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastHungDownloadSweepTicksUtc, nowTicks, lastTicks) != lastTicks)
        {
            return;
        }

        var cutoff = DateTime.UtcNow - HungDownloadTimeout;
        foreach (var pair in _downloadAttempts)
        {
            var attempt = pair.Value;
            if (attempt.StartedAtUtc >= cutoff)
            {
                continue;
            }

            if (!_downloadAttempts.TryGetValue(pair.Key, out var liveAttempt)
                || !ReferenceEquals(liveAttempt, attempt))
            {
                continue;
            }

            if (!_downloadInFlight.TryGetValue(pair.Key, out var task) || task.IsCompleted)
            {
                _downloadAttempts.TryRemove(new KeyValuePair<string, DownloadAttempt>(pair.Key, attempt));
                continue;
            }

            lock (_cacheMutationGate)
            {
                if (!_downloadAttempts.TryGetValue(pair.Key, out liveAttempt)
                    || !ReferenceEquals(liveAttempt, attempt))
                {
                    continue;
                }

                _downloadGenerations.AddOrUpdate(pair.Key, 1, static (_, generation) => generation + 1);
                _downloadInFlight.TryRemove(pair.Key, out _);
                _downloadCreationLocks.TryRemove(pair.Key, out _);
                _downloadAttempts.TryRemove(new KeyValuePair<string, DownloadAttempt>(pair.Key, attempt));
            }

            try { attempt.Cancellation.Cancel(); } catch { }
        }
    }

    private static bool ExceedsMaxDecodedPixels(int width, int height) =>
        width <= 0 || height <= 0 || (long)width * height > MaxDecodedPixels;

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

    private static async Task<byte[]?> ReadBoundedContentAsync(HttpContent content, CancellationToken ct)
    {
        var declaredLength = content.Headers.ContentLength;
        if (declaredLength is > MaxImageDownloadBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(declaredLength is > 0 ? (int)Math.Min(declaredLength.Value, (long)MaxImageDownloadBytes) : 81920);
        var rented = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            var buffer = rented.AsMemory(0, 81920);
            int read;
            while ((read = await BoundedHttpContentReader.ReadWithStallTimeoutAsync(stream, buffer, ImageReadStallTimeout, ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxImageDownloadBytes)
                {
                    return null;
                }

                ms.Write(rented, 0, read);
            }

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string? ResolveBridgeImageSite(string url, string? siteHint)
    {
        if (SiteNameHelper.TryNormalizeSite(siteHint, out var normalizedSite)
            && !string.Equals(normalizedSite, "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalizedSite, "community_pulse", StringComparison.OrdinalIgnoreCase))
        {
            return normalizedSite;
        }

        return TryGetBridgeImageSite(url, out var ruleSite) ? ruleSite : null;
    }

    private static bool TryGetSiteHintHeaders(string? siteHint, out string referer, out string origin)
    {
        referer = string.Empty;
        origin = string.Empty;

        if (string.IsNullOrWhiteSpace(siteHint))
        {
            return false;
        }

        var baseUrl = SiteNameHelper.GetBaseUrl(siteHint);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        referer = baseUrl.TrimEnd('/') + "/";
        origin = baseUrl.TrimEnd('/');
        return true;
    }

    private static bool TryGetHotlinkHeaders(string url, out string referer, out string origin)
    {
        referer = string.Empty;
        origin = string.Empty;

        if (TryMatchBridgeImageSiteRule(url, out var rule) &&
            !string.IsNullOrWhiteSpace(rule.Referer) &&
            !string.IsNullOrWhiteSpace(rule.Origin))
        {
            referer = rule.Referer!;
            origin = rule.Origin!;
            return true;
        }

        return false;
    }

    private static bool TryGetBridgeImageSite(string url, out string site)
    {
        site = string.Empty;

        if (!TryMatchBridgeImageSiteRule(url, out var rule))
        {
            return false;
        }

        site = rule.SiteTag;
        return true;
    }

    private static bool TryMatchBridgeImageSiteRule(string url, out BridgeImageSiteRule rule)
    {
        rule = default;

        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            {
                return false;
            }

            var host = uri.Host;
            foreach (var candidate in BridgeImageSiteRules)
            {
                if (HostMatchesToken(host, candidate.HostToken))
                {
                    rule = candidate;
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<byte[]?> TryDownloadBytesOnceAsync(string url, string? siteHint, CancellationToken ct)
    {
        if (!await IsAllowedRemoteImageUrlForDownloadAsync(url, ct).ConfigureAwait(false))
        {
            return null;
        }

        byte[]? bytes = null;
        var currentUrl = url;

        try
        {
            for (var hop = 0; hop <= MaxImageRedirectHops; hop++)
            {
                if (!await IsAllowedRemoteImageUrlForDownloadAsync(currentUrl, ct).ConfigureAwait(false))
                {
                    return null;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                request.Headers.Accept.ParseAdd("image/webp,image/apng,image/png,image/jpeg,image/*,*/*;q=0.8");

                if (TryGetSiteHintHeaders(siteHint, out var hintReferer, out var hintOrigin))
                {
                    request.Headers.Referrer = new Uri(hintReferer);
                    request.Headers.TryAddWithoutValidation("Origin", hintOrigin);
                }
                else if (TryGetHotlinkHeaders(currentUrl, out var referer, out var origin))
                {
                    request.Headers.Referrer = new Uri(referer);
                    request.Headers.TryAddWithoutValidation("Origin", origin);
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var statusCode = (int)response.StatusCode;
                if (statusCode is >= 300 and <= 399)
                {
                    var location = response.Headers.Location?.ToString();
                    if (string.IsNullOrWhiteSpace(location))
                    {
                        break;
                    }

                    if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var baseUri))
                    {
                        break;
                    }

                    if (Uri.TryCreate(baseUri, location, out var nextUri))
                    {
                        currentUrl = nextUri.ToString();
                    }
                    else if (Uri.TryCreate(location, UriKind.Absolute, out var absoluteUri))
                    {
                        currentUrl = absoluteUri.ToString();
                    }
                    else
                    {
                        break;
                    }
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    var contentType = response.Content.Headers.ContentType?.MediaType?.Trim() ?? string.Empty;
                    bytes = await ReadBoundedContentAsync(response.Content, ct).ConfigureAwait(false);

                    if (bytes is null ||
                        bytes.Length == 0 ||
                        (!string.IsNullOrWhiteSpace(contentType) && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) ||
                        LooksLikeHtmlPayload(bytes))
                    {
                        bytes = null;
                    }
                }

                break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("imagecache", $"Direct image download failed: {ex.GetType().Name}");
        }

        var bridgeSite = ResolveBridgeImageSite(url, siteHint);
        if ((bytes is null || bytes.Length == 0) && !string.IsNullOrWhiteSpace(bridgeSite))
        {
            if (!await IsAllowedRemoteImageUrlForDownloadAsync(url, ct).ConfigureAwait(false))
            {
                return null;
            }

            try
            {
                bytes = await TryDownloadViaBridgeAsync(url, bridgeSite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {

                bytes = null;
            }
        }

        return bytes;
    }

    private static Task<byte[]?> TryDownloadViaBridgeAsync(string url, string site, CancellationToken ct)
    {
        return PythonScraperService.DownloadImageViaBridgeAsync(url, site, ct);
    }

    private static Task<BitmapSource?> DecodeCachedFileOffThreadAsync(string localPath, int? decodePixelWidth, CancellationToken ct, double dpiScale = 1.0)
    {
        return Task.Run(async () => await TryDecodeCachedFileAsync(localPath, decodePixelWidth, ct, dpiScale).ConfigureAwait(false), ct);
    }

    private static async Task<BitmapSource?> TryDecodeCachedFileAsync(string localPath, int? decodePixelWidth, CancellationToken ct, double dpiScale = 1.0)
    {
        try
        {
            var info = new FileInfo(localPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxLocalImageDecodeBytes)
            {
                return null;
            }

            if (!BoundedFileReader.TryReadUtf8Bytes(localPath, checked((int)MaxLocalImageDecodeBytes), out var bytes)
                || bytes.Length == 0)
            {
                return null;
            }

            using var lease = await AcquireGlobalDecodeLeaseAsync(ct);
            return TryDecodeBitmap(bytes, decodePixelWidth, dpiScale);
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

    private bool TryGetValidCachedFilePath(string filePath, string hash, out string? cachedPath)
    {
        cachedPath = null;
        long length;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                return false;
            }

            length = info.Length;
        }
        catch
        {
            return false;
        }

        if (!IsCachedImageFileSizeWithinLimit(length) || !LooksLikeCachedImageFile(filePath))
        {
            TryDeleteFileQuietly(filePath);
            if (!File.Exists(filePath))
            {
                AdjustCachedSizeEstimateAfterRemoval(length);
            }

            return false;
        }

        _accessLog[hash] = DateTime.UtcNow;
        cachedPath = filePath;
        return true;
    }

    internal static bool IsTransientCacheFile(string fileName)
    {


        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".tmp.", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsCacheImageDataFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName.StartsWith('_')
            || IsTransientCacheFile(fileName))
        {
            return false;
        }

        return AllowedImageExtensions.Contains(Path.GetExtension(fileName));
    }

    internal static bool IsCachedImageFileSizeWithinLimit(long length) =>
        length is > 0 and <= MaxImageDownloadBytes;

    private void AdjustCachedSizeEstimateAfterRemoval(long removedBytes)
    {
        if (removedBytes <= 0)
        {
            return;
        }

        var estimate = Interlocked.Read(ref _cachedSizeEstimate);
        if (estimate >= 0)
        {
            Interlocked.Exchange(ref _cachedSizeEstimate, Math.Max(0, estimate - removedBytes));
        }
    }

    private static bool LooksLikeCachedImageFile(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            var toRead = (int)Math.Min(stream.Length, 512);
            if (toRead == 0)
            {
                return false;
            }

            var header = ArrayPool<byte>.Shared.Rent(toRead);
            try
            {
                var read = stream.Read(header, 0, toRead);
                if (read <= 0)
                {
                    return false;
                }

                var inspected = header.AsSpan(0, read);
                if (LooksLikeHtmlPayload(inspected))
                {
                    return false;
                }

                if (LooksLikeImageMagicBytes(inspected))
                {
                    return true;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(header);
            }

            try
            {
                stream.Position = 0;
                using var codec = SKCodec.Create(stream);
                return codec is not null;
            }
            catch
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFileQuietly(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {

        }
    }


    private const int MaxReaderDecodePixelHeight = 16384;

    private static BitmapSource? TryDecodeBitmap(byte[] bytes, int? decodePixelWidth = null, double dpiScale = 1.0)
    {
        var probed = TryProbeImageDimensions(bytes, out var srcW, out var srcH);
        if (probed && ExceedsMaxDecodedPixels(srcW, srcH))
        {
            return null;
        }

        if (!probed)
        {

            var safeWidth = Math.Min(decodePixelWidth ?? 2048, 2048);
            if (ExceedsMaxDecodedPixels(safeWidth, MaxReaderDecodePixelHeight))
            {
                return null;
            }

            decodePixelWidth = safeWidth;
        }


        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            if (decodePixelWidth.HasValue)
            {


                var decodeWidth = probed
                    ? ResolveDecodePixelWidthForSource(srcW, srcH, decodePixelWidth.Value)
                    : decodePixelWidth.Value;
                if (probed)
                {
                    var scaledHeight = (int)Math.Round(decodeWidth * (srcH / (double)srcW));
                    if (ExceedsMaxDecodedPixels(decodeWidth, scaledHeight))
                    {
                        return null;
                    }
                }
                else if (ExceedsMaxDecodedPixels(decodeWidth, MaxReaderDecodePixelHeight))
                {
                    return null;
                }

                bitmap.DecodePixelWidth = decodeWidth;
            }
            else if (!probed)
            {
                return null;
            }
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {

        }

        return TryDecodeBitmapWithSkia(bytes, decodePixelWidth, dpiScale);
    }


    internal static int ResolveDecodePixelWidthForSource(int sourceWidth, int sourceHeight, int requestedWidth)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || requestedWidth <= 0)
        {
            return requestedWidth;
        }

        var aspectSafeWidth = ComputeAspectPreservingDecodeWidth(sourceWidth, sourceHeight, requestedWidth);
        return Math.Min(sourceWidth, aspectSafeWidth);
    }

    private static bool TryProbeImageDimensions(byte[] bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            using var stream = new SKMemoryStream(bytes);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return false;
            }

            width = codec.Info.Width;
            height = codec.Info.Height;
            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }


    public static bool TryGetSourceDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        long length;
        long lastWriteTicks;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxLocalImageDecodeBytes)
            {
                return false;
            }

            length = info.Length;
            lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            return false;
        }

        if (_sourceDimensionCache.TryGetValue(filePath, out var cached)
            && cached.Length == length
            && cached.LastWriteTicksUtc == lastWriteTicks
            && cached.Width > 0 && cached.Height > 0)
        {
            width = cached.Width;
            height = cached.Height;
            return true;
        }

        if (!TryProbeFileDimensions(filePath, out width, out height))
        {
            width = 0;
            height = 0;
            return false;
        }

        var probe = new SourceDimensionProbe(width, height, length, lastWriteTicks, Interlocked.Increment(ref _sourceDimensionCacheSequence));
        _sourceDimensionCache[filePath] = probe;
        TrimSourceDimensionCache();
        return true;
    }

    private static bool TryProbeFileDimensions(string filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {


            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return false;
            }

            width = codec.Info.Width;
            height = codec.Info.Height;
            return width > 0 && height > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TrimSourceDimensionCache()
    {
        if (_sourceDimensionCache.Count <= MaxSourceDimensionCacheEntries)
        {
            return;
        }

        lock (_sourceDimensionCacheGate)
        {
            if (_sourceDimensionCache.Count <= MaxSourceDimensionCacheEntries)
            {
                return;
            }


            var victims = _sourceDimensionCache.ToArray()
                .OrderBy(static pair => pair.Value.Sequence)
                .Take(_sourceDimensionCache.Count - SourceDimensionCacheTrimTarget)
                .ToList();
            foreach (var pair in victims)
            {
                _sourceDimensionCache.TryRemove(new KeyValuePair<string, SourceDimensionProbe>(pair.Key, pair.Value));
            }
        }
    }

    private static int ComputeAspectPreservingDecodeWidth(int srcW, int srcH, int requestedWidth)
    {
        if (srcW <= 0 || srcH <= 0 || requestedWidth <= 0)
        {
            return requestedWidth;
        }

        var scaledHeight = (int)Math.Round(requestedWidth * (srcH / (double)srcW));
        if (scaledHeight <= MaxReaderDecodePixelHeight)
        {
            return requestedWidth;
        }

        return Math.Max(1, (int)Math.Round(MaxReaderDecodePixelHeight * (srcW / (double)srcH)));
    }

    private static BitmapSource? TryDecodeBitmapWithSkia(byte[] bytes, int? decodePixelWidth = null, double dpiScale = 1.0)
    {
        try
        {
            using var stream = new SKMemoryStream(bytes);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return null;
            }

            if (ExceedsMaxDecodedPixels(codec.Info.Width, codec.Info.Height))
            {
                return null;
            }

            var targetWidth = decodePixelWidth.HasValue
                ? ResolveDecodePixelWidthForSource(codec.Info.Width, codec.Info.Height, decodePixelWidth.Value)
                : codec.Info.Width;

            var scale = codec.Info.Width > 0
                ? targetWidth / (float)codec.Info.Width
                : 1f;

            var scaledSize = codec.GetScaledDimensions(scale);
            if (scaledSize.Width <= 0 || scaledSize.Height <= 0)
            {
                return null;
            }

            if (ExceedsMaxDecodedPixels(scaledSize.Width, scaledSize.Height))
            {
                return null;
            }

            var info = new SKImageInfo(scaledSize.Width, scaledSize.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var skBitmap = new SKBitmap(info);
            var result = codec.GetPixels(info, skBitmap.GetPixels());
            if (result != SKCodecResult.Success)
            {
                return null;
            }

            var byteLength = info.RowBytes * info.Height;
            var managedBytes = new byte[byteLength];
            Marshal.Copy(skBitmap.GetPixels(), managedBytes, 0, managedBytes.Length);


            var dpi = 96 * ReaderLayoutMetrics.SanitizeDpiScale(dpiScale);
            var source = BitmapSource.Create(
                info.Width,
                info.Height,
                dpi,
                dpi,
                PixelFormats.Bgra32,
                null,
                managedBytes,
                info.RowBytes);
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    internal static bool LooksLikeImageMagicBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12)
        {
            return false;
        }


        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return true;
        }


        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return true;
        }


        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
        {
            return true;
        }


        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            return true;
        }


        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return true;
        }


        return false;
    }

    private static bool LooksLikeImagePayload(byte[] bytes)
    {
        if (LooksLikeImageMagicBytes(bytes))
        {
            return true;
        }


        try
        {
            using var stream = new SKMemoryStream(bytes);
            using var codec = SKCodec.Create(stream);
            return codec is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeHtmlPayload(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return false;
        }

        var inspectLength = Math.Min(512, bytes.Length);
        var head = Encoding.UTF8.GetString(bytes[..inspectLength])
            .TrimStart('\uFEFF', ' ', '\t', '\r', '\n')
            .ToLowerInvariant();

        if (head.Length == 0)
        {
            return false;
        }

        return head.StartsWith("<!doctype html", StringComparison.Ordinal) ||
               head.StartsWith("<html", StringComparison.Ordinal) ||
               head.Contains("<head", StringComparison.Ordinal) ||
               head.Contains("just a moment", StringComparison.Ordinal) ||
               head.Contains("cf-browser-verification", StringComparison.Ordinal);
    }

    private void LoadSettings()
    {
        _maxCacheBytes = DefaultMaxCacheBytes;
        try
        {
            if (File.Exists(_settingsPath)
                && BoundedFileReader.TryReadUtf8Text(_settingsPath, MaxCacheSettingsFileBytes, out var json))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, long>>(json);
                if (data != null && data.TryGetValue("MaxCacheBytes", out var val))
                {
                    _maxCacheBytes = Math.Max(50L * 1024 * 1024, val);
                }
            }
        }
        catch { }
    }

    private void ScheduleSettingsPersist()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_settingsPersistGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _settingsPersistPending = true;
            _settingsPersistTimer ??= new Timer(static state =>
            {
                ((ImageCacheService)state!).FlushScheduledSettingsPersist();
            }, this, Timeout.Infinite, Timeout.Infinite);
            _settingsPersistTimer.Change(SettingsPersistDebounceMs, Timeout.Infinite);
        }
    }

    private void FlushScheduledSettingsPersist()
    {
        lock (_settingsPersistGate)
        {
            if (!_settingsPersistPending)
            {
                return;
            }

            _settingsPersistPending = false;
            SaveSettings(Interlocked.Read(ref _maxCacheBytes));
        }

        QueueEvictionIfNeeded(0);
    }

    private void FlushScheduledSettingsPersistOnDispose()
    {
        bool shouldPersist;
        lock (_settingsPersistGate)
        {
            shouldPersist = _settingsPersistPending;
            _settingsPersistPending = false;
            try { _settingsPersistTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            try { _settingsPersistTimer?.Dispose(); } catch { }
            _settingsPersistTimer = null;
        }

        if (shouldPersist)
        {
            SaveSettings(Interlocked.Read(ref _maxCacheBytes));
        }
    }

    private void SaveSettings(long maxCacheBytes)
    {
        try
        {
            var data = new Dictionary<string, long> { ["MaxCacheBytes"] = maxCacheBytes };
            AtomicFileWriter.WriteJsonAtomic(_settingsPath, data, SettingsJsonOptions, createBackup: false);
        }
        catch { }
    }

    private void LoadAccessLog()
    {
        try
        {
            var logPath = Path.Combine(_cacheDir, "_access.json");
            if (File.Exists(logPath)
                && BoundedFileReader.TryReadUtf8Text(logPath, MaxAccessLogFileBytes, out var json))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (data != null)
                {
                    foreach (var kv in data
                        .Select(kv => (kv.Key, Parsed: DateTime.TryParse(kv.Value, out var parsed) ? parsed : (DateTime?)null))
                        .Where(item => item.Parsed.HasValue)
                        .OrderByDescending(item => item.Parsed!.Value)
                        .Take(MaxPersistedAccessLogEntries))
                    {
                        _accessLog[kv.Key] = kv.Parsed!.Value;
                    }
                }
            }


            var existingKeys = new HashSet<string>(
                Directory.EnumerateFiles(_cacheDir)
                    .Where(file => IsCacheImageDataFile(Path.GetFileName(file)))
                    .Select(file => Path.GetFileNameWithoutExtension(file))
                    .Select(name => name ?? string.Empty)
                    .Where(name => name.Length > 0 && !name.StartsWith('_')),
                StringComparer.OrdinalIgnoreCase);

            foreach (var key in _accessLog.Keys)
            {
                if (!existingKeys.Contains(key))
                {
                    _accessLog.TryRemove(key, out _);
                }
            }
        }
        catch { }
    }

    public void SaveAccessLog()
    {
        try
        {
            var logPath = Path.Combine(_cacheDir, "_access.json");
            var recentEntries = _accessLog
                .OrderByDescending(kv => kv.Value)
                .Take(MaxPersistedAccessLogEntries)
                .ToArray();
            var data = recentEntries.ToDictionary(kv => kv.Key, kv => kv.Value.ToString("O"));
            AtomicFileWriter.WriteJsonAtomic(logPath, data, null, createBackup: false);
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FlushScheduledSettingsPersistOnDispose();

        try
        {
            _shutdownCts.Cancel();
        }
        catch
        {

        }


        Interlocked.Increment(ref _globalClearGeneration);

        foreach (var pair in _downloadAttempts.ToArray())
        {
            try { pair.Value.Cancellation.Cancel(); } catch { }
        }

        foreach (var hash in _downloadInFlight.Keys)
        {
            _downloadGenerations.AddOrUpdate(hash, 1, static (_, generation) => generation + 1);
        }

        ClearCompletedDecodeCache();

        try
        {
            SaveAccessLog();
        }
        catch
        {

        }

        try { _httpClient.Dispose(); } catch { }


        try
        {
            if (_evictionLock.Wait(TimeSpan.FromSeconds(2)))
            {
                try { }
                finally
                {
                    try { _evictionLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }
        catch (ObjectDisposedException)
        {

        }
        catch (Exception)
        {

        }

        try { _evictionLock.Dispose(); } catch { }
        try { _shutdownCts.Dispose(); } catch { }
    }

    private static bool HostMatchesToken(string host, string hostToken)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(hostToken))
        {
            return false;
        }

        return host.Equals(hostToken, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith("." + hostToken, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct BridgeImageSiteRule(string HostToken, string SiteTag, string? Referer, string? Origin);
}
