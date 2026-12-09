using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using Nf10.Core.Models;
using Nf10.Core.Services;

namespace Nf10.Desktop.Services;


public sealed class OfflineAnimeService
{
    public sealed class OfflineAnimeEpisode
    {
        public string Site { get; set; } = "";
        public string SeriesId { get; set; } = "";
        public string SeriesTitle { get; set; } = "";
        public string EpisodeId { get; set; } = "";
        public string EpisodeName { get; set; } = "";
        public string? CoverUrl { get; set; }
        public string? LocalCoverPath { get; set; }
        public string? StreamPageUrl { get; set; }
        public string? EmbedUrl { get; set; }
        public string? LocalVideoPath { get; set; }
        public long LocalVideoBytes { get; set; }
        public bool HasSubtitles { get; set; } = true;
        public DateTime DownloadedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class OfflineAnimeSeriesSummary
    {
        public string Site { get; init; } = "";
        public string SeriesId { get; init; } = "";
        public string Title { get; init; } = "";
        public string? CoverUrl { get; init; }
        public string? LocalCoverPath { get; init; }
        public int EpisodeCount { get; init; }
        public DateTime LastDownloadedUtc { get; init; }
    }

    private sealed class Store
    {
        public int Version { get; set; } = 1;
        public List<OfflineAnimeEpisode> Episodes { get; set; } = [];
    }

    private static readonly Lazy<OfflineAnimeService> _instance = new(() => new OfflineAnimeService());
    public static OfflineAnimeService Instance => _instance.Value;


    private const long MinVideoBytes = 256 * 1024;
    private const int MaxEmbedHtmlBytes = 1 * 1024 * 1024;


    internal const long MaxEpisodeDownloadBytes = 8L * 1024 * 1024 * 1024;
    private static readonly TimeSpan VideoReadStallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EmbedReadStallTimeout = TimeSpan.FromSeconds(15);
    private const long MaxIndexFileBytes = 16L * 1024 * 1024;
    private const long MinCoverBytes = 128;
    private static readonly HashSet<string> AllowedCoverImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".apng", ".img",
    };
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly Regex SourceTagRegex = new(
        @"<source[^>]+src=[""'](https?://[^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VideoTokenRegex = new(
        @"VIDEO_TOKEN\s*=\s*[""']([a-f0-9]{16,})[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnimeStreamUrlRegex = new(
        @"https?://(?:my\.)?1anime\.site/stream/([a-f0-9]{16,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MediaFileUrlRegex = new(
        @"https?://[^\s""'<>\\]+?\.(?:mp4|webm|m3u8)[^\s""'<>\\]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _gate = new();
    private sealed class EpisodeDownloadGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal readonly object Sync = new();
        internal int RefCount;
        internal bool Retired;
    }


