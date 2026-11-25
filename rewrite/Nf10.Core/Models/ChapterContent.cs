namespace Nf10.Core.Models;

public sealed class ChapterContent
{
    public required string MangaId { get; init; }
    public required string ChapterId { get; init; }
    public required IReadOnlyList<string> PageUrls { get; init; }

    public string Text { get; init; } = "";

    public ChapterFetchOutcome Outcome { get; init; } = ChapterFetchOutcome.Success;


    public int OfflineMissingPageCount { get; init; }


    public bool HasPages => PageUrls is { Count: > 0 };
}
