using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;

public sealed class OfflineSyncQueue
{
    private static readonly Lazy<OfflineSyncQueue> _instance = new(() => new OfflineSyncQueue());
    public static OfflineSyncQueue Instance => _instance.Value;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SemaphoreSlim _readHistoryMutationGate = new(1, 1);
    private readonly object _pendingCountRefreshGate = new();
    private int _isProcessing;
    private int _lastFailedCount;
    private int _currentUserPendingCount = -1;
    private int _pendingCountRefreshQueued;
    private string? _lastError;
    private int _queueFullDropCount;
    private int _delayedRetryGeneration;
    private volatile string? _activeUserId;


    private long _queueGeneration;
    private const int MaxDelayedRetries = 8;
    private const int MaxQueueFileBytes = 1 * 1024 * 1024;


    internal const int MaxQueuedItemsPerOwner = 256;
    internal const int ReadHistoryBatchMaxItems = 50;
    internal static readonly TimeSpan ReadHistoryBatchWindow = TimeSpan.FromSeconds(5);
    private const int MaxSiteUtf8Bytes = 96;
    private const int MaxMangaIdUtf8Bytes = 512;
    private const int MaxChapterIdUtf8Bytes = 512;
    private const int MaxChapterNameUtf8Bytes = 384;
    private const int MaxOwnerUserIdUtf8Bytes = 128;
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new() { PropertyNameCaseInsensitive = true };


    public event Action? QueueChanged;


    public sealed record SyncItem(
        string Site,
        string MangaId,
        string ChapterId,
        string ChapterName,
        DateTime QueuedAt,
        string? OwnerUserId = null,
        int? ReadPercent = null,
        int? ProgressPageIndex = null,
        int? ProgressPageCount = null,
        double? ProgressPageFraction = null);

    private OfflineSyncQueue()
    {
        ConnectivityService.Instance.ConnectionStatusChanged += OnConnectionStatusChanged;
        OfflineSessionPolicy.LocalOnlyModeChanged += OnLocalOnlyModeChanged;
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
        _activeUserId = GetCurrentUserId();
        QueuePendingCountRefresh();

        QueueBackgroundSyncAttempt("Initial offline sync attempt failed.", "Initial offline sync task faulted unexpectedly.");
    }


