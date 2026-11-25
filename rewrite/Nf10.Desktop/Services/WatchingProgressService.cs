using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Nf10.Desktop.Services;

public sealed class WatchingProgressEntry
{
    public string Site { get; set; } = "";
    public string SeriesId { get; set; } = "";
    public string EpisodeId { get; set; } = "";
    public string SeriesTitle { get; set; } = "";
    public string EpisodeTitle { get; set; } = "";
    public string? CoverUrl { get; set; }
    public string? PageUrl { get; set; }
    public bool HasSubtitles { get; set; } = true;
    public double? PositionSec { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}


public sealed class WatchingProgressService
{
    private static readonly Lazy<WatchingProgressService> _instance = new(() => new WatchingProgressService());
    public static WatchingProgressService Instance => _instance.Value;

    private readonly object _gate = new();
    private readonly object _persistGate = new();
    private string _path = string.Empty;
    private string? _activeOwnerUserId;
    private List<WatchingProgressEntry> _entries = [];
    private Timer? _persistTimer;
    private bool _persistPending;
    private bool _isShutdown;
    private long _ownerGeneration;
    private long _stateRevision;
    private const int MaxWatchingProgressFileBytes = 1 * 1024 * 1024;
    private const int MaxEntries = 80;
    private const int MaxSiteLength = 96;
    private const int MaxSeriesIdLength = 1_024;
    private const int MaxEpisodeIdLength = 1_024;
    private const int MaxTitleLength = 512;
    private const int MaxUrlLength = 2_048;
    private const double MaxPlaybackPositionSeconds = 24 * 60 * 60;
    private const int PersistDebounceMs = 750;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private WatchingProgressService()
    {
        _activeOwnerUserId = SupabaseApiService.Instance.CurrentUserId;
        _path = ResolveScopedPath(_activeOwnerUserId);
        MigrateLegacyAnonymousStoreIfNeeded();
        LoadNoLock();
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
    }

    public IReadOnlyList<WatchingProgressEntry> GetRecent(int limit = 20)
    {
        lock (_gate)
        {
            return _entries
                .OrderByDescending(e => e.UpdatedUtc)
                .Take(Math.Max(1, limit))
                .Select(Clone)
                .ToList();
        }
    }

    public WatchingProgressEntry? TryGet(string site, string seriesId)
    {
        lock (_gate)
        {
            var hit = _entries.FirstOrDefault(e =>
                string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase));
            return hit is null ? null : Clone(hit);
        }
    }

