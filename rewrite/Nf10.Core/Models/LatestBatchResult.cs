namespace Nf10.Core.Models;

public sealed class LatestBatchResult
{
    public IReadOnlyList<MangaCard> Cards { get; init; } = [];
    public bool HasMore { get; init; }
    public int NextOffset { get; init; }
}
