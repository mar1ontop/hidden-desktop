using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Core.Models;
using Nf10.Core.Services;

namespace Nf10.Desktop.Services;

public sealed class OfflineLightNovelService
{
    public sealed class ChapterRecord
    {
        public string Site { get; set; } = "";
        public string SeriesId { get; set; } = "";
        public string SeriesTitle { get; set; } = "";
        public string ChapterId { get; set; } = "";
        public string ChapterName { get; set; } = "";
        public string? CoverUrl { get; set; }
        public string RelativeTextPath { get; set; } = "";
        public DateTime DownloadedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class SeriesSummary
    {
        public string Site { get; init; } = "";
        public string SeriesId { get; init; } = "";
        public string Title { get; init; } = "";
        public string? CoverUrl { get; init; }
        public int ChapterCount { get; init; }
        public DateTime LastDownloadedUtc { get; init; }
    }

    private sealed class Store
    {
        public int Version { get; set; } = 1;
        public List<ChapterRecord> Chapters { get; set; } = [];
    }

    public const int MaxProseChars = 500_000;
    private const int MaxSegmentLength = 80;

    private static readonly Lazy<OfflineLightNovelService> InstanceHolder = new(() => new OfflineLightNovelService());
    public static OfflineLightNovelService Instance => InstanceHolder.Value;
    private static readonly HashSet<char> InvalidSegmentChars = new(Path.GetInvalidFileNameChars());
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private Store? _store;

    private OfflineLightNovelService()
    {
    }