    public WatchingProgressEntry? TryGetEpisode(string site, string seriesId, string episodeId)
    {
        lock (_gate)
        {
            var hit = _entries.FirstOrDefault(e =>
                string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.EpisodeId, episodeId, StringComparison.OrdinalIgnoreCase));
            return hit is null ? null : Clone(hit);
        }
    }

    public void Save(WatchingProgressEntry entry, bool persistImmediately = false)
    {
        if (!TryNormalizeEntry(entry, out var normalized))
        {
            return;
        }

        List<WatchingProgressEntry>? snapshot = null;
        string? targetPath = null;
        long targetOwnerGeneration = 0;
        long targetRevision = 0;
        lock (_gate)
        {
            if (_isShutdown)
            {
                return;
            }


            normalized.UpdatedUtc = DateTime.UtcNow;
            _entries.RemoveAll(e =>
                string.Equals(e.Site, normalized.Site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, normalized.SeriesId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.EpisodeId, normalized.EpisodeId, StringComparison.OrdinalIgnoreCase));

            var existingSeriesIndex = _entries.FindIndex(e =>
                string.Equals(e.Site, normalized.Site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, normalized.SeriesId, StringComparison.OrdinalIgnoreCase));

            var existingEpisode = existingSeriesIndex >= 0 ? _entries[existingSeriesIndex] : null;
            if (existingEpisode is not null
                && !string.Equals(existingEpisode.EpisodeId, normalized.EpisodeId, StringComparison.OrdinalIgnoreCase)
                && (DateTime.UtcNow - existingEpisode.UpdatedUtc).TotalSeconds < 3.0)
            {

                normalized.UpdatedUtc = existingEpisode.UpdatedUtc.AddMilliseconds(-10);
                _entries.Insert(existingSeriesIndex + 1, normalized);
            }
            else
            {
                _entries.Insert(0, normalized);
            }

            _stateRevision++;
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }

            if (persistImmediately)
            {
                _persistPending = false;
                _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                snapshot = _entries.Select(Clone).ToList();
                targetPath = _path;
                targetOwnerGeneration = _ownerGeneration;
                targetRevision = _stateRevision;
            }
            else
            {
                SchedulePersistNoLock();
            }
        }

        if (snapshot is not null && targetPath is not null)
        {
            PersistImmediateSnapshot(snapshot, targetPath, targetOwnerGeneration, targetRevision);
        }
    }

    public void ClearAll()
    {


        ResetStore(DeleteCurrentOwnerArtifactsNoLock);
    }


    public void ClearAllAccounts()
    {
        ResetStore(DeleteAllWatchingProgressArtifactsNoLock);
    }

    private void ResetStore(Action deleteArtifacts)
    {
        lock (_persistGate)
        {
            lock (_gate)
            {
                _entries.Clear();
                _persistPending = false;
                _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _ownerGeneration++;
                _stateRevision++;
                deleteArtifacts();
            }
        }
    }


    public bool RemoveSeries(string site, string seriesId)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(seriesId))
        {
            return false;
        }

        List<WatchingProgressEntry>? snapshot = null;
        string? targetPath = null;
        long targetOwnerGeneration = 0;
        long targetRevision = 0;
        lock (_gate)
        {
            if (_isShutdown)
            {
                return false;
            }

            var removed = _entries.RemoveAll(e =>
                string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            _stateRevision++;
            _persistPending = false;
            _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            snapshot = _entries.Select(Clone).ToList();
            targetPath = _path;
            targetOwnerGeneration = _ownerGeneration;
            targetRevision = _stateRevision;
        }

        if (snapshot is not null && targetPath is not null)
        {
            PersistImmediateSnapshot(snapshot, targetPath, targetOwnerGeneration, targetRevision);
        }

        return true;
    }

    private void PersistImmediateSnapshot(
        List<WatchingProgressEntry> snapshot,
        string targetPath,
        long targetOwnerGeneration,
        long targetRevision)
    {
        lock (_persistGate)
        {
            lock (_gate)
            {
                if (_ownerGeneration != targetOwnerGeneration
                    || _stateRevision != targetRevision
                    || !string.Equals(_path, targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            PersistEntries(targetPath, snapshot);
        }
    }


    public void Shutdown()
    {
        List<WatchingProgressEntry>? snapshot = null;
        string? targetPath = null;
        lock (_gate)
        {
            if (_isShutdown)
            {
                return;
            }

            _isShutdown = true;
            try { SupabaseApiService.Instance.AuthStateChanged -= OnAuthStateChanged; } catch { }
            if (_persistPending)
            {
                _persistPending = false;
                snapshot = _entries.Select(Clone).ToList();
                targetPath = _path;
            }

            try { _persistTimer?.Dispose(); } catch { }
            _persistTimer = null;
        }

        if (snapshot is not null && targetPath is not null)
        {
            lock (_persistGate)
            {
                PersistEntries(targetPath, snapshot);
            }
        }
    }

    internal static void ShutdownIfInitialized()
    {
        if (_instance.IsValueCreated)
        {
            _instance.Value.Shutdown();
        }
    }

    internal static void DeleteWatchingProgressArtifacts(string path)
    {
        foreach (var candidate in new[] { path, path + ".bak", path + ".corrupt" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch
            {

            }
        }

        AtomicFileWriter.DeleteTransientFiles(path);
    }

    private void LoadNoLock()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            if (new FileInfo(_path).Length > MaxWatchingProgressFileBytes)
            {
                AppLogger.Warn("watching.progress", $"Progress file exceeds the {MaxWatchingProgressFileBytes} byte limit; skipping load.");
                return;
            }

            if (AtomicFileWriter.TryReadJson<List<WatchingProgressEntry>>(_path, null, out var list, out var recovered, MaxWatchingProgressFileBytes) && list is { Count: > 0 })
            {
                _entries = list
                    .Select(static entry => TryNormalizeEntry(entry, out var normalized) ? normalized : null)
                    .Where(static entry => entry is not null)
                    .Select(static entry => entry!)
                    .OrderByDescending(static entry => entry.UpdatedUtc)
                    .Take(MaxEntries)
                    .ToList();
                if (recovered)
                {
                    AppLogger.Info("watching.progress", "Recovered watching progress from .bak backup.");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("watching.progress", $"Load failed: {ex.Message}");
        }
    }

    private static void PersistEntries(string path, List<WatchingProgressEntry> entries)
    {
        try
        {
            AtomicFileWriter.WriteJsonAtomic(path, entries, JsonOptions, createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("watching.progress", $"Save failed: {ex.Message}");
        }
    }

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        var nextOwnerUserId = isLoggedIn ? SupabaseApiService.Instance.CurrentUserId : null;
        List<WatchingProgressEntry>? oldSnapshot = null;
        string? oldPath = null;
        lock (_gate)
        {
            if (_isShutdown || string.Equals(_activeOwnerUserId, nextOwnerUserId, StringComparison.Ordinal))
            {
                return;
            }

            if (_persistPending || _entries.Count > 0)
            {
                oldSnapshot = _entries.Select(Clone).ToList();
                oldPath = _path;
            }

            _persistPending = false;
            _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _ownerGeneration++;
            _stateRevision = 0;
            _entries = [];
            _activeOwnerUserId = nextOwnerUserId;
            _path = ResolveScopedPath(nextOwnerUserId);
            LoadNoLock();
        }

        if (oldSnapshot is not null && oldPath is not null)
        {
            lock (_persistGate)
            {
                PersistEntries(oldPath, oldSnapshot);
            }
        }
    }

    private static string ResolveScopedPath(string? userId)
    {
        var directory = Path.Combine(AppDataPaths.LocalApplicationData, "NF10");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, GetWatchingProgressStoreFileName(userId));
    }

    internal static string GetWatchingProgressStoreFileName(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return "watching_progress.local.json";
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.Trim().ToLowerInvariant()))).ToLowerInvariant();
        return $"watching_progress.{hash[..16]}.json";
    }

    private void MigrateLegacyAnonymousStoreIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(_activeOwnerUserId) || File.Exists(_path))
        {
            return;
        }

        var legacyPath = Path.Combine(AppDataPaths.LocalApplicationData, "NF10", "watching_progress.json");
        if (!File.Exists(legacyPath))
        {
            return;
        }

        _path = legacyPath;
        LoadNoLock();
        _path = ResolveScopedPath(null);
        if (_entries.Count > 0)
        {
            lock (_persistGate)
            {
                PersistEntries(_path, _entries);
            }
        }
        DeleteWatchingProgressArtifacts(legacyPath);
    }

    private void DeleteCurrentOwnerArtifactsNoLock()
    {
        DeleteWatchingProgressArtifacts(_path);
    }

    private void DeleteAllWatchingProgressArtifactsNoLock()
    {
        var directory = Path.GetDirectoryName(_path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            DeleteWatchingProgressArtifacts(_path);
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "watching_progress*"))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private void SchedulePersistNoLock()
    {
        if (_isShutdown)
        {
            return;
        }

        _persistPending = true;
        _persistTimer ??= new Timer(static state =>
        {
            ((WatchingProgressService)state!).FlushScheduledPersist();
        }, this, Timeout.Infinite, Timeout.Infinite);
        _persistTimer.Change(PersistDebounceMs, Timeout.Infinite);
    }

    private void FlushScheduledPersist()
    {
        List<WatchingProgressEntry>? snapshot = null;
        string? targetPath = null;
        long ownerGeneration = 0;
        long stateRevision = 0;
        lock (_gate)
        {
            if (_isShutdown || !_persistPending)
            {
                return;
            }

            _persistPending = false;
            snapshot = _entries.Select(Clone).ToList();
            targetPath = _path;
            ownerGeneration = _ownerGeneration;
            stateRevision = _stateRevision;
        }

        if (snapshot is not null && targetPath is not null)
        {
            lock (_persistGate)
            {
                lock (_gate)
                {
                    if (_isShutdown
                        || _ownerGeneration != ownerGeneration
                        || _stateRevision != stateRevision
                        || !string.Equals(_path, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                PersistEntries(targetPath, snapshot);
            }
        }
    }

    private static WatchingProgressEntry Clone(WatchingProgressEntry e) => new()
    {
        Site = e.Site,
        SeriesId = e.SeriesId,
        EpisodeId = e.EpisodeId,
        SeriesTitle = e.SeriesTitle,
        EpisodeTitle = e.EpisodeTitle,
        CoverUrl = e.CoverUrl,
        PageUrl = e.PageUrl,
        HasSubtitles = e.HasSubtitles,
        PositionSec = e.PositionSec,
        UpdatedUtc = e.UpdatedUtc,
    };

    internal static bool TryNormalizeEntry(WatchingProgressEntry? source, out WatchingProgressEntry normalized)
    {
        normalized = new WatchingProgressEntry();
        if (source is null)
        {
            return false;
        }

        var site = NormalizeRequired(source.Site, MaxSiteLength);
        var seriesId = NormalizeRequired(source.SeriesId, MaxSeriesIdLength);
        var episodeId = NormalizeRequired(source.EpisodeId, MaxEpisodeIdLength);
        if (site is null || seriesId is null || episodeId is null)
        {
            return false;
        }

        normalized = new WatchingProgressEntry
        {
            Site = site,
            SeriesId = seriesId,
            EpisodeId = episodeId,
            SeriesTitle = NormalizeOptional(source.SeriesTitle, MaxTitleLength),
            EpisodeTitle = NormalizeOptional(source.EpisodeTitle, MaxTitleLength),
            CoverUrl = NormalizeNullable(source.CoverUrl, MaxUrlLength),
            PageUrl = NormalizeNullable(source.PageUrl, MaxUrlLength),
            HasSubtitles = source.HasSubtitles,
            PositionSec = source.PositionSec is double position && double.IsFinite(position)
                ? Math.Clamp(position, 0, MaxPlaybackPositionSeconds)
                : null,
            UpdatedUtc = source.UpdatedUtc == default ? DateTime.UtcNow : source.UpdatedUtc,
        };
        return true;
    }

    private static string? NormalizeRequired(string? value, int maxLength)
    {
        var normalized = NormalizeOptional(value, maxLength);
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string NormalizeOptional(string? value, int maxLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        return normalized.Length <= maxLength ? normalized : string.Empty;
    }

    private static string? NormalizeNullable(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        return normalized.Length <= maxLength ? normalized : null;
    }
}
