using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;


public sealed class BridgeLatestChapterLabelsDto
{
    private Dictionary<string, string> _labels = [];

    [JsonPropertyName("labels")]
    public Dictionary<string, string> Labels
    {
        get => _labels;
        set => _labels = value ?? [];
    }
}