    private readonly ConcurrentDictionary<string, EpisodeDownloadGate> _episodeDownloadGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long LastCheckedTick, bool Valid)> _episodeValidationCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _deleteAllLock = new(1, 1);
    private readonly SemaphoreSlim _deleteSeriesLock = new(1, 1);
    private readonly string _indexPath;
    private Store _store = new();
    private TaskCompletionSource<bool>? _activeDownloadsDrained;
    private int _activeDownloadCount;
    private bool _deleteAllInProgress;
    private long _deleteAllGeneration;
    private static readonly HttpClient Http = CreateHttp();
    private static readonly HttpClient RedirectHttp = CreateRedirectHttp();

    public event Action<string, string, string, double>? DownloadProgressChanged;
    public event Action<string, string, string, string>? DownloadStateChanged;

    private OfflineAnimeService()
    {
        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        var dir = ProjectPaths.OfflineAnimeDirectory(root);
        Directory.CreateDirectory(dir);
        _indexPath = Path.Combine(dir, "index.json");
        Load();
        PruneBrokenEntriesUnlocked();
    }

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = ConnectToValidatedPublicEndpointAsync,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(45) };
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "video/mp4,video/*,application/octet-stream,*/*");
        return c;
    }

    private static HttpClient CreateRedirectHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = ConnectToValidatedPublicEndpointAsync,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }


    public bool HasEpisode(string site, string seriesId, string episodeId)
    {
        lock (_gate)
        {
            var e = FindUnlocked(site, seriesId, episodeId);
            return IsCompleteEpisode(e);
        }
    }

    public HashSet<string> GetDownloadedEpisodeIdSet(string site, string seriesId)
    {
        List<OfflineAnimeEpisode> matches;
        lock (_gate)
        {
            matches = _store.Episodes
                .Where(episode =>
                    string.Equals(episode.Site, site, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(episode.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var episode in matches)
        {
            bool complete;
            lock (_gate)
            {
                complete = IsCompleteEpisode(episode);
            }

            if (complete && !string.IsNullOrWhiteSpace(episode.EpisodeId))
            {
                ids.Add(episode.EpisodeId);
            }
        }

        return ids;
    }

    public int GetDownloadedEpisodeCount(string site, string seriesId)
    {
        lock (_gate)
        {
            return _store.Episodes.Count(e =>
                string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                && IsCompleteEpisode(e));
        }
    }


    public IReadOnlyList<ChapterItem> GetEpisodeItemsForSeries(string site, string seriesId)
    {
        lock (_gate)
        {
            return _store.Episodes
                .Where(e =>
                    string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                    && IsCompleteEpisode(e))
                .OrderBy(EpisodeSortValue)
                .ThenBy(e => e.EpisodeName, StringComparer.OrdinalIgnoreCase)
                .Select(e => new ChapterItem
                {
                    Id = e.EpisodeId,
                    Name = string.IsNullOrWhiteSpace(e.EpisodeName) ? e.EpisodeId : e.EpisodeName,
                    IsRead = false,
                })
                .ToList();
        }
    }

    private static double EpisodeSortValue(OfflineAnimeEpisode episode)
    {
        var fromName = Nf10.Desktop.Utilities.ReadingResumeHelper.ParseChapterSortValue(episode.EpisodeName);
        if (fromName >= 0)
        {
            return fromName;
        }

        var fromId = Nf10.Desktop.Utilities.ReadingResumeHelper.ParseChapterSortValue(episode.EpisodeId);
        return fromId >= 0 ? fromId : double.MaxValue;
    }

    public OfflineAnimeSeriesSummary? GetSeriesSummary(string site, string seriesId)
    {
        lock (_gate)
        {
            var list = _store.Episodes
                .Where(e =>
                    string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                    && IsCompleteEpisode(e))
                .OrderByDescending(e => e.DownloadedAtUtc)
                .ToList();
            if (list.Count == 0) return null;
            var head = list[0];
            var coverEntry = list.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.LocalCoverPath)
                && File.Exists(ResolveLocalPath(e.LocalCoverPath) ?? string.Empty)) ?? head;
            return new OfflineAnimeSeriesSummary
            {
                Site = head.Site,
                SeriesId = head.SeriesId,
                Title = string.IsNullOrWhiteSpace(head.SeriesTitle) ? head.SeriesId : head.SeriesTitle,
                CoverUrl = coverEntry.CoverUrl,
                LocalCoverPath = coverEntry.LocalCoverPath,
                EpisodeCount = list.Count,
                LastDownloadedUtc = head.DownloadedAtUtc,
            };
        }
    }

    public OfflineAnimeEpisode? TryGet(string site, string seriesId, string episodeId)
    {
        lock (_gate)
        {
            var e = FindUnlocked(site, seriesId, episodeId);
            return e is null ? null : Clone(e);
        }
    }

    public string? GetSeriesDirectory(string site, string seriesId)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(seriesId))
        {
            return null;
        }

        var root = ProjectPaths.ResolveRepoRoot();
        return Path.Combine(
            ProjectPaths.OfflineAnimeDirectory(root),
            Sanitize(site),
            Sanitize(seriesId));
    }

    public string? TryGetLocalVideoPath(string site, string seriesId, string episodeId)
    {
        lock (_gate)
        {
            var e = FindUnlocked(site, seriesId, episodeId);
            if (!IsCompleteEpisode(e))
            {
                return null;
            }

            return ResolveLocalPath(e!.LocalVideoPath!);
        }
    }

    public IReadOnlyList<OfflineAnimeSeriesSummary> GetDownloadedSeries()
    {
        lock (_gate)
        {
            var bySeries = new Dictionary<string, (OfflineAnimeEpisode Head, OfflineAnimeEpisode? CoverEntry, int Count, DateTime LatestUtc)>(StringComparer.OrdinalIgnoreCase);

            foreach (var ep in _store.Episodes)
            {
                if (!IsCompleteEpisode(ep)) continue;
                var key = $"{ep.Site}\u001f{ep.SeriesId}";

                if (!bySeries.TryGetValue(key, out var existing))
                {
                    var hasCover = !string.IsNullOrWhiteSpace(ep.LocalCoverPath);
                    bySeries[key] = (ep, hasCover ? ep : null, 1, ep.DownloadedAtUtc);
                }
                else
                {
                    var isNewer = ep.DownloadedAtUtc > existing.LatestUtc;
                    var head = isNewer ? ep : existing.Head;
                    var latestUtc = isNewer ? ep.DownloadedAtUtc : existing.LatestUtc;
                    var coverEntry = existing.CoverEntry ?? (!string.IsNullOrWhiteSpace(ep.LocalCoverPath) ? ep : null);
                    bySeries[key] = (head, coverEntry, existing.Count + 1, latestUtc);
                }
            }

            var result = new List<OfflineAnimeSeriesSummary>(bySeries.Count);
            foreach (var entry in bySeries.Values)
            {
                var head = entry.Head;
                var cover = entry.CoverEntry ?? head;
                result.Add(new OfflineAnimeSeriesSummary
                {
                    Site = head.Site,
                    SeriesId = head.SeriesId,
                    Title = string.IsNullOrWhiteSpace(head.SeriesTitle) ? head.SeriesId : head.SeriesTitle,
                    CoverUrl = cover.CoverUrl,
                    LocalCoverPath = cover.LocalCoverPath,
                    EpisodeCount = entry.Count,
                    LastDownloadedUtc = entry.LatestUtc,
                });
            }

            result.Sort(static (a, b) => b.LastDownloadedUtc.CompareTo(a.LastDownloadedUtc));
            return result;
        }
    }

    private readonly HashSet<string> _pendingDeletions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _seriesDeletionGenerations = new(StringComparer.OrdinalIgnoreCase);

    private static string SeriesKey(string site, string seriesId) =>
        $"{site.Trim().ToLowerInvariant()}|{seriesId.Trim().ToLowerInvariant()}";

    public void DeleteSeries(string site, string seriesId)
    {
        _ = DeleteSeriesAsync(site, seriesId).ContinueWith(
            task =>
            {
                if (task.IsFaulted)
                {
                    AppLogger.Error("offline.anime", "DeleteSeriesAsync failed.", task.Exception?.GetBaseException());
                }
            },
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public async Task DeleteSeriesAsync(string site, string seriesId, CancellationToken ct = default)
    {
        var key = SeriesKey(site, seriesId);
        await _deleteSeriesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _pendingDeletions.Add(key);
                _seriesDeletionGenerations.TryGetValue(key, out var deleteGeneration);
                _seriesDeletionGenerations[key] = deleteGeneration + 1;
            }


            OfflineDownloadQueue.Instance.CancelSeries(site, seriesId);
            await WaitForSeriesDownloadGatesAsync(key, ct).ConfigureAwait(false);

            var deleteFailure = await Task.Run<Exception?>(() =>
            {
                try
                {
                    var seriesDir = GetSeriesDirectory(site, seriesId);
                    if (!string.IsNullOrWhiteSpace(seriesDir) && Directory.Exists(seriesDir))
                    {
                        Directory.Delete(seriesDir, recursive: true);
                    }

                    return null;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("offline.anime", $"Delete series dir failed for {site}/{seriesId}: {ex.Message}");
                    return ex;
                }
            }, CancellationToken.None).ConfigureAwait(false);

            if (deleteFailure is not null)
            {
                throw new IOException("The offline series files could not be deleted. Close any app using them and try again.", deleteFailure);
            }

            lock (_gate)
            {
                _store.Episodes.RemoveAll(e =>
                    string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase));
                _episodeValidationCache.Clear();
                PersistUnlocked();
            }
        }
        finally
        {
            lock (_gate)
            {
                _pendingDeletions.Remove(key);


                _seriesDeletionGenerations.Remove(key);
            }

            _deleteSeriesLock.Release();
        }
    }

    private async Task WaitForSeriesDownloadGatesAsync(string seriesKey, CancellationToken ct)
    {
        var prefix = seriesKey + "|";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var gates = _episodeDownloadGates
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Value)
                .ToArray();
            if (gates.Length == 0)
            {
                return;
            }

            foreach (var gate in gates)
            {
                try
                {
                    await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
                    try { gate.Semaphore.Release(); } catch (ObjectDisposedException) { }
                }
                catch (ObjectDisposedException)
                {


                }
            }

            var stillBusy = _episodeDownloadGates
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Any(pair => Volatile.Read(ref pair.Value.RefCount) > 0);
            if (!stillBusy)
            {
                return;
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }


    public async Task DeleteAllOfflineAsync(CancellationToken ct = default)
    {
        await _deleteAllLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _deleteSeriesLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Task activeDownloads;
                lock (_gate)
                {
                    _deleteAllInProgress = true;
                    _deleteAllGeneration++;
                    activeDownloads = _activeDownloadsDrained?.Task ?? Task.CompletedTask;
                }


                await activeDownloads.ConfigureAwait(false);

                await Task.Run(() =>
                {
                    var root = ProjectPaths.ResolveRepoRoot();
                    var directory = ProjectPaths.OfflineAnimeDirectory(root);
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                    }

                    Directory.CreateDirectory(directory);
                }).ConfigureAwait(false);

                lock (_gate)
                {
                    _store.Episodes.Clear();
                    _episodeValidationCache.Clear();
                    PersistUnlocked();
                }
            }
            finally
            {
                _deleteSeriesLock.Release();
            }
        }
        finally
        {
            lock (_gate)
            {
                _deleteAllInProgress = false;
            }

            _deleteAllLock.Release();
        }
    }

    public async Task DownloadEpisodeAsync(
        IScraperService scraper,
        string site,
        MangaDetails details,
        ChapterItem episode,
        CancellationToken ct = default)
    {
        if (details is null || episode is null)
        {
            throw new ArgumentNullException(nameof(details));
        }

        site = (site ?? "").Trim();
        var seriesId = details.Id ?? "";
        var episodeId = episode.Id ?? "";
        var episodeKey = EpisodeKey(site, seriesId, episodeId);
        var episodeGate = AcquireEpisodeDownloadGate(episodeKey);
        var episodeGateAcquired = false;
        var seriesKey = SeriesKey(site, seriesId);
        long deletionGeneration;
        long deleteAllGeneration;

        try
        {
            await episodeGate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            episodeGateAcquired = true;

            lock (_gate)
            {
                if (OfflineStorageService.IsDownloadAdmissionBlocked(
                        OfflineStorageService.Instance.IsFullLibraryClearInProgress)
                    || _deleteAllInProgress
                    || _pendingDeletions.Contains(seriesKey))
                {
                    throw new OperationCanceledException("Offline storage is being deleted; download refused.");
                }

                deletionGeneration = _seriesDeletionGenerations.TryGetValue(seriesKey, out var generation)
                    ? generation
                    : 0;
                deleteAllGeneration = _deleteAllGeneration;
                BeginActiveDownloadNoLock();
            }

            try
            {
            if (HasEpisode(site, seriesId, episodeId))
            {
                await EnsureSeriesCoverOnDiskAsync(site, details, ct, statusEpisodeId: episodeId).ConfigureAwait(false);
                RaiseProgress(site, seriesId, episodeId, 1.0);
                RaiseState(site, seriesId, episodeId, "Already downloaded");
                return;
            }

        ActivityTrackingService.Instance.Record(
            ActivityTrackingService.BucketWatching,
            ActivityTrackingService.EventDownload,
            site: site,
            seriesId: seriesId,
            itemId: episodeId,
            itemName: episode.Name,
            detail: "episode");
        RaiseState(site, seriesId, episodeId, "Resolving stream…");
        RaiseProgress(site, seriesId, episodeId, 0.05);

        var play = await scraper.GetEpisodePlayInfoAsync(
            site, seriesId, episodeId, episode.Name, ct).ConfigureAwait(false);

        RaiseProgress(site, seriesId, episodeId, 0.12);
        RaiseState(site, seriesId, episodeId, "Finding video URL…");

        var referer = FirstNonEmpty(play.StreamReferer, play.EmbedUrl, play.PageUrl);
        var directUrl = await TryFindDirectMediaUrlAsync(play, referer, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(directUrl))
        {
            throw new InvalidOperationException(
                "No downloadable video URL for this episode (stream extract failed).");
        }

        if (LooksLikeHls(directUrl))
        {
            throw new InvalidOperationException(
                "Episode is HLS (.m3u8) — progressive download not supported yet. Play online instead.");
        }

        RaiseState(site, seriesId, episodeId, "Downloading video…");
        RaiseProgress(site, seriesId, episodeId, 0.15);

        var root = ProjectPaths.ResolveRepoRoot();
        var baseDir = ProjectPaths.OfflineAnimeDirectory(root);
        var seriesDir = Path.Combine(baseDir, Sanitize(site), Sanitize(seriesId));
        var epDir = Path.Combine(seriesDir, Sanitize(episodeId));
        Directory.CreateDirectory(epDir);


        try
        {
            foreach (var stalePart in Directory.EnumerateFiles(epDir, "video.*.part.*", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(stalePart); } catch { }
            }
        }
        catch { }


        var localCoverPath = await EnsureSeriesCoverOnDiskAsync(
                site,
                details,
                ct,
                seriesDirectory: seriesDir,
                statusEpisodeId: episodeId)
            .ConfigureAwait(false);

        var ext = GuessExtension(directUrl);
        var fullPath = Path.Combine(epDir, "video" + ext);
        var tmpPath = fullPath + ".part." + Guid.NewGuid().ToString("N");

        try
        {
            await DownloadFileAsync(directUrl, tmpPath, referer, site, seriesId, episodeId, ct)
                .ConfigureAwait(false);

            ValidateDownloadedVideo(tmpPath);

            if (File.Exists(fullPath))
            {
                File.Replace(tmpPath, fullPath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmpPath, fullPath);
            }
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        var localVideoRel = ToRelativeOfflinePath(root, fullPath);
        var bytes = new FileInfo(fullPath).Length;

        var entry = new OfflineAnimeEpisode
        {
            Site = site,
            SeriesId = seriesId,
            SeriesTitle = details.Title ?? seriesId,
            EpisodeId = episodeId,
            EpisodeName = episode.Name ?? episodeId,
            CoverUrl = details.ImageUrl,
            LocalCoverPath = localCoverPath,
            StreamPageUrl = play.PageUrl,
            EmbedUrl = play.EmbedUrl,
            LocalVideoPath = localVideoRel,
            LocalVideoBytes = bytes,
            HasSubtitles = play.HasSubtitles,
            DownloadedAtUtc = DateTime.UtcNow,
        };

        lock (_gate)
        {


            var currentDeletionGeneration = _seriesDeletionGenerations.TryGetValue(seriesKey, out var generation)
                ? generation
                : 0;
            if (_pendingDeletions.Contains(seriesKey)
                || currentDeletionGeneration != deletionGeneration
                || IsDownloadInvalidated(_deleteAllInProgress, _deleteAllGeneration, deleteAllGeneration))
            {
                AppLogger.Warn("offline.anime", $"Discarding downloaded episode {episodeId} — offline storage changed during download.");
                try { if (File.Exists(fullPath)) File.Delete(fullPath); } catch { }
                return;
            }

            _store.Episodes.RemoveAll(e =>
                string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.EpisodeId, episodeId, StringComparison.OrdinalIgnoreCase));
            _store.Episodes.Insert(0, entry);
            _episodeValidationCache[fullPath] = (Environment.TickCount64, true);
            PersistUnlocked();
        }

        RaiseProgress(site, seriesId, episodeId, 1.0);
        RaiseState(site, seriesId, episodeId, $"Complete ({FormatBytes(bytes)})");
        AppLogger.Info(
            "offline.anime",
            $"Downloaded {site}/{seriesId}/{episodeId} → {localVideoRel} ({bytes} bytes)");
            }
            finally
            {
                EndActiveDownload();
            }
        }
        finally
        {
            if (episodeGateAcquired)
            {
                try { episodeGate.Semaphore.Release(); } catch { }
            }

            ReleaseEpisodeDownloadGate(episodeKey, episodeGate);
        }
    }

    private static string EpisodeKey(string site, string seriesId, string episodeId) =>
        $"{site.Trim().ToLowerInvariant()}|{seriesId.Trim().ToLowerInvariant()}|{episodeId.Trim().ToLowerInvariant()}";

    private EpisodeDownloadGate AcquireEpisodeDownloadGate(string key)
    {
        while (true)
        {
            var gate = _episodeDownloadGates.GetOrAdd(key, static _ => new EpisodeDownloadGate());
            lock (gate.Sync)
            {
                if (!gate.Retired)
                {
                    gate.RefCount++;
                    return gate;
                }
            }

            Thread.Yield();
        }
    }

    private void ReleaseEpisodeDownloadGate(string key, EpisodeDownloadGate gate)
    {
        lock (gate.Sync)
        {
            gate.RefCount = Math.Max(0, gate.RefCount - 1);
            if (gate.RefCount != 0)
            {
                return;
            }

            gate.Retired = true;
        }

        _episodeDownloadGates.TryRemove(new KeyValuePair<string, EpisodeDownloadGate>(key, gate));
        try { gate.Semaphore.Dispose(); } catch { }
    }

    private async Task<string?> TryFindDirectMediaUrlAsync(
        EpisodePlayInfo play,
        string? referer,
        CancellationToken ct)
    {

        if (!string.IsNullOrWhiteSpace(play.StreamUrl) && LooksLikeMediaUrl(play.StreamUrl))
        {
            var fromStream = await ResolveRedirectIfNeededAsync(play.StreamUrl!, referer, ct)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(fromStream))
            {
                return fromStream;
            }
        }


        foreach (var u in new[] { play.EmbedUrl, play.PageUrl })
        {
            if (string.IsNullOrWhiteSpace(u) || !LooksLikeMediaUrl(u)) continue;

            if (IsPlayerShellUrl(u) && !u.Contains(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolved = await ResolveRedirectIfNeededAsync(u, referer, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
            if (IsAllowedRemoteMediaUrl(u) && (u.Contains(".mp4", StringComparison.OrdinalIgnoreCase)
                || u.Contains(".webm", StringComparison.OrdinalIgnoreCase)
                || u.Contains("/videos/", StringComparison.OrdinalIgnoreCase)))
            {
                return u;
            }
        }


        var probe = FirstNonEmpty(play.EmbedUrl, play.PageUrl);
        if (string.IsNullOrWhiteSpace(probe) || !IsAllowedRemoteMediaUrl(probe)) return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, probe);
            if (!string.IsNullOrWhiteSpace(play.PageUrl))
            {
                req.Headers.TryAddWithoutValidation("Referer", play.PageUrl);
            }

            req.Headers.TryAddWithoutValidation(
                "Accept",
                "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var html = await ReadTextWithLimitAsync(resp.Content, MaxEmbedHtmlBytes, ct).ConfigureAwait(false);
            if (html is null) return null;
            var candidate = ExtractMediaFromHtml(html);
            if (string.IsNullOrWhiteSpace(candidate)) return null;

            var resolved = await ResolveRedirectIfNeededAsync(
                    candidate, referer ?? play.PageUrl, ct)
                .ConfigureAwait(false);
            return resolved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("offline.anime", $"Probe embed failed: {ex.Message}");
        }

        return null;
    }

    private static string? ExtractMediaFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var candidates = new List<string>();
        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            url = url.Trim().Replace("\\/", "/").Replace("\\u0026", "&");
            if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
            if (!LooksLikeMediaUrl(url)) return;
            if (!seenCandidates.Add(url)) return;
            candidates.Add(url);
        }

        foreach (Match m in SourceTagRegex.Matches(html))
        {
            Add(m.Groups[1].Value);
        }

        foreach (Match m in VideoTokenRegex.Matches(html))
        {
            var token = m.Groups[1].Value;
            Add($"https://my.1anime.site/stream/{token}");
            Add($"https://1anime.site/stream/{token}");
        }

        foreach (Match m in AnimeStreamUrlRegex.Matches(html))
        {
            Add(m.Value);
        }

        foreach (Match m in MediaFileUrlRegex.Matches(html))
        {
            Add(m.Value);
        }


        string? ScorePick()
        {
            static int Score(string u)
            {
                var low = u.ToLowerInvariant();
                var s = 0;
                if (low.Contains("/videos/") && low.Contains(".mp4")) s += 30;
                if (low.Contains("/stream/") && low.Contains("1anime")) s += 20;
                if (low.Contains(".mp4")) s += 10;
                if (low.Contains(".webm")) s += 8;
                if (low.Contains("preview") || low.Contains("trailer")) s -= 20;
                if (low.Contains("gmpg.org") || low.Contains(".js") || low.Contains(".css")) s -= 100;
                return s;
            }

            string? best = null;
            var bestScore = 0;
            foreach (var candidate in candidates)
            {
                var score = Score(candidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        return ScorePick();
    }

    private async Task<string?> ResolveRedirectIfNeededAsync(
        string url,
        string? referer,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !IsAllowedRemoteMediaUrl(url)) return null;
        var low = url.ToLowerInvariant();


        if (!low.Contains("/stream/") && !IsPlayerShellUrl(url))
        {
            return url;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(referer))
            {
                req.Headers.TryAddWithoutValidation("Referer", referer);
            }
            else if (low.Contains("1anime.site"))
            {
                req.Headers.TryAddWithoutValidation("Referer", "https://my.1anime.site/");
            }

            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "video/mp4,video/*,*/*");

            using var resp = await RedirectHttp.SendAsync(
                    req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if ((int)resp.StatusCode is >= 300 and < 400)
            {
                var loc = resp.Headers.Location;
                if (loc is not null)
                {
                    var absolute = loc.IsAbsoluteUri
                        ? loc.AbsoluteUri
                        : new Uri(new Uri(url), loc).AbsoluteUri;
                    if (IsAllowedRemoteMediaUrl(absolute)
                        && (LooksLikeMediaUrl(absolute) || absolute.Contains("/videos/", StringComparison.OrdinalIgnoreCase)))
                    {
                        AppLogger.Info("offline.anime", "Resolved media redirect.");
                        return absolute;
                    }
                }
            }

            var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (ctHeader.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("offline.anime", $"Redirect resolve failed: {ex.Message}");
        }

        return url;
    }

    private async Task DownloadFileAsync(
        string url,
        string destPath,
        string? referer,
        string site,
        string seriesId,
        string episodeId,
        CancellationToken ct)
    {
        if (!IsAllowedRemoteMediaUrl(url))
        {
            throw new InvalidOperationException("Refusing to download video from a non-public HTTP(S) URL.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(referer))
        {
            req.Headers.TryAddWithoutValidation("Referer", referer);
        }
        else if (url.Contains("1anime.site", StringComparison.OrdinalIgnoreCase))
        {
            req.Headers.TryAddWithoutValidation("Referer", "https://my.1anime.site/");
        }

        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "video/mp4,video/*,application/octet-stream,*/*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"CDN returned {contentType} instead of video — check stream URL / referer.");
        }

        var total = resp.Content.Headers.ContentLength ?? -1L;
        var maximumAllowedBytes = GetMaximumVideoDownloadBytesForCurrentVolume();
        ValidateVideoDownloadLength(total, maximumAllowedBytes);
        if (total > 0 && total < MinVideoBytes)
        {
            throw new InvalidOperationException(
                $"Remote file too small ({total} bytes) — not a real episode video.");
        }

        await using var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(
            destPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true);

        var buffer = new byte[256 * 1024];
        long readTotal = 0;
        int n;
        var headerChecked = false;
        while ((n = await BoundedHttpContentReader.ReadWithStallTimeoutAsync(input, buffer.AsMemory(0, buffer.Length), VideoReadStallTimeout, ct).ConfigureAwait(false)) > 0)
        {
            if (readTotal > maximumAllowedBytes - n)
            {
                throw new InvalidOperationException("Video download exceeds the available safe storage limit.");
            }

            if (!headerChecked)
            {
                headerChecked = true;
                if (LooksLikeHtml(buffer.AsSpan(0, n)))
                {
                    throw new InvalidOperationException(
                        "Download returned HTML (player page), not video. Stream extraction failed.");
                }
            }

            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            readTotal += n;
            if (total > 0)
            {
                var p = 0.15 + 0.8 * (readTotal / (double)total);
                RaiseProgress(site, seriesId, episodeId, Math.Clamp(p, 0.15, 0.95));
            }
            else if (readTotal % (2 * 1024 * 1024) < buffer.Length)
            {

                var fake = Math.Min(0.9, 0.2 + Math.Log10(1 + readTotal / (1024.0 * 1024.0)) * 0.15);
                RaiseProgress(site, seriesId, episodeId, fake);
            }
        }

        await output.FlushAsync(ct).ConfigureAwait(false);

        if (readTotal < MinVideoBytes)
        {
            throw new InvalidOperationException(
                $"Downloaded only {readTotal} bytes — expected a multi-MB video file.");
        }
    }

    internal static void ValidateVideoDownloadLength(long declaredLength, long maximumAllowedBytes)
    {
        if (maximumAllowedBytes < MinVideoBytes)
        {
            throw new InvalidOperationException("Not enough free disk space to download an episode safely.");
        }

        if (declaredLength > maximumAllowedBytes)
        {
            throw new InvalidOperationException("Video download exceeds the available safe storage limit.");
        }
    }

    private static long GetMaximumVideoDownloadBytesForCurrentVolume()
    {
        var freeBytes = OfflineStorageService.Instance.GetFreeBytesOnOfflineVolume();
        if (freeBytes == long.MaxValue)
        {
            return MaxEpisodeDownloadBytes;
        }

        var usableBytes = Math.Max(0L, freeBytes - OfflineStorageService.MinFreeBytesWarning);
        return Math.Min(MaxEpisodeDownloadBytes, usableBytes);
    }

    internal static async Task<string?> ReadTextWithLimitAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        if (content.Headers.ContentLength is long declaredLength && declaredLength > maxBytes)
        {
            return null;
        }

        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[81_920];
        var total = 0;
        int read;
        while ((read = await BoundedHttpContentReader.ReadWithStallTimeoutAsync(input, buffer.AsMemory(), EmbedReadStallTimeout, ct).ConfigureAwait(false)) > 0)
        {
            if (read > maxBytes - total)
            {
                return null;
            }

            output.Write(buffer, 0, read);
            total += read;
        }

        return Encoding.UTF8.GetString(output.GetBuffer(), 0, total);
    }

    internal static bool IsAllowedRemoteMediaUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || IsBlockedRemoteHost(uri.Host))
        {
            return false;
        }

        return !IPAddress.TryParse(uri.Host, out var ip) || !IsPrivateOrReservedIp(ip);
    }

    private static bool IsBlockedRemoteHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        return normalized is "localhost" or "0.0.0.0" or "metadata" or "metadata.google" or "metadata.google.internal"
            || normalized.EndsWith(".local", StringComparison.Ordinal)
            || normalized.EndsWith(".internal", StringComparison.Ordinal);
    }

    private static async ValueTask<Stream> ConnectToValidatedPublicEndpointAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsPrivateOrReservedIp(literalIp))
            {
                throw new HttpRequestException("Blocked private or reserved video host.");
            }

            return await OpenTcpStreamAsync(literalIp, port, ct).ConfigureAwait(false);
        }

        if (IsBlockedRemoteHost(host))
        {
            throw new HttpRequestException("Blocked video host.");
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch
        {
            throw new HttpRequestException("Video host DNS resolution failed.");
        }

        if (addresses.Length == 0 || addresses.Any(IsPrivateOrReservedIp))
        {
            throw new HttpRequestException("Video host resolved to a blocked address.");
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            try
            {
                return await OpenTcpStreamAsync(address, port, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                lastError = ex;
            }
        }

        throw lastError is null
            ? new HttpRequestException("Unable to connect to video host.")
            : new HttpRequestException("Unable to connect to video host.", lastError);
    }

    private static async Task<Stream> OpenTcpStreamAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsPrivateOrReservedIp(IPAddress ip)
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
                || ip.Equals(IPAddress.IPv6Any)
                || ip.Equals(IPAddress.IPv6None)
                || ip.IsIPv6LinkLocal
                || ip.IsIPv6SiteLocal
                || ip.IsIPv6UniqueLocal
                || ip.IsIPv6Teredo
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

        var bytes4 = ip.GetAddressBytes();
        if (bytes4.Length != 4)
        {
            return true;
        }

        return bytes4[0] == 0
            || bytes4[0] == 10
            || (bytes4[0] == 100 && bytes4[1] is >= 64 and <= 127)
            || bytes4[0] == 127
            || (bytes4[0] == 169 && bytes4[1] == 254)
            || (bytes4[0] == 172 && bytes4[1] is >= 16 and <= 31)
            || (bytes4[0] == 192 && bytes4[1] == 0 && bytes4[2] is 0 or 2)
            || (bytes4[0] == 192 && bytes4[1] == 88 && bytes4[2] == 99)
            || (bytes4[0] == 192 && bytes4[1] == 168)
            || (bytes4[0] == 198 && bytes4[1] is 18 or 19)
            || (bytes4[0] == 198 && bytes4[1] == 51 && bytes4[2] == 100)
            || (bytes4[0] == 203 && bytes4[1] == 0 && bytes4[2] == 113)
            || bytes4[0] >= 224;
    }

    private static void ValidateDownloadedVideo(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException("Download file missing after transfer.");
        }

        var info = new FileInfo(path);
        if (info.Length < MinVideoBytes)
        {
            throw new InvalidOperationException(
                $"Downloaded file too small ({info.Length} bytes).");
        }


        Span<byte> head = stackalloc byte[16];
        using (var fs = File.OpenRead(path))
        {
            var read = fs.Read(head);
            if (read > 0 && LooksLikeHtml(head[..read]))
            {
                throw new InvalidOperationException("Saved file is HTML, not video.");
            }


            if (read >= 8)
            {
                var ftyp = System.Text.Encoding.ASCII.GetString(head.Slice(4, 4));
                if (ftyp is "ftyp" or "moov" or "mdat" or "free" or "wide")
                {
                    return;
                }
            }


            if (read >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
            {
                return;
            }
        }


        AppLogger.Info("offline.anime", $"Video magic not ftyp/webm; accepting by size ({info.Length} bytes).");
    }

    private static bool LooksLikeHtml(ReadOnlySpan<byte> data)
    {

        var i = 0;
        while (i < data.Length && (data[i] is 0x20 or 0x09 or 0x0D or 0x0A or 0xEF or 0xBB or 0xBF))
        {
            i++;
        }

        if (i >= data.Length) return false;
        if (data[i] == (byte)'<')
        {

            return true;
        }


        var sample = System.Text.Encoding.ASCII.GetString(data);
        return sample.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
               || sample.Contains("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeMediaUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var low = url.ToLowerInvariant();
        if (low.Contains("gmpg.org") || low.Contains("doubleclick") || low.Contains("googlesyndication"))
            return false;
        if (low.EndsWith(".js") || low.EndsWith(".css") || low.Contains(".png") || low.Contains(".jpg"))
            return false;
        return low.Contains(".mp4")
               || low.Contains(".webm")
               || low.Contains(".mkv")
               || low.Contains(".m3u8")
               || low.Contains("/stream/")
               || low.Contains("/videos/")
               || low.Contains("/hls/")
               || low.Contains("type=video");
    }

    private static bool IsPlayerShellUrl(string url)
    {
        var low = (url ?? "").ToLowerInvariant();
        return low.Contains("/play/")
               || low.Contains("action=play")
               || low.Contains("megaplay")
               || low.Contains("filemoon");
    }

    private static bool LooksLikeHls(string url) =>
        (url ?? "").Contains(".m3u8", StringComparison.OrdinalIgnoreCase);

    private static string GuessExtension(string url)
    {
        try
        {
            var path = new Uri(url).AbsolutePath.ToLowerInvariant();
            if (path.EndsWith(".webm")) return ".webm";
            if (path.EndsWith(".mkv")) return ".mkv";

        }
        catch { }

        return ".mp4";
    }

    private bool IsCompleteEpisode(OfflineAnimeEpisode? e)
    {
        if (e is null || string.IsNullOrWhiteSpace(e.LocalVideoPath)) return false;
        try
        {
            var full = ResolveLocalPath(e.LocalVideoPath);
            if (string.IsNullOrWhiteSpace(full)) return false;

            if (_episodeValidationCache.TryGetValue(full, out var cached) &&
                (Environment.TickCount64 - cached.LastCheckedTick < 300_000))
            {
                return cached.Valid;
            }

            var fileInfo = new FileInfo(full);
            if (!fileInfo.Exists || fileInfo.Length < MinVideoBytes)
            {
                _episodeValidationCache[full] = (Environment.TickCount64, false);
                return false;
            }


            Span<byte> head = stackalloc byte[8];
            using var fs = fileInfo.OpenRead();
            var n = fs.Read(head);
            var valid = n > 0 && !LooksLikeHtml(head[..n]);
            _episodeValidationCache[full] = (Environment.TickCount64, valid);
            return valid;
        }
        catch
        {
            return false;
        }
    }

    private OfflineAnimeEpisode? FindUnlocked(string site, string seriesId, string episodeId) =>
        _store.Episodes.FirstOrDefault(e =>
            string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.EpisodeId, episodeId, StringComparison.OrdinalIgnoreCase));


    public int PruneBrokenEntries()
    {
        lock (_gate)
        {
            return PruneBrokenEntriesUnlocked();
        }
    }

    private int PruneBrokenEntriesUnlocked()
    {
        try
        {
            _episodeValidationCache.Clear();
            var before = _store.Episodes.Count;
            _store.Episodes.RemoveAll(e => !IsCompleteEpisode(e) && !string.IsNullOrWhiteSpace(e.LocalVideoPath));

            _store.Episodes.RemoveAll(e => string.IsNullOrWhiteSpace(e.LocalVideoPath));
            if (_store.Episodes.Count != before)
            {
                PersistUnlocked();
                AppLogger.Info(
                    "offline.anime",
                    $"Pruned broken/metadata-only offline entries ({before} → {_store.Episodes.Count}).");
            }

            return before - _store.Episodes.Count;
        }
        catch
        {
            return 0;
        }
    }

    private void BeginActiveDownloadNoLock()
    {
        if (_activeDownloadCount++ == 0)
        {
            _activeDownloadsDrained = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void EndActiveDownload()
    {
        lock (_gate)
        {
            if (_activeDownloadCount <= 0)
            {
                AppLogger.Warn("offline.anime", "Active download count underflow during cleanup.");
                return;
            }

            if (--_activeDownloadCount == 0)
            {
                _activeDownloadsDrained?.TrySetResult(true);
                _activeDownloadsDrained = null;
            }
        }
    }

    internal static bool IsDownloadInvalidated(
        bool deleteAllInProgress,
        long currentDeleteAllGeneration,
        long downloadDeleteAllGeneration) =>
        deleteAllInProgress || currentDeleteAllGeneration != downloadDeleteAllGeneration;

    private void Load()
    {
        try
        {
            if (!File.Exists(_indexPath)) return;
            if (AtomicFileWriter.TryReadJson<Store>(_indexPath, null, out var store, out var recovered, MaxIndexFileBytes))
            {
                if (store is not null) _store = store;
                if (recovered)
                {
                    AppLogger.Info("offline.anime", "Recovered offline anime index from .bak backup.");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.anime", $"Load index failed: {ex.Message}");
        }
    }

    private void PersistUnlocked()
    {
        try
        {
            AtomicFileWriter.WriteJsonAtomic(
                _indexPath,
                _store,
                IndentedJsonOptions,
                createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.anime", $"Save index failed: {ex.Message}");
        }
    }

    private static readonly Regex DosDeviceNameRegex = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string Sanitize(string value)
    {
        var s = string.Join("_", (value ?? "").Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries))
            .Trim()
            .TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(s) || s is "." or "..") return "unknown";
        if (DosDeviceNameRegex.IsMatch(s))
        {
            s = "_" + s;
        }
        return s;
    }

    private async Task<string?> EnsureSeriesCoverOnDiskAsync(
        string site,
        MangaDetails details,
        CancellationToken ct,
        string? seriesDirectory = null,
        string? statusEpisodeId = null)
    {
        if (details is null) return null;
        var seriesId = details.Id?.Trim();
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(seriesId)) return null;

        var root = ProjectPaths.ResolveRepoRoot();
        var siteFolder = Sanitize(site);
        var seriesFolder = Sanitize(seriesId);
        var seriesDir = seriesDirectory ?? Path.Combine(
            ProjectPaths.OfflineAnimeDirectory(root), siteFolder, seriesFolder);
        Directory.CreateDirectory(seriesDir);

        try
        {
            var existing = Directory.EnumerateFiles(seriesDir, "cover.*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(IsUsableSeriesCoverFile);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                var relativeExisting = ToRelativeOfflinePath(root, existing);
                PatchSeriesLocalCoverPath(site, seriesId, relativeExisting, details.ImageUrl);
                return relativeExisting;
            }
        }
        catch
        {

        }

        var remoteUrl = details.ImageUrl?.Trim();
        if (string.IsNullOrWhiteSpace(remoteUrl)) return null;

        try
        {
            RaiseState(site, seriesId, statusEpisodeId ?? seriesId, "Downloading cover…");
            var cachedCoverPath = await ImageCacheService.Instance
                .GetOrDownloadAsync(remoteUrl, site, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(cachedCoverPath) || !File.Exists(cachedCoverPath)) return null;

            var bytes = await File.ReadAllBytesAsync(cachedCoverPath, ct).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > 12 * 1024 * 1024) return null;

            var extension = Path.GetExtension(cachedCoverPath);
            if (string.IsNullOrWhiteSpace(extension) || extension.Length > 8) extension = ".img";
            var coverPath = Path.Combine(seriesDir, "cover" + extension);
            await AtomicFileWriter.WriteBytesAtomicAsync(coverPath, bytes, ct, createBackup: false)
                .ConfigureAwait(false);
            var relativePath = ToRelativeOfflinePath(root, coverPath);
            PatchSeriesLocalCoverPath(site, seriesId, relativePath, remoteUrl);
            return relativePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.anime", $"Cover download skipped for {site}/{seriesId}: {ex.Message}");
            return null;
        }
    }

    internal static bool IsUsableSeriesCoverFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            if (!AllowedCoverImageExtensions.Contains(Path.GetExtension(filePath)))
            {
                return false;
            }

            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= MinCoverBytes)
            {
                return false;
            }

            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            return codec is not null;
        }
        catch
        {
            return false;
        }
    }

    private void PatchSeriesLocalCoverPath(string site, string seriesId, string localCoverPath, string? remoteCoverUrl)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var entry in _store.Episodes.Where(e =>
                         string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.Equals(entry.LocalCoverPath, localCoverPath, StringComparison.OrdinalIgnoreCase))
                {
                    entry.LocalCoverPath = localCoverPath;
                    changed = true;
                }

                if (string.IsNullOrWhiteSpace(entry.CoverUrl) && !string.IsNullOrWhiteSpace(remoteCoverUrl))
                {
                    entry.CoverUrl = remoteCoverUrl;
                    changed = true;
                }
            }

            if (changed) PersistUnlocked();
        }
    }

    private static string ToRelativeOfflinePath(string repoRoot, string fullPath)
    {
        var offlineRoot = Path.GetFullPath(ProjectPaths.OfflineAnimeDirectory(repoRoot));
        var normalizedPath = Path.GetFullPath(fullPath);
        if (TryGetPathRelativeToRoot(normalizedPath, offlineRoot, out var relativePath))
        {
            return relativePath.Replace('\\', '/');
        }

        throw new InvalidOperationException("Offline anime video path escapes the managed storage root.");
    }


    internal static string? ResolveLocalPath(string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            return null;
        }

        var root = ProjectPaths.ResolveRepoRoot();
        var offlineRoot = Path.GetFullPath(ProjectPaths.OfflineAnimeDirectory(root));
        string candidate;
        try
        {
            if (Path.IsPathRooted(relativeOrAbsolute))
            {
                candidate = Path.GetFullPath(relativeOrAbsolute);
            }
            else
            {
                var normalizedRelative = relativeOrAbsolute.Replace('/', Path.DirectorySeparatorChar);
                candidate = Path.GetFullPath(Path.Combine(offlineRoot, normalizedRelative));


                if (!File.Exists(candidate)
                    && normalizedRelative.StartsWith("anime" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = Path.GetFullPath(Path.Combine(
                        ProjectPaths.OfflineDataDirectory(root),
                        normalizedRelative));
                }
            }
        }
        catch
        {
            return null;
        }

        return TryGetPathRelativeToRoot(candidate, offlineRoot, out _)
            ? candidate
            : null;
    }

    private static bool TryGetPathRelativeToRoot(string fullPath, string rootPath, out string relativePath)
    {
        relativePath = string.Empty;
        var normalizedRoot = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPath = Path.GetFullPath(fullPath);
        var rootWithSeparator = normalizedRoot + Path.DirectorySeparatorChar;
        if (!normalizedPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        relativePath = normalizedPath[rootWithSeparator.Length..];
        return !string.IsNullOrWhiteSpace(relativePath);
    }

    private static OfflineAnimeEpisode Clone(OfflineAnimeEpisode e) => new()
    {
        Site = e.Site,
        SeriesId = e.SeriesId,
        SeriesTitle = e.SeriesTitle,
        EpisodeId = e.EpisodeId,
        EpisodeName = e.EpisodeName,
        CoverUrl = e.CoverUrl,
        LocalCoverPath = e.LocalCoverPath,
        StreamPageUrl = e.StreamPageUrl,
        EmbedUrl = e.EmbedUrl,
        LocalVideoPath = e.LocalVideoPath,
        LocalVideoBytes = e.LocalVideoBytes,
        HasSubtitles = e.HasSubtitles,
        DownloadedAtUtc = e.DownloadedAtUtc,
    };

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }

        return null;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1_000_000_000) return $"{bytes / 1_000_000_000.0:0.#} GB";
        if (bytes >= 1_000_000) return $"{bytes / 1_000_000.0:0.#} MB";
        if (bytes >= 1_000) return $"{bytes / 1_000.0:0.#} KB";
        return $"{bytes} B";
    }

    private void RaiseProgress(string site, string seriesId, string episodeId, double p)
    {
        try { DownloadProgressChanged?.Invoke(site, seriesId, episodeId, p); } catch { }
    }

    private void RaiseState(string site, string seriesId, string episodeId, string state)
    {
        try { DownloadStateChanged?.Invoke(site, seriesId, episodeId, state); } catch { }
        AppLogger.Info("offline.anime", $"{site}/{seriesId}/{episodeId}: {state}");
    }
}
