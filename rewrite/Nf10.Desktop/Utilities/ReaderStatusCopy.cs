using Nf10.Core.Models;

namespace Nf10.Desktop.Utilities;


internal static class ReaderStatusCopy
{


    public static string BuildInitialChapterStatus(
        ChapterFetchOutcome outcome,
        string chapterName,
        int pageCount,
        int offlineMissingPageCount = 0)
    {
        var name = string.IsNullOrWhiteSpace(chapterName) ? "Chapter" : chapterName.Trim();
        if (pageCount <= 0)
        {
            return DescribeFetchFailure(outcome);
        }

        if (offlineMissingPageCount > 0)
        {
            return $"{pageCount} pages · {name} · {offlineMissingPageCount} offline page(s) missing — loading…";
        }

        return $"Loading {pageCount} pages · {name}";
    }

    public static string FormatPageProgress(string? chapterLabel, int current, int total)
    {
        var name = string.IsNullOrWhiteSpace(chapterLabel) ? "Chapter" : chapterLabel.Trim();
        if (total <= 0)
        {
            return name;
        }

        var page = Math.Clamp(current, 1, Math.Max(1, total));
        return $"{name} · {page}/{total}";
    }

    public static bool IsReaderErrorStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return false;
        }

        return status.Contains("Failed", StringComparison.OrdinalIgnoreCase)
            || status.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no pages", StringComparison.OrdinalIgnoreCase)
            || status.Contains("No readable", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Navigation failed", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Tap Retry", StringComparison.OrdinalIgnoreCase)
            || status.Contains("Try another chapter", StringComparison.OrdinalIgnoreCase);
    }

    public static string DescribeFetchFailure(ChapterFetchOutcome outcome) =>
        outcome switch
        {
            ChapterFetchOutcome.Timeout =>
                "Chapter request timed out. Check your connection, then tap Retry.",
            ChapterFetchOutcome.Failed =>
                "Could not load chapter pages from the source. Tap Retry.",
            ChapterFetchOutcome.Empty =>
                "This chapter has no pages on the source.",
            _ => "No pages found for this chapter.",
        };
}
