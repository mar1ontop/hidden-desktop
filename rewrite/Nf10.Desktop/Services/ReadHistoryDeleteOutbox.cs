using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public static class ReadHistoryDeleteOutbox
{
    private const string TombstoneFileName = "read_history.deletes.json";
    private const int MaxTombstoneFileBytes = 16 * 1024 * 1024;
    private const int MaxSeriesEntries = 1000;
    private const int MaxChapterEntries = 10000;
    private const int MaxKeyLength = 2048;
    private const int MaxUploadAttemptsPerPass = 5;
    private const int InitialBackoffMs = 2000;
    private const int MaxBackoffMs = 16000;
    private const int WaitPollMs = 50;

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim WorkerGate = new(1, 1);
    private static int _activeWorkers;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private sealed class DeleteTombstone
    {
        public DateTime? ClearAllUtc { get; set; }
        public string? ClearOwnerUserId { get; set; }
        public List<OwnerClearEntry> Clears { get; set; } = new();
        public List<SeriesDeleteEntry> Series { get; set; } = new();
        public List<ChapterDeleteEntry> Chapters { get; set; } = new();
    }

    private sealed class OwnerClearEntry
    {
        public string OwnerUserId { get; set; } = string.Empty;
        public DateTime ClearAllUtc { get; set; }
    }

    private sealed class SeriesDeleteEntry
    {
        public string Key { get; set; } = string.Empty;
        public DateTime RecordedUtc { get; set; }
        public string? OwnerUserId { get; set; }
    }

    private sealed class ChapterDeleteEntry
    {
        public string Site { get; set; } = string.Empty;
        public string MangaId { get; set; } = string.Empty;
        public string ChapterId { get; set; } = string.Empty;
        public DateTime RecordedUtc { get; set; }
        public string? OwnerUserId { get; set; }
    }

    private sealed class UploadSnapshot
    {
        public DateTime? ClearAllUtc { get; set; }
        public string? ClearOwnerUserId { get; set; }
        public List<SeriesDeleteEntry> Series { get; set; } = new();
        public List<ChapterDeleteEntry> Chapters { get; set; } = new();
    }

    private sealed class UploadResult
    {
        public bool ClearSucceeded;
        public HashSet<string> SeriesKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ChapterKeys { get; } = new(StringComparer.Ordinal);
    }

    static ReadHistoryDeleteOutbox()
    {
        try
        {
            SupabaseApiService.Instance.AuthStateChanged += static isLoggedIn =>
            {
                if (isLoggedIn)
                {
                    KickWorker();
                }
            };
            ConnectivityService.Instance.ConnectionStatusChanged += static (_, isOnline) =>
            {
                if (isOnline)
                {
                    KickWorker();
                }
            };
            OfflineSessionPolicy.LocalOnlyModeChanged += static enabled =>
            {
                if (!enabled)
                {
                    KickWorker();
                }
            };
        }
        catch (Exception ex)
        {
            AppLogger.Warn("history.outbox", $"Delete-outbox resume triggers unavailable: {ex.Message}");
        }
    }


    public static void RecordClearAll()
    {
        try
        {
            var now = DateTime.UtcNow;
            var owner = NormalizeOwner(SupabaseApiService.Instance.CurrentUserId);
            if (owner is null)
            {
                return;
            }

            lock (Gate)
            {
                var tombstone = ReadTombstoneLocked();
                var existing = tombstone.Clears.FirstOrDefault(entry =>
                    string.Equals(entry.OwnerUserId, owner, StringComparison.Ordinal));
                if (existing is null)
                {
                    tombstone.Clears.Add(new OwnerClearEntry
                    {
                        OwnerUserId = owner,
                        ClearAllUtc = now,
                    });
                }
                else
                {
                    existing.ClearAllUtc = now;
                }

                tombstone.Series.RemoveAll(entry =>
                    string.Equals(entry.OwnerUserId, owner, StringComparison.Ordinal));
                WriteTombstoneLocked(tombstone);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("history.outbox", "RecordClearAll failed.", ex);
        }

        KickWorker();
    }


    public static void RecordSeriesDelete(string seriesKey)
    {
        try
        {
            var key = seriesKey?.Trim();
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength)
            {
                return;
            }

            var owner = NormalizeOwner(SupabaseApiService.Instance.CurrentUserId);
            if (owner is null)
            {
                return;
            }

            lock (Gate)
            {
                var tombstone = ReadTombstoneLocked();
                tombstone.Series.RemoveAll(entry =>
                    string.Equals(entry.OwnerUserId, owner, StringComparison.Ordinal) && string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase));
                if (tombstone.Series.Count >= MaxSeriesEntries)
                {
                    tombstone.Series.RemoveAt(0);
                    AppLogger.Warn("history.outbox", $"Delete tombstone is full ({MaxSeriesEntries} entries); evicted the oldest entry.");
                }

                tombstone.Series.Add(new SeriesDeleteEntry
                {
                    Key = key,
                    RecordedUtc = DateTime.UtcNow,
                    OwnerUserId = owner,
                });
                WriteTombstoneLocked(tombstone);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("history.outbox", "RecordSeriesDelete failed.", ex);
        }

        KickWorker();
    }

    public static bool RecordChapterDeletes(string site, string mangaId, IEnumerable<string> chapterIds, DateTime clearedAtUtc, string ownerUserId)
    {
        var normalizedSite = site?.Trim();
        var normalizedManga = mangaId?.Trim();
        var owner = NormalizeOwner(ownerUserId);
        var ids = chapterIds?.Where(id => !string.IsNullOrWhiteSpace(id) && id.Trim().Length <= 256)
            .Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(normalizedSite) || normalizedSite.Length > 64
            || string.IsNullOrWhiteSpace(normalizedManga) || normalizedManga.Length > 256
            || owner is null || ids.Length == 0) return false;

        try
        {
            var persisted = false;
            lock (Gate)
            {
                var tombstone = ReadTombstoneLocked();
                var missing = ids.Count(id => !tombstone.Chapters.Any(entry =>
                    string.Equals(entry.OwnerUserId, owner, StringComparison.Ordinal)
                    && string.Equals(entry.Site, normalizedSite, StringComparison.Ordinal)
                    && string.Equals(entry.MangaId, normalizedManga, StringComparison.Ordinal)
                    && string.Equals(entry.ChapterId, id, StringComparison.Ordinal)));
                if (tombstone.Chapters.Count + missing > MaxChapterEntries)
                {
                    AppLogger.Error("history.outbox", $"Chapter-delete outbox is full ({MaxChapterEntries} entries); unread action was not durably queued.");
                    return false;
                }
                foreach (var id in ids)
                {
                    var existing = tombstone.Chapters.FirstOrDefault(entry =>
                        string.Equals(entry.OwnerUserId, owner, StringComparison.Ordinal)
                        && string.Equals(entry.Site, normalizedSite, StringComparison.Ordinal)
                        && string.Equals(entry.MangaId, normalizedManga, StringComparison.Ordinal)
                        && string.Equals(entry.ChapterId, id, StringComparison.Ordinal));
                    if (existing is not null)
                    {
                        if (clearedAtUtc > existing.RecordedUtc) existing.RecordedUtc = clearedAtUtc;
                        continue;
                    }
                    tombstone.Chapters.Add(new ChapterDeleteEntry
                    {
                        Site = normalizedSite, MangaId = normalizedManga, ChapterId = id,
                        RecordedUtc = clearedAtUtc, OwnerUserId = owner,
                    });
                }
                persisted = WriteTombstoneLocked(tombstone);
            }
            if (!persisted) return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("history.outbox", "RecordChapterDeletes failed.", ex);
            return false;
        }
        KickWorker();
        return true;
    }


    public static async Task WaitForPendingAsync(TimeSpan timeout)
    {
        if (HasPending && Volatile.Read(ref _activeWorkers) == 0)
        {
            KickWorker();
        }

        if (!HasPending || Volatile.Read(ref _activeWorkers) == 0 || timeout <= TimeSpan.Zero)
        {
            return;
        }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (HasPending && Volatile.Read(ref _activeWorkers) != 0)
            {
                await Task.Delay(WaitPollMs, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }


    public static DateTime? GetLastClearUtc(string? userId)
    {
        var owner = NormalizeOwner(userId);
        if (owner is null)
        {
            return null;
        }

        try
        {
            lock (Gate)
            {
                var tombstone = ReadTombstoneLocked();
                return ClearUtcForOwner(tombstone.Clears.Select(entry => (entry.OwnerUserId, entry.ClearAllUtc)), owner);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("history.outbox", $"GetLastClearUtc failed: {ex.Message}");
            return null;
        }
    }

    internal static DateTime? ClearUtcForOwner(
        IEnumerable<(string OwnerId, DateTime ClearUtc)> clears,
        string? ownerId)
    {
        var owner = NormalizeOwner(ownerId);
        if (owner is null)
        {
            return null;
        }

        DateTime? latest = null;
        foreach (var clear in clears)
        {
            if (!string.Equals(clear.OwnerId, owner, StringComparison.Ordinal))
            {
                continue;
            }

            if (latest is null || clear.ClearUtc > latest.Value)
            {
                latest = clear.ClearUtc;
            }
        }

        return latest;
    }

    internal static bool SeriesDeleteWasUploaded(
        string? entryOwnerId,
        string entryKey,
        DateTime entryRecordedUtc,
        string? uploadedOwnerId,
        string uploadedKey,
        DateTime uploadedCutoff)
    {
        return string.Equals(entryOwnerId, uploadedOwnerId, StringComparison.Ordinal)
            && string.Equals(entryKey, uploadedKey, StringComparison.OrdinalIgnoreCase)
            && entryRecordedUtc <= uploadedCutoff;
    }


    public static bool HasPending
    {
        get
        {
            try
            {
                lock (Gate)
                {
                    var tombstone = ReadTombstoneLocked();
                    return tombstone.Clears.Count > 0 || tombstone.Series.Count > 0 || tombstone.Chapters.Count > 0;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("history.outbox", $"HasPending check failed: {ex.Message}");
                return false;
            }
        }
    }

    private static void KickWorker()
    {
        try
        {
            _ = ProcessPassAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("history.outbox", $"Delete-outbox kick failed: {ex.Message}");
        }
    }

    private static async Task ProcessPassAsync()
    {


        Interlocked.Increment(ref _activeWorkers);
        try
        {
            await WorkerGate.WaitAsync().ConfigureAwait(false);
            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    if (!await CanAttemptUploadAsync().ConfigureAwait(false))
                    {
                        return;
                    }


                    var owner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
                    if (owner is null)
                    {
                        return;
                    }

                    var snapshot = TakeRunnableSnapshot(owner.Value.UserId);
                    if (snapshot is null)
                    {
                        return;
                    }

                    var succeeded = await UploadSnapshotAsync(snapshot, owner.Value).ConfigureAwait(false);
                    RemoveUploadedLocked(snapshot, succeeded);

                    if ((!snapshot.ClearAllUtc.HasValue || succeeded.ClearSucceeded)
                        && succeeded.SeriesKeys.Count == snapshot.Series.Count
                        && succeeded.ChapterKeys.Count == snapshot.Chapters.Count)
                    {
                        return;
                    }

                    if (attempt >= MaxUploadAttemptsPerPass)
                    {
                        AppLogger.Warn("history.outbox", "Delete upload attempts exhausted for this pass; tombstone kept for a later retry.");
                        return;
                    }

                    if (!await DelayForRetryAsync(ComputeBackoffDelay(attempt)).ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }
            finally
            {
                WorkerGate.Release();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("history.outbox", "Delete-outbox worker pass failed.", ex);
        }
        finally
        {
            Interlocked.Decrement(ref _activeWorkers);
        }
    }

    private static async Task<bool> CanAttemptUploadAsync()
    {
        try
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                return false;
            }

            if (!SupabaseApiService.Instance.HasRefreshableSession())
            {
                return false;
            }

            return await ConnectivityService.Instance.IsInternetAvailableAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("history.outbox", $"Upload precondition check failed: {ex.Message}");
            return false;
        }
    }

    private static UploadSnapshot? TakeRunnableSnapshot(string currentUserId)
    {
        lock (Gate)
        {
            var tombstone = ReadTombstoneLocked();
            var snapshot = new UploadSnapshot();
            var ownedClear = tombstone.Clears.FirstOrDefault(entry =>
                string.Equals(entry.OwnerUserId, currentUserId, StringComparison.Ordinal));
            if (ownedClear is not null)
            {
                snapshot.ClearAllUtc = ownedClear.ClearAllUtc;
                snapshot.ClearOwnerUserId = ownedClear.OwnerUserId;
            }

            var droppedInvalid = tombstone.Clears.RemoveAll(entry =>
                string.IsNullOrWhiteSpace(entry.OwnerUserId)) > 0;

            foreach (var entry in tombstone.Series)
            {
                if (entry.OwnerUserId is null)
                {
                    droppedInvalid = true;
                    continue;
                }

                if (!string.Equals(entry.OwnerUserId, currentUserId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!TrySplitSeriesKey(entry.Key, out _, out _))
                {
                    droppedInvalid = true;
                    continue;
                }

                snapshot.Series.Add(entry);
            }

            foreach (var entry in tombstone.Chapters)
            {
                if (!string.Equals(entry.OwnerUserId, currentUserId, StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(entry.Site) || entry.Site.Length > 64
                    || string.IsNullOrWhiteSpace(entry.MangaId) || entry.MangaId.Length > 256
                    || string.IsNullOrWhiteSpace(entry.ChapterId) || entry.ChapterId.Length > 256
                    || entry.RecordedUtc == default)
                {
                    droppedInvalid = true;
                    continue;
                }
                snapshot.Chapters.Add(entry);
            }

            if (droppedInvalid)
            {

                tombstone.Series.RemoveAll(entry => entry.OwnerUserId is null
                    || !TrySplitSeriesKey(entry.Key, out _, out _));
                tombstone.Chapters.RemoveAll(entry => entry.OwnerUserId is null
                    || string.IsNullOrWhiteSpace(entry.Site) || string.IsNullOrWhiteSpace(entry.MangaId)
                    || string.IsNullOrWhiteSpace(entry.ChapterId));
                WriteTombstoneLocked(tombstone);
                AppLogger.Warn("history.outbox", "Dropped unattributable or malformed deletes from the tombstone.");
            }

            if (snapshot.ClearAllUtc is null && snapshot.Series.Count == 0 && snapshot.Chapters.Count == 0)
            {
                return null;
            }

            return snapshot;
        }
    }

    private static async Task<UploadResult> UploadSnapshotAsync(
        UploadSnapshot snapshot,
        SupabaseApiService.ReadHistoryWorkOwner owner)
    {
        var result = new UploadResult();
        if (snapshot.ClearAllUtc.HasValue)
        {
            try
            {
                if (await SupabaseApiService.Instance.ClearAllReadHistoryAsync(owner).ConfigureAwait(false))
                {
                    result.ClearSucceeded = true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("history.outbox", $"Clear-all upload failed: {ex.Message}");
            }
        }

        foreach (var entry in snapshot.Series)
        {
            if (!TrySplitSeriesKey(entry.Key, out var site, out var mangaId))
            {
                continue;
            }

            try
            {
                if (await SupabaseApiService.Instance.DeleteReadHistoryAsync(site, mangaId, owner).ConfigureAwait(false))
                {
                    result.SeriesKeys.Add(entry.Key);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("history.outbox", $"Series-delete upload failed for '{entry.Key}': {ex.Message}");
            }
        }

        foreach (var group in snapshot.Chapters.GroupBy(entry =>
            (entry.Site, entry.MangaId, entry.RecordedUtc)))
        {
            var entries = group.ToArray();
            try
            {
                if (await SupabaseApiService.Instance.DeleteReadHistoryChaptersAsync(
                    entries[0].Site, entries[0].MangaId, entries.Select(entry => entry.ChapterId).ToArray(),
                    owner, entries[0].RecordedUtc).ConfigureAwait(false))
                {
                    foreach (var entry in entries) result.ChapterKeys.Add(ChapterEntryKey(entry));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("history.outbox", $"Chapter-delete upload failed for '{entries[0].Site}|{entries[0].MangaId}': {ex.Message}");
            }
        }

        return result;
    }

    private static void RemoveUploadedLocked(UploadSnapshot snapshot, UploadResult result)
    {
        lock (Gate)
        {
            var tombstone = ReadTombstoneLocked();
            var changed = false;
            if (result.ClearSucceeded
                && snapshot.ClearAllUtc.HasValue
                && !string.IsNullOrWhiteSpace(snapshot.ClearOwnerUserId))
            {
                var beforeClears = tombstone.Clears.Count;
                tombstone.Clears.RemoveAll(entry =>
                    string.Equals(entry.OwnerUserId, snapshot.ClearOwnerUserId, StringComparison.Ordinal)
                    && entry.ClearAllUtc == snapshot.ClearAllUtc);
                changed = tombstone.Clears.Count != beforeClears;
            }

            if (result.SeriesKeys.Count > 0)
            {
                var cutoffs = new Dictionary<string, (string? OwnerId, string Key, DateTime Cutoff)>(StringComparer.Ordinal);
                foreach (var entry in snapshot.Series)
                {
                    if (!result.SeriesKeys.Contains(entry.Key))
                    {
                        continue;
                    }

                    var cutoffKey = SeriesCutoffKey(entry.OwnerUserId, entry.Key);
                    if (!cutoffs.TryGetValue(cutoffKey, out var existing) || entry.RecordedUtc > existing.Cutoff)
                    {
                        cutoffs[cutoffKey] = (entry.OwnerUserId, entry.Key, entry.RecordedUtc);
                    }
                }

                var before = tombstone.Series.Count;
                tombstone.Series.RemoveAll(entry =>
                    cutoffs.TryGetValue(SeriesCutoffKey(entry.OwnerUserId, entry.Key), out var uploaded)
                    && SeriesDeleteWasUploaded(
                        entry.OwnerUserId,
                        entry.Key,
                        entry.RecordedUtc,
                        uploaded.OwnerId,
                        uploaded.Key,
                        uploaded.Cutoff));
                changed |= tombstone.Series.Count != before;
            }

            if (result.ChapterKeys.Count > 0)
            {
                var uploaded = snapshot.Chapters.Where(entry => result.ChapterKeys.Contains(ChapterEntryKey(entry))).ToArray();
                var cutoffs = uploaded.ToDictionary(ChapterEntryKey, entry => entry.RecordedUtc, StringComparer.Ordinal);
                var before = tombstone.Chapters.Count;
                tombstone.Chapters.RemoveAll(entry => cutoffs.TryGetValue(ChapterEntryKey(entry), out var cutoff)
                    && entry.RecordedUtc <= cutoff);
                changed |= tombstone.Chapters.Count != before;
            }

            if (changed)
            {
                WriteTombstoneLocked(tombstone);
            }
        }
    }

    private static bool TrySplitSeriesKey(string? key, out string site, out string mangaId)
    {
        site = string.Empty;
        mangaId = string.Empty;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var separator = key.IndexOf('|');
        if (separator <= 0 || separator >= key.Length - 1)
        {
            return false;
        }

        site = key.Substring(0, separator).Trim();
        mangaId = key.Substring(separator + 1).Trim();
        return !string.IsNullOrWhiteSpace(site) && !string.IsNullOrWhiteSpace(mangaId);
    }

    private static TimeSpan ComputeBackoffDelay(int attempt) =>
        TimeSpan.FromMilliseconds(
            Math.Min(MaxBackoffMs, InitialBackoffMs * (1 << Math.Min(attempt - 1, 4)))
            + Random.Shared.Next(0, 250));

    private static async Task<bool> DelayForRetryAsync(TimeSpan delay)
    {
        using var cts = new CancellationTokenSource();
        Action<bool> cancelOnAccountChange = _ =>
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };
        EventHandler cancelOnShutdown = (_, _) =>
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        try
        {
            SupabaseApiService.Instance.AuthStateChanged += cancelOnAccountChange;
            if (dispatcher is not null)
            {
                dispatcher.ShutdownStarted += cancelOnShutdown;
            }

            await Task.Delay(delay, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            try { SupabaseApiService.Instance.AuthStateChanged -= cancelOnAccountChange; } catch { }
            if (dispatcher is not null)
            {
                try { dispatcher.ShutdownStarted -= cancelOnShutdown; } catch { }
            }
        }

        if (App.ApplicationExitRequested
            || (dispatcher is not null && (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)))
        {
            return false;
        }

        return true;
    }

    private static string GetTombstonePath()
    {
        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        return Path.Combine(ProjectPaths.DataDirectory(root), TombstoneFileName);
    }

    private static DeleteTombstone ReadTombstoneLocked()
    {
        try
        {
            var path = GetTombstonePath();
            if (!File.Exists(path))
            {
                return new DeleteTombstone();
            }

            if (!AtomicFileWriter.TryReadJson<DeleteTombstone>(path, JsonOptions, out var tombstone, out var readError, MaxTombstoneFileBytes)
                || tombstone is null)
            {
                AppLogger.Error("history.outbox", $"Delete tombstone could not be read and was not resumed: {readError}");
                return new DeleteTombstone();
            }

            tombstone.Series ??= new List<SeriesDeleteEntry>();
            tombstone.Chapters ??= new List<ChapterDeleteEntry>();
            tombstone.Clears ??= new List<OwnerClearEntry>();
            FoldLegacyClear(tombstone);
            tombstone.Series.RemoveAll(entry =>
                string.IsNullOrWhiteSpace(entry?.Key) || entry.Key.Length > MaxKeyLength);
            if (tombstone.Series.Count > MaxSeriesEntries)
            {
                tombstone.Series = tombstone.Series.TakeLast(MaxSeriesEntries).ToList();
            }
            tombstone.Chapters.RemoveAll(entry => entry is null || string.IsNullOrWhiteSpace(entry.OwnerUserId)
                || string.IsNullOrWhiteSpace(entry.Site) || string.IsNullOrWhiteSpace(entry.MangaId)
                || string.IsNullOrWhiteSpace(entry.ChapterId)
                || entry.Site.Length > 64 || entry.MangaId.Length > 256 || entry.ChapterId.Length > 256
                || entry.RecordedUtc == default);
            if (tombstone.Chapters.Count > MaxChapterEntries)
                tombstone.Chapters = tombstone.Chapters.TakeLast(MaxChapterEntries).ToList();

            tombstone.ClearOwnerUserId = NormalizeOwner(tombstone.ClearOwnerUserId);
            return tombstone;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("history.outbox", $"Delete tombstone read failed: {ex.Message}");
            return new DeleteTombstone();
        }
    }

    private static bool WriteTombstoneLocked(DeleteTombstone tombstone)
    {
        try
        {
            AtomicFileWriter.WriteJsonAtomic(GetTombstonePath(), tombstone, JsonOptions, createBackup: true);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("history.outbox", "Delete tombstone write failed.", ex);
            return false;
        }
    }

    private static string? NormalizeOwner(string? owner) =>
        string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();

    private static void FoldLegacyClear(DeleteTombstone tombstone)
    {
        if (!tombstone.ClearAllUtc.HasValue)
        {
            tombstone.ClearOwnerUserId = null;
            return;
        }

        var owner = NormalizeOwner(tombstone.ClearOwnerUserId);
        if (owner is not null)
        {
            var when = tombstone.ClearAllUtc.Value;
            var existing = tombstone.Clears.FirstOrDefault(entry =>
                string.Equals(entry.OwnerUserId, owner, StringComparison.Ordinal));
            if (existing is null)
            {
                tombstone.Clears.Add(new OwnerClearEntry
                {
                    OwnerUserId = owner,
                    ClearAllUtc = when,
                });
            }
            else if (when > existing.ClearAllUtc)
            {
                existing.ClearAllUtc = when;
            }
        }

        tombstone.ClearAllUtc = null;
        tombstone.ClearOwnerUserId = null;
    }

    private static string SeriesCutoffKey(string? ownerId, string key) =>
        (ownerId ?? string.Empty) + "\n" + key.ToLowerInvariant();

    private static string ChapterEntryKey(ChapterDeleteEntry entry)
    {
        static string Part(string value) => value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + value;
        return Part(entry.OwnerUserId ?? string.Empty) + Part(entry.Site) + Part(entry.MangaId) + Part(entry.ChapterId);
    }
}
