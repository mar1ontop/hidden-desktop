using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using WinForms = System.Windows.Forms;
using Nf10.Core.Bridge;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private sealed class LatestFeedState
    {
        public List<MangaCard> Cards { get; } = [];
        public HashSet<string> CardKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int NextOffset { get; set; }
        public bool HasMore { get; set; }
        public bool PaginationInitialized { get; set; }
        public DateTime LastUpdatedUtc { get; set; } = DateTime.MinValue;

        public void TryAddCards(IEnumerable<MangaCard>? cards)
        {
            if (cards is null)
            {
                return;
            }

            foreach (var card in cards)
            {
                TryAddCard(card);
            }
        }

        public bool TryAddCard(MangaCard? card)
        {
            if (card is null || string.IsNullOrWhiteSpace(card.Id))
            {
                return false;
            }

            if (Cards.Count >= MaxLatestFeedCards)
            {
                return false;
            }

            var key = BuildCardKey(card);
            if (!CardKeys.Add(key))
            {
                return false;
            }

            Cards.Add(card);
            return true;
        }
    }

    private enum SearchSourceProgress
    {
        Pending,
        Running,
        Completed,
        Failed,
        Canceled,
        Timeout,
        Skipped,
    }

    private sealed class SearchSourceResultState
    {
        public string Site { get; set; } = string.Empty;
        public SearchSourceProgress State { get; set; } = SearchSourceProgress.Pending;
        public int ResultCount { get; set; }
        public TimeSpan Elapsed { get; set; } = TimeSpan.Zero;
        public string? ErrorMessage { get; set; }
    }

    private sealed class SourceHomeCacheState
    {
        public HomePayload Payload { get; set; } = new HomePayload();
        public DateTime CachedAtUtc { get; set; } = DateTime.MinValue;
    }

    private sealed class BookmarkUpdateEntry
    {
        public string Title { get; set; } = string.Empty;
        public string Site { get; set; } = string.Empty;
        public string? CoverUrl { get; set; }
        public int NewChapters { get; set; }
        public int TotalChapters { get; set; }
        public bool LatestChanged { get; set; }
        public bool FetchSucceeded { get; set; } = true;

        public bool HasUpdate => FetchSucceeded && (NewChapters > 0 || LatestChanged);
    }

    private sealed class BookmarkRefreshItemContext
    {
        public string Key { get; set; } = string.Empty;
        public string Site { get; set; } = string.Empty;

        public bool HasResolvableSite => !string.IsNullOrWhiteSpace(Site);

        public static BookmarkRefreshItemContext Create(BookmarkRow row, string? fallbackSite = null)
        {
            var site = NormalizeSiteTag(row.Site);


            if (string.IsNullOrWhiteSpace(site)
                && string.IsNullOrWhiteSpace(row.Site)
                && !string.IsNullOrWhiteSpace(fallbackSite))
            {
                site = NormalizeSiteTag(fallbackSite);
            }

            return new BookmarkRefreshItemContext
            {
                Key = BuildBookmarkKey(row),
                Site = site,
            };
        }
    }

    public sealed class BookmarkRow
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Site { get; set; }
        public string? Image { get; set; }
        public string? Collection { get; set; }
        public string? Section { get; set; }
        public string? LatestChapter { get; set; }
        public int ChapterCount { get; set; }
        public int UnreadCount { get; set; }
        public DateTime? LastCheckedUtc { get; set; }
    }


    private sealed class PendingSeriesMigration
    {
        public required string FromSite { get; init; }
        public required string FromMangaId { get; init; }
        public required string FromTitle { get; init; }
        public string? BookmarkSection { get; init; }
        public bool HadBookmark { get; init; }
        public IReadOnlyList<ChapterItem> FromChapters { get; init; } = [];
        public HashSet<string> ReadChapterIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public string? ProgressChapterId { get; init; }
        public int ProgressPageIndex { get; init; }
        public double ProgressPageFraction { get; init; }
        public int ProgressPageCount { get; init; }
        public double ProgressScrollFraction { get; init; }
    }

    private sealed class HistoryRow
    {
        public string Id { get; set; } = string.Empty;
        public string Site { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Image { get; set; } = string.Empty;
        public string LastReadChapterId { get; set; } = string.Empty;
        public string LastReadChapterLabel { get; set; } = string.Empty;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.MinValue;
        public bool IsFinished { get; set; }
    }

    private sealed class HistoryMetadataCacheEntry
    {
        public string Title { get; set; } = string.Empty;
        public string Image { get; set; } = string.Empty;
        public DateTime CachedAtUtc { get; set; } = DateTime.MinValue;
    }

    private enum DashboardSectionMode
    {
        Home,
        Bookmarks,
        History,
        Downloaded,
        Insights,
    }
}
