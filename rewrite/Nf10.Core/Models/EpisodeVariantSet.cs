namespace Nf10.Core.Models;


public sealed class EpisodeVariantSet
{

    public string DefaultVariantId { get; init; } = string.Empty;


    public IReadOnlyList<EpisodeVariant> Variants { get; init; } = Array.Empty<EpisodeVariant>();

    public IReadOnlyList<EpisodePlayerServer> Servers { get; init; } = Array.Empty<EpisodePlayerServer>();

    public bool HasDistinctChoices => Variants.Count(static variant => variant.Episodes.Count > 0) > 1;

    public EpisodeVariant? ResolveDefault()
    {
        var requested = DefaultVariantId?.Trim() ?? string.Empty;
        if (requested.Length == 0)
        {
            foreach (var variant in Variants)
            {
                if (variant.Episodes.Count > 0)
                {
                    return variant;
                }
            }

            return null;
        }

        EpisodeVariant? firstWithEpisodes = null;
        foreach (var variant in Variants)
        {
            if (variant.Episodes.Count == 0)
            {
                continue;
            }

            firstWithEpisodes ??= variant;
            if (string.Equals(variant.Id, requested, StringComparison.OrdinalIgnoreCase))
            {
                return variant;
            }
        }

        return firstWithEpisodes;
    }
}

public sealed class EpisodePlayerServer
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public required string Host { get; init; }
}


public sealed class EpisodeVariant
{


    public required string Id { get; init; }


    public required string Label { get; init; }


    public IReadOnlyList<ChapterItem> Episodes { get; init; } = Array.Empty<ChapterItem>();
}
