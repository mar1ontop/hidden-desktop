using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;


public sealed class ReadingProgressService
{
    public sealed class ProgressEntry
    {
        public string ChapterId { get; set; } = string.Empty;

        public int PageIndex { get; set; }

        public double PageFraction { get; set; }

        public int PageCount { get; set; }


        public double ChapterScrollFraction { get; set; }
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const int MaxProgressEntries = 2_000;
    private const int MaxSiteLength = 96;
    private const int MaxSeriesIdLength = 1_024;
    private const int MaxChapterIdLength = 1_024;
    private const int MaxPageCount = 1_000_000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Lazy<ReadingProgressService> InstanceLazy = new(() => new ReadingProgressService());
    public static ReadingProgressService Instance => InstanceLazy.Value;

    private readonly object _gate = new();
    private readonly object _persistGate = new();
    private string _path = string.Empty;
    private string? _activeOwnerUserId;
    private Dictionary<string, ProgressEntry>? _cache;
    private Timer? _persistTimer;
    private bool _persistPending;
    private bool _isShutdown;
    private long _ownerGeneration;
    private const int PersistDebounceMs = 750;

    private ReadingProgressService()
    {
        _activeOwnerUserId = SupabaseApiService.Instance.CurrentUserId;
        _path = ResolveScopedPath(_activeOwnerUserId);
        MigrateLegacyAnonymousStoreIfNeeded();
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
    }

