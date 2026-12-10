using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public enum OfflineMediaKind
{
    Manga,
    Anime,
    LightNovel,
}


public sealed class OfflineStorageService
{
    private static readonly Lazy<OfflineStorageService> _instance = new(() => new OfflineStorageService());
    public static OfflineStorageService Instance => _instance.Value;


    private readonly SemaphoreSlim _fullLibraryClearLock = new(1, 1);
    private readonly object _snapshotCacheLock = new();
    private OfflineStorageSnapshot? _cachedSnapshot;
    private DateTime _cachedSnapshotUtc = DateTime.MinValue;
    private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(2);
    private int _fullLibraryClearInProgress;

    public const long MinFreeBytesWarning = 1L * 1024 * 1024 * 1024;

    public sealed record SeriesStorageRow(
        string Site,
        string MangaId,
        string Title,
        int ChapterCount,
        long Bytes,
        DateTime LastDownloadedUtc,
        OfflineMediaKind MediaKind = OfflineMediaKind.Manga);

    public sealed record OfflineStorageSnapshot(
        long TotalBytes,


        int SeriesCount,
        int ChapterCount,
        IReadOnlyList<SeriesStorageRow> Series)
    {
        public int AnimeSeriesCount { get; init; }
        public int AnimeEpisodeCount { get; init; }
        public int LightNovelSeriesCount { get; init; }
        public int LightNovelChapterCount { get; init; }
        public int TotalSeriesCount => SeriesCount + AnimeSeriesCount + LightNovelSeriesCount;
        public int TotalItemCount => ChapterCount + AnimeEpisodeCount + LightNovelChapterCount;
    }

    public sealed record IncompleteChapter(
        string Site,
        string MangaId,
        string ChapterId,
        string ChapterName,
        string Reason);

    public sealed record RepairReport(
        int IncompleteCount,
        int OrphanFoldersRecovered,
        IReadOnlyList<IncompleteChapter> Incomplete,
        int BrokenAnimeEntryCount = 0);

    private OfflineStorageService()
    {
    }


    public bool IsFullLibraryClearInProgress => Volatile.Read(ref _fullLibraryClearInProgress) != 0;

    internal static bool IsDownloadAdmissionBlocked(bool fullLibraryClearInProgress) =>
        fullLibraryClearInProgress;

    public string OfflineRootPath
    {
        get
        {
            var root = ProjectPaths.ResolveRepoRoot();
            return ProjectPaths.OfflineDataDirectory(root);
        }
    }

    public Task<OfflineStorageSnapshot> GetSnapshotAsync(CancellationToken ct = default) =>
        Task.Run(() => GetSnapshotCore(ct), ct);

