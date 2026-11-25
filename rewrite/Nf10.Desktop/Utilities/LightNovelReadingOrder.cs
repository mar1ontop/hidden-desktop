using System;
using System.Collections.Generic;
using System.Linq;
using Nf10.Core.Models;

namespace Nf10.Desktop.Utilities;

/// <summary>
/// Light novels are read from the earliest chapter toward the latest.
/// Source lists are often newest-first, so next and previous follow the chapter
/// number rather than the row order on the series page.
/// </summary>
public static class LightNovelReadingOrder
{
    public static IReadOnlyList<ChapterItem> InReadingOrder(IReadOnlyList<ChapterItem> chapters)
    {
        return chapters
            .Select((chapter, index) => (chapter, index))
            .OrderBy(item =>
            {
                var score = ReadingResumeHelper.ScoreChapter(item.chapter.Id, item.chapter.Name);
                return score < 0 ? double.MaxValue : score;
            })
            .ThenBy(item => item.index)
            .Select(item => item.chapter)
            .ToList();
    }

    public static int IndexOf(IReadOnlyList<ChapterItem> readingOrder, string? chapterId)
    {
        if (string.IsNullOrWhiteSpace(chapterId))
        {
            return -1;
        }

        for (var index = 0; index < readingOrder.Count; index++)
        {
            if (string.Equals(readingOrder[index].Id, chapterId, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    public static ChapterItem? Next(IReadOnlyList<ChapterItem> readingOrder, string? chapterId)
    {
        var index = IndexOf(readingOrder, chapterId);
        if (index < 0 || index + 1 >= readingOrder.Count)
        {
            return null;
        }

        return readingOrder[index + 1];
    }

    public static ChapterItem? Previous(IReadOnlyList<ChapterItem> readingOrder, string? chapterId)
    {
        var index = IndexOf(readingOrder, chapterId);
        if (index <= 0)
        {
            return null;
        }

        return readingOrder[index - 1];
    }
}