    public Task WarmCacheAsync(CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                EnsureLoadedNoLock();
            }
        }, cancellationToken);

    public ProgressEntry? TryGet(string site, string mangaId)
    {
        var key = BuildKey(site, mangaId);
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        lock (_gate)
        {
            EnsureLoadedNoLock();
            if (_cache is null)
            {
                return null;
            }

            if (!_cache.TryGetValue(key, out var entry) || entry is null)
            {

                var underscore = BuildKey(site, mangaId, pipe: false);
                if (string.IsNullOrWhiteSpace(underscore) || !_cache.TryGetValue(underscore, out entry) || entry is null)
                {
                    return null;
                }
            }

            if (string.IsNullOrWhiteSpace(entry.ChapterId))
            {
                return null;
            }

            return Clone(entry);
        }
    }

    public void Save(
        string site,
        string mangaId,
        string chapterId,
        int pageIndex,
        double pageFraction,
        int pageCount = 0,
        double chapterScrollFraction = 0)
    {
        var key = BuildKey(site, mangaId);
        if (string.IsNullOrWhiteSpace(key)
            || !TryNormalizeProgressEntry(new ProgressEntry
            {
                ChapterId = chapterId,
                PageIndex = pageIndex,
                PageFraction = pageFraction,
                PageCount = pageCount,
                ChapterScrollFraction = chapterScrollFraction,
            }, out var normalized))
        {
            return;
        }

        lock (_gate)
        {
            EnsureLoadedNoLock();
            _cache ??= new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase);
            normalized.UpdatedAtUtc = DateTime.UtcNow;
            _cache[key] = normalized;
            TrimCacheNoLock();
            SchedulePersistNoLock();
        }
    }

    public void Clear(string site, string mangaId)
    {
        var key = BuildKey(site, mangaId);
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_gate)
        {
            EnsureLoadedNoLock();
            if (_cache is null)
            {
                return;
            }

            var removed = _cache.Remove(key);
            var underscore = BuildKey(site, mangaId, pipe: false);
            if (!string.IsNullOrWhiteSpace(underscore))
            {
                removed |= _cache.Remove(underscore);
            }

            if (removed)
            {
                SchedulePersistNoLock();
            }
        }
    }


    public void ClearAll()
    {


        ResetStore(() => DeleteReadingProgressArtifacts(_path));
    }

    public void ClearAllAccounts()
    {
        ResetStore(DeleteAllProgressArtifactsNoLock);
    }

    private void ResetStore(Action deleteArtifacts)
    {
        lock (_persistGate)
        {
            lock (_gate)
            {
                _cache = new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase);
                _persistPending = false;
                _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _ownerGeneration++;
                deleteArtifacts();
            }
        }
    }

    internal static void DeleteReadingProgressArtifacts(string path)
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


    public void Shutdown()
    {
        Dictionary<string, ProgressEntry>? snapshot = null;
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
                snapshot = CreateSnapshotNoLock();
                targetPath = _path;
            }

            try { _persistTimer?.Dispose(); } catch { }
            _persistTimer = null;
        }

        if (snapshot is not null && targetPath is not null)
        {
            lock (_persistGate)
            {
                PersistSnapshot(targetPath, snapshot);
            }
        }
    }

    internal static void ShutdownIfInitialized()
    {
        if (InstanceLazy.IsValueCreated)
        {
            InstanceLazy.Value.Shutdown();
        }
    }

    private void EnsureLoadedNoLock()
    {
        if (_cache is not null)
        {
            return;
        }

        _cache = new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = _path;
            if (!File.Exists(path))
            {
                return;
            }


            if (!IsReadingProgressFileSizeWithinLimit(new FileInfo(path).Length))
            {
                AppLogger.Warn("reading.progress", $"Progress file exceeds the {MaxFileBytes} byte limit; skipping load.");
                return;
            }

            if (!AtomicFileWriter.TryReadJson<Dictionary<string, ProgressEntry>>(path, JsonOptions, out var parsed, out var recovered, MaxFileBytes) || parsed is null)
            {
                return;
            }

            if (recovered)
            {
                AppLogger.Info("reading.progress", "Recovered reading progress from .bak backup.");
            }

            foreach (var kv in parsed)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)
                    || kv.Key.Length > MaxSiteLength + MaxSeriesIdLength + 1
                    || kv.Value is null
                    || !TryNormalizeProgressEntry(kv.Value, out var normalized))
                {
                    continue;
                }

                _cache[kv.Key.Trim()] = normalized;
            }
            TrimCacheNoLock();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reading.progress", $"Failed to load reading progress: {ex.Message}");
        }
    }

    internal static bool IsReadingProgressFileSizeWithinLimit(long length) =>
        length is >= 0 and <= MaxFileBytes;

    private void SchedulePersistNoLock()
    {
        if (_isShutdown)
        {
            return;
        }

        _persistPending = true;
        _persistTimer ??= new Timer(static state =>
        {
            ((ReadingProgressService)state!).FlushScheduledPersist();
        }, this, Timeout.Infinite, Timeout.Infinite);
        _persistTimer.Change(PersistDebounceMs, Timeout.Infinite);
    }


    public void Flush()
    {
        Dictionary<string, ProgressEntry>? snapshot = null;
        string? targetPath = null;
        long ownerGeneration = 0;
        lock (_gate)
        {
            if (_isShutdown || !_persistPending)
            {
                return;
            }

            _persistPending = false;
            try { _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            snapshot = CreateSnapshotNoLock();
            targetPath = _path;
            ownerGeneration = _ownerGeneration;
        }

        if (snapshot is not null && targetPath is not null)
        {
            lock (_persistGate)
            {
                lock (_gate)
                {
                    if (_isShutdown
                        || _ownerGeneration != ownerGeneration
                        || !string.Equals(_path, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                PersistSnapshot(targetPath, snapshot);
            }
        }
    }

    private void FlushScheduledPersist()
    {
        Dictionary<string, ProgressEntry>? snapshot = null;
        string? targetPath = null;
        long ownerGeneration = 0;
        lock (_gate)
        {
            if (_isShutdown || !_persistPending)
            {
                return;
            }

            _persistPending = false;
            snapshot = CreateSnapshotNoLock();
            targetPath = _path;
            ownerGeneration = _ownerGeneration;
        }

        if (snapshot is not null && targetPath is not null)
        {
            lock (_persistGate)
            {
                lock (_gate)
                {
                    if (_isShutdown
                        || _ownerGeneration != ownerGeneration
                        || !string.Equals(_path, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                PersistSnapshot(targetPath, snapshot);
            }
        }
    }

    private Dictionary<string, ProgressEntry> CreateSnapshotNoLock()
    {
        var source = _cache ?? new Dictionary<string, ProgressEntry>(StringComparer.OrdinalIgnoreCase);
        return source.ToDictionary(
            static pair => pair.Key,
            static pair => Clone(pair.Value),
            StringComparer.OrdinalIgnoreCase);
    }

    private void TrimCacheNoLock()
    {
        if (_cache is null || _cache.Count <= MaxProgressEntries)
        {
            return;
        }

        foreach (var key in _cache
                     .OrderBy(static pair => pair.Value.UpdatedAtUtc)
                     .Take(_cache.Count - MaxProgressEntries)
                     .Select(static pair => pair.Key)
                     .ToList())
        {
            _cache.Remove(key);
        }
    }

    private static void PersistSnapshot(string path, Dictionary<string, ProgressEntry> snapshot)
    {
        try
        {
            AtomicFileWriter.WriteJsonAtomic(path, snapshot, JsonOptions, createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reading.progress", $"Failed to save reading progress: {ex.Message}");
        }
    }

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        var nextOwnerUserId = isLoggedIn ? SupabaseApiService.Instance.CurrentUserId : null;
        Dictionary<string, ProgressEntry>? oldSnapshot = null;
        string? oldPath = null;
        lock (_gate)
        {
            if (_isShutdown || string.Equals(_activeOwnerUserId, nextOwnerUserId, StringComparison.Ordinal))
            {
                return;
            }

            if (_cache is not null && (_persistPending || _cache.Count > 0))
            {
                oldSnapshot = CreateSnapshotNoLock();
                oldPath = _path;
            }

            _persistPending = false;
            _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _ownerGeneration++;
            _cache = null;
            _activeOwnerUserId = nextOwnerUserId;
            _path = ResolveScopedPath(nextOwnerUserId);
        }

        if (oldSnapshot is not null && oldPath is not null)
        {
            lock (_persistGate)
            {
                PersistSnapshot(oldPath, oldSnapshot);
            }
        }
    }

    private static string ResolveScopedPath(string? userId)
    {
        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        var directory = ProjectPaths.DataDirectory(root);
        return Path.Combine(directory, GetProgressStoreFileName(userId));
    }

    internal static string GetProgressStoreFileName(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return "reading_progress.local.json";
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.Trim().ToLowerInvariant()))).ToLowerInvariant();
        return $"reading_progress.{hash[..16]}.json";
    }

    private void MigrateLegacyAnonymousStoreIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(_activeOwnerUserId) || File.Exists(_path))
        {
            return;
        }

        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        var legacyPath = ProjectPaths.ReadingProgressPath(root);
        if (!File.Exists(legacyPath))
        {
            return;
        }

        _path = legacyPath;
        EnsureLoadedNoLock();
        _path = ResolveScopedPath(null);
        if (_cache is not null)
        {
            PersistSnapshot(_path, CreateSnapshotNoLock());
        }
        DeleteReadingProgressArtifacts(legacyPath);
    }

    private void DeleteAllProgressArtifactsNoLock()
    {
        var directory = Path.GetDirectoryName(_path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            DeleteReadingProgressArtifacts(_path);
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "reading_progress*"))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static string BuildKey(string site, string mangaId, bool pipe = true)
    {
        var s = (site ?? string.Empty).Trim();
        var id = (mangaId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(s)
            || string.IsNullOrWhiteSpace(id)
            || s.Length > MaxSiteLength
            || id.Length > MaxSeriesIdLength)
        {
            return string.Empty;
        }

        return pipe ? $"{s}|{id}" : $"{s}_{id}";
    }

    internal static bool TryNormalizeProgressEntry(ProgressEntry? source, out ProgressEntry normalized)
    {
        normalized = new ProgressEntry();
        if (source is null)
        {
            return false;
        }

        var chapterId = (source.ChapterId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(chapterId) || chapterId.Length > MaxChapterIdLength)
        {
            return false;
        }

        normalized = new ProgressEntry
        {
            ChapterId = chapterId,
            PageIndex = Math.Clamp(source.PageIndex, 0, MaxPageCount),
            PageFraction = double.IsFinite(source.PageFraction) ? Math.Clamp(source.PageFraction, 0, 1) : 0,
            PageCount = Math.Clamp(source.PageCount, 0, MaxPageCount),
            ChapterScrollFraction = double.IsFinite(source.ChapterScrollFraction)
                ? Math.Clamp(source.ChapterScrollFraction, 0, 1)
                : 0,
            UpdatedAtUtc = source.UpdatedAtUtc == default ? DateTime.UtcNow : source.UpdatedAtUtc,
        };
        return true;
    }

    private static ProgressEntry Clone(ProgressEntry e) => new()
    {
        ChapterId = e.ChapterId,
        PageIndex = e.PageIndex,
        PageFraction = e.PageFraction,
        PageCount = e.PageCount,
        ChapterScrollFraction = e.ChapterScrollFraction,
        UpdatedAtUtc = e.UpdatedAtUtc,
    };
}
