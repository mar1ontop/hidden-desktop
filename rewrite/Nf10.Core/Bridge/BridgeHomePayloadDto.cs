using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;

public sealed class BridgeHomePayloadDto
{
    private List<BridgeMangaCardDto> _updated = [];
    private List<BridgeMangaCardDto> _popular = [];
    private List<BridgeMangaCardDto> _featured = [];

    [JsonPropertyName("updated")]
    public List<BridgeMangaCardDto> Updated
    {
        get => _updated;
        set => _updated = value ?? [];
    }

    [JsonPropertyName("popular")]
    public List<BridgeMangaCardDto> Popular
    {
        get => _popular;
        set => _popular = value ?? [];
    }


    [JsonPropertyName("featured")]
    public List<BridgeMangaCardDto> Featured
    {
        get => _featured;
        set => _featured = value ?? [];
    }
}
