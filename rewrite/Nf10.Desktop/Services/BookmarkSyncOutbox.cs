using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Core.Models;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;


public static class BookmarkSyncOutbox
{
    private const string DirtyFlagFileName = "bookmarks.sync.json";
    private const int MaxFlagFileBytes = 64 * 1024;
    private const int MaxFlushAttempts = 4;
    private const int InitialBackoffMs = 1000;
    private const int MaxBackoffMs = 8000;
    private const int WaitPollMs = 50;

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim FlushGate = new(1, 1);
    private static int _activeFlushes;
    private static long _dirtySequence;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private sealed class DirtyFlag
    {
        public DateTime DirtyUtc { get; set; }
        public string? OwnerUserId { get; set; }
        public long Sequence { get; set; }
    }

    static BookmarkSyncOutbox()
    {
        try
        {
            SupabaseApiService.Instance.AuthStateChanged += static isLoggedIn =>
            {
                if (isLoggedIn)
                {
                    KickFlush();
                }
            };
            ConnectivityService.Instance.ConnectionStatusChanged += static (_, isOnline) =>
            {
                if (isOnline)
                {
                    KickFlush();
                }
            };
            OfflineSessionPolicy.LocalOnlyModeChanged += static enabled =>
            {
                if (!enabled)
                {
                    KickFlush();
                }
            };
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Bookmark-outbox resume triggers unavailable: {ex.Message}");
        }
    }


