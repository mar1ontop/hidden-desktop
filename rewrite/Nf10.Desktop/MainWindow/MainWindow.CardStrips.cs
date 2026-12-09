using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private const double HistoryCardStride = 192;
    private const double BookmarkCardStride = 222;

    private int _historyStripColumns;
    private int _bookmarkStripColumns;
    private Dictionary<string, HashSet<string>> _bookmarkStripReadHistory = new(StringComparer.OrdinalIgnoreCase);
    private List<BookmarkRow> _bookmarkPagingRows = [];
    private ScrollViewer? _historyCardsScrollViewerCache;
    private ScrollViewer? _bookmarkCardsScrollViewerCache;

    private ScrollViewer? HistoryCardsScrollViewer =>
        GetCachedStripScrollViewer(HistoryCardsList, ref _historyCardsScrollViewerCache);

    private ScrollViewer? BookmarkCardsScrollViewer =>
        GetCachedStripScrollViewer(BookmarkCardsList, ref _bookmarkCardsScrollViewerCache);

    // The strip lists are templated once, but these accessors run back-to-back
    // (populate, restore, selection) and inside retry loops, so cache the inner
    // ScrollViewer. A re-resolve happens while the template is not applied yet
    // or after a re-template drops the cached viewer from the tree.
    private static ScrollViewer? GetCachedStripScrollViewer(ListBox list, ref ScrollViewer? cache)
    {
        if (cache is not null && cache.IsLoaded)
        {
            return cache;
        }

        cache = VisualTreeQueries.FindScrollViewer(list);
        return cache;
    }

    internal UIElement? CreateDashboardStripCard(CardStripKind kind, object row)
    {
        if (kind == CardStripKind.History)
        {
            return row is HistoryRow history ? CreateHistoryCard(history) : null;
        }

        return row is BookmarkRow bookmark
            ? CreateBookmarkCard(bookmark, _bookmarkStripReadHistory)
            : null;
    }

    internal void ReleaseRealizedStrip(DependencyObject strip)
    {
        foreach (var box in FindVisualChecks(strip))
        {
            if (box.Tag is not string key)
            {
                continue;
            }

            if (_bookmarkSelectionBoxes.TryGetValue(key, out var current) && ReferenceEquals(current, box))
            {
                _bookmarkSelectionBoxes.Remove(key);
            }

            _bookmarkUnreadBadges.Remove(key);
            _bookmarkUnreadTexts.Remove(key);
            _bookmarkLatestChapterTextBlocks.Remove(key);
            _bookmarkLatestButtonTexts.Remove(key);
            _bookmarkLatestChapterExtraTextBlocks.Remove(key);
        }
    }

    private void OnHistoryCardsListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || !_isHistoryDashboardActive)
        {
            return;
        }

        var columns = ViewportStripColumnCount(HistoryCardsList, HistoryCardsList.ActualWidth, HistoryCardStride);
        if (columns == _historyStripColumns || _historyDashboardRows.Count == 0)
        {
            return;
        }

        _ = RenderFilteredHistoryAsync(_historyLoadVersion);
    }

    private void OnBookmarkCardsListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || !_isBookmarksDashboardActive || _bookmarkPagingRows.Count == 0)
        {
            return;
        }

        var columns = BookmarkStripColumnCount(BookmarkCardsList.ActualWidth);
        if (columns == _bookmarkStripColumns)
        {
            return;
        }

        _ = PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark resize", BookmarkPopulateScope.CardsOnly);
    }

    private void OnBookmarkLoadMoreClick(object sender, RoutedEventArgs e)
    {
        _bookmarkCardRenderLimit = Math.Min(
            _bookmarkPagingRows.Count,
            _bookmarkCardRenderLimit + BookmarkCardPageSize);
        _ = PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "bookmark load more", BookmarkPopulateScope.CardsOnly);
    }

    private void BindHistoryStrips(IReadOnlyList<HistoryRow> rows)
    {
        var width = HistoryCardsList.ActualWidth;
        if (width <= 1)
        {
            width = Math.Max(640, ActualWidth - 360);
        }

        _historyStripColumns = ViewportStripColumnCount(HistoryCardsList, width, HistoryCardStride);
        HistoryCardsList.ItemsSource = ChunkRows(rows, _historyStripColumns);
    }

    private void BindBookmarkStrips(IReadOnlyList<BookmarkRow> rows, Dictionary<string, HashSet<string>> readHistory)
    {
        _bookmarkStripReadHistory = readHistory;
        var width = BookmarkCardsList.ActualWidth;
        if (width <= 1)
        {
            width = Math.Max(640, ActualWidth - 360);
        }

        _bookmarkStripColumns = BookmarkStripColumnCount(width);
        BookmarkCardsList.ItemsSource = ChunkRows(rows, _bookmarkStripColumns);
    }

    private void ClearHistoryStrips()
    {
        HistoryCardsList.ItemsSource = null;
    }

    private void ClearBookmarkStrips()
    {
        ReleaseRealizedStrip(BookmarkCardsList);
        BookmarkCardsList.ItemsSource = null;
        if (BookmarkLoadMoreButton is not null)
        {
            BookmarkLoadMoreButton.Visibility = Visibility.Collapsed;
        }
    }

    private int BookmarkStripColumnCount(double listWidth)
    {
        return ViewportStripColumnCount(BookmarkCardsList, listWidth, BookmarkCardStride);
    }

    private int ViewportStripColumnCount(ListBox list, double listWidth, double stride)
    {
        var padding = list.Padding.Left + list.Padding.Right;
        var border = list.BorderThickness.Left + list.BorderThickness.Right;
        return Utilities.DashboardChromeLayout.CountStripColumns(listWidth, padding, border, stride);
    }

    private static List<T[]> ChunkRows<T>(IReadOnlyList<T> rows, int columns)
    {
        columns = Math.Max(1, columns);
        var chunks = new List<T[]>((rows.Count + columns - 1) / columns);
        for (var index = 0; index < rows.Count; index += columns)
        {
            var take = Math.Min(columns, rows.Count - index);
            var chunk = new T[take];
            for (var offset = 0; offset < take; offset++)
            {
                chunk[offset] = rows[index + offset];
            }

            chunks.Add(chunk);
        }

        return chunks;
    }

    // Iterative traversal: ReleaseRealizedStrip runs this on every strip
    // rebuild, and the previous recursive iterator allocated an enumerator
    // per visual node.
    private static IEnumerable<CheckBox> FindVisualChecks(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is CheckBox box)
            {
                yield return box;
            }

            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var index = count - 1; index >= 0; index--)
            {
                stack.Push(VisualTreeHelper.GetChild(current, index));
            }
        }
    }
}