    public static string SanitizeSegment(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed is "." or "..")
        {
            return "_";
        }

        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxSegmentLength));
        foreach (var ch in trimmed)
        {
            if (builder.Length >= MaxSegmentLength)
            {
                break;
            }

            builder.Append(InvalidSegmentChars.Contains(ch) || ch is '/' or '\\' or ':' ? '_' : ch);
        }

        var safe = builder.ToString().Trim().TrimEnd('.');
        if (safe.Length == 0 || safe is "." or "..")
        {
            return "_";
        }

        return safe;
    }

    /// <summary>
    /// A sibling whose name starts with the library folder, such as offline_ln_evil, is outside.
    /// </summary>
    internal static bool IsInsideLibrary(string libraryRoot, string candidate)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(libraryRoot) || string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            var root = Path.GetFullPath(libraryRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(candidate);
            var rootWithSep = root + Path.DirectorySeparatorChar;
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public bool HasChapter(string site, string seriesId, string chapterId)
    {
        lock (_gate)
        {
            EnsureLoadedNoLock();
            return FindNoLock(site, seriesId, chapterId) is not null;
        }
    }

    public int GetDownloadedChapterCount(string site, string seriesId)
    {
        lock (_gate)
        {
            EnsureLoadedNoLock();
            return _store!.Chapters.Count(row => SameSeries(row, site, seriesId) && File.Exists(AbsoluteTextPath(row)));
        }
    }

    public IReadOnlyList<ChapterItem> GetChapterItemsForSeries(string site, string seriesId)
    {
        lock (_gate)
        {
            EnsureLoadedNoLock();
            return _store!.Chapters
                .Where(row => SameSeries(row, site, seriesId) && File.Exists(AbsoluteTextPath(row)))
                .Select(row => new ChapterItem
                {
                    Id = row.ChapterId,
                    Name = string.IsNullOrWhiteSpace(row.ChapterName) ? row.ChapterId : row.ChapterName,
                })
                .ToList();
        }
    }

    public IReadOnlyList<SeriesSummary> GetDownloadedSeries()
    {
        lock (_gate)
        {
            EnsureLoadedNoLock();
            return _store!.Chapters
                .Where(row => File.Exists(AbsoluteTextPath(row)))
                .GroupBy(row => $"{Normalize(row.Site)}|{row.SeriesId.Trim()}", StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var first = group.First();
                    return new SeriesSummary
                    {
                        Site = Normalize(first.Site),
                        SeriesId = first.SeriesId.Trim(),
                        Title = string.IsNullOrWhiteSpace(first.SeriesTitle) ? first.SeriesId : first.SeriesTitle,
                        CoverUrl = first.CoverUrl,
                        ChapterCount = group.Count(),
                        LastDownloadedUtc = group.Max(row => row.DownloadedAtUtc),
                    };
                })
                .OrderByDescending(row => row.LastDownloadedUtc)
                .ToList();
        }
    }

    public long GetSeriesByteCount(string site, string seriesId)
    {
        lock (_gate)
        {
            EnsureLoadedNoLock();
            long total = 0;
            foreach (var row in _store!.Chapters)
            {
                if (!SameSeries(row, site, seriesId))
                {
                    continue;
                }

                var path = AbsoluteTextPath(row);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        total += info.Length;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A chapter that cannot be measured stays out of the series total.
                }
            }

            return total;
        }
    }

    public bool TryReadChapter(string site, string seriesId, string chapterId, out string text)
    {
        text = string.Empty;
        string? path;
        lock (_gate)
        {
            EnsureLoadedNoLock();
            var row = FindNoLock(site, seriesId, chapterId);
            path = row is null ? null : AbsoluteTextPath(row);
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        text = File.ReadAllText(path);
        return !string.IsNullOrWhiteSpace(text);
    }

    public void SaveChapterText(
        string site,
        string seriesId,
        string seriesTitle,
        string chapterId,
        string chapterName,
        string? coverUrl,
        string text)
    {
        var prose = (text ?? string.Empty).Trim();
        if (prose.Length > MaxProseChars)
        {
            prose = prose[..MaxProseChars];
        }

        if (string.IsNullOrWhiteSpace(prose))
        {
            throw new InvalidOperationException("Light novel chapter text is empty.");
        }

        var root = LibraryRoot();
        Directory.CreateDirectory(root);
        var relative = Path.Combine(SanitizeSegment(site), SanitizeSegment(seriesId), SanitizeSegment(chapterId) + ".txt");
        var absolute = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsInsideLibrary(root, absolute))
        {
            throw new InvalidOperationException("Light novel download path escaped the library folder.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        AtomicFileWriter.WriteTextAtomic(absolute, prose, createBackup: true);

        lock (_gate)
        {
            EnsureLoadedNoLock();
            var existing = FindNoLock(site, seriesId, chapterId);
            if (existing is null)
            {
                _store!.Chapters.Add(new ChapterRecord
                {
                    Site = Normalize(site),
                    SeriesId = seriesId.Trim(),
                    SeriesTitle = seriesTitle.Trim(),
                    ChapterId = chapterId.Trim(),
                    ChapterName = chapterName.Trim(),
                    CoverUrl = coverUrl,
                    RelativeTextPath = relative,
                    DownloadedAtUtc = DateTime.UtcNow,
                });
            }
            else
            {
                existing.SeriesTitle = seriesTitle.Trim();
                existing.ChapterName = chapterName.Trim();
                existing.CoverUrl = coverUrl;
                existing.RelativeTextPath = relative;
                existing.DownloadedAtUtc = DateTime.UtcNow;
            }

            PersistNoLock();
        }
    }

    public async Task DownloadChapterAsync(
        IScraperService scraper,
        string site,
        MangaDetails details,
        ChapterItem chapter,
        CancellationToken cancellationToken)
    {
        var content = await scraper.GetChapterContentAsync(
            site,
            details.Id,
            chapter.Id,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var prose = content.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(prose))
        {
            throw new InvalidOperationException("Source did not return chapter text.");
        }

        SaveChapterText(
            site,
            details.Id,
            details.Title ?? details.Id,
            chapter.Id,
            chapter.Name ?? chapter.Id,
            details.ImageUrl,
            prose);
    }

    public Task DeleteAllOfflineAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = LibraryRoot();
        lock (_gate)
        {
            _store = new Store();
            PersistNoLock();
        }

        try
        {
            if (Directory.Exists(root))
            {
                foreach (var directory in Directory.EnumerateDirectories(root))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.ln", $"Could not clear light-novel downloads: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public Task DeleteSeriesAsync(string site, string seriesId)
    {
        List<string> files;
        lock (_gate)
        {
            EnsureLoadedNoLock();
            var rows = _store!.Chapters.Where(row => SameSeries(row, site, seriesId)).ToList();
            files = rows.Select(AbsoluteTextPath).Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
            _store.Chapters.RemoveAll(row => SameSeries(row, site, seriesId));
            PersistNoLock();
        }

        foreach (var file in files)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("offline.ln", $"Could not delete {file}: {ex.Message}");
            }
        }

        return Task.CompletedTask;
    }

    private ChapterRecord? FindNoLock(string site, string seriesId, string chapterId) =>
        _store!.Chapters.FirstOrDefault(row =>
            SameSeries(row, site, seriesId)
            && string.Equals(row.ChapterId.Trim(), (chapterId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool SameSeries(ChapterRecord row, string site, string seriesId) =>
        string.Equals(Normalize(row.Site), Normalize(site), StringComparison.OrdinalIgnoreCase)
        && string.Equals(row.SeriesId.Trim(), (seriesId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? site) => (site ?? string.Empty).Trim().ToLowerInvariant();

    private string LibraryRoot()
    {
        var root = ProjectPaths.OfflineLightNovelDirectory(ProjectPaths.ResolveRepoRoot());
        Directory.CreateDirectory(root);
        return root;
    }

    private string IndexPath() => Path.Combine(LibraryRoot(), "index.json");

    private string AbsoluteTextPath(ChapterRecord row)
    {
        var relative = (row.RelativeTextPath ?? string.Empty).Replace('/', Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains("..", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var root = Path.GetFullPath(LibraryRoot());
        var absolute = Path.GetFullPath(Path.Combine(root, relative));
        return IsInsideLibrary(root, absolute) ? absolute : string.Empty;
    }

    private void EnsureLoadedNoLock()
    {
        if (_store is not null)
        {
            return;
        }

        var path = IndexPath();
        if (!File.Exists(path))
        {
            _store = new Store();
            return;
        }

        try
        {
            var json = File.ReadAllText(path);
            _store = JsonSerializer.Deserialize<Store>(json) ?? new Store();
            _store.Chapters ??= [];
        }
        catch (Exception ex)
        {
            AppLogger.Warn("offline.ln", $"Could not read light-novel index: {ex.Message}");
            _store = new Store();
        }
    }

    private void PersistNoLock()
    {
        var path = IndexPath();
        var json = JsonSerializer.Serialize(_store, IndentedJsonOptions);
        AtomicFileWriter.WriteTextAtomic(path, json, createBackup: true);
    }
}