    public static void MarkDirty()
    {
        try
        {
            var owner = NormalizeOwner(SupabaseApiService.Instance.CurrentUserId);
            lock (Gate)
            {
                WriteFlagLocked(new DirtyFlag
                {
                    DirtyUtc = DateTime.UtcNow,
                    OwnerUserId = owner,
                    Sequence = Interlocked.Increment(ref _dirtySequence),
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"MarkDirty failed: {ex.Message}");
        }

        KickFlush();
    }


    public static async Task FlushAsync()
    {


        Interlocked.Increment(ref _activeFlushes);
        try
        {
            await FlushGate.WaitAsync().ConfigureAwait(false);
            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    var flag = ReadFlag();
                    if (flag is null)
                    {
                        return;
                    }

                    if (OfflineSessionPolicy.IsLocalOnlyMode)
                    {
                        return;
                    }

                    if (!SupabaseApiService.Instance.HasRefreshableSession())
                    {
                        return;
                    }

                    var currentUser = SupabaseApiService.Instance.CurrentUserId?.Trim();
                    if (string.IsNullOrWhiteSpace(currentUser))
                    {
                        return;
                    }

                    if (flag.OwnerUserId is null)
                    {
                        AppLogger.Warn("bookmarks.outbox", "Bookmark sync flag has no owner; leaving it unsent.");
                        return;
                    }

                    if (!string.Equals(flag.OwnerUserId, currentUser, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!await ConnectivityService.Instance.IsInternetAvailableAsync().ConfigureAwait(false))
                    {
                        return;
                    }

                    if (!TryReadCloudUpload(out var payload))
                    {
                        return;
                    }

                    var owner = SupabaseApiService.Instance.CaptureCloudPreferenceWorkOwner();
                    if (owner is null
                        || !string.Equals(owner.Value.UserId, currentUser, StringComparison.Ordinal))
                    {
                        return;
                    }

                    bool uploaded;
                    try
                    {
                        uploaded = await SupabaseApiService.Instance.SyncBookmarksToCloudAsync(
                            payload.BookmarksJson,
                            payload.ManagedSites,
                            owner.Value).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("bookmarks.outbox", $"Bookmark cloud upload failed (attempt {attempt}): {ex.Message}");
                        if (attempt >= MaxFlushAttempts)
                        {
                            return;
                        }

                        if (!await DelayForRetryAsync(ComputeBackoffDelay(attempt)).ConfigureAwait(false))
                        {
                            return;
                        }

                        continue;
                    }

                    if (!uploaded)
                    {
                        if (attempt >= MaxFlushAttempts)
                        {
                            return;
                        }

                        if (!await DelayForRetryAsync(ComputeBackoffDelay(attempt)).ConfigureAwait(false))
                        {
                            return;
                        }

                        continue;
                    }

                    ClearFlagIfUnchanged(flag.Sequence);
                    return;
                }
            }
            finally
            {
                FlushGate.Release();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Bookmark flush failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _activeFlushes);
        }
    }


    public static async Task WaitForPendingAsync(TimeSpan timeout)
    {
        if (HasPending && Volatile.Read(ref _activeFlushes) == 0)
        {
            KickFlush();
        }

        if (!HasPending || Volatile.Read(ref _activeFlushes) == 0 || timeout <= TimeSpan.Zero)
        {
            return;
        }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            while (HasPending && Volatile.Read(ref _activeFlushes) != 0)
            {
                await Task.Delay(WaitPollMs, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }


    public static bool HasPending
    {
        get
        {
            try
            {
                lock (Gate)
                {
                    return ReadFlagLocked() is not null;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("bookmarks.outbox", $"HasPending check failed: {ex.Message}");
                return false;
            }
        }
    }

    private static void KickFlush()
    {
        try
        {
            _ = FlushAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Bookmark-outbox kick failed: {ex.Message}");
        }
    }

    internal const int CloudBodyLimitBytes = 512 * 1024;
    private const int CloudRequestReserveBytes = 8 * 1024;
    private const int MaxCloudBookmarkRows = 10_000;
    private const int MaxManagedSites = 800;
    private const int MaxSiteBytes = 64;
    private const int MaxSeriesIdBytes = 256;
    private const int MaxTitleBytes = 1024;
    private const int MaxImageBytes = 4096;
    private const int MaxSectionBytes = 256;

    internal enum BookmarkCloudBuildStatus
    {
        Ready,
        Unreadable,
        TooLarge,
    }

    internal readonly record struct BookmarkCloudUpload(string BookmarksJson, string[] ManagedSites);

    private sealed class CloudBookmark
    {
        public string Site { get; init; } = string.Empty;
        public string Id { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Image { get; init; } = string.Empty;
        public string Section { get; init; } = string.Empty;
    }

    internal static BookmarkCloudBuildStatus TryBuildCloudUpload(
        string? mangaPath,
        string? animePath,
        string? lightNovelPath,
        IReadOnlyList<string> mangaSites,
        IReadOnlyList<string> animeSites,
        IReadOnlyList<string> lightNovelSites,
        int maxBodyBytes,
        out BookmarkCloudUpload upload)
    {
        upload = default;
        var rows = new List<CloudBookmark>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!TryAppendMode(mangaPath, mangaSites, rows, seen, managed)
            || !TryAppendMode(animePath, animeSites, rows, seen, managed)
            || !TryAppendMode(lightNovelPath, lightNovelSites, rows, seen, managed))
        {
            return BookmarkCloudBuildStatus.Unreadable;
        }

        if (rows.Count > MaxCloudBookmarkRows || managed.Count > MaxManagedSites)
        {
            return BookmarkCloudBuildStatus.TooLarge;
        }

        var bookmarksJson = JsonSerializer.Serialize(rows);
        var sites = managed.OrderBy(site => site, StringComparer.Ordinal).ToArray();
        var envelope = JsonSerializer.Serialize(new
        {
            token = "",
            operation = "UPSERT_BOOKMARKS",
            data = bookmarksJson,
            managed_sites = sites,
        });
        if (Encoding.UTF8.GetByteCount(envelope) + CloudRequestReserveBytes > maxBodyBytes)
        {
            return BookmarkCloudBuildStatus.TooLarge;
        }

        upload = new BookmarkCloudUpload(bookmarksJson, sites);
        return BookmarkCloudBuildStatus.Ready;
    }

    private static bool TryReadCloudUpload(out BookmarkCloudUpload upload)
    {
        upload = default;
        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var status = TryBuildCloudUpload(
                ProjectPaths.BookmarksPathForMode(root, AppMediaMode.Manga),
                ProjectPaths.BookmarksPathForMode(root, AppMediaMode.Anime),
                ProjectPaths.BookmarksPathForMode(root, AppMediaMode.LightNovel),
                SiteNameHelper.GetMangaBrowsableSites(includeAdult: true),
                SiteNameHelper.GetAnimeBrowsableSites(),
                SiteNameHelper.GetLightNovelBrowsableSites(),
                CloudBodyLimitBytes,
                out upload);
            if (status == BookmarkCloudBuildStatus.Ready)
            {
                return true;
            }

            AppLogger.Warn(
                "bookmarks.outbox",
                status == BookmarkCloudBuildStatus.TooLarge
                    ? "Bookmark payload exceeds the cloud body limit; keeping the dirty flag."
                    : "Bookmark payload unreadable; keeping the dirty flag.");
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Bookmark payload read failed: {ex.Message}");
            return false;
        }
    }

    private static bool TryAppendMode(
        string? path,
        IReadOnlyList<string> catalog,
        List<CloudBookmark> rows,
        HashSet<string> seen,
        HashSet<string> managed)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return true;
        }

        if (!BookmarkFileStorage.TryReadRows(path, out var parsed))
        {
            return false;
        }

        foreach (var site in catalog)
        {
            if (TryNormalizeSite(site, out var normalized))
            {
                managed.Add(normalized);
            }
        }

        foreach (var row in parsed)
        {
            if (!TryProjectRow(row, out var cloud))
            {
                return false;
            }

            managed.Add(cloud.Site);
            if (seen.Add(cloud.Site + "\u0000" + cloud.Id))
            {
                rows.Add(cloud);
            }
        }

        return true;
    }

    private static bool TryNormalizeSite(string? site, out string normalized)
    {
        normalized = site?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized.Length > 0
            && !string.Equals(normalized, "all", StringComparison.Ordinal)
            && Encoding.UTF8.GetByteCount(normalized) <= MaxSiteBytes;
    }

    private static bool TryProjectRow(MainWindow.BookmarkRow row, out CloudBookmark cloud)
    {
        cloud = new CloudBookmark();
        if (!TryNormalizeSite(row.Site, out var site))
        {
            return false;
        }

        var id = row.Id?.Trim() ?? string.Empty;
        if (id.Length == 0 || Encoding.UTF8.GetByteCount(id) > MaxSeriesIdBytes)
        {
            return false;
        }

        var title = row.Title?.Trim() ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(title) > MaxTitleBytes)
        {
            return false;
        }

        var image = row.Image?.Trim() ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(image) > MaxImageBytes)
        {
            return false;
        }

