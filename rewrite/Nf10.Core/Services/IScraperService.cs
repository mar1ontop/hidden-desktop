using Nf10.Core.Models;

namespace Nf10.Core.Services;

public interface IScraperService
{
    Task<IReadOnlyList<string>> GetAvailableSourcesAsync(CancellationToken cancellationToken = default);
    Task<HomePayload> GetHomeAsync(string site, CancellationToken cancellationToken = default, bool forceRefresh = false);
    Task<LatestBatchResult> GetLatestBatchAsync(string site, int offset, int limit, CancellationToken cancellationToken = default, bool forceRefresh = false);
    Task<IReadOnlyList<MangaCard>> SearchAsync(string site, string query, CancellationToken cancellationToken = default);


    Task<MangaDetails> GetMangaDetailsAsync(
        string site,
        string mangaId,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false);


    Task<IReadOnlyList<ChapterItem>> GetChaptersAsync(string site, string mangaId, CancellationToken cancellationToken = default, bool forceRefresh = false);


    Task<EpisodeVariantSet> GetEpisodeVariantsAsync(
        string site,
        string mangaId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, string>> GetLatestChapterLabelsAsync(
        string site,
        IReadOnlyList<string> mangaIds,
        CancellationToken cancellationToken = default);
    Task<ChapterContent> GetChapterContentAsync(
        string site,
        string mangaId,
        string chapterId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);


    Task<EpisodePlayInfo> GetEpisodePlayInfoAsync(
        string site,
        string seriesId,
        string episodeId,
        string? episodeTitle = null,
        CancellationToken cancellationToken = default);

    IReadOnlyDictionary<string, string> GetCachedLatestChapterLabels(string site, IReadOnlyList<string> mangaIds);
}
