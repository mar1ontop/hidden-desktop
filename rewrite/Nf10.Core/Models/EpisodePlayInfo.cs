namespace Nf10.Core.Models;


public sealed class EpisodePlayInfo
{
    public required string Site { get; init; }
    public required string SeriesId { get; init; }
    public required string EpisodeId { get; init; }
    public required string Title { get; init; }


    public required string PageUrl { get; init; }


    public string? EmbedUrl { get; init; }


    public string? StreamUrl { get; init; }

    public bool HasPlayableMedia =>
        !string.IsNullOrWhiteSpace(StreamUrl) || !string.IsNullOrWhiteSpace(EmbedUrl);


    public string? StreamReferer { get; init; }


    public bool HasSubtitles { get; init; } = true;


    public string? SubtitleLanguage { get; init; } = "en";


    public IReadOnlyList<SubtitleTrack> SubtitleTracks { get; init; } = Array.Empty<SubtitleTrack>();
}
