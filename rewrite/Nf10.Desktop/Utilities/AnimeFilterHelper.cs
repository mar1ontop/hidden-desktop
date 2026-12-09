using System;
using System.Text.RegularExpressions;

namespace Nf10.Desktop.Utilities;

public enum AnimeAudioFilter
{
    All = 0,
    Sub = 1,
    Dub = 2
}


public static partial class AnimeFilterHelper
{
    [GeneratedRegex(@"(?:\b(?:dub|dubbed)\b|\(dub\)|\b\[dub\]|(?:^|-)dub(?:bed)?$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DubKeywordRegex();


    public static bool IsDub(string? title, string? hint = null)
    {
        if (!string.IsNullOrWhiteSpace(title) && DubKeywordRegex().IsMatch(title))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(hint) && DubKeywordRegex().IsMatch(hint))
        {
            return true;
        }

        return false;
    }


    public static bool MatchesAudioFilter(string? title, string? hint, AnimeAudioFilter filter)
    {
        return filter switch
        {
            AnimeAudioFilter.All => true,
            AnimeAudioFilter.Dub => IsDub(title, hint),
            AnimeAudioFilter.Sub => !IsDub(title, hint),
            _ => true
        };
    }


    public static string GetFilterLabel(AnimeAudioFilter filter)
    {
        return filter switch
        {
            AnimeAudioFilter.Sub => "Sub",
            AnimeAudioFilter.Dub => "Dub",
            _ => "All"
        };
    }
}
