using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nf10.Core.Models;
using Nf10.Core.Services;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;

public sealed class OfflineChapterService
{
    private const long MaxIndexFileBytes = 32L * 1024 * 1024;

    public event Action<string, string, string, double>? DownloadProgressChanged;
    public event Action<string, string, string, string>? DownloadStateChanged;


    private void RaiseDownloadProgress(string site, string mangaId, string chapterId, double progress)
    {
        if (DownloadProgressChanged is not { } handlers) return;
        foreach (var d in handlers.GetInvocationList())
        {
            if (d is not Action<string, string, string, double> handler) continue;
            try
            {
                if (handler.Target is System.Windows.Threading.DispatcherObject dispatcherObj && !dispatcherObj.CheckAccess())
                {
                    _ = dispatcherObj.Dispatcher.BeginInvoke(() => handler(site, mangaId, chapterId, progress));
                }
                else
                {
                    handler(site, mangaId, chapterId, progress);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("offline", $"DownloadProgressChanged listener failed: {ex.Message}");
            }
        }
    }

    private void RaiseDownloadState(string site, string mangaId, string chapterId, string state)
    {
        if (DownloadStateChanged is not { } handlers) return;
        foreach (var d in handlers.GetInvocationList())
        {
            if (d is not Action<string, string, string, string> handler) continue;
            try
            {
                if (handler.Target is System.Windows.Threading.DispatcherObject dispatcherObj && !dispatcherObj.CheckAccess())
                {
                    _ = dispatcherObj.Dispatcher.BeginInvoke(() => handler(site, mangaId, chapterId, state));
                }
                else
                {
                    handler(site, mangaId, chapterId, state);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("offline", $"DownloadStateChanged listener failed: {ex.Message}");
            }
        }
    }

    public sealed class OfflineChapterEntry
    {
        public string Site { get; set; } = string.Empty;
        public string MangaId { get; set; } = string.Empty;
        public string MangaTitle { get; set; } = string.Empty;
        public string? CoverUrl { get; set; }
        public string? LocalCoverPath { get; set; }
        public string Synopsis { get; set; } = string.Empty;
        public string ChapterId { get; set; } = string.Empty;
        public string ChapterName { get; set; } = string.Empty;
        public List<string> PageUrls { get; set; } = [];
        public DateTime DownloadedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class OfflineSeriesSummary
    {
        public string Site { get; init; } = string.Empty;
        public string MangaId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Synopsis { get; init; } = string.Empty;
        public string? CoverUrl { get; init; }
        public int ChapterCount { get; init; }
        public DateTime LastDownloadedUtc { get; init; }
        public string? LocalCoverPath { get; init; }
    }

    private sealed class OfflineStore
    {
        public int Version { get; set; } = 1;
        public List<OfflineChapterEntry> Chapters { get; set; } = [];
    }

    private static readonly Lazy<OfflineChapterService> _instance = new(() => new OfflineChapterService());
    public static OfflineChapterService Instance => _instance.Value;

    private readonly object _gate = new();
    private readonly object _indexWriteGate = new();
    private readonly Task _storeReady;
    private string _path = string.Empty;
    private int _indexGeneration;
    private int _indexWrittenGeneration;
    private sealed record ScannedChapter(
        string Site,
        string MangaId,
        string ChapterId,
        string Key,
        List<string> Pages,
        string? LocalCoverPath,
        DateTime CreatedUtc);
    private sealed class ChapterDownloadGate
    {
        public readonly SemaphoreSlim Sem = new(1, 1);
        public readonly object Sync = new();
        public int RefCount;
        public bool Retired;
    }

    private readonly ConcurrentDictionary<string, ChapterDownloadGate> _chapterDownloadLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, byte> _seriesDeleting = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int PageCount, long CheckedTick, bool Exists)> _chapterVerificationCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _deleteSeriesLock = new(1, 1);
    private OfflineStore _store = new();

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".apng",
    };
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex ChapterNumberRegex = new("(\\d+(?:\\.\\d+)?)", RegexOptions.Compiled);
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<char> InvalidFileNameCharSet = new(InvalidFileNameChars);


    private const long MinStoredPageBytes = 200;


    internal const int MaxChapterPageCount = 3000;
    internal const int MaxChapterPageUrlLength = 16 * 1024;

    private OfflineChapterService()
    {
        _storeReady = Task.Run(InitializeStoreFromDisk);
    }

    private void InitializeStoreFromDisk()
    {
        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            _path = ProjectPaths.OfflineChaptersPath(root);
            Load();
            var rebuild = false;
            lock (_gate)
            {
                rebuild = _store.Chapters.Count == 0;
            }

            if (rebuild)
            {
                RebuildMissingFromDiskCore();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("offline", "Offline chapter store initialization failed.", ex);
            throw;
        }
    }

    private void EnsureStoreReady()
    {
        var ready = _storeReady;
        if (!ready.IsCompleted)
        {
            ready.GetAwaiter().GetResult();
        }
    }

    public void RebuildMissingFromDisk()
    {
        EnsureStoreReady();
        RebuildMissingFromDiskCore();
    }

    private void RebuildMissingFromDiskCore()
    {
        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            var baseDir = ProjectPaths.OfflineDataDirectory(root);
            if (!Directory.Exists(baseDir)) return;
            var animeDirectory = Path.GetFullPath(ProjectPaths.OfflineAnimeDirectory(root));

            var scanned = ScanChapterDirectories(baseDir, animeDirectory);
            Dictionary<string, OfflineChapterEntry> indexed;
            lock (_gate)
            {
                indexed = new Dictionary<string, OfflineChapterEntry>(StringComparer.Ordinal);
                foreach (var entry in _store.Chapters)
                {
                    var key = BuildKey(entry.Site, entry.MangaId, entry.ChapterId);
                    if (key is null || indexed.ContainsKey(key))
                    {
                        continue;
                    }

                    indexed[key] = CloneEntry(entry);
                }
            }

            var pagesExist = new Dictionary<string, bool>(indexed.Count, StringComparer.Ordinal);
            foreach (var pair in indexed)
            {
                pagesExist[pair.Key] = ChapterPagesExistOnDisk(pair.Value);
            }

            IndexSnapshot? snapshot = null;
            var addedCount = 0;
            var repairedCount = 0;
            lock (_gate)
            {
                foreach (var chapter in scanned)
                {
                    var existing = _store.Chapters.FirstOrDefault(c =>
                        BuildKey(c.Site, c.MangaId, c.ChapterId) == chapter.Key);
                    var known = indexed.GetValueOrDefault(chapter.Key);
                    var pagesMatchKnown = existing is not null
                        && known is not null
                        && SamePageList(existing.PageUrls, known.PageUrls);
                    var existingPagesOk = pagesMatchKnown
                        && pagesExist.TryGetValue(chapter.Key, out var exists)
                        && exists;
                    if (!pagesMatchKnown && existing is not null && existing.PageUrls is { Count: > 0 })
                    {
                        existingPagesOk = ChapterPagesExistOnDisk(existing);
                    }

                    if (existing is not null && existingPagesOk)
                    {
                        if (string.IsNullOrWhiteSpace(existing.LocalCoverPath) &&
                            !string.IsNullOrWhiteSpace(chapter.LocalCoverPath))
                        {
                            existing.LocalCoverPath = chapter.LocalCoverPath;
                            repairedCount++;
                        }

                        continue;
                    }

                    if (existing is not null)
                    {
                        existing.PageUrls = chapter.Pages;
                        if (string.IsNullOrWhiteSpace(existing.LocalCoverPath) &&
                            !string.IsNullOrWhiteSpace(chapter.LocalCoverPath))
                        {
                            existing.LocalCoverPath = chapter.LocalCoverPath;
                        }

                        repairedCount++;
                        continue;
                    }

                    _store.Chapters.Add(new OfflineChapterEntry
                    {
                        Site = chapter.Site,
                        MangaId = chapter.MangaId,
                        ChapterId = chapter.ChapterId,
                        MangaTitle = chapter.MangaId,
                        ChapterName = string.IsNullOrWhiteSpace(chapter.ChapterId) ? "Chapter" : $"Chapter {chapter.ChapterId}",
                        PageUrls = chapter.Pages,
                        LocalCoverPath = chapter.LocalCoverPath,
                        DownloadedAtUtc = chapter.CreatedUtc,
                    });
                    addedCount++;
                }

                if (addedCount > 0 || repairedCount > 0)
                {
                    snapshot = CaptureIndexSnapshot();
                    AppLogger.Info(
                        "offline",
                        $"Disk rebuild: recovered {addedCount} chapter(s), repaired {repairedCount} index row(s).");
                }
            }

            if (snapshot is not null)
            {
                PersistIndexSnapshot(snapshot, rethrow: false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("offline", "RebuildMissingFromDisk failed.", ex);
        }
    }

    private static List<ScannedChapter> ScanChapterDirectories(string baseDir, string animeDirectory)
    {
        var scanned = new List<ScannedChapter>();
        foreach (var siteDir in Directory.EnumerateDirectories(baseDir))
        {
            if (string.Equals(Path.GetFullPath(siteDir), animeDirectory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sitePathSegment = NormalizeSite(Path.GetFileName(siteDir));
            foreach (var mangaDir in Directory.EnumerateDirectories(siteDir))
            {
                try
                {
                    var mangaPathSegment = SanitizePathComponent(Path.GetFileName(mangaDir));
                    string? localCoverPath = null;
                    var coverFile = Directory.EnumerateFiles(mangaDir).FirstOrDefault(f =>
                    {
                        var ext = Path.GetExtension(f).ToLowerInvariant();
                        return AllowedImageExtensions.Contains(ext)
                            && Path.GetFileNameWithoutExtension(f).Equals("cover", StringComparison.OrdinalIgnoreCase);
                    });
                    if (coverFile is not null)
                    {
                        localCoverPath = BuildStoredRelativePath(sitePathSegment, mangaPathSegment, Path.GetFileName(coverFile));
                    }

                    foreach (var chapterDir in Directory.EnumerateDirectories(mangaDir))
                    {
                        try
                        {
                            var chapterPathSegment = SanitizePathComponent(Path.GetFileName(chapterDir));
                            var key = BuildKey(sitePathSegment, mangaPathSegment, chapterPathSegment);
                            if (key is null)
                            {
                                continue;
                            }

                            var pages = Directory.EnumerateFiles(chapterDir)
                                .Where(IsUsableOfflinePageFile)
                                .OrderBy(f => f)
                                .Select(f => BuildStoredRelativePath(sitePathSegment, mangaPathSegment, chapterPathSegment, Path.GetFileName(f)))
                                .Where(IsSafeStoredPagePath)
                                .OfType<string>()
                                .ToList();
                            if (pages.Count == 0)
                            {
                                continue;
                            }

                            scanned.Add(new ScannedChapter(
                                sitePathSegment,
                                mangaPathSegment,
                                chapterPathSegment,
                                key,
                                pages,
                                localCoverPath,
                                Directory.GetCreationTimeUtc(chapterDir)));
                        }
                        catch (Exception chapEx)
                        {
                            AppLogger.Warn("offline", $"Skipped corrupt chapter dir during rebuild: {chapEx.Message}");
                        }
                    }
                }
                catch (Exception mangaEx)
                {
                    AppLogger.Warn("offline", $"Skipped manga dir during rebuild: {mangaEx.Message}");
                }
            }
        }

        return scanned;
    }

    public bool HasChapter(string site, string mangaId, string chapterId)
    {
        EnsureStoreReady();
        var key = BuildKey(site, mangaId, chapterId);
        if (key is null)
        {
            return false;
        }

        OfflineChapterEntry? entry;
        lock (_gate)
        {
            entry = _store.Chapters.FirstOrDefault(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
        }

        if (entry is null)
        {
            return false;
        }


        return ChapterPagesExistOnDisk(entry);
    }


    private bool ChapterPagesExistOnDisk(OfflineChapterEntry entry)
    {
        if (entry.PageUrls is null || entry.PageUrls.Count == 0)
        {
            return false;
        }

        var key = BuildKey(entry.Site, entry.MangaId, entry.ChapterId);
        if (key is not null &&
            _chapterVerificationCache.TryGetValue(key, out var cached) &&
            cached.PageCount == entry.PageUrls.Count &&
            (Environment.TickCount64 - cached.CheckedTick < 30_000))
        {
            return cached.Exists;
        }

        bool allExist = true;
        foreach (var page in entry.PageUrls)
        {
            var normalizedPage = NormalizeStoredPagePath(page);
            if (string.IsNullOrWhiteSpace(normalizedPage))
            {
                allExist = false;
                break;
            }

            if (!TryResolveStoredPagePath(normalizedPage, out var fullPath) || !IsUsableOfflinePageFile(fullPath))
            {
                allExist = false;
                break;
            }
        }

        if (key is not null)
        {
            _chapterVerificationCache[key] = (entry.PageUrls.Count, Environment.TickCount64, allExist);
        }

        return allExist;
    }


    public HashSet<string> GetDownloadedChapterIdSet(string site, string mangaId)
    {
        EnsureStoreReady();
        var normalizedSite = NormalizeSite(site);
        var normalizedId = (mangaId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSite) || string.IsNullOrWhiteSpace(normalizedId))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        List<OfflineChapterEntry> candidates;
        lock (_gate)
        {
            candidates = _store.Chapters
                .Where(c => string.Equals(c.MangaId, normalizedId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(NormalizeSite(c.Site), normalizedSite, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chapter in candidates)
        {
            if (ChapterPagesExistOnDisk(chapter))
            {
                ids.Add(chapter.ChapterId);
            }
        }

        return ids;
    }

    public int GetDownloadedChapterCount(string site, string mangaId)
    {
        EnsureStoreReady();
        var seriesKey = BuildSeriesKey(site, mangaId);
        if (seriesKey is null)
        {
            return 0;
        }


        lock (_gate)
        {
            return _store.Chapters.Count(c =>
                BuildSeriesKey(c.Site, c.MangaId) == seriesKey
                && ChapterPagesExistOnDisk(c));
        }
    }

    public IReadOnlyList<OfflineChapterEntry> GetChaptersForSeries(string site, string mangaId)
    {
        EnsureStoreReady();
        var seriesKey = BuildSeriesKey(site, mangaId);
        if (seriesKey is null)
        {
            return [];
        }

        lock (_gate)
        {
            return _store.Chapters
                .Where(c => BuildSeriesKey(c.Site, c.MangaId) == seriesKey)
                .OrderByDescending(c => ChapterSortValue(c.ChapterId, c.ChapterName))
                .ThenByDescending(c => c.ChapterId, StringComparer.OrdinalIgnoreCase)
                .Select(CloneEntry)
                .ToList();
        }
    }

    public IReadOnlyList<ChapterItem> GetChapterItemsForSeries(string site, string mangaId)
    {
        EnsureStoreReady();
        var seriesKey = BuildSeriesKey(site, mangaId);
        if (seriesKey is null)
        {
            return [];
        }

        lock (_gate)
        {
            return _store.Chapters
                .Where(c => BuildSeriesKey(c.Site, c.MangaId) == seriesKey)
                .OrderByDescending(c => ChapterSortValue(c.ChapterId, c.ChapterName))
                .ThenByDescending(c => c.ChapterId, StringComparer.OrdinalIgnoreCase)
                .Select(c => new ChapterItem
                {
                    Id = c.ChapterId,
                    Name = string.IsNullOrWhiteSpace(c.ChapterName) ? c.ChapterId : c.ChapterName,
                    IsRead = false,
                })
                .ToList();
        }
    }

    public IReadOnlyList<OfflineSeriesSummary> GetDownloadedSeries()
    {
        EnsureStoreReady();
        lock (_gate)
        {
            var bySeries = new Dictionary<string, (OfflineChapterEntry Head, int Count, DateTime LatestUtc)>(StringComparer.OrdinalIgnoreCase);
            foreach (var chapter in _store.Chapters)
            {
                var key = BuildSeriesKey(chapter.Site, chapter.MangaId);
                if (key is null) continue;

                if (!bySeries.TryGetValue(key, out var existing))
                {
                    bySeries[key] = (chapter, 1, chapter.DownloadedAtUtc);
                }
                else
                {
                    var isNewer = chapter.DownloadedAtUtc > existing.LatestUtc;
                    var head = isNewer ? chapter : existing.Head;
                    var latestUtc = isNewer ? chapter.DownloadedAtUtc : existing.LatestUtc;
                    bySeries[key] = (head, existing.Count + 1, latestUtc);
                }
            }

            var result = new List<OfflineSeriesSummary>(bySeries.Count);
            foreach (var entry in bySeries.Values)
            {
                var head = entry.Head;
                var title = string.IsNullOrWhiteSpace(head.MangaTitle) ? head.MangaId : head.MangaTitle;
                result.Add(new OfflineSeriesSummary
                {
                    Site = NormalizeSite(head.Site),
                    MangaId = head.MangaId,
                    Title = title,
                    CoverUrl = head.CoverUrl,
                    ChapterCount = entry.Count,
                    LastDownloadedUtc = entry.LatestUtc,
                    LocalCoverPath = head.LocalCoverPath,
                });
            }

            result.Sort(static (a, b) =>
            {
                var cmp = b.LastDownloadedUtc.CompareTo(a.LastDownloadedUtc);
                return cmp != 0 ? cmp : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            return result;
        }
    }

    public OfflineSeriesSummary? GetSeriesSummary(string site, string mangaId)
    {
        EnsureStoreReady();
        var seriesKey = BuildSeriesKey(site, mangaId);
        if (seriesKey is null)
        {
            return null;
        }

        List<OfflineChapterEntry> group;
        lock (_gate)
        {
            group = _store.Chapters
                .Where(c => BuildSeriesKey(c.Site, c.MangaId) == seriesKey)
                .Select(static c => new OfflineChapterEntry
                {
                    Site = c.Site,
                    MangaId = c.MangaId,
                    MangaTitle = c.MangaTitle,
                    CoverUrl = c.CoverUrl,
                    LocalCoverPath = c.LocalCoverPath,
                    Synopsis = c.Synopsis,
                    DownloadedAtUtc = c.DownloadedAtUtc,
                })
                .ToList();
        }

        if (group.Count == 0)
        {
            return null;
        }

        var latest = group.OrderByDescending(c => c.DownloadedAtUtc).FirstOrDefault();
        var any = latest ?? group[0];
        var title = string.IsNullOrWhiteSpace(any.MangaTitle) ? any.MangaId : any.MangaTitle;
        var withCover = group.FirstOrDefault(c =>
            !string.IsNullOrWhiteSpace(c.LocalCoverPath) &&
            TryResolveStoredPagePath(c.LocalCoverPath, out var abs) &&
            File.Exists(abs));
        if (withCover is not null)
        {
            any = withCover;
        }

        return new OfflineSeriesSummary
        {
            Site = NormalizeSite(any.Site),
            MangaId = any.MangaId,
            Title = title,
            Synopsis = any.Synopsis ?? string.Empty,
            CoverUrl = any.CoverUrl,
            ChapterCount = group.Count,
            LastDownloadedUtc = latest?.DownloadedAtUtc ?? DateTime.MinValue,
            LocalCoverPath = any.LocalCoverPath,
        };
    }


    public string? ResolveSeriesCoverDisplayUrl(string site, string mangaId, string? fallbackRemoteUrl = null)
    {
        var summary = GetSeriesSummary(site, mangaId);
        if (summary is not null &&
            !string.IsNullOrWhiteSpace(summary.LocalCoverPath) &&
            TryResolveStoredPagePath(summary.LocalCoverPath, out var abs) &&
            File.Exists(abs))
        {
            try
            {
                return new Uri(abs).AbsoluteUri;
            }
            catch
            {

            }
        }

        if (!string.IsNullOrWhiteSpace(summary?.CoverUrl) && IsAllowedRemoteUrl(summary.CoverUrl))
        {
            return summary.CoverUrl;
        }

        if (!string.IsNullOrWhiteSpace(fallbackRemoteUrl) && IsAllowedRemoteUrl(fallbackRemoteUrl))
        {
            return fallbackRemoteUrl;
        }


        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            var mangaDir = Path.Combine(
                ProjectPaths.OfflineDataDirectory(root),
                NormalizeSite(site),
                SanitizePathComponent(mangaId));
            if (Directory.Exists(mangaDir))
            {
                var coverFile = Directory.EnumerateFiles(mangaDir)
                    .FirstOrDefault(f =>
                    {
                        var name = Path.GetFileNameWithoutExtension(f);
                        return name.Equals("cover", StringComparison.OrdinalIgnoreCase);
                    });
                if (coverFile is not null && File.Exists(coverFile))
                {
                    return new Uri(coverFile).AbsoluteUri;
                }
            }
        }
        catch
        {

        }

        return fallbackRemoteUrl;
    }


    public async Task<string?> EnsureSeriesCoverOnDiskAsync(
        string site,
        MangaDetails details,
        CancellationToken ct,
        string? mangaDir = null,
        string? siteFolder = null,
        string? mangaFolder = null)
    {
        await _storeReady.ConfigureAwait(false);
        ThrowIfFullLibraryClearInProgress();

        if (details is null || string.IsNullOrWhiteSpace(details.Id))
        {
            return null;
        }

        siteFolder ??= NormalizeSite(site);
        mangaFolder ??= SanitizePathComponent(details.Id);
        mangaDir ??= Path.Combine(ProjectPaths.OfflineDataDirectory(ProjectPaths.ResolveRepoRoot()), siteFolder, mangaFolder);
        Directory.CreateDirectory(mangaDir);


        string? existingCover = null;
        try
        {
            existingCover = Directory.EnumerateFiles(mangaDir)
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f)
                    .Equals("cover", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(existingCover) && File.Exists(existingCover))
        {
            var relExisting = BuildStoredRelativePath(siteFolder, mangaFolder, Path.GetFileName(existingCover));
            PatchSeriesLocalCoverPath(site, details.Id, relExisting, details.ImageUrl);
            return relExisting;
        }

        var remoteUrl = details.ImageUrl?.Trim();
        if (string.IsNullOrWhiteSpace(remoteUrl) || !IsAllowedRemoteUrl(remoteUrl))
        {

            lock (_gate)
            {
                var key = BuildSeriesKey(site, details.Id);
                remoteUrl = _store.Chapters
                    .Where(c => BuildSeriesKey(c.Site, c.MangaId) == key)
                    .Select(c => c.CoverUrl)
                    .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u) && IsAllowedRemoteUrl(u!));
            }
        }

        if (string.IsNullOrWhiteSpace(remoteUrl) || !IsAllowedRemoteUrl(remoteUrl))
        {
            return null;
        }

        try
        {
            RaiseDownloadState(site, details.Id, details.Id, "Downloading cover...");
            var ext = GetSafeImageExtension(remoteUrl);
            var coverFileName = $"cover{ext}";
            var coverFilePath = Path.Combine(mangaDir, coverFileName);


            var coverCachedPath = await ImageCacheService.Instance
                .GetOrDownloadAsync(remoteUrl, siteHint: site, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(coverCachedPath) || !File.Exists(coverCachedPath))
            {
                AppLogger.Warn("offline", $"Cover download returned no file for {site}/{details.Id}");
                return null;
            }

            var coverData = await File.ReadAllBytesAsync(coverCachedPath, ct).ConfigureAwait(false);
            if (coverData.Length == 0)
            {
                return null;
            }

            ThrowIfFullLibraryClearInProgress();
            await AtomicFileWriter.WriteBytesAtomicAsync(coverFilePath, coverData, ct, createBackup: false).ConfigureAwait(false);
            var rel = BuildStoredRelativePath(siteFolder, mangaFolder, coverFileName);
            PatchSeriesLocalCoverPath(site, details.Id, rel, remoteUrl);
            return rel;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception coverEx)
        {
            AppLogger.Warn("offline", $"Cover download skipped for {site}/{details.Id}: {coverEx.Message}");
            return null;
        }
    }

    private void PatchSeriesLocalCoverPath(string site, string mangaId, string localCoverRelPath, string? remoteCoverUrl)
    {
        if (string.IsNullOrWhiteSpace(localCoverRelPath))
        {
            return;
        }

        IndexSnapshot? snapshot = null;
        lock (_gate)
        {
            var seriesKey = BuildSeriesKey(site, mangaId);
            if (seriesKey is null)
            {
                return;
            }

            var changed = false;
            foreach (var entry in _store.Chapters)
            {
                if (BuildSeriesKey(entry.Site, entry.MangaId) != seriesKey)
                {
                    continue;
                }

                if (!string.Equals(entry.LocalCoverPath, localCoverRelPath, StringComparison.OrdinalIgnoreCase))
                {
                    entry.LocalCoverPath = localCoverRelPath;
                    changed = true;
                }

                if (string.IsNullOrWhiteSpace(entry.CoverUrl) && !string.IsNullOrWhiteSpace(remoteCoverUrl))
                {
                    entry.CoverUrl = remoteCoverUrl;
                    changed = true;
                }
            }

            if (!changed)
            {
                return;
            }

            snapshot = CaptureIndexSnapshot();
        }

        if (snapshot is not null)
        {
            PersistIndexSnapshot(snapshot, rethrow: false);
        }
    }

    public bool TryGetChapterContent(string site, string mangaId, string chapterId, out ChapterContent content)
    {
        EnsureStoreReady();
        content = null!;
        var key = BuildKey(site, mangaId, chapterId);
        if (key is null)
        {
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            OfflineChapterEntry entry;
            lock (_gate)
            {
                var stored = _store.Chapters.FirstOrDefault(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
                if (stored is null || stored.PageUrls is not { Count: > 0 })
                {
                    return false;
                }

                entry = CloneEntry(stored);
            }

            var validPages = CollectUsablePages(entry.PageUrls);
            if (validPages.Count == entry.PageUrls.Count)
            {
                content = new ChapterContent
                {
                    MangaId = entry.MangaId,
                    ChapterId = entry.ChapterId,
                    PageUrls = validPages,
                };
                return true;
            }

            if (validPages.Count > 0)
            {
                AppLogger.Warn(
                    "offline",
                    $"Incomplete offline chapter {entry.Site}/{entry.MangaId}/{entry.ChapterId}: {validPages.Count}/{entry.PageUrls.Count} pages on disk.");
                return false;
            }

            IndexSnapshot? snapshot = null;
            lock (_gate)
            {
                var stored = _store.Chapters.FirstOrDefault(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
                if (stored is null || stored.PageUrls is not { Count: > 0 })
                {
                    return false;
                }

                if (!SamePageList(stored.PageUrls, entry.PageUrls))
                {
                    continue;
                }

                _store.Chapters.RemoveAll(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
                _chapterVerificationCache.TryRemove(key, out _);
                snapshot = CaptureIndexSnapshot();
            }

            if (snapshot is not null)
            {
                PersistIndexSnapshot(snapshot, rethrow: false, leaveUiThread: true);
            }

            return false;
        }

        return false;
    }

    public void UpsertChapter(string site, MangaDetails details, ChapterItem chapter, IReadOnlyList<string> pageUrls, string? localCoverPath = null, string? synopsis = null)
    {
        EnsureStoreReady();
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(details?.Id) || string.IsNullOrWhiteSpace(chapter?.Id))
        {
            return;
        }

        var normalizedSite = NormalizeSite(site);
        var normalizedMangaId = (details.Id ?? string.Empty).Trim();
        var normalizedChapterId = (chapter.Id ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSite) || string.IsNullOrWhiteSpace(normalizedMangaId) || string.IsNullOrWhiteSpace(normalizedChapterId))
        {
            return;
        }

        var distinctPages = pageUrls
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(NormalizeStoredPagePath)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Where(IsSafeStoredPagePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OfType<string>()
            .ToList();
        if (distinctPages.Count == 0)
        {
            return;
        }

        var entry = new OfflineChapterEntry
        {
            Site = normalizedSite,
            MangaId = normalizedMangaId,
            MangaTitle = (details.Title ?? string.Empty).Trim(),
            CoverUrl = details.ImageUrl,
            LocalCoverPath = NormalizeStoredPagePath(localCoverPath),
            Synopsis = synopsis ?? details.Description ?? string.Empty,
            ChapterId = normalizedChapterId,
            ChapterName = (chapter.Name ?? string.Empty).Trim(),
            PageUrls = distinctPages,
            DownloadedAtUtc = DateTime.UtcNow,
        };

        IndexSnapshot snapshot;
        lock (_gate)
        {
            ThrowIfFullLibraryClearInProgress();

            var key = BuildKey(normalizedSite, normalizedMangaId, normalizedChapterId);
            var index = _store.Chapters.FindIndex(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
            if (index >= 0)
            {
                _store.Chapters[index] = entry;
            }
            else
            {
                _store.Chapters.Add(entry);
            }

            if (key is not null)
            {
                _chapterVerificationCache[key] = (entry.PageUrls.Count, Environment.TickCount64, true);
            }

            snapshot = CaptureIndexSnapshot();
        }

        PersistIndexSnapshot(snapshot, rethrow: true);
    }


    public void UpdateSeriesTitle(string site, string mangaId, string title)
    {
        EnsureStoreReady();
        if (string.IsNullOrWhiteSpace(title)) return;
        var seriesKey = BuildSeriesKey(site, mangaId);
        if (seriesKey is null) return;

        IndexSnapshot? snapshot = null;
        lock (_gate)
        {
            var changed = false;
            foreach (var c in _store.Chapters)
            {
                if (BuildSeriesKey(c.Site, c.MangaId) == seriesKey &&
                    (string.IsNullOrWhiteSpace(c.MangaTitle) ||
                     string.Equals(c.MangaTitle, mangaId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(c.MangaTitle, c.MangaId, StringComparison.OrdinalIgnoreCase)))
                {
                    c.MangaTitle = title;
                    changed = true;
                }
            }

            if (changed)
            {
                snapshot = CaptureIndexSnapshot();
            }
        }

        if (snapshot is not null)
        {
            PersistIndexSnapshot(snapshot, rethrow: false, leaveUiThread: true);
        }
    }

    public void RemoveChapterFromIndex(string site, string mangaId, string chapterId)
    {
        EnsureStoreReady();
        var key = BuildKey(site, mangaId, chapterId);
        if (key is null)
        {
            return;
        }

        IndexSnapshot? snapshot = null;
        lock (_gate)
        {
            var removed = _store.Chapters.RemoveAll(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
            if (removed > 0)
            {
                _chapterVerificationCache.TryRemove(key, out _);
                snapshot = CaptureIndexSnapshot();
            }
        }

        if (snapshot is not null)
        {
            PersistIndexSnapshot(snapshot, rethrow: false);
        }
    }


    public string? GetSeriesDirectory(string site, string mangaId)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            return null;
        }

        var root = ProjectPaths.ResolveRepoRoot();
        var baseDir = ProjectPaths.OfflineDataDirectory(root);
        return Path.Combine(baseDir, NormalizeSite(site), SanitizePathComponent(mangaId));
    }


    public IReadOnlyList<OfflineChapterEntry> GetAllChapterEntries()
    {
        EnsureStoreReady();
        lock (_gate)
        {
            return _store.Chapters.Select(CloneEntry).ToList();
        }
    }


    public async Task DeleteAllOfflineAsync(CancellationToken ct = default)
    {
        await _storeReady.ConfigureAwait(false);
        await _deleteSeriesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitForActiveDownloadsAsync(ct).ConfigureAwait(false);

            List<string> seriesKeys;
            lock (_gate)
            {
                seriesKeys = _store.Chapters
                    .Select(c => BuildSeriesKey(c.Site, c.MangaId))
                    .Where(k => k is not null)
                    .Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            foreach (var key in seriesKeys)
            {
                _seriesDeleting[key] = 0;
            }

            try
            {
                foreach (var key in seriesKeys)
                {
                    ct.ThrowIfCancellationRequested();
                    await WaitForSeriesDownloadLocksAsync(key, ct).ConfigureAwait(false);
                }

                var deleteFailure = await Task.Run<Exception?>(() =>
                {
                    try
                    {
                        var root = ProjectPaths.ResolveRepoRoot();
                        var baseDir = ProjectPaths.OfflineDataDirectory(root);
                        if (Directory.Exists(baseDir))
                        {
                            Directory.Delete(baseDir, true);
                        }

                        Directory.CreateDirectory(baseDir);
                        return null;
                    }
                    catch (Exception delEx)
                    {
                        AppLogger.Warn("offline", $"Delete of offline root failed: {delEx.Message}");
                        return delEx;
                    }
                }, CancellationToken.None).ConfigureAwait(false);

                if (deleteFailure is not null)
                {
                    throw new IOException("The offline library files could not be deleted. Close any app using them and try again.", deleteFailure);
                }

                IndexSnapshot? snapshot = null;
                lock (_gate)
                {
                    _store.Chapters.Clear();
                    _chapterVerificationCache.Clear();
                    snapshot = CaptureIndexSnapshot();
                }

                if (snapshot is not null)
                {
                    PersistIndexSnapshot(snapshot, rethrow: true);
                }

                foreach (var key in seriesKeys)
                {
                    await RemoveSeriesDownloadLocksWhenIdleAsync(key, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var key in seriesKeys)
                {
                    _seriesDeleting.TryRemove(key, out _);
                }
            }
        }
        finally
        {
            _deleteSeriesLock.Release();
        }
    }

    public async Task DeleteSeriesAsync(string site, string mangaId, CancellationToken ct = default)
    {
        var seriesKey = BuildSeriesKey(site, mangaId);
        if (seriesKey is null) return;

        await _storeReady.ConfigureAwait(false);
        await _deleteSeriesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _seriesDeleting[seriesKey] = 0;


            OfflineDownloadQueue.Instance.CancelSeries(site, mangaId);
            await WaitForSeriesDownloadLocksAsync(seriesKey, ct).ConfigureAwait(false);

            var deleteFailure = await Task.Run<Exception?>(() =>
            {
                try
                {
                    var mangaDir = GetSeriesDirectory(site, mangaId);
                    if (mangaDir is not null && Directory.Exists(mangaDir))
                    {
                        Directory.Delete(mangaDir, true);
                    }

                    return null;
                }
                catch (Exception delEx)
                {
                    AppLogger.Warn("offline", $"Delete of offline series dir failed for {site}/{mangaId}: {delEx.Message}");
                    return delEx;
                }
            }, CancellationToken.None).ConfigureAwait(false);

            if (deleteFailure is not null)
            {
                throw new IOException("The offline series files could not be deleted. Close any app using them and try again.", deleteFailure);
            }

            IndexSnapshot? snapshot = null;
            lock (_gate)
            {
                _store.Chapters.RemoveAll(c => BuildSeriesKey(c.Site, c.MangaId) == seriesKey);
                _chapterVerificationCache.Clear();
                snapshot = CaptureIndexSnapshot();
            }

            if (snapshot is not null)
            {
                PersistIndexSnapshot(snapshot, rethrow: true);
            }

            await RemoveSeriesDownloadLocksWhenIdleAsync(seriesKey, ct).ConfigureAwait(false);
        }
        finally
        {
            _seriesDeleting.TryRemove(seriesKey, out _);
            _deleteSeriesLock.Release();
        }
    }

    internal async Task WaitForActiveDownloadsAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var entries = _chapterDownloadLocks.Values.ToArray();
            if (entries.Length == 0)
            {
                return;
            }

            foreach (var gate in entries)
            {
                try
                {
                    await gate.Sem.WaitAsync(ct).ConfigureAwait(false);
                    try { gate.Sem.Release(); } catch (ObjectDisposedException) { }
                }
                catch (ObjectDisposedException)
                {


                }
            }

            if (!_chapterDownloadLocks.Values.Any(gate => Volatile.Read(ref gate.RefCount) > 0))
            {
                return;
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    private async Task WaitForSeriesDownloadLocksAsync(string seriesKey, CancellationToken ct)
    {
        var seriesPrefix = seriesKey + "|";


        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var entries = _chapterDownloadLocks
                .Where(e => e.Key.StartsWith(seriesPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Value)
                .ToArray();
            if (entries.Length == 0)
            {
                return;
            }

            foreach (var gate in entries)
            {
                try
                {

                    await gate.Sem.WaitAsync(ct).ConfigureAwait(false);
                    try { gate.Sem.Release(); } catch (ObjectDisposedException) { }
                }
                catch (ObjectDisposedException)
                {

                }
            }

            var stillBusy = _chapterDownloadLocks
                .Where(e => e.Key.StartsWith(seriesPrefix, StringComparison.OrdinalIgnoreCase))
                .Any(e => Volatile.Read(ref e.Value.RefCount) > 0);
            if (!stillBusy)
            {
                return;
            }


            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    private async Task RemoveSeriesDownloadLocksWhenIdleAsync(string seriesKey, CancellationToken ct)
    {
        var seriesPrefix = seriesKey + "|";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var keys = _chapterDownloadLocks.Keys
                .Where(k => k.StartsWith(seriesPrefix, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (keys.Length == 0)
            {
                return;
            }

            var anyBusy = false;
            foreach (var key in keys)
            {
                if (!_chapterDownloadLocks.TryGetValue(key, out var gate))
                {
                    continue;
                }

                if (TryRetireChapterDownloadGate(key, gate))
                {
                    continue;
                }

                lock (gate.Sync)
                {
                    anyBusy |= gate.RefCount > 0;
                }
            }

            if (!anyBusy)
            {
                return;
            }

            await Task.Delay(40, ct).ConfigureAwait(false);
        }
    }

    public async Task DownloadChapterAsync(IScraperService scraper, string site, MangaDetails details, ChapterItem chapter, CancellationToken ct = default)
    {
        await _storeReady.ConfigureAwait(false);
        ThrowIfFullLibraryClearInProgress();

        if (string.IsNullOrWhiteSpace(site) || details == null || chapter == null) return;

        var downloadKey = BuildKey(site, details.Id, chapter.Id);
        if (downloadKey is null)
        {
            return;
        }

        var seriesKey = BuildSeriesKey(site, details.Id);
        if (seriesKey is not null && _seriesDeleting.ContainsKey(seriesKey))
        {
            throw new OperationCanceledException("Series is being deleted; offline download refused.");
        }

        var gate = AcquireChapterDownloadGate(downloadKey);
        var acquired = false;
        string? chapterDir = null;
        try
        {

            if (seriesKey is not null && _seriesDeleting.ContainsKey(seriesKey))
            {
                throw new OperationCanceledException("Series is being deleted; offline download refused.");
            }

            await gate.Sem.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            ThrowIfFullLibraryClearInProgress();

            if (seriesKey is not null && _seriesDeleting.ContainsKey(seriesKey))
            {
                throw new OperationCanceledException("Series is being deleted; offline download refused.");
            }

            ActivityTrackingService.Instance.Record(
                ActivityTrackingService.BucketReading,
                ActivityTrackingService.EventDownload,
                site: site,
                seriesId: details.Id,
                itemId: chapter.Id,
                itemName: chapter.Name,
                detail: "chapter");
            await DownloadChapterCoreAsync(scraper, site, details, chapter, ct, chapterDirPath => chapterDir = chapterDirPath);
        }
        catch (Exception)
        {
            if (!string.IsNullOrWhiteSpace(chapterDir) && Directory.Exists(chapterDir))
            {
                var hadIndexRow = false;
                try
                {
                    var key = BuildKey(site, details.Id, chapter.Id);
                    if (key is not null)
                    {
                        lock (_gate)
                        {
                            hadIndexRow = _store.Chapters.Any(c =>
                                BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
                        }
                    }
                }
                catch
                {
                    hadIndexRow = true;
                }

                if (!hadIndexRow)
                {
                    // Remove the partial chapter before releasing the gate so a retry cannot treat it as complete.
                    try { Directory.Delete(chapterDir, true); }
                    catch (Exception cleanupEx)
                    {
                        AppLogger.Warn("offline", $"Failed to cleanup failed chapter dir: {cleanupEx.Message}");
                    }
                }
            }

            throw;
        }
        finally
        {
            if (acquired)
            {
                try { gate.Sem.Release(); } catch { }
            }

            ReleaseChapterDownloadGate(downloadKey, gate);
        }
    }


    private ChapterDownloadGate AcquireChapterDownloadGate(string downloadKey)
    {
        while (true)
        {
            var gate = _chapterDownloadLocks.GetOrAdd(downloadKey, static _ => new ChapterDownloadGate());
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

    private void ReleaseChapterDownloadGate(string downloadKey, ChapterDownloadGate gate)
    {
        var shouldRetire = false;
        lock (gate.Sync)
        {
            gate.RefCount = Math.Max(0, gate.RefCount - 1);
            shouldRetire = gate.RefCount == 0;
        }

        if (shouldRetire)
        {
            TryRetireChapterDownloadGate(downloadKey, gate);
        }
    }

    private bool TryRetireChapterDownloadGate(string downloadKey, ChapterDownloadGate gate)
    {
        lock (gate.Sync)
        {
            if (gate.Retired || gate.RefCount != 0)
            {
                return false;
            }

            gate.Retired = true;
        }

        _chapterDownloadLocks.TryRemove(new KeyValuePair<string, ChapterDownloadGate>(downloadKey, gate));
        try { gate.Sem.Dispose(); } catch { }
        return true;
    }

    private async Task DownloadChapterCoreAsync(
        IScraperService scraper,
        string site,
        MangaDetails details,
        ChapterItem chapter,
        CancellationToken ct,
        Action<string> onChapterDirReady)
    {
        ThrowIfFullLibraryClearInProgress();

        var mangaId = details.Id ?? "unknown";
        var chapterId = chapter.Id ?? "unknown";

        OfflineChapterEntry? indexedChapter = null;
        lock (_gate)
        {
            var key = BuildKey(site, mangaId, chapterId);
            if (key is not null)
            {
                var entry = _store.Chapters.FirstOrDefault(c => BuildKey(c.Site, c.MangaId, c.ChapterId) == key);
                if (entry is not null && entry.PageUrls is { Count: > 0 })
                {
                    indexedChapter = CloneEntry(entry);
                }
            }
        }

        var chapterAlreadyComplete = false;
        if (indexedChapter is not null)
        {
            chapterAlreadyComplete = CollectUsablePages(indexedChapter.PageUrls).Count == indexedChapter.PageUrls.Count;
        }

        if (chapterAlreadyComplete)
        {


            await EnsureSeriesCoverOnDiskAsync(site, details, ct).ConfigureAwait(false);
            RaiseDownloadProgress(site, mangaId, chapterId, 1.0);
            RaiseDownloadState(site, mangaId, chapterId, "Complete");
            return;
        }

        RaiseDownloadState(site, mangaId, chapterId, "Fetching metadata...");

        ChapterContent? content = null;
        int metadataRetries = 3;
        for (int r = 0; r < metadataRetries; r++)
        {
            try
            {
                content = await scraper.GetChapterContentAsync(
                    site,
                    details.Id ?? "unknown",
                    chapter.Id ?? "unknown",
                    forceRefresh: true,
                    cancellationToken: ct);
                if (content?.PageUrls != null && content.PageUrls.Count > 0)
                    break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (r < metadataRetries - 1)
            {
                await Task.Delay(1000, ct);
            }
        }

        if (content?.PageUrls == null || content.PageUrls.Count == 0)
        {
            throw new Exception("No pages found for this chapter.");
        }

        if (content.PageUrls.Count > MaxChapterPageCount)
        {
            throw new InvalidDataException(
                $"Chapter metadata contains too many pages ({content.PageUrls.Count}; maximum {MaxChapterPageCount}).");
        }

        if (content.PageUrls.Any(url => string.IsNullOrWhiteSpace(url) || url.Length > MaxChapterPageUrlLength))
        {
            throw new InvalidDataException("Chapter metadata contains an invalid or oversized page URL.");
        }

        ThrowIfFullLibraryClearInProgress();

        var root = ProjectPaths.ResolveRepoRoot();
        var baseDir = ProjectPaths.OfflineDataDirectory(root);
        var siteFolder = NormalizeSite(site);
        var mangaFolder = SanitizePathComponent(details.Id ?? "unknown");
        var chapterFolder = SanitizePathComponent(chapter.Id ?? "unknown");

        var mangaDir = Path.Combine(baseDir, siteFolder, mangaFolder);
        Directory.CreateDirectory(mangaDir);

        var chapterDir = Path.Combine(mangaDir, chapterFolder);
        onChapterDirReady(chapterDir);


        Directory.CreateDirectory(chapterDir);


        var localCoverRelPath = await EnsureSeriesCoverOnDiskAsync(site, details, ct, mangaDir, siteFolder, mangaFolder)
            .ConfigureAwait(false);

        RaiseDownloadState(site, details.Id ?? "unknown", chapter.Id ?? "unknown", "Downloading pages...");


        var pageUrls = content.PageUrls
            .Select(NormalizePageUrl)
            .ToList();
        var localPaths = new string?[pageUrls.Count];
        var totalPages = pageUrls.Count;
        var savedCount = 0;


        for (var i = 0; i < totalPages; i++)
        {

            foreach (var ext in AllowedImageExtensions)
            {
                var candidateName = $"{i:D3}{ext}";
                var candidatePath = Path.Combine(chapterDir, candidateName);
                try
                {
                    if (IsUsableOfflinePageFile(candidatePath))
                    {
                        localPaths[i] = BuildStoredRelativePath(siteFolder, mangaFolder, chapterFolder, candidateName);
                        savedCount++;
                        break;
                    }
                }
                catch
                {

                }
            }
        }

        if (savedCount > 0)
        {
            RaiseDownloadProgress(site, mangaId, chapterId, Math.Min(1.0, (double)savedCount / totalPages));
        }


        const int maxPasses = 4;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfFullLibraryClearInProgress();

            var missing = new List<int>(totalPages);
            for (var i = 0; i < totalPages; i++)
            {
                if (string.IsNullOrWhiteSpace(localPaths[i]))
                {
                    missing.Add(i);
                }
            }

            if (missing.Count == 0)
            {
                break;
            }

            if (pass > 0)
            {

                var coolMs = pass switch
                {
                    1 => 1500,
                    2 => 3500,
                    _ => 6000,
                };
                RaiseDownloadState(site, mangaId, chapterId, $"Retrying missing pages ({missing.Count})…");
                await Task.Delay(coolMs, ct).ConfigureAwait(false);
            }


            var concurrency = pass == 0 ? 2 : 1;
            try
            {
                await Parallel.ForEachAsync(
                    missing,
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
                    async (i, _) =>
                    {
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            ThrowIfFullLibraryClearInProgress();

                            var url = pageUrls[i];
                            if (string.IsNullOrWhiteSpace(url) || !IsAllowedRemoteUrl(url))
                            {
                                return;
                            }

                            var ext = GetSafeImageExtension(url);
                            var fileName = $"{i:D3}{ext}";
                            var filePath = Path.Combine(chapterDir, fileName);


                            if (IsUsableOfflinePageFile(filePath))
                            {
                                localPaths[i] = BuildStoredRelativePath(siteFolder, mangaFolder, chapterFolder, fileName);
                                var doneExisting = Interlocked.Increment(ref savedCount);
                                RaiseDownloadProgress(site, mangaId, chapterId, Math.Min(1.0, (double)doneExisting / totalPages));
                                return;
                            }

                            var pageRetries = pass == 0 ? 3 : 4;
                            for (var r = 0; r < pageRetries; r++)
                            {
                                try
                                {
                                    var cachedPath = await ImageCacheService.Instance
                                        .GetOrDownloadAsync(url, siteHint: site, ct)
                                        .ConfigureAwait(false);
                                    if (string.IsNullOrWhiteSpace(cachedPath) || !File.Exists(cachedPath))
                                    {
                                        throw new IOException("Downloaded page payload was empty.");
                                    }

                                    var data = await File.ReadAllBytesAsync(cachedPath, ct).ConfigureAwait(false);
                                    if (data.Length <= MinStoredPageBytes || !ImageCacheService.LooksLikeImageMagicBytes(data))
                                    {
                                        throw new IOException("Downloaded page payload was not a valid image.");
                                    }

                                    ThrowIfFullLibraryClearInProgress();


                                    await AtomicFileWriter.WriteBytesAtomicAsync(
                                            filePath,
                                            data,
                                            ct,
                                            createBackup: false)
                                        .ConfigureAwait(false);
                                    localPaths[i] = BuildStoredRelativePath(siteFolder, mangaFolder, chapterFolder, fileName);
                                    var done = Interlocked.Increment(ref savedCount);
                                    RaiseDownloadProgress(site, mangaId, chapterId, Math.Min(1.0, (double)done / totalPages));
                                    return;
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch when (r < pageRetries - 1)
                                {

                                    var delayMs = (int)(800 * Math.Pow(2, r) * (pass + 1));
                                    await Task.Delay(Math.Min(delayMs, 12_000), ct).ConfigureAwait(false);

                                    try { ImageCacheService.Instance.InvalidateUrl(url); } catch { }
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {


            }
        }

        var savedPages = localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
        if (savedPages.Count == 0)
        {
            throw new Exception("Failed to download any chapter pages (CDN may be rate-limiting). Try again in a moment.");
        }

        if (savedPages.Count != totalPages)
        {

            throw new Exception(
                $"Incomplete chapter download ({savedPages.Count}/{totalPages} pages saved). " +
                "The CDN rate-limited some images — wait a few seconds and download again.");
        }

        ThrowIfFullLibraryClearInProgress();
        UpsertChapter(site, details, chapter, savedPages, localCoverRelPath, details.Description);


        try
        {
            var keep = new HashSet<string>(
                savedPages.Select(p => Path.GetFileName(p.Replace('/', Path.DirectorySeparatorChar))),
                StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(chapterDir))
            {
                var name = Path.GetFileName(file);
                if (name is null || keep.Contains(name))
                {
                    continue;
                }


                if (name.StartsWith("cover", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { File.Delete(file); }
                catch (Exception cleanEx)
                {
                    AppLogger.Warn("offline", $"Failed to remove stale page file {name}: {cleanEx.Message}");
                }
            }
        }
        catch (Exception cleanEx)
        {
            AppLogger.Warn("offline", $"Post-download chapter dir cleanup skipped: {cleanEx.Message}");
        }

        RaiseDownloadState(site, details.Id ?? "unknown", chapter.Id ?? "unknown", "Complete");
    }

    private static void ThrowIfFullLibraryClearInProgress()
    {
        if (OfflineStorageService.IsDownloadAdmissionBlocked(
                OfflineStorageService.Instance.IsFullLibraryClearInProgress))
        {
            throw new OperationCanceledException("Offline library is being cleared; download refused.");
        }
    }


    private static string NormalizePageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + trimmed;
        }

        return trimmed;
    }

    private void Load()
    {
        IndexSnapshot? snapshot = null;
        if (!File.Exists(_path))
        {
            lock (_gate)
            {
                _store = new OfflineStore();
                snapshot = CaptureIndexSnapshot();
            }
        }
        else if (AtomicFileWriter.TryReadJson<OfflineStore>(
            _path,
            CaseInsensitiveJsonOptions,
            out var parsed,
            out var recovered,
            MaxIndexFileBytes))
        {
            lock (_gate)
            {
                _store = parsed ?? new OfflineStore();
                if (recovered)
                {
                    AppLogger.Info("offline", "Recovered offline chapters index from .bak backup.");
                }

                if (NormalizeStoredPathsNoLock())
                {
                    snapshot = CaptureIndexSnapshot();
                }
            }
        }
        else
        {
            AppLogger.Warn("offline", "Offline chapters index corrupt and unrecoverable; resetting to clean store.");
            lock (_gate)
            {
                try
                {
                    if (NormalizeStoredPathsNoLock())
                    {
                        snapshot = CaptureIndexSnapshot();
                    }
                }
                catch
                {
                }
            }
        }

        if (snapshot is not null)
        {
            PersistIndexSnapshot(snapshot, rethrow: false);
        }
    }

    private sealed class IndexSnapshot
    {
        public required OfflineStore Store { get; init; }
        public required int Generation { get; init; }
    }

    // The index lock covers the in-memory store only. A newer generation skips an older snapshot so a stale write cannot replace fresher chapters.
    private IndexSnapshot CaptureIndexSnapshot()
    {
        var generation = Interlocked.Increment(ref _indexGeneration);
        return new IndexSnapshot
        {
            Store = CloneStore(_store),
            Generation = generation,
        };
    }

    private void PersistIndexSnapshot(IndexSnapshot snapshot, bool rethrow, bool leaveUiThread = false)
    {
        if (leaveUiThread && !rethrow && IsOnUiThread())
        {
            _ = Task.Run(() => PersistIndexSnapshot(snapshot, rethrow: false));
            return;
        }

        try
        {
            lock (_indexWriteGate)
            {
                if (snapshot.Generation <= _indexWrittenGeneration)
                {
                    return;
                }

                var toWrite = snapshot;
                if (Volatile.Read(ref _indexGeneration) != snapshot.Generation)
                {
                    lock (_gate)
                    {
                        var latestGeneration = _indexGeneration;
                        if (latestGeneration <= _indexWrittenGeneration)
                        {
                            return;
                        }

                        toWrite = new IndexSnapshot
                        {
                            Store = CloneStore(_store),
                            Generation = latestGeneration,
                        };
                    }
                }

                AtomicFileWriter.WriteJsonAtomic(
                    _path,
                    toWrite.Store,
                    IndentedJsonOptions,
                    createBackup: true);
                _indexWrittenGeneration = toWrite.Generation;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("offline", "Failed to persist offline chapters index.", ex);
            if (rethrow)
            {
                throw;
            }
        }
    }

    private static bool IsOnUiThread()
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            return dispatcher is { HasShutdownStarted: false } && dispatcher.CheckAccess();
        }
        catch
        {
            return false;
        }
    }

    private static OfflineStore CloneStore(OfflineStore store) => new()
    {
        Version = store.Version,
        Chapters = store.Chapters.Select(CloneEntry).ToList(),
    };

    private static List<string> CollectUsablePages(IReadOnlyList<string>? pageUrls)
    {
        var validPages = new List<string>();
        if (pageUrls is null)
        {
            return validPages;
        }

        foreach (var page in pageUrls)
        {
            var normalizedPage = NormalizeStoredPagePath(page);
            if (string.IsNullOrWhiteSpace(normalizedPage))
            {
                continue;
            }

            if (TryResolveStoredPagePath(normalizedPage, out var fullPath) && IsUsableOfflinePageFile(fullPath))
            {
                validPages.Add(normalizedPage);
            }
        }

        return validPages;
    }

    private static bool SamePageList(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        left ??= [];
        right ??= [];
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static OfflineChapterEntry CloneEntry(OfflineChapterEntry entry)
    {
        return new OfflineChapterEntry
        {
            Site = entry.Site,
            MangaId = entry.MangaId,
            MangaTitle = entry.MangaTitle,
            CoverUrl = entry.CoverUrl,
            LocalCoverPath = entry.LocalCoverPath,
            Synopsis = entry.Synopsis,
            ChapterId = entry.ChapterId,
            ChapterName = entry.ChapterName,
            PageUrls = entry.PageUrls?.ToList() ?? [],
            DownloadedAtUtc = entry.DownloadedAtUtc,
        };
    }

    public static string NormalizeSite(string? site)
    {
        if (string.IsNullOrWhiteSpace(site)) return "unknown";
        var norm = site.Trim().ToLowerInvariant();
        var span = norm.AsSpan();
        var needsReplace = false;
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if ((c < 'a' || c > 'z') && (c < '0' || c > '9'))
            {
                needsReplace = true;
                break;
            }
        }

        if (!needsReplace)
        {
            return norm;
        }

        return string.Create(span.Length, norm, static (dest, src) =>
        {
            for (var i = 0; i < src.Length; i++)
            {
                var c = src[i];
                dest[i] = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ? c : '_';
            }
        });
    }

    private static readonly Regex DosDeviceNameRegex = new(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string SanitizePathComponent(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "unknown";
        var result = input.Trim();
        if (result.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0)
        {
            result = string.Create(result.Length, result, static (dest, src) =>
            {
                for (var i = 0; i < src.Length; i++)
                {
                    var c = src[i];
                    dest[i] = InvalidFileNameCharSet.Contains(c) ? '_' : c;
                }
            });
        }
        result = result.Replace("..", "_");
        result = result.Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(result) || DosDeviceNameRegex.IsMatch(result))
        {
            result = "_" + result;
        }


        const int MaxSegmentLength = 64;
        if (result.Length > MaxSegmentLength)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(result)))[..12];
            var head = result[..(MaxSegmentLength - 13)].Trim('.', ' ');
            if (string.IsNullOrWhiteSpace(head))
            {
                head = "seg";
            }

            result = head + "_" + hash;
        }
        return string.IsNullOrWhiteSpace(result) ? "unknown" : result;
    }

    private static string? BuildSeriesKey(string? site, string? mangaId)
    {
        var normalizedSite = NormalizeSite(site);
        var normalizedId = (mangaId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSite) || string.IsNullOrWhiteSpace(normalizedId))
        {
            return null;
        }

        return normalizedSite + "|" + normalizedId;
    }

    private static string? BuildKey(string? site, string? mangaId, string? chapterId)
    {
        var seriesKey = BuildSeriesKey(site, mangaId);
        var normalizedChapter = (chapterId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(seriesKey) || string.IsNullOrWhiteSpace(normalizedChapter))
        {
            return null;
        }

        return seriesKey + "|" + normalizedChapter;
    }

    private static bool IsAllowedRemoteUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Scheme is "http" or "https";
    }

    private static string? NormalizeStoredPagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }

        return normalized;
    }

    private static string BuildStoredRelativePath(params string[] segments)
    {


        return "offline_chapters/" + string.Join("/", segments.Select(s => s.Replace('\\', '/')));
    }

    private bool NormalizeStoredPathsNoLock()
    {
        var changed = false;
        foreach (var entry in _store.Chapters)
        {
            for (var i = 0; i < entry.PageUrls.Count; i++)
            {
                var normalized = NormalizeStoredPagePath(entry.PageUrls[i]);
                if (string.IsNullOrWhiteSpace(normalized) ||
                    string.Equals(normalized, entry.PageUrls[i], StringComparison.Ordinal))
                {
                    continue;
                }

                entry.PageUrls[i] = normalized;
                changed = true;
            }

            var normalizedCover = NormalizeStoredPagePath(entry.LocalCoverPath);
            if (!string.IsNullOrWhiteSpace(normalizedCover) &&
                !string.Equals(normalizedCover, entry.LocalCoverPath, StringComparison.Ordinal))
            {
                entry.LocalCoverPath = normalizedCover;
                changed = true;
            }
        }

        return changed;
    }

    private static bool TryResolveStoredPagePath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        var normalizedPath = NormalizeStoredPagePath(path);
        if (!IsSafeStoredPagePath(normalizedPath ?? string.Empty))
        {
            return false;
        }

        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            var dataDir = Path.GetFullPath(ProjectPaths.DataDirectory(root));
            var offlineRoot = Path.GetFullPath(ProjectPaths.OfflineDataDirectory(root));
            var offlineRootWithSep = offlineRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(dataDir, normalizedPath!.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(offlineRootWithSep, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(candidate, offlineRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSafeStoredPagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.Contains('\\', StringComparison.Ordinal) ||
            Path.IsPathRooted(path) ||
            path.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return path.StartsWith("offline_chapters/", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetSafeImageExtension(string url)
    {
        try
        {
            var ext = Path.GetExtension(new Uri(url).AbsolutePath);
            if (!string.IsNullOrEmpty(ext) && AllowedImageExtensions.Contains(ext))
            {
                return ext;
            }
        }
        catch
        {

        }

        return ".jpg";
    }

    internal static bool IsUsableOfflinePageFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            var extension = Path.GetExtension(filePath);
            if (!AllowedImageExtensions.Contains(extension))
            {
                return false;
            }

            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= MinStoredPageBytes)
            {
                return false;
            }

            using var stream = File.OpenRead(filePath);
            Span<byte> header = stackalloc byte[16];
            var read = stream.Read(header);
            return read >= 12 && ImageCacheService.LooksLikeImageMagicBytes(header[..read]);
        }
        catch
        {
            return false;
        }
    }

    private static double ChapterSortValue(string chapterId, string chapterName)
    {
        if (!string.IsNullOrWhiteSpace(chapterId) && double.TryParse(chapterId, out var idVal))
        {
            return idVal;
        }

        var match = ChapterNumberRegex.Match(chapterName ?? string.Empty);
        if (match.Success && double.TryParse(match.Groups[1].Value, out var parsed))
        {
            return parsed;
        }

        return -1;
    }
}
