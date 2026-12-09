namespace Nf10.Core.Bridge;


public static class BridgeCardHeuristics
{
    public static bool LooksLikeChapterTitle(string? title)
    {
        var trimmed = ScraperBridgeJson.TrimOrEmpty(title);
        // Equivalent to ^chapter\s+\d (case-insensitive) without regex overhead.
        if (trimmed.Length < 9 || !trimmed.StartsWith("chapter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var i = "chapter".Length;
        if (!char.IsWhiteSpace(trimmed[i]))
        {
            return false;
        }

        i++;
        while (i < trimmed.Length && char.IsWhiteSpace(trimmed[i]))
        {
            i++;
        }

        return i < trimmed.Length && char.IsDigit(trimmed[i]);
    }
}
