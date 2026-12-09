using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nf10.Desktop.Utilities;


public static partial class ReadingResumeHelper
{
    [GeneratedRegex(@"(?:_e|_ep_|\bep_?|\be_?)(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SEpisodeRegex();

    [GeneratedRegex(@"(?:chapter|chap|ch|episode|ep)[-_\s]*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChapterKeywordRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingNumberRegex();

    [GeneratedRegex(@"(?:chapter|chap|ch|episode|ep)\.?\s*\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChapterMarkRegex();



    public static string? ResolveContinueChapterId(
        IReadOnlyList<string> orderedChapterIdsOldestFirst,
        string? progressChapterId,
        IReadOnlyCollection<string>? readChapterIds)
    {
        if (orderedChapterIdsOldestFirst is null || orderedChapterIdsOldestFirst.Count == 0)
        {
            return null;
        }

        string? progressMatch = null;
        double progressSort = double.MinValue;

        if (!string.IsNullOrWhiteSpace(progressChapterId))
        {
            progressMatch = orderedChapterIdsOldestFirst.FirstOrDefault(id =>
                string.Equals(id, progressChapterId, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(progressMatch))
            {
                progressSort = ParseChapterSortValue(progressMatch);
            }
            else
            {
                var pSort = ParseChapterSortValue(progressChapterId);
                if (pSort >= 0)
                {
                    string? nearestEarlier = null;
                    var bestSort = double.MinValue;
                    foreach (var id in orderedChapterIdsOldestFirst)
                    {
                        var sort = ParseChapterSortValue(id);
                        if (sort < 0 || sort > pSort)
                        {
                            continue;
                        }

                        if (sort > bestSort)
                        {
                            bestSort = sort;
                            nearestEarlier = id;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(nearestEarlier))
                    {
                        progressMatch = nearestEarlier;
                        progressSort = bestSort;
                    }
                }
            }
        }

        string? highestReadMatch = null;
        double highestReadSort = double.MinValue;

        if (readChapterIds is { Count: > 0 })
        {
            var readSet = new HashSet<string>(
                readChapterIds.Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
            foreach (var id in orderedChapterIdsOldestFirst)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (readSet.Contains(id))
                {
                    var sort = ParseChapterSortValue(id);
                    if (sort > highestReadSort)
                    {
                        highestReadSort = sort;
                        highestReadMatch = id;
                    }
                }
            }
        }


        if (highestReadMatch is not null && highestReadSort > progressSort)
        {
            return highestReadMatch;
        }

        if (progressMatch is not null)
        {
            return progressMatch;
        }

        if (highestReadMatch is not null)
        {
            return highestReadMatch;
        }

        return orderedChapterIdsOldestFirst[0];
    }


    public static string ResolveHistoryLabelChapterId(
        string? progressChapterId,
        IEnumerable<string>? readChapterIds)
    {
        if (!string.IsNullOrWhiteSpace(progressChapterId))
        {
            return progressChapterId.Trim();
        }

        if (readChapterIds is null)
        {
            return string.Empty;
        }

        return readChapterIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .OrderByDescending(ParseChapterSortValue)
            .ThenByDescending(v => v, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() ?? string.Empty;
    }

    public static double ParseChapterSortValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return -1;
        }

        if (double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var raw))
        {
            return raw;
        }

        var sEpMatch = SEpisodeRegex().Match(value);
        if (sEpMatch.Success && double.TryParse(sEpMatch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var sEpParsed))
        {
            return sEpParsed;
        }

        var keywordMatch = ChapterKeywordRegex().Match(value);
        if (keywordMatch.Success && double.TryParse(keywordMatch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var kwParsed))
        {
            return kwParsed;
        }

        var trimmed = value.Trim();

        if (trimmed.Length >= 16 && trimmed.Any(char.IsLetter) && trimmed.Any(char.IsDigit) && !trimmed.Contains(' '))
        {
            return -1;
        }

        var matches = TrailingNumberRegex().Matches(value);
        if (matches.Count > 0)
        {
            var lastGroup = matches[^1].Groups[1].Value;
            if (double.TryParse(lastGroup, NumberStyles.Any, CultureInfo.InvariantCulture, out var lastParsed))
            {
                return lastParsed;
            }
        }

        return -1;
    }

    /// <summary>
    /// Order a chapter by its chapter or episode number. A title such as
    /// "Season 2 Chapter 15" sorts as 15. A bare numeric id is used when the
    /// title has no chapter mark.
    /// </summary>
    public static double ScoreChapter(string? id, string? name)
    {
        var nameScore = ParseChapterSortValue(name);
        if (nameScore >= 0 && HasChapterOrEpisodeMark(name))
        {
            return nameScore;
        }

        if (!string.IsNullOrWhiteSpace(id)
            && double.TryParse(id.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var idValue))
        {
            return idValue;
        }

        var idScore = ParseChapterSortValue(id);
        if (idScore >= 0)
        {
            return idScore;
        }

        return nameScore;
    }

    public static string FormatChapterNumber(double score)
    {
        if (score < 0 || !double.IsFinite(score))
        {
            return string.Empty;
        }

        return Math.Abs(score - Math.Round(score)) < 0.001
            ? score.ToString("0", CultureInfo.InvariantCulture)
            : score.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Light-novel chapter ids are URL paths. The series row chip shows the
    /// chapter number instead of that path.
    /// </summary>
    public static string FormatLightNovelChapterBadge(string? name, string? id)
    {
        var score = -1d;
        if (HasChapterOrEpisodeMark(name))
        {
            score = ParseChapterSortValue(name);
        }

        if (score < 0 && HasChapterOrEpisodeMark(id))
        {
            score = ParseChapterSortValue(id);
        }

        var number = FormatChapterNumber(score);
        return string.IsNullOrEmpty(number) ? "CH" : "CH " + number;
    }

    private static bool HasChapterOrEpisodeMark(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return ChapterMarkRegex().IsMatch(value);
    }

    public static int? NormalizeReadPercent(int? percent)
    {
        if (percent is not int value)
        {
            return null;
        }

        return value is >= 0 and <= 100 ? value : null;
    }

    public static double? NormalizePageFraction(double? value)
    {
        if (value is not double fraction || !double.IsFinite(fraction))
        {
            return null;
        }

        return Math.Clamp(fraction, 0, 1);
    }

    public static double SanitizePageFraction(double value)
    {
        if (!double.IsFinite(value))
        {
            return 0;
        }

        return Math.Clamp(value, 0, 1);
    }

    public static double CaptureScrollFraction(double offset, double extent)
    {
        if (!double.IsFinite(offset) || !double.IsFinite(extent) || extent <= 1)
        {
            return 0;
        }

        return SanitizePageFraction(offset / extent);
    }

    public static double RestoreScrollOffset(double extent, double fraction)
    {
        if (!double.IsFinite(extent) || extent <= 1)
        {
            return 0;
        }

        return Math.Max(0, extent * SanitizePageFraction(fraction));
    }

    public static int SanitizePageIndex(int value) => Math.Max(0, value);


    public static int? ComputeChapterReadPercent(
        bool isFullyRead,
        bool isResumeChapter,
        int pageIndex,
        double pageFraction,
        int pageCount)
    {
        if (isResumeChapter && pageCount > 0)
        {
            var raw = (SanitizePageIndex(pageIndex) + SanitizePageFraction(pageFraction)) / pageCount;
            var pct = (int)Math.Round(Math.Clamp(raw, 0, 1) * 100, MidpointRounding.AwayFromZero);

            if (pct >= 100 && !isFullyRead)
            {
                return 99;
            }

            if (pct <= 0)
            {
                return isFullyRead ? 100 : 1;
            }

            return pct;
        }

        if (isFullyRead)
        {
            return 100;
        }

        if (isResumeChapter)
        {

            return null;
        }

        return null;
    }


    public static string FormatChapterReadBadge(int? percent, bool isFullyRead, bool isResumeChapter)
    {
        if (isFullyRead || (percent is int p1 && p1 >= 100))
        {
            return "Read";
        }

        if (percent is int p2 && p2 > 0)
        {
            return $"{p2}%";
        }

        if (isResumeChapter)
        {
            return "Resume";
        }

        return string.Empty;
    }


    public static string FormatChapterReadBadgeToolTip(string badgeText, bool isResumeChapter)
    {
        if (string.IsNullOrWhiteSpace(badgeText))
        {
            return string.Empty;
        }

        if (string.Equals(badgeText, "Read", StringComparison.OrdinalIgnoreCase))
        {
            return "You've finished this chapter";
        }

        if (string.Equals(badgeText, "In progress", StringComparison.OrdinalIgnoreCase)
            || isResumeChapter)
        {
            return badgeText.EndsWith('%')
                ? $"Resume here · {badgeText} through this chapter"
                : "Resume here · in progress";
        }

        if (badgeText.EndsWith('%'))
        {
            return $"{badgeText} through this chapter";
        }

        return badgeText;
    }


    public static string FormatSeriesContinueButtonLabel(bool hasProgress) =>
        hasProgress ? "Continue" : "First Chapter";


    public static string FormatContinueDestination(
        string? chapterId,
        int pageIndex,
        double pageFraction,
        int pageCount)
    {
        var chSort = ParseChapterSortValue(chapterId);
        return chSort >= 0 ? $"Ch. {chSort:0.##}" : "last chapter";
    }
}
