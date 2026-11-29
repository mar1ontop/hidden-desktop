using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;


public sealed class BridgeEpisodeVariantSetDto
{
    [JsonPropertyName("defaultVariant")]
    public string? DefaultVariant { get; set; }

    [JsonPropertyName("default_variant")]
    public string? DefaultVariantSnake { get; set; }

    private List<BridgeEpisodeVariantDto> _variants = [];

    [JsonPropertyName("variants")]
    public List<BridgeEpisodeVariantDto> Variants
    {
        get => _variants;
        set => _variants = value ?? [];
    }

    public string ResolveDefaultVariant() =>
        ScraperBridgeJson.FirstNonEmpty(DefaultVariant, DefaultVariantSnake);

    private List<BridgeEpisodePlayerServerDto> _servers = [];

    [JsonPropertyName("servers")]
    public List<BridgeEpisodePlayerServerDto> Servers
    {
        get => _servers;
        set => _servers = value ?? [];
    }
}

public sealed class BridgeEpisodePlayerServerDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("host")]
    public string? Host { get; set; }
}

public sealed class BridgeEpisodeVariantDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("variant")]
    public string? Variant { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    private List<BridgeChapterDto> _episodes = [];

    [JsonPropertyName("episodes")]
    public List<BridgeChapterDto> Episodes
    {
        get => _episodes;
        set => _episodes = value ?? [];
    }

    public string ResolveId() => ScraperBridgeJson.FirstNonEmpty(Id, Variant);

    public string ResolveLabel() => ScraperBridgeJson.FirstNonEmpty(Label, Name);
}