        var section = string.IsNullOrWhiteSpace(row.Section) ? row.Collection : row.Section;
        section = string.IsNullOrWhiteSpace(section) ? "Uncategorized" : section.Trim();
        if (Encoding.UTF8.GetByteCount(section) > MaxSectionBytes)
        {
            return false;
        }

        cloud = new CloudBookmark
        {
            Site = site,
            Id = id,
            Title = title,
            Image = image,
            Section = section,
        };
        return true;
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

    private static string GetFlagPath()
    {
        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        return Path.Combine(ProjectPaths.DataDirectory(root), DirtyFlagFileName);
    }

    private static DirtyFlag? ReadFlag()
    {
        lock (Gate)
        {
            return ReadFlagLocked();
        }
    }

    private static DirtyFlag? ReadFlagLocked()
    {
        try
        {
            var path = GetFlagPath();
            if (!File.Exists(path))
            {
                return null;
            }

            if (!AtomicFileWriter.TryReadJson<DirtyFlag>(path, JsonOptions, out var flag, out _, MaxFlagFileBytes)
                || flag is null
                || flag.Sequence <= 0)
            {
                return null;
            }

            flag.OwnerUserId = NormalizeOwner(flag.OwnerUserId);
            return flag;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Dirty-flag read failed: {ex.Message}");
            return null;
        }
    }

    private static void WriteFlagLocked(DirtyFlag flag)
    {
        try
        {
            AtomicFileWriter.WriteJsonAtomic(GetFlagPath(), flag, JsonOptions, createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("bookmarks.outbox", "Dirty-flag write failed.", ex);
        }
    }

    private static void ClearFlagIfUnchanged(long sequence)
    {
        try
        {
            lock (Gate)
            {
                var current = ReadFlagLocked();
                if (current is null || current.Sequence != sequence)
                {


                    return;
                }

                var path = GetFlagPath();
                TryDeleteQuietly(path);
                TryDeleteQuietly(path + ".bak");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Dirty-flag clear failed: {ex.Message}");
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks.outbox", $"Stale flag cleanup failed for '{path}': {ex.Message}");
        }
    }

    private static string? NormalizeOwner(string? owner) =>
        string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
}
