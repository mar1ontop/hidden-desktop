namespace Nf10.Core.Models;

public sealed class MangaDetails
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Description { get; init; } = string.Empty;

    public string ImageUrl { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
}
