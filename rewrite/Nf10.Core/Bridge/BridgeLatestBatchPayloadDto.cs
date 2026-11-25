using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;

public sealed class BridgeLatestBatchPayloadDto
{
    private List<BridgeMangaCardDto> _cards = [];

    [JsonPropertyName("cards")]
    public List<BridgeMangaCardDto> Cards
    {
        get => _cards;
        set => _cards = value ?? [];
    }

    private bool? _hasMore;

    [JsonPropertyName("hasMore")]
    public bool? HasMore
    {
        get => _hasMore;
        set => _hasMore = value;
    }

    [JsonPropertyName("has_more")]
    public bool? HasMoreSnake
    {
        get => _hasMore;
        set => _hasMore = value;
    }

    private int _nextOffset;

    [JsonPropertyName("nextOffset")]
    public int NextOffset
    {
        get => _nextOffset;
        set => _nextOffset = value;
    }

    [JsonPropertyName("next_offset")]
    public int NextOffsetSnake
    {
        get => _nextOffset;
        set => _nextOffset = value;
    }
}