    public void RequestSyncIfReady()
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return;
        }

        QueueBackgroundSyncAttempt("Auth-triggered offline sync attempt failed.", "Auth-triggered offline sync task faulted unexpectedly.");
    }


    private void QueueBackgroundSyncAttempt(string attemptFailureMessage, string taskFaultMessage)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (OfflineSessionPolicy.IsLocalOnlyMode)
                {
                    return;
                }

                if (await ConnectivityService.Instance.IsInternetAvailableAsync().ConfigureAwait(false))
                {
                    await ProcessQueueSafeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("sync", attemptFailureMessage, ex);
            }
        }).ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                AppLogger.Error("sync", taskFaultMessage, t.Exception?.GetBaseException());
            }
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    public bool IsProcessing => Volatile.Read(ref _isProcessing) != 0;


    public sealed record SyncRunResult(
        int PendingBefore,
        int PendingAfter,
        int SucceededApprox,
        int FailedCount,
        bool Offline,
        bool NotSignedIn,
        bool AlreadyRunning,
        string? ErrorMessage)
    {
        public bool FullySucceeded => !Offline && !NotSignedIn && !AlreadyRunning && PendingAfter == 0 && FailedCount == 0;
        public bool PartialFailure => FailedCount > 0 || (PendingAfter > 0 && !Offline && !NotSignedIn && !AlreadyRunning);
    }


    public async Task<SyncRunResult> ProcessNowAsync()
    {
        var pendingBefore = PendingCount;

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return new SyncRunResult(
                pendingBefore,
                pendingBefore,
                0,
                LastFailedCount,
                Offline: true,
                NotSignedIn: false,
                AlreadyRunning: false,
                ErrorMessage: "Local-only mode is enabled; cloud sync is paused.");
        }

        if (!await ConnectivityService.Instance.IsInternetAvailableAsync().ConfigureAwait(false))
        {
            return new SyncRunResult(pendingBefore, pendingBefore, 0, LastFailedCount, Offline: true, NotSignedIn: false, AlreadyRunning: false, ErrorMessage: "No internet connection.");
        }

        if (!SupabaseApiService.Instance.HasRefreshableSession())
        {
            return new SyncRunResult(pendingBefore, pendingBefore, 0, LastFailedCount, Offline: false, NotSignedIn: true, AlreadyRunning: false, ErrorMessage: "Sign in to sync reading history.");
        }

        if (IsProcessing)
        {

            for (var i = 0; i < 40 && IsProcessing; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }

            var afterBusy = PendingCount;
            var failedBusy = LastFailedCount;
            return new SyncRunResult(
                pendingBefore,
                afterBusy,
                SucceededApprox: Math.Max(0, pendingBefore - afterBusy),
                FailedCount: failedBusy,
                Offline: false,
                NotSignedIn: false,
                AlreadyRunning: true,
                ErrorMessage: LastError);
        }

        await ProcessQueueSafeAsync().ConfigureAwait(false);

        var pendingAfter = PendingCount;
        var failed = LastFailedCount;
        var succeeded = Math.Max(0, pendingBefore - pendingAfter);
        string? err = failed > 0
            ? (LastError ?? $"Could not sync {failed} update(s).")
            : pendingAfter > 0
                ? "Some updates are still pending."
                : null;

        return new SyncRunResult(
            pendingBefore,
            pendingAfter,
            SucceededApprox: succeeded,
            FailedCount: failed,
            Offline: false,
            NotSignedIn: false,
            AlreadyRunning: false,
            ErrorMessage: err);
    }

    public int PendingCount
    {
        get
        {
            var count = Volatile.Read(ref _currentUserPendingCount);
            if (count < 0)
            {
                QueuePendingCountRefresh();
            }

            return Math.Max(0, count);
        }
    }

    public int LastFailedCount => Volatile.Read(ref _lastFailedCount);

    public string? LastError => Volatile.Read(ref _lastError);

    public int QueueFullDropCount => Volatile.Read(ref _queueFullDropCount);

    private void NoteQueueFullDrops(int count)
    {
        if (count <= 0)
        {
            return;
        }


        var total = Interlocked.Add(ref _queueFullDropCount, count);
        Volatile.Write(
            ref _lastError,
            $"The pending sync queue is full ({MaxQueuedItemsPerOwner} items); {total} read update(s) were dropped.");
        RaiseQueueChanged();
    }

    public IReadOnlyList<SyncItem> GetPending()
    {
        try
        {
            if (!_lock.Wait(2000))
            {
                return Array.Empty<SyncItem>();
            }

            List<SyncItem> snapshot;
            try
            {
                snapshot = ReadQueueItems(GetQueueFilePath());
            }
            finally
            {
                _lock.Release();
            }

            return GetItemsForCurrentUser(snapshot);
        }
        catch
        {
            return Array.Empty<SyncItem>();
        }
    }

    public async Task<IReadOnlyList<SyncItem>> GetPendingAsync(CancellationToken ct = default)
    {
        try
        {
            if (!await _lock.WaitAsync(2000, ct).ConfigureAwait(false))
            {
                return Array.Empty<SyncItem>();
            }

            List<SyncItem> snapshot;
            try
            {
                snapshot = ReadQueueItems(GetQueueFilePath());
            }
            finally
            {
                _lock.Release();
            }

            return GetItemsForCurrentUser(snapshot);
        }
        catch
        {
            return Array.Empty<SyncItem>();
        }
    }

    public bool DiscardAll()
    {
        try
        {
            if (_lock.Wait(250))
            {
                try
                {
                    DiscardUnderLock();
                }
                finally
                {
                    _lock.Release();
                }

                RaiseQueueChanged();
                return true;
            }


            _ = Task.Run(async () =>
            {
                try
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (DateTime.UtcNow < deadline)
                    {
                        if (await _lock.WaitAsync(250).ConfigureAwait(false))
                        {
                            try
                            {
                                DiscardUnderLock();
                            }
                            finally
                            {
                                _lock.Release();
                            }

                            RaiseQueueChanged();
                            return;
                        }
                    }

                    AppLogger.Warn("sync", "DiscardAll background retry timed out waiting for queue lock.");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("sync", "Failed to discard pending sync queue.", ex);
                }
            });
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to discard pending sync queue.", ex);
            return false;
        }
    }

    private void DiscardUnderLock()
    {
        var path = GetQueueFilePath();
        WriteQueueItemsAtomic(path, []);
        Interlocked.Increment(ref _queueGeneration);
        _lastFailedCount = 0;
        Volatile.Write(ref _currentUserPendingCount, 0);
        Volatile.Write(ref _lastError, null);
    }


    internal void DiscardForOwner(string? ownerUserId)
    {
        var normalizedOwner = NormalizeRequired(ownerUserId, MaxOwnerUserIdUtf8Bytes);
        if (normalizedOwner is null)
        {
            return;
        }

        try
        {
            if (!_lock.Wait(2000))
            {
                AppLogger.Warn("sync", "DiscardForOwner timed out waiting for queue lock.");
                return;
            }

            try
            {
                var path = GetQueueFilePath();
                var remaining = RemoveOwnedItems(ReadQueueItems(path), normalizedOwner);
                WriteQueueItemsAtomic(path, remaining);
                Interlocked.Increment(ref _queueGeneration);
                _lastFailedCount = 0;
                UpdateCurrentUserPendingCount(remaining);
                Volatile.Write(ref _lastError, null);
            }
            finally
            {
                _lock.Release();
            }

            RaiseQueueChanged();
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to discard the owner-specific pending sync queue.", ex);
        }
    }


    internal void DiscardForSeries(string? ownerUserId, string? site, string? mangaId)
    {
        var normalizedOwner = NormalizeRequired(ownerUserId, MaxOwnerUserIdUtf8Bytes);
        var normalizedSite = (site ?? string.Empty).Trim();
        var normalizedMangaId = (mangaId ?? string.Empty).Trim();
        if (normalizedOwner is null
            || string.IsNullOrWhiteSpace(normalizedSite)
            || string.IsNullOrWhiteSpace(normalizedMangaId))
        {
            return;
        }

        try
        {
            if (!_lock.Wait(2000))
            {
                AppLogger.Warn("sync", "DiscardForSeries timed out waiting for queue lock.");
                return;
            }

            try
            {
                var path = GetQueueFilePath();
                var remaining = RemoveSeriesItems(ReadQueueItems(path), normalizedOwner, normalizedSite, normalizedMangaId);
                WriteQueueItemsAtomic(path, remaining);
                Interlocked.Increment(ref _queueGeneration);
                _lastFailedCount = 0;
                UpdateCurrentUserPendingCount(remaining);
                Volatile.Write(ref _lastError, null);
            }
            finally
            {
                _lock.Release();
            }

            RaiseQueueChanged();
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to discard the series-specific pending sync queue.", ex);
        }
    }

    private void RaiseQueueChanged()
    {
        try { QueueChanged?.Invoke(); }
        catch (Exception ex) { AppLogger.Warn("sync.ui", $"QueueChanged listener failed: {ex.Message}"); }
    }

    private void OnConnectionStatusChanged(object? sender, bool isOnline)
    {
        if (isOnline && !OfflineSessionPolicy.IsLocalOnlyMode)
        {
            Interlocked.Exchange(ref _delayedRetryGeneration, 0);
            _ = Task.Run(async () =>
            {
                await ProcessQueueSafeAsync().ConfigureAwait(false);
                if (SupabaseApiService.Instance.HasRefreshableSession())
                {
                    await SupabaseApiService.Instance.RestoreCloudUserDataAsync().ConfigureAwait(false);
                }
            }).ContinueWith(static t =>
            {
                if (t.IsFaulted)
                {
                    AppLogger.Error("sync", "Connection-triggered sync faulted.", t.Exception?.GetBaseException());
                }
            }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    private void OnLocalOnlyModeChanged(bool enabled)
    {
        Interlocked.Exchange(ref _delayedRetryGeneration, 0);
        RaiseQueueChanged();


        if (!enabled)
        {
            RequestSyncIfReady();
        }
    }

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        var currentUserId = isLoggedIn ? GetCurrentUserId() : null;
        if (string.Equals(_activeUserId, currentUserId, StringComparison.Ordinal))
        {
            return;
        }


        _activeUserId = currentUserId;
        Interlocked.Increment(ref _queueGeneration);
        Interlocked.Exchange(ref _delayedRetryGeneration, 0);
        Interlocked.Exchange(ref _lastFailedCount, 0);
        Volatile.Write(ref _currentUserPendingCount, -1);
        Volatile.Write(ref _lastError, null);
        QueuePendingCountRefresh();
        RaiseQueueChanged();

        if (!string.IsNullOrWhiteSpace(currentUserId) && !OfflineSessionPolicy.IsLocalOnlyMode)
        {
            RequestSyncIfReady();
        }
    }

    private static string? GetCurrentUserId()
    {
        var userId = SupabaseApiService.Instance.CurrentUserId;
        return string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
    }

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

    private static List<SyncItem> GetItemsForCurrentUser(IEnumerable<SyncItem> items)
    {
        var userId = GetCurrentUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        return items.Where(item => IsOwnedBy(item, userId)).ToList();
    }

    private static bool IsOwnedBy(SyncItem item, string userId) =>
        !string.IsNullOrWhiteSpace(item.OwnerUserId)
        && string.Equals(item.OwnerUserId, userId, StringComparison.Ordinal);

    private string GetQueueFilePath()
    {
        return Path.Combine(ProjectPaths.DataDirectory(ProjectPaths.ResolveRepoRoot()), "pending_sync.json");
    }

    internal async Task EnqueueReadHistoryAsync(
        string site,
        string mangaId,
        string chapterId,
        string chapterName,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner,
        int? readPercent = null,
        int? progressPageIndex = null,
        int? progressPageCount = null,
        double? progressPageFraction = null)
    {
        await _readHistoryMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Reader progress writes can finish after the user marks a chapter unread.
            // Recheck the authoritative local set while holding the same gate used by
            // unread deletion so stale background tasks cannot recreate an upload.
            if (!ReadLocalChapterIds(site, mangaId).Contains(chapterId))
            {
                return;
            }

            await EnqueueReadHistoryCoreAsync(
                site,
                mangaId,
                chapterId,
                chapterName,
                expectedOwner,
                readPercent,
                progressPageIndex,
                progressPageCount,
                progressPageFraction).ConfigureAwait(false);
        }
        finally
        {
            _readHistoryMutationGate.Release();
        }
    }

    internal async Task EnqueueReadHistoryBatchAsync(
        string site,
        string mangaId,
        IReadOnlyList<(string ChapterId, string ChapterName)> chapters,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner,
        int? readPercent = null)
    {
        if (chapters is null || chapters.Count == 0)
        {
            return;
        }

        await _readHistoryMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode
                || !SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
            {
                return;
            }

            var locallyRead = ReadLocalChapterIds(site, mangaId);
            var changed = false;
            var dropped = 0;
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
                {
                    return;
                }

                var path = GetQueueFilePath();
                var items = ReadQueueItems(path);
                var ownedCount = items.Count(item => IsOwnedBy(item, expectedOwner.UserId));
                foreach (var (chapterId, chapterName) in chapters)
                {
                    if (!locallyRead.Contains(chapterId))
                    {
                        continue;
                    }

                    if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
                    {
                        break;
                    }

                    try
                    {
                        if (!TryCreateSafeItem(
                                site,
                                mangaId,
                                chapterId,
                                chapterName,
                                DateTime.UtcNow,
                                expectedOwner.UserId,
                                out var newItem,
                                readPercent,
                                progressPageIndex: null,
                                progressPageCount: null,
                                progressPageFraction: null))
                        {
                            continue;
                        }

                        var existingIndex = items.FindIndex(item =>
                            string.Equals(item.Site, newItem.Site, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(item.MangaId, newItem.MangaId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(item.ChapterId, newItem.ChapterId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(item.OwnerUserId, newItem.OwnerUserId, StringComparison.Ordinal));

                        if (existingIndex >= 0)
                        {
                            items[existingIndex] = newItem;
                        }
                        else
                        {
                            if (ownedCount >= MaxQueuedItemsPerOwner)
                            {
                                dropped++;
                                continue;
                            }

                            items.Add(newItem);
                            ownedCount++;
                        }

                        changed = true;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("sync", "Failed to enqueue offline read history.", ex);
                    }
                }

                if (changed)
                {
                    items = NormalizeQueueItems(items);
                    WriteQueueItemsAtomic(path, items);
                    UpdateCurrentUserPendingCount(items);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("sync", "Failed to enqueue offline read history.", ex);
            }
            finally
            {
                _lock.Release();
            }

            if (changed)
            {
                RaiseQueueChanged();
            }

            if (dropped > 0)
            {
                AppLogger.Warn("sync", $"Pending sync queue is full for the active account ({MaxQueuedItemsPerOwner} items); preserving existing entries.");
                NoteQueueFullDrops(dropped);
            }

            if (changed || dropped > 0)
            {
                RequestSyncIfReady();
            }
        }
        finally
        {
            _readHistoryMutationGate.Release();
        }
    }

    private async Task EnqueueReadHistoryCoreAsync(
        string site,
        string mangaId,
        string chapterId,
        string chapterName,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner,
        int? readPercent,
        int? progressPageIndex,
        int? progressPageCount,
        double? progressPageFraction)
    {
        if (string.IsNullOrWhiteSpace(site) ||
            string.IsNullOrWhiteSpace(mangaId) ||
            string.IsNullOrWhiteSpace(chapterId))
        {
            return;
        }


        if (OfflineSessionPolicy.IsLocalOnlyMode
            || !SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
        {
            return;
        }

        var queued = false;
        var queueFullDrop = false;
        await _lock.WaitAsync();
        try
        {


            if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
            {
                return;
            }

            var path = GetQueueFilePath();
            var items = ReadQueueItems(path);
            if (!TryCreateSafeItem(
                    site,
                    mangaId,
                    chapterId,
                    chapterName,
                    DateTime.UtcNow,
                    expectedOwner.UserId,
                    out var newItem,
                    readPercent,
                    progressPageIndex,
                    progressPageCount,
                    progressPageFraction))
            {
                return;
            }

            var existingIndex = items.FindIndex(item =>
                string.Equals(item.Site, newItem.Site, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.MangaId, newItem.MangaId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.ChapterId, newItem.ChapterId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.OwnerUserId, newItem.OwnerUserId, StringComparison.Ordinal));

            if (existingIndex >= 0)
            {
                items[existingIndex] = newItem;
            }
            else
            {
                if (items.Count(item => IsOwnedBy(item, expectedOwner.UserId)) >= MaxQueuedItemsPerOwner)
                {
                    AppLogger.Warn("sync", $"Pending sync queue is full for the active account ({MaxQueuedItemsPerOwner} items); preserving existing entries.");
                    queueFullDrop = true;
                    return;
                }

                items.Add(newItem);
            }

            items = NormalizeQueueItems(items);
            WriteQueueItemsAtomic(path, items);
            UpdateCurrentUserPendingCount(items);
            queued = true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to enqueue offline read history.", ex);
        }
        finally
        {
            _lock.Release();
        }

        if (queued)
        {
            RaiseQueueChanged();
        }

        if (queueFullDrop)
        {
            NoteQueueFullDrops(1);
        }

        RequestSyncIfReady();
    }

    internal async Task RemoveQueuedReadHistoryAsync(
        string site,
        string mangaId,
        IReadOnlyCollection<string> chapterIds,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner)
    {
        await _readHistoryMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RemoveQueuedReadHistoryCoreAsync(site, mangaId, chapterIds, expectedOwner).ConfigureAwait(false);
        }
        finally
        {
            _readHistoryMutationGate.Release();
        }
    }

    internal async Task<bool> RemoveQueuedAndDeleteReadHistoryAsync(
        string site,
        string mangaId,
        IReadOnlyCollection<string> chapterIds,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner,
        DateTime clearedAtUtc)
    {
        await _readHistoryMutationGate.WaitAsync().ConfigureAwait(false);
        var ownsWorkerGate = false;
        try
        {
        // Hold the sync worker gate across queue removal and the cloud delete.
        // Otherwise a batch already taken by the worker can reinsert a chapter
        // after an unread action deleted it from Supabase.
        while (Interlocked.CompareExchange(ref _isProcessing, 1, 0) != 0)
        {
            if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
            {
                return false;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }
        ownsWorkerGate = true;

            if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
            {
                return false;
            }

            await RemoveQueuedReadHistoryCoreAsync(site, mangaId, chapterIds, expectedOwner).ConfigureAwait(false);
            return await SupabaseApiService.Instance.DeleteReadHistoryChaptersAsync(
                site, mangaId, chapterIds, expectedOwner, clearedAtUtc).ConfigureAwait(false);
        }
        finally
        {
            if (ownsWorkerGate)
            {
                Volatile.Write(ref _isProcessing, 0);
                RequestSyncIfReady();
            }
            _readHistoryMutationGate.Release();
        }
    }

    private async Task RemoveQueuedReadHistoryCoreAsync(
        string site,
        string mangaId,
        IReadOnlyCollection<string> chapterIds,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId) || chapterIds.Count == 0)
        {
            return;
        }

        var ids = chapterIds.ToHashSet(StringComparer.Ordinal);
        var changed = false;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner)) return;
            var path = GetQueueFilePath();
            var items = ReadQueueItems(path);
            var before = items.Count;
            items.RemoveAll(item =>
                string.Equals(item.OwnerUserId, expectedOwner.UserId, StringComparison.Ordinal)
                && string.Equals(item.Site, site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.MangaId, mangaId, StringComparison.OrdinalIgnoreCase)
                && ids.Contains(item.ChapterId));
            changed = items.Count != before;
            if (changed)
            {
                WriteQueueItemsAtomic(path, NormalizeQueueItems(items));
                UpdateCurrentUserPendingCount(items);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to remove queued read-history entries for unread chapters.", ex);
        }
        finally
        {
            _lock.Release();
        }

        if (changed) RaiseQueueChanged();
    }

    internal async Task<(int Enqueued, int DroppedForCap)> EnqueueMissingLocalHistoryAsync(
        IReadOnlyList<(string Site, string MangaId, string ChapterId)> rows,
        SupabaseApiService.ReadHistoryWorkOwner expectedOwner)
    {
        if (rows is null || rows.Count == 0)
        {
            return (0, 0);
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode
            || !SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
        {
            return (0, 0);
        }

        await _readHistoryMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
        var locallyRead = LoadLocalReadHistory();
        var enqueued = 0;
        var dropped = 0;
        var changed = false;
        await _lock.WaitAsync();
        try
        {


            if (!SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(expectedOwner))
            {
                return (0, 0);
            }

            var path = GetQueueFilePath();
            var items = ReadQueueItems(path);
            var ownedCount = items.Count(item => IsOwnedBy(item, expectedOwner.UserId));
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (IsOwnedBy(item, expectedOwner.UserId))
                {
                    present.Add(SyncIdentityKey(item.Site, item.MangaId, item.ChapterId));
                }
            }


            var now = DateTime.UtcNow;
            foreach (var (site, mangaId, chapterId) in rows)
            {
                if (!IsLocallyRead(locallyRead, site, mangaId, chapterId))
                {
                    continue;
                }

                if (!TryCreateSafeItem(site, mangaId, chapterId, string.Empty, now, expectedOwner.UserId, out var safe))
                {
                    continue;
                }

                if (!present.Add(SyncIdentityKey(safe.Site, safe.MangaId, safe.ChapterId)))
                {
                    continue;
                }

                if (ownedCount >= MaxQueuedItemsPerOwner)
                {
                    dropped++;
                    continue;
                }

                items.Add(safe);
                ownedCount++;
                enqueued++;
                changed = true;
            }

            if (changed)
            {
                items = NormalizeQueueItems(items);
                WriteQueueItemsAtomic(path, items);
                UpdateCurrentUserPendingCount(items);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to enqueue local read history for restore.", ex);
        }
        finally
        {
            _lock.Release();
        }

        if (dropped > 0)
        {
            NoteQueueFullDrops(dropped);
        }
        else if (changed)
        {
            RaiseQueueChanged();
        }

        return (enqueued, dropped);
        }
        finally
        {
            _readHistoryMutationGate.Release();
        }
    }

    private static HashSet<string> ReadLocalChapterIds(string site, string mangaId)
    {
        var history = LoadLocalReadHistory();
        var normalizedSite = SiteNameHelper.TryNormalizeSite(site, out var normalized)
            ? normalized
            : (site ?? string.Empty).Trim();
        var key = $"{normalizedSite}|{(mangaId ?? string.Empty).Trim()}";
        return history.TryGetValue(key, out var chapterIds)
            ? chapterIds
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, HashSet<string>> LoadLocalReadHistory()
    {
        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var path = ProjectPaths.ReadHistoryPath(root);
            lock (global::Nf10.Desktop.MainWindow.ReadHistoryFileGate)
            {
                return ReadHistoryStorage.TryRead(path, out var history)
                    ? history
                    : new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("sync", $"Could not recheck local read history before upload: {ex.Message}");
            return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool IsLocallyRead(
        IReadOnlyDictionary<string, HashSet<string>> history,
        string site,
        string mangaId,
        string chapterId)
    {
        var normalizedSite = SiteNameHelper.TryNormalizeSite(site, out var normalized)
            ? normalized
            : (site ?? string.Empty).Trim();
        var key = $"{normalizedSite}|{(mangaId ?? string.Empty).Trim()}";
        return history.TryGetValue(key, out var chapterIds) && chapterIds.Contains(chapterId);
    }

    private static string SyncIdentityKey(string site, string mangaId, string chapterId) =>
        $"{site}{'\u0001'}{mangaId}{'\u0001'}{chapterId}";

    private async Task ProcessQueueSafeAsync()
    {


        try
        {
            await ProcessQueueAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Offline sync queue processing failed.", ex);
        }
    }

    private static void MergeSucceededBatchIntoLocalHistory(HashSet<SyncItem> succeeded)
    {
        try
        {


            foreach (var group in succeeded.GroupBy(static item => (item.Site, item.MangaId)))
            {
                global::Nf10.Desktop.MainWindow.MergeReadHistoryChapterIdsStatic(
                    group.Key.Site,
                    group.Key.MangaId,
                    group.Select(static item => item.ChapterId));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Merging uploaded read history into the local file failed.", ex);
        }
    }

    internal static List<List<SyncItem>> GroupIntoUploadBatches(IEnumerable<SyncItem> items)
    {


        var ordered = items.OrderBy(static item => item.QueuedAt).ToList();
        var groups = new List<List<SyncItem>>();
        List<SyncItem>? current = null;
        var windowStart = default(DateTime);
        foreach (var item in ordered)
        {
            if (current is null)
            {
                current = new List<SyncItem>();
                groups.Add(current);
                windowStart = item.QueuedAt;
            }
            else if (current.Count >= ReadHistoryBatchMaxItems
                || (item.QueuedAt - windowStart) > ReadHistoryBatchWindow)
            {
                current = new List<SyncItem>();
                groups.Add(current);
                windowStart = item.QueuedAt;
            }

            current.Add(item);
        }

        return groups;
    }

    private static IReadOnlyList<SupabaseApiService.ReadHistoryBatchRow> ToBatchRows(IEnumerable<SyncItem> group) =>
        group.Select(static item => new SupabaseApiService.ReadHistoryBatchRow(
            item.Site,
            item.MangaId,
            item.ChapterId,
            item.QueuedAt,
            item.ChapterName,
            item.ReadPercent,
            item.ProgressPageIndex,
            item.ProgressPageCount,
            item.ProgressPageFraction)).ToList();

    private async Task ProcessQueueAsync()
    {
        if (Interlocked.CompareExchange(ref _isProcessing, 1, 0) != 0)
        {
            return;
        }

        try
        {
            while (true)
            {
                if (!OfflineSessionPolicy.CanSyncCloud)
                {
                    return;
                }

                List<SyncItem> batch;
                long batchGeneration;
                string? batchOwnerUserId;
                SupabaseApiService.ReadHistoryWorkOwner? batchOwner;
                await _lock.WaitAsync();
                try
                {


                    batchOwnerUserId = GetCurrentUserId();
                    if (!SupabaseApiService.Instance.HasRefreshableSession() || string.IsNullOrWhiteSpace(batchOwnerUserId))
                    {
                        return;
                    }

                    batchOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
                    if (batchOwner is null
                        || !string.Equals(batchOwner.Value.UserId, batchOwnerUserId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    var path = GetQueueFilePath();
                    batch = ReadQueueItems(path)
                        .Where(item => IsOwnedBy(item, batchOwnerUserId))
                        .ToList();
                    Volatile.Write(ref _currentUserPendingCount, batch.Count);
                    if (batch.Count == 0)
                    {
                        return;
                    }

                    batchGeneration = _queueGeneration;


                }
                finally
                {
                    _lock.Release();
                }


                var succeeded = new HashSet<SyncItem>();
                var failed = new List<SyncItem>();
                var localHistoryEpochBeforeBatch = Volatile.Read(ref global::Nf10.Desktop.MainWindow.ReadHistoryEpoch);
                var skippedInvalid = new HashSet<SyncItem>();


                var valid = new List<SyncItem>(batch.Count);
                foreach (var item in batch)
                {
                    if (!OfflineSessionPolicy.CanSyncCloud)
                    {
                        break;
                    }

                    if (!string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal))
                    {


                        break;
                    }

                    if (string.IsNullOrWhiteSpace(item.Site) ||
                        string.IsNullOrWhiteSpace(item.MangaId) ||
                        string.IsNullOrWhiteSpace(item.ChapterId))
                    {
                        skippedInvalid.Add(item);
                        continue;
                    }

                    valid.Add(item);
                }

                var stopBatch = !OfflineSessionPolicy.CanSyncCloud
                    || !string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal);
                foreach (var group in GroupIntoUploadBatches(valid))
                {
                    if (stopBatch)
                    {
                        break;
                    }

                    if (!OfflineSessionPolicy.CanSyncCloud)
                    {
                        break;
                    }

                    if (!string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal))
                    {
                        break;
                    }

                    var uploadedAsBatch = false;
                    if (group.Count > 1)
                    {
                        try
                        {
                            uploadedAsBatch = await SupabaseApiService.Instance.RecordReadHistoryBatchAsync(
                                ToBatchRows(group),
                                batchOwner.Value).ConfigureAwait(false);
                        }
                        catch (Exception batchEx)
                        {
                            AppLogger.Warn(
                                "sync",
                                $"Batch history upload failed for {group.Count} item(s); falling back to sequential upload: {batchEx.Message}");
                            uploadedAsBatch = false;
                        }

                        if (!OfflineSessionPolicy.CanSyncCloud)
                        {


                            break;
                        }

                        if (!string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal))
                        {
                            break;
                        }

                        if (uploadedAsBatch)
                        {
                            succeeded.UnionWith(group);
                            continue;
                        }

                        AppLogger.Warn(
                            "sync",
                            $"Batch history upload returned false for {group.Count} item(s); falling back to sequential upload.");
                    }

                    foreach (var item in group)
                    {
                        if (!OfflineSessionPolicy.CanSyncCloud)
                        {
                            stopBatch = true;
                            break;
                        }

                        if (!string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal))
                        {


                            stopBatch = true;
                            break;
                        }

                        try
                        {
                            var synced = await SupabaseApiService.Instance.RecordReadHistoryAsync(
                                item.Site,
                                item.MangaId,
                                item.ChapterId,
                                item.ChapterName,
                                batchOwner.Value,
                                readAt: item.QueuedAt,
                                readPercent: item.ReadPercent,
                                progressPageIndex: item.ProgressPageIndex,
                                progressPageCount: item.ProgressPageCount,
                                progressPageFraction: item.ProgressPageFraction).ConfigureAwait(false);
                            if (!OfflineSessionPolicy.CanSyncCloud)
                            {


                                stopBatch = true;
                                break;
                            }

                            if (!string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal))
                            {
                                stopBatch = true;
                                break;
                            }

                            if (synced)
                            {
                                succeeded.Add(item);
                            }
                            else
                            {
                                failed.Add(item);
                                AppLogger.Warn(
                                    "sync",
                                    $"Failed to sync read history for {item.Site}/{item.MangaId}/{item.ChapterId} (server returned false).");
                            }
                        }
                        catch (Exception itemEx)
                        {
                            if (!OfflineSessionPolicy.CanSyncCloud)
                            {
                                stopBatch = true;
                                break;
                            }

                            failed.Add(item);
                            AppLogger.Warn(
                                "sync",
                                $"Exception syncing read history for {item.Site}/{item.MangaId}/{item.ChapterId}: {itemEx.Message}");
                        }
                    }
                }


                var batchWasDiscarded = false;
                if (succeeded.Count > 0 || failed.Count > 0 || skippedInvalid.Count > 0)
                {
                    await _lock.WaitAsync();
                    try
                    {


                        batchWasDiscarded = !IsBatchGenerationCurrent(_queueGeneration, batchGeneration)
                            || !string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal);
                        if (!batchWasDiscarded)
                        {
                            var path = GetQueueFilePath();
                            var pending = ReadQueueItems(path);
                            var remaining = ReconcileCompletedBatch(pending, succeeded, skippedInvalid, failed);
                            WriteQueueItemsAtomic(path, remaining);
                            UpdateCurrentUserPendingCount(remaining);
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("sync", "Failed to update offline sync queue after processing batch.", ex);
                    }
                    finally
                    {
                        _lock.Release();
                    }
                }


                await _lock.WaitAsync();
                try
                {
                    batchWasDiscarded |= !IsBatchGenerationCurrent(_queueGeneration, batchGeneration)
                        || !string.Equals(GetCurrentUserId(), batchOwnerUserId, StringComparison.Ordinal);
                    if (!batchWasDiscarded)
                    {
                        Interlocked.Exchange(ref _lastFailedCount, failed.Count);
                        Volatile.Write(
                            ref _lastError,
                            failed.Count > 0 ? $"Failed to sync {failed.Count} item(s)" : null);
                    }
                }
                finally
                {
                    _lock.Release();
                }

                if (batchWasDiscarded)
                {


                    continue;
                }

                if (succeeded.Count > 0
                    && localHistoryEpochBeforeBatch == Volatile.Read(ref global::Nf10.Desktop.MainWindow.ReadHistoryEpoch))
                {
                    MergeSucceededBatchIntoLocalHistory(succeeded);
                }

                if (failed.Count > 0)
                {
                    RaiseQueueChanged();

                    var gen = Interlocked.Increment(ref _delayedRetryGeneration);
                    if (gen <= MaxDelayedRetries)
                    {
                        var delaySec = Math.Min(120, 15 * gen);

                        delaySec += Random.Shared.Next(0, 6);

                        var rateLimitDelaySec = (int)Math.Ceiling(SupabaseApiService.GetRateLimitRetryDelay().TotalSeconds);
                        if (rateLimitDelaySec > delaySec)
                        {
                            delaySec = rateLimitDelaySec;
                        }
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                if (!await DelayForRetryAsync(TimeSpan.FromSeconds(delaySec)).ConfigureAwait(false))
                                {
                                    return;
                                }

                                if (Volatile.Read(ref _delayedRetryGeneration) != gen)
                                {
                                    return;
                                }

                                if (await ConnectivityService.Instance.IsInternetAvailableAsync().ConfigureAwait(false))
                                {
                                    await ProcessQueueSafeAsync().ConfigureAwait(false);
                                }
                            }
                            catch (Exception delayEx)
                            {
                                AppLogger.Error("sync", "Delayed sync retry scheduling failed.", delayEx);
                            }
                        });
                    }
                    else
                    {
                        AppLogger.Warn("sync", $"Sync delayed retries capped at {MaxDelayedRetries}; waiting for connectivity event.");
                    }

                    break;
                }

                Interlocked.Exchange(ref _delayedRetryGeneration, 0);
                RaiseQueueChanged();


                if (!SupabaseApiService.Instance.HasRefreshableSession())
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "ProcessQueueAsync failed.", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _isProcessing, 0);
        }
    }

    private const int MaxQueueRecoveryReadBytes = 4 * 1024 * 1024;

    private static List<SyncItem> ReadTrimmedOversizeQueue(string path, long queueLength)
    {
        if (queueLength > MaxQueueRecoveryReadBytes)
        {
            throw new InvalidDataException(
                $"Pending sync queue exceeds the {MaxQueueRecoveryReadBytes} byte recovery limit and was left unchanged.");
        }

        List<SyncItem>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<SyncItem>>(
                AtomicFileWriter.ReadTextWithRetry(path),
                CaseInsensitiveJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(
                $"Pending sync queue exceeds the {MaxQueueFileBytes} byte limit and was left unchanged.", ex);
        }

        if (items is null)
        {
            throw new InvalidDataException(
                $"Pending sync queue exceeds the {MaxQueueFileBytes} byte limit and was left unchanged.");
        }

        var trimmed = NormalizeQueueItems(items);
        var low = 0;
        var high = trimmed.Count;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (DoesQueuePayloadFit(trimmed.Take(mid)))
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        var dropped = trimmed.Count - low;
        if (dropped > 0)
        {
            AppLogger.Warn("sync", $"Trimmed {dropped} oldest entries from the oversize offline sync queue.");
            trimmed.RemoveRange(low, dropped);
        }

        try
        {
            WriteQueueItemsAtomic(path, trimmed);
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to persist the trimmed offline sync queue.", ex);
        }

        return trimmed;
    }

    internal static List<SyncItem> ReadQueueItems(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        long queueLength;
        try
        {
            queueLength = new FileInfo(path).Length;
        }
        catch
        {
            return [];
        }

        if (queueLength > MaxQueueFileBytes)
        {
            return ReadTrimmedOversizeQueue(path, queueLength);
        }

        if (AtomicFileWriter.TryReadJson<List<SyncItem>>(path, null, out var items, out var recovered, MaxQueueFileBytes))
        {
            if (recovered)
            {
                AppLogger.Info("sync", "Recovered offline sync queue from .bak backup.");
            }

            return NormalizeQueueItems(items ?? []);
        }

        return [];
    }


    internal static List<SyncItem> ReconcileCompletedBatch(
        IEnumerable<SyncItem> pending,
        ISet<SyncItem> succeeded,
        ISet<SyncItem> skippedInvalid,
        IEnumerable<SyncItem> failed)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(succeeded);
        ArgumentNullException.ThrowIfNull(skippedInvalid);
        ArgumentNullException.ThrowIfNull(failed);

        var remaining = pending
            .Where(item => !succeeded.Contains(item) && !skippedInvalid.Contains(item))
            .ToList();

        foreach (var item in failed)
        {
            if (!remaining.Any(existing => IsSameSyncIdentity(existing, item)))
            {
                remaining.Add(item);
            }
        }

        return remaining;
    }

    internal static List<SyncItem> RemoveOwnedItems(IEnumerable<SyncItem> pending, string ownerUserId)
    {
        ArgumentNullException.ThrowIfNull(pending);
        return pending
            .Where(item => !IsOwnedBy(item, ownerUserId))
            .ToList();
    }

    internal static List<SyncItem> RemoveSeriesItems(IEnumerable<SyncItem> pending, string ownerUserId, string site, string mangaId)
    {
        ArgumentNullException.ThrowIfNull(pending);
        return pending
            .Where(item => !IsOwnedBy(item, ownerUserId)
                || !string.Equals(item.Site, site, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(item.MangaId, mangaId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    internal static bool IsBatchGenerationCurrent(long currentGeneration, long batchGeneration) =>
        currentGeneration == batchGeneration;

    internal static bool TryCreateSafeItem(
        string? site,
        string? mangaId,
        string? chapterId,
        string? chapterName,
        DateTime queuedAt,
        string? ownerUserId,
        out SyncItem item,
        int? readPercent = null,
        int? progressPageIndex = null,
        int? progressPageCount = null,
        double? progressPageFraction = null)
    {
        item = default!;
        var normalizedSite = NormalizeRequired(site, MaxSiteUtf8Bytes);
        var normalizedMangaId = NormalizeRequired(mangaId, MaxMangaIdUtf8Bytes);
        var normalizedChapterId = NormalizeRequired(chapterId, MaxChapterIdUtf8Bytes);
        var normalizedChapterName = NormalizeOptional(chapterName, MaxChapterNameUtf8Bytes);
        var normalizedOwnerUserId = NormalizeRequired(ownerUserId, MaxOwnerUserIdUtf8Bytes);
        if (normalizedSite is null || normalizedMangaId is null || normalizedChapterId is null || normalizedOwnerUserId is null)
        {
            return false;
        }

        item = new SyncItem(
            normalizedSite,
            normalizedMangaId,
            normalizedChapterId,
            normalizedChapterName,
            queuedAt,
            normalizedOwnerUserId,
            ReadingResumeHelper.NormalizeReadPercent(readPercent),
            progressPageIndex is >= 0 ? progressPageIndex : null,
            progressPageCount is >= 0 ? progressPageCount : null,
            ReadingResumeHelper.NormalizePageFraction(progressPageFraction));
        return true;
    }

    internal static List<SyncItem> NormalizeQueueItems(IEnumerable<SyncItem> items)
    {
        var safeItems = new List<SyncItem>();
        foreach (var candidate in items)
        {
            if (TryCreateSafeItem(
                    candidate.Site,
                    candidate.MangaId,
                    candidate.ChapterId,
                    candidate.ChapterName,
                    candidate.QueuedAt,
                    candidate.OwnerUserId,
                    out var normalized,
                    candidate.ReadPercent,
                    candidate.ProgressPageIndex,
                    candidate.ProgressPageCount,
                    candidate.ProgressPageFraction))
            {
                safeItems.Add(normalized);
            }
        }

        return safeItems
            .OrderByDescending(item => item.QueuedAt)
            .ToList();
    }

    internal static bool DoesQueuePayloadFit(IEnumerable<SyncItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            items,
            IndentedJsonOptions);
        return bytes.Length <= MaxQueueFileBytes;
    }

    private static string? NormalizeRequired(string? value, int maxUtf8Bytes)
    {
        var normalized = NormalizeOptional(value, maxUtf8Bytes);
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string NormalizeOptional(string? value, int maxUtf8Bytes)
    {
        var normalized = (value ?? string.Empty).Trim();
        return Encoding.UTF8.GetByteCount(normalized) <= maxUtf8Bytes ? normalized : string.Empty;
    }

    private static bool IsSameSyncIdentity(SyncItem left, SyncItem right) =>
        string.Equals(left.Site, right.Site, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.MangaId, right.MangaId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.ChapterId, right.ChapterId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.OwnerUserId, right.OwnerUserId, StringComparison.Ordinal);

    private void QueuePendingCountRefresh()
    {
        lock (_pendingCountRefreshGate)
        {
            _pendingCountRefreshQueued++;
            if (_pendingCountRefreshQueued > 1)
            {
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await _lock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        UpdateCurrentUserPendingCount(ReadQueueItems(GetQueueFilePath()));
                    }
                    finally
                    {
                        _lock.Release();
                    }

                    lock (_pendingCountRefreshGate)
                    {
                        if (--_pendingCountRefreshQueued == 0)
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_pendingCountRefreshGate)
                {
                    _pendingCountRefreshQueued = 0;
                }
                AppLogger.Error("sync", "Pending sync count refresh failed.", ex);
            }
            finally
            {
                RaiseQueueChanged();
            }
        });
    }

    private void UpdateCurrentUserPendingCount(IEnumerable<SyncItem> items)
    {
        var userId = GetCurrentUserId();
        var count = string.IsNullOrWhiteSpace(userId)
            ? 0
            : items.Count(item => IsOwnedBy(item, userId));
        Volatile.Write(ref _currentUserPendingCount, count);
    }

    private static void WriteQueueItemsAtomic(string path, List<SyncItem> items)
    {
        try
        {
            items = NormalizeQueueItems(items);
            if (items.Count == 0)
            {
                DeleteQueueArtifacts(path);
                return;
            }

            if (!DoesQueuePayloadFit(items))
            {
                throw new InvalidDataException(
                    $"Pending sync queue would exceed the {MaxQueueFileBytes} byte limit; existing entries were preserved.");
            }

            AtomicFileWriter.WriteJsonAtomic(
                path,
                items,
                IndentedJsonOptions,
                createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("sync", "Failed to persist offline sync queue.", ex);
            throw;
        }
    }

    internal static void DeleteQueueArtifacts(string path)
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
}
