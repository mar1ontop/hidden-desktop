namespace Nf10.Core.Models;

public sealed class MangaCard
{
    public required string Id { get; init; }
    public required string Title { get; init; }

    public string ImageUrl { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;

    public string? LatestChapterHint { get; init; }
}
