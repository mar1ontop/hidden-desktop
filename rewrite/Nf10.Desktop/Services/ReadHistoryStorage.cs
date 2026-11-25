using System.Text.Json;

namespace Nf10.Desktop.Services;

internal static class ReadHistoryStorage
{
    internal const int MaxFileBytes = 8 * 1024 * 1024;
    internal const int MaxSeriesCount = 10_000;
    internal const int MaxEntriesPerSeries = 50_000;
    internal const int MaxEntryCount = 250_000;
    internal const int MaxKeyLength = 1_536;
    internal const int MaxChapterIdLength = 1_024;

    public static bool TryRead(string path, out Dictionary<string, HashSet<string>> history)
    {
        history = CreateEmpty();
        if (!BoundedFileReader.TryReadUtf8Text(path, MaxFileBytes, out var json))
        {
            return false;
        }

        history = Parse(json);
        return true;
    }

    internal static Dictionary<string, HashSet<string>> Parse(string json)
    {
        var result = CreateEmpty();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            var totalEntries = 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (result.Count >= MaxSeriesCount || totalEntries >= MaxEntryCount)
                {
                    break;
                }

                var key = NormalizeKey(property.Name);
                if (key is null || property.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }


                var isNewKey = !result.TryGetValue(key, out var entries);
                if (entries is null)
                {
                    entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    result[key] = entries;
                }

                foreach (var value in property.Value.EnumerateArray())
                {
                    if (entries.Count >= MaxEntriesPerSeries || totalEntries >= MaxEntryCount)
                    {
                        break;
                    }

                    if (value.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var chapterId = NormalizeChapterId(value.GetString());
                    if (chapterId is not null && entries.Add(chapterId))
                    {
                        totalEntries++;
                    }
                }

                if (isNewKey && entries.Count == 0)
                {
                    result.Remove(key);
                }
            }
        }
        catch (JsonException)
        {
        }

        return result;
    }

    public static Dictionary<string, HashSet<string>> Normalize(
        IEnumerable<KeyValuePair<string, IEnumerable<string>?>> entries)
    {
        var result = CreateEmpty();
        var totalEntries = 0;
        foreach (var source in entries)
        {
            if (result.Count >= MaxSeriesCount || totalEntries >= MaxEntryCount)
            {
                break;
            }

            var key = NormalizeKey(source.Key);
            if (key is null || source.Value is null)
            {
                continue;
            }

            if (!result.TryGetValue(key, out var destination))
            {
                destination = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[key] = destination;
            }

            foreach (var rawChapterId in source.Value)
            {
                if (destination.Count >= MaxEntriesPerSeries || totalEntries >= MaxEntryCount)
                {
                    break;
                }

                var chapterId = NormalizeChapterId(rawChapterId);
                if (chapterId is not null && destination.Add(chapterId))
                {
                    totalEntries++;
                }
            }

            if (destination.Count == 0)
            {
                result.Remove(key);
            }
        }

        return result;
    }

    public static Dictionary<string, List<string>> ToSerializable(
        IEnumerable<KeyValuePair<string, IEnumerable<string>?>> entries)
    {
        var normalized = Normalize(entries);
        return normalized.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(static chapterId => chapterId, StringComparer.OrdinalIgnoreCase).ToList(),
            StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, HashSet<string>> CreateEmpty() =>
        new(StringComparer.OrdinalIgnoreCase);

    private static string? NormalizeKey(string? raw)
    {
        var key = raw?.Trim();
        return string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength ? null : key;
    }

    private static string? NormalizeChapterId(string? raw)
    {
        var chapterId = raw?.Trim();
        return string.IsNullOrWhiteSpace(chapterId) || chapterId.Length > MaxChapterIdLength ? null : chapterId;
    }
}
