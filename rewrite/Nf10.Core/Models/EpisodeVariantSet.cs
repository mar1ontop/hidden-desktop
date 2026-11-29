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
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var matched = Variants.FirstOrDefault(variant =>
                string.Equals(variant.Id, requested, StringComparison.OrdinalIgnoreCase)
                && variant.Episodes.Count > 0);
            if (matched is not null)
            {
                return matched;
            }
        }

        return Variants.FirstOrDefault(static variant => variant.Episodes.Count > 0);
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