    private OfflineStorageSnapshot GetSnapshotCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_snapshotCacheLock)
        {
            if (_cachedSnapshot is not null && DateTime.UtcNow - _cachedSnapshotUtc < SnapshotCacheTtl)
                return _cachedSnapshot;
        }
        var mangaSummaries = OfflineChapterService.Instance.GetDownloadedSeries();
        var animeSummaries = OfflineAnimeService.Instance.GetDownloadedSeries();
        var novelSummaries = OfflineLightNovelService.Instance.GetDownloadedSeries();
        var rows = new List<SeriesStorageRow>(mangaSummaries.Count + animeSummaries.Count + novelSummaries.Count);
        var mangaBytes = new long[mangaSummaries.Count];
        var animeBytes = new long[animeSummaries.Count];
        var mangaChapterCount = 0;
        var animeEpisodeCount = 0;

        var dirOwners = new Dictionary<string, List<(bool IsAnime, int Index)>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < mangaSummaries.Count; i++)
        {
            RegisterSeriesDirOwner(dirOwners, OfflineChapterService.Instance.GetSeriesDirectory(mangaSummaries[i].Site, mangaSummaries[i].MangaId), isAnime: false, i);
        }
        for (var i = 0; i < animeSummaries.Count; i++)
        {
            RegisterSeriesDirOwner(dirOwners, OfflineAnimeService.Instance.GetSeriesDirectory(animeSummaries[i].Site, animeSummaries[i].SeriesId), isAnime: true, i);
        }

        long diskTotal = 0;
        try
        {
            var offlineRoot = OfflineRootPath;
            if (Directory.Exists(offlineRoot))
            {
                diskTotal = AccumulateSeriesBytes(offlineRoot, dirOwners, mangaBytes, animeBytes, ct);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.storage", $"Orphan size probe failed: {ex.Message}");
        }

        long total = 0;
        for (var i = 0; i < mangaSummaries.Count; i++)
        {
            var s = mangaSummaries[i];
            total += mangaBytes[i];
            mangaChapterCount += s.ChapterCount;
            rows.Add(new SeriesStorageRow(
                s.Site,
                s.MangaId,
                s.Title,
                s.ChapterCount,
                mangaBytes[i],
                s.LastDownloadedUtc,
                OfflineMediaKind.Manga));
        }
        for (var i = 0; i < animeSummaries.Count; i++)
        {
            var s = animeSummaries[i];
            total += animeBytes[i];
            animeEpisodeCount += s.EpisodeCount;
            rows.Add(new SeriesStorageRow(
                s.Site,
                s.SeriesId,
                s.Title,
                s.EpisodeCount,
                animeBytes[i],
                s.LastDownloadedUtc,
                OfflineMediaKind.Anime));
        }
        var novelChapterCount = 0;
        foreach (var s in novelSummaries)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = OfflineLightNovelService.Instance.GetSeriesByteCount(s.Site, s.SeriesId);
            total += bytes;
            novelChapterCount += s.ChapterCount;
            rows.Add(new SeriesStorageRow(
                s.Site,
                s.SeriesId,
                s.Title,
                s.ChapterCount,
                bytes,
                s.LastDownloadedUtc,
                OfflineMediaKind.LightNovel));
        }
        if (diskTotal > total)
        {
            total = diskTotal;
        }

        rows.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        var snapshot = new OfflineStorageSnapshot(total, mangaSummaries.Count, mangaChapterCount, rows)
        {
            AnimeSeriesCount = animeSummaries.Count,
            AnimeEpisodeCount = animeEpisodeCount,
            LightNovelSeriesCount = novelSummaries.Count,
            LightNovelChapterCount = novelChapterCount,
        };
        lock (_snapshotCacheLock)
        {
            _cachedSnapshot = snapshot;
            _cachedSnapshotUtc = DateTime.UtcNow;
        }
        return snapshot;
    }

    public long GetFreeBytesOnOfflineVolume()
    {
        try
        {
            var root = OfflineRootPath;
            var full = Path.GetFullPath(root);
            var rootPath = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return long.MaxValue;
            }

            var drive = new DriveInfo(rootPath);
            return drive.IsReady ? drive.AvailableFreeSpace : long.MaxValue;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.storage", $"Free space check failed: {ex.Message}");
            return long.MaxValue;
        }
    }

    public bool HasLowFreeSpace(long thresholdBytes = MinFreeBytesWarning)
    {
        return GetFreeBytesOnOfflineVolume() < thresholdBytes;
    }

    internal static string FormatUsageSummary(OfflineStorageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var size = FormatBytes(snapshot.TotalBytes);
        var hasAnime = snapshot.AnimeSeriesCount > 0 || snapshot.AnimeEpisodeCount > 0;
        var hasNovels = snapshot.LightNovelSeriesCount > 0 || snapshot.LightNovelChapterCount > 0;
        if (!hasAnime && !hasNovels)
        {
            return $"{snapshot.SeriesCount} series · {snapshot.ChapterCount} chapters · {size} on disk";
        }

        if (snapshot.SeriesCount <= 0 && snapshot.ChapterCount <= 0 && !hasNovels)
        {
            return $"{snapshot.AnimeSeriesCount} anime series · {snapshot.AnimeEpisodeCount} episodes · {size} on disk";
        }

        var parts = new List<string>();
        if (snapshot.SeriesCount > 0 || snapshot.ChapterCount > 0)
        {
            parts.Add($"{snapshot.SeriesCount} manga series · {snapshot.ChapterCount} chapters");
        }

        if (hasAnime)
        {
            parts.Add($"{snapshot.AnimeSeriesCount} anime series · {snapshot.AnimeEpisodeCount} episodes");
        }

        if (hasNovels)
        {
            parts.Add($"{snapshot.LightNovelSeriesCount} novel series · {snapshot.LightNovelChapterCount} chapters");
        }

        return string.Join(" · ", parts) + $" · {size} on disk";
    }

    public async Task<RepairReport> ScanIntegrityAsync(CancellationToken ct = default)
    {


        await _fullLibraryClearLock.WaitAsync(ct).ConfigureAwait(false);
        var downloadsWerePaused = OfflineDownloadQueue.Instance.IsPaused;
        long maintenancePauseGeneration = 0;
        try
        {


            maintenancePauseGeneration = OfflineDownloadQueue.Instance.BeginMaintenancePause();
            await OfflineDownloadQueue.Instance
                .WaitForWorkersAsync(ct)
                .ConfigureAwait(false);
            return await Task.Run(() =>
            {

                var before = OfflineChapterService.Instance.GetDownloadedSeries().Count;
                OfflineChapterService.Instance.RebuildMissingFromDisk();
                var after = OfflineChapterService.Instance.GetDownloadedSeries().Count;
                var recovered = Math.Max(0, after - before);
                var prunedAnime = OfflineAnimeService.Instance.PruneBrokenEntries();

                var incomplete = new List<IncompleteChapter>();
                foreach (var entry in OfflineChapterService.Instance.GetAllChapterEntries())
                {
                    ct.ThrowIfCancellationRequested();
                    if (OfflineChapterService.Instance.HasChapter(entry.Site, entry.MangaId, entry.ChapterId))
                    {
                        continue;
                    }

                    incomplete.Add(new IncompleteChapter(
                        entry.Site,
                        entry.MangaId,
                        entry.ChapterId,
                        entry.ChapterName,
                        "Missing page files on disk"));


                    try
                    {
                        OfflineChapterService.Instance.RemoveChapterFromIndex(entry.Site, entry.MangaId, entry.ChapterId);
                    }
                    catch
                    {

                    }
                }

                InvalidateSnapshotCache();
                return new RepairReport(incomplete.Count, recovered, incomplete, prunedAnime);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!downloadsWerePaused)
            {
                OfflineDownloadQueue.Instance.ResumeIfStillPausedByMaintenance(maintenancePauseGeneration);
            }
            _fullLibraryClearLock.Release();
        }
    }

    public async Task DeleteAllOfflineAsync(CancellationToken ct = default)
    {
        await _fullLibraryClearLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _fullLibraryClearInProgress, 1);

            try
            {
                OfflineDownloadQueue.Instance.CancelAll();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("offline.storage", $"CancelAll before wipe failed: {ex.Message}");
            }


            await OfflineAnimeService.Instance.DeleteAllOfflineAsync(ct).ConfigureAwait(false);
            await OfflineChapterService.Instance.DeleteAllOfflineAsync(ct).ConfigureAwait(false);
            await OfflineLightNovelService.Instance.DeleteAllOfflineAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            InvalidateSnapshotCache();
            Volatile.Write(ref _fullLibraryClearInProgress, 0);
            _fullLibraryClearLock.Release();
        }
    }

    private void InvalidateSnapshotCache()
    {
        lock (_snapshotCacheLock)
        {
            _cachedSnapshot = null;
            _cachedSnapshotUtc = DateTime.MinValue;
        }
    }

    private static readonly string[] ByteUnits = ["KB", "MB", "GB", "TB"];

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes / 1024.0;
        string[] units = ByteUnits;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{value:0} {units[unit]}"
            : $"{value:0.##} {units[unit]}";
    }

    private static long AccumulateSeriesBytes(
        string offlineRoot,
        Dictionary<string, List<(bool IsAnime, int Index)>> dirOwners,
        long[] mangaBytes,
        long[] animeBytes,
        CancellationToken ct)
    {
        long diskTotal = 0;
        var rootFull = NormalizeDirectoryPath(offlineRoot);
        if (rootFull is null)
        {
            return 0;
        }

        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var file in new DirectoryInfo(offlineRoot).EnumerateFiles("*", opts))
            {
                ct.ThrowIfCancellationRequested();
                long length;
                try
                {
                    length = file.Length;
                }
                catch
                {
                    continue;
                }

                diskTotal += length;
                var owner = FindSeriesDirOwner(file.FullName, rootFull, dirOwners);
                if (owner is not null)
                {
                    foreach (var (isAnime, index) in dirOwners[owner])
                    {
                        if (isAnime)
                        {
                            animeBytes[index] += length;
                        }
                        else
                        {
                            mangaBytes[index] += length;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.storage", $"Directory size failed for {offlineRoot}: {ex.Message}");
        }

        return diskTotal;
    }

    private static void RegisterSeriesDirOwner(
        Dictionary<string, List<(bool IsAnime, int Index)>> dirOwners,
        string? dir,
        bool isAnime,
        int index)
    {
        var full = NormalizeDirectoryPath(dir);
        if (full is null)
        {
            return;
        }

        if (!dirOwners.TryGetValue(full, out var owners))
        {
            owners = new List<(bool IsAnime, int Index)>();
            dirOwners[full] = owners;
        }

        owners.Add((isAnime, index));
    }

    private static string? FindSeriesDirOwner(
        string file,
        string rootFull,
        Dictionary<string, List<(bool IsAnime, int Index)>> dirOwners)
    {
        string? dir;
        try
        {
            dir = Path.GetDirectoryName(file);
        }
        catch
        {
            return null;
        }

        while (!string.IsNullOrEmpty(dir))
        {
            if (dirOwners.ContainsKey(dir))
            {
                return dir;
            }

            if (dir.Length <= rootFull.Length)
            {
                return null;
            }

            try
            {
                dir = Path.GetDirectoryName(dir);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static string? NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }
}
