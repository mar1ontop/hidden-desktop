using System.IO;
using System.Text;
using System.Text.Json;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;

/// <summary>
/// Local sentence mark for the light-novel narrator. Stores a character index only, never the chapter text.
/// </summary>
internal static class LightNovelLeaveOff
{
    internal const int MaxEntries = 300;
    internal const int MaxMarkUtf8Bytes = 12 * 1024;
    private const int MaxSiteBytes = 64;
    private const int MaxSeriesBytes = 256;
    private const int MaxChapterBytes = 256;
    private const int MaxSentence = 2_000_000;

    private static readonly JsonSerializerOptions MarkJson = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions MarkReadJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions MarkWriteJson = new() { WriteIndented = false };

    internal static int? SentenceToMark(bool narratorOn, string? prose, int charIndex)
    {
        if (!narratorOn || string.IsNullOrWhiteSpace(prose))
        {
            return null;
        }

        var index = charIndex < 0 ? 0 : charIndex;
        if (index >= prose.Length)
        {
            index = prose.Length - 1;
        }

        return LightNovelNarrator.SentenceStart(prose, index);
    }

    internal static void Remember(string? site, string? seriesId, string? chapterId, int sentenceStart)
    {
        if (sentenceStart < 0 || !TryKey(site, seriesId, chapterId, out var key))
        {
            return;
        }

        var map = Read();
        map.Remove(key);
        map[key] = sentenceStart;
        var sanitized = Sanitize(map);
        Write(sanitized);
        UserPreferencesService.Instance.ReplaceLightNovelLeaveOffMarks(sanitized);
    }

    internal static void Forget(string? site, string? seriesId, string? chapterId)
    {
        if (!TryKey(site, seriesId, chapterId, out var key))
        {
            return;
        }

        var map = Read();
        if (!map.Remove(key))
        {
            return;
        }

        var sanitized = Sanitize(map);
        Write(sanitized);
        UserPreferencesService.Instance.ReplaceLightNovelLeaveOffMarks(sanitized);
    }

    internal static int? Recall(string? site, string? seriesId, string? chapterId)
    {
        if (!TryKey(site, seriesId, chapterId, out var key))
        {
            return null;
        }

        return Read().TryGetValue(key, out var sentence) && sentence >= 0 ? sentence : null;
    }

    internal static Dictionary<string, int> ReadMap() => Read();

    internal static void WriteMap(IReadOnlyDictionary<string, int> marks) =>
        Write(marks);

    internal static Dictionary<string, int> Sanitize(IReadOnlyDictionary<string, int>? marks)
    {
        var ordered = new Dictionary<string, int>(StringComparer.Ordinal);
        AppendValid(ordered, marks);
        return Trim(ordered);
    }

    internal static Dictionary<string, int> Merge(
        IReadOnlyDictionary<string, int>? local,
        IReadOnlyDictionary<string, int>? cloud)
    {
        var ordered = new Dictionary<string, int>(StringComparer.Ordinal);
        AppendValid(ordered, cloud);
        AppendValid(ordered, local);
        return Trim(ordered);
    }

    internal static bool SameMarks(IReadOnlyDictionary<string, int>? left, IReadOnlyDictionary<string, int>? right)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }

        if (left is null || right is null)
        {
            return true;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static void AppendValid(Dictionary<string, int> target, IReadOnlyDictionary<string, int>? source)
    {
        if (source is null)
        {
            return;
        }

        foreach (var pair in source)
        {
            if (!TryNormalizeMark(pair.Key, pair.Value, out var key, out var sentence))
            {
                continue;
            }

            target.Remove(key);
            target[key] = sentence;
        }
    }

    private static Dictionary<string, int> Trim(Dictionary<string, int> ordered)
    {
        // Count first without serializing: MarkBytes re-serializes the whole map,
        // so the old combined condition paid O(n) serializations per trim.
        while (ordered.Count > MaxEntries)
        {
            ordered.Remove(ordered.Keys.First());
        }

        while (ordered.Count > 0 && MarkBytes(ordered) > MaxMarkUtf8Bytes)
        {
            ordered.Remove(ordered.Keys.First());
        }

        return ordered;
    }

    private static int MarkBytes(Dictionary<string, int> ordered) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(ordered, MarkJson));

    private static bool TryNormalizeMark(string? rawKey, int sentence, out string key, out int normalizedSentence)
    {
        key = string.Empty;
        normalizedSentence = 0;
        if (string.IsNullOrWhiteSpace(rawKey) || sentence < 0 || sentence > MaxSentence)
        {
            return false;
        }

        var parts = rawKey.Trim().Split('|');
        if (parts.Length != 3)
        {
            return false;
        }

        var site = parts[0].Trim();
        var series = parts[1].Trim();
        var chapter = parts[2].Trim();
        if (site.Length == 0 || series.Length == 0 || chapter.Length == 0)
        {
            return false;
        }

        if (Encoding.UTF8.GetByteCount(site) > MaxSiteBytes
            || Encoding.UTF8.GetByteCount(series) > MaxSeriesBytes
            || Encoding.UTF8.GetByteCount(chapter) > MaxChapterBytes)
        {
            return false;
        }

        key = site + "|" + series + "|" + chapter;
        normalizedSentence = sentence;
        return true;
    }

    private static bool TryKey(string? site, string? seriesId, string? chapterId, out string key)
    {
        key = $"{site?.Trim()}|{seriesId?.Trim()}|{chapterId?.Trim()}";
        return !string.IsNullOrWhiteSpace(site)
            && !string.IsNullOrWhiteSpace(seriesId)
            && !string.IsNullOrWhiteSpace(chapterId);
    }

    private static string StorePath()
    {
        var root = ProjectPaths.ResolveRepoRoot();
        return Path.Combine(ProjectPaths.DataDirectory(root), "ln_narrator_place.json");
    }

    private static Dictionary<string, int> Read()
    {
        try
        {
            if (AtomicFileWriter.TryReadJson(
                    StorePath(),
                    MarkReadJson,
                    out Dictionary<string, int>? map,
                    out _)
                && map != null)
            {
                return map;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not read the narrator place: {ex.Message}");
        }

        return new Dictionary<string, int>(StringComparer.Ordinal);
    }

    private static void Write(IReadOnlyDictionary<string, int> map)
    {
        try
        {
            var path = StorePath();
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            AtomicFileWriter.WriteJsonAtomic(path, map, MarkWriteJson, createBackup: false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not save the narrator place: {ex.Message}");
        }
    }
}
