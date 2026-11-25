using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;


public sealed class BridgeSourceListPayloadDto
{
    private const int MaxSourceCount = 256;
    private const int MaxSourceLength = 128;

    private List<string> _sources = [];

    [JsonPropertyName("sources")]
    public List<string> Sources
    {
        get => _sources;
        set => _sources = value ?? [];
    }

    public IReadOnlyList<string> ResolveSources()
    {
        if (_sources.Count == 0)
        {
            return Array.Empty<string>();
        }

        var resolved = new List<string>(Math.Min(_sources.Count, MaxSourceCount));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in _sources)
        {
            if (resolved.Count >= MaxSourceCount)
            {
                break;
            }

            var source = ScraperBridgeJson.TrimOrEmpty(raw);
            if (source.Length == 0
                || source.Length > MaxSourceLength
                || source.Any(char.IsControl)
                || !seen.Add(source))
            {
                continue;
            }

            resolved.Add(source);
        }

        return resolved;
    }
}
