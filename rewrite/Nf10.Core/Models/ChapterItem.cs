namespace Nf10.Core.Models;

public sealed class ChapterItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsRead { get; init; }
}
