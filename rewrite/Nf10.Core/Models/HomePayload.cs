namespace Nf10.Core.Models;

public sealed class HomePayload
{
    public IReadOnlyList<MangaCard> Updated { get; init; } = [];
    public IReadOnlyList<MangaCard> Popular { get; init; } = [];


    public int HomeSourcesAttempted { get; init; }

    public int HomeSourcesFailed { get; init; }

    public bool HasPartialSourceFailures =>
        HomeSourcesAttempted > 0 && HomeSourcesFailed > 0 && HomeSourcesFailed < HomeSourcesAttempted;
}
