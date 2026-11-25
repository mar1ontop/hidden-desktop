using System.Text.RegularExpressions;

namespace Nf10.Core.Bridge;


internal static partial class BridgeCardHeuristics
{
    [GeneratedRegex("^chapter\\s+\\d", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ChapterTitleRegex();

    public static bool LooksLikeChapterTitle(string? title)
    {
        var trimmed = ScraperBridgeJson.TrimOrEmpty(title);
        return trimmed.Length > 0 && ChapterTitleRegex().IsMatch(trimmed);
    }
}
