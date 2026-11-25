using System.Windows;

namespace Nf10.Desktop.Services;

public enum ReaderStripKind
{
    Page,
    ChapterSeparator,
    NextChapterCta,
}

public sealed class ReaderStripItem
{
    public ReaderStripKind Kind { get; init; }
    public string? PageUrl { get; init; }
    public double Height { get; set; }
    public double MarginBottom { get; set; }
    public double? AspectRatio { get; set; }
    public bool HasDecodedContent { get; set; }
    public int LastDecodePixelWidth { get; set; }
    public bool DecodeWidthCapped { get; set; }
    public int ChapterPageNumber { get; set; }
    public int ChapterPageCount { get; set; }
    public string ChapterLabel { get; set; } = string.Empty;
    public string ChapterId { get; set; } = string.Empty;
    public FrameworkElement? ChromeElement { get; set; }

    public double Footprint => Math.Max(0, Height) + Math.Max(0, MarginBottom);
}

public sealed class ReaderPageStripModel
{
    private readonly List<ReaderStripItem> _items = new();
    private readonly List<double> _prefix = new() { 0 };

    // Page heights only. Margins stay in _prefix so virtual spacers keep fractional footprints.
    private readonly List<double> _pageHeightPrefix = new() { 0 };
    private int _pageCount;

    public IReadOnlyList<ReaderStripItem> Items => _items;
    public int Count => _items.Count;
    public double TotalHeight => _prefix[^1];
    public long LayoutRevision { get; private set; }

    public void Clear()
    {
        _items.Clear();
        _prefix.Clear();
        _prefix.Add(0);
        _pageHeightPrefix.Clear();
        _pageHeightPrefix.Add(0);
        _pageCount = 0;
        LayoutRevision++;
    }

    public void Append(ReaderStripItem item)
    {
        _items.Add(item);
        _prefix.Add(_prefix[^1] + item.Footprint);
        _pageHeightPrefix.Add(_pageHeightPrefix[^1] + PageHeightContribution(item));
        if (item.Kind == ReaderStripKind.Page)
        {
            _pageCount++;
        }

        LayoutRevision++;
    }

    public ReaderStripItem this[int index] => _items[index];

    public double GetTop(int index)
    {
        if (index < 0 || index >= _items.Count)
        {
            return 0;
        }

        return _prefix[index];
    }

    public double GetBottom(int index)
    {
        if (index < 0 || index >= _items.Count)
        {
            return 0;
        }

        return _prefix[index + 1];
    }

    public double SumFootprint(int startInclusive, int endExclusive)
    {
        if (startInclusive >= endExclusive)
        {
            return 0;
        }

        var count = _items.Count;
        if (startInclusive < 0 || endExclusive > count)
        {
            startInclusive = Math.Clamp(startInclusive, 0, count);
            endExclusive = Math.Clamp(endExclusive, 0, count);
            if (startInclusive >= endExclusive)
            {
                return 0;
            }
        }

        return _prefix[endExclusive] - _prefix[startInclusive];
    }

    public int HitTestY(double contentY)
    {
        var count = _items.Count;
        if (count == 0)
        {
            return -1;
        }

        if (contentY <= 0)
        {
            return 0;
        }

        if (contentY >= _prefix[count])
        {
            return count - 1;
        }

        var lo = 0;
        var hi = count - 1;
        var best = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            if (_prefix[mid] <= contentY)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    public double SetHeight(int index, double newHeight)
    {
        if (index < 0 || index >= _items.Count)
        {
            return 0;
        }

        newHeight = Sanitize(newHeight);
        var item = _items[index];
        var oldFootprint = item.Footprint;
        var oldPageHeight = PageHeightContribution(item);
        item.Height = newHeight;
        var footprintDelta = item.Footprint - oldFootprint;
        var pageHeightDelta = PageHeightContribution(item) - oldPageHeight;

        if (item.Kind == ReaderStripKind.Page && !double.IsFinite(pageHeightDelta))
        {
            RebuildPageHeightPrefix();
            pageHeightDelta = 0;
        }

        // Sub-pixel changes stay out of the spacer prefix. Byte estimates still follow the stored height.
        if (Math.Abs(footprintDelta) < 0.01)
        {
            if (pageHeightDelta != 0)
            {
                AddSuffixDelta(_pageHeightPrefix, index, pageHeightDelta);
            }

            return 0;
        }

        if (pageHeightDelta != 0)
        {
            for (var i = index + 1; i < _prefix.Count; i++)
            {
                _prefix[i] += footprintDelta;
                _pageHeightPrefix[i] += pageHeightDelta;
            }
        }
        else
        {
            AddSuffixDelta(_prefix, index, footprintDelta);
        }

        LayoutRevision++;
        return footprintDelta;
    }

    public bool SetHeightsBatch(IReadOnlyList<double> heights)
    {
        if (heights is null || heights.Count != _items.Count)
        {
            return false;
        }

        var changed = false;
        for (var i = 0; i < _items.Count; i++)
        {
            var next = Sanitize(heights[i]);
            if (Math.Abs(_items[i].Height - next) < 0.01)
            {
                continue;
            }

            _items[i].Height = next;
            changed = true;
        }

        if (!changed)
        {
            return false;
        }

        RebuildPrefix();
        LayoutRevision++;
        return true;
    }

    public double RemovePrefix(int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        count = Math.Min(count, _items.Count);
        var removed = _prefix[count];
        _items.RemoveRange(0, count);
        RebuildPrefix();
        LayoutRevision++;
        return removed;
    }

    public bool TryRemoveTrailing(ReaderStripKind kind)
    {
        if (_items.Count == 0 || _items[^1].Kind != kind)
        {
            return false;
        }

        _items.RemoveAt(_items.Count - 1);
        RebuildPrefix();
        LayoutRevision++;
        return true;
    }

    public int FindPageIndexByUrl(string? pageUrl, int hintIndex = -1)
    {
        if (string.IsNullOrWhiteSpace(pageUrl))
        {
            return hintIndex >= 0 && hintIndex < _items.Count ? hintIndex : -1;
        }

        if (hintIndex >= 0
            && hintIndex < _items.Count
            && _items[hintIndex].Kind == ReaderStripKind.Page
            && string.Equals(_items[hintIndex].PageUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
        {
            return hintIndex;
        }

        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Kind == ReaderStripKind.Page
                && string.Equals(_items[i].PageUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    public long EstimateDecodedBytes(int startInclusive, int endInclusive, int decodePixelWidth)
    {
        var count = _items.Count;
        if (count == 0 || decodePixelWidth <= 0)
        {
            return 0;
        }

        startInclusive = Math.Clamp(startInclusive, 0, count - 1);
        endInclusive = Math.Clamp(endInclusive, 0, count - 1);
        if (startInclusive > endInclusive)
        {
            return 0;
        }

        var totalHeight = _pageHeightPrefix[endInclusive + 1] - _pageHeightPrefix[startInclusive];
        if (totalHeight < 0)
        {
            totalHeight = 0;
        }

        try
        {
            return checked((long)(totalHeight * decodePixelWidth * 4.0));
        }
        catch (OverflowException)
        {
            return long.MaxValue;
        }
    }

    public int CountPages() => _pageCount;

    public IReadOnlyList<(string Url, double Top, double Bottom)> BuildPageLayouts()
    {
        var list = new List<(string, double, double)>(_pageCount);
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Kind != ReaderStripKind.Page || string.IsNullOrWhiteSpace(item.PageUrl))
            {
                continue;
            }

            var top = _prefix[i];
            list.Add((item.PageUrl!, top, top + Math.Max(0, item.Height)));
        }

        return list;
    }

    private void RebuildPrefix()
    {
        _prefix.Clear();
        _pageHeightPrefix.Clear();
        _prefix.Add(0);
        _pageHeightPrefix.Add(0);

        double y = 0;
        double pageY = 0;
        var pages = 0;
        foreach (var item in _items)
        {
            y += item.Footprint;
            pageY += PageHeightContribution(item);
            if (item.Kind == ReaderStripKind.Page)
            {
                pages++;
            }

            _prefix.Add(y);
            _pageHeightPrefix.Add(pageY);
        }

        _pageCount = pages;
    }

    private void RebuildPageHeightPrefix()
    {
        _pageHeightPrefix.Clear();
        _pageHeightPrefix.Add(0);
        double pageY = 0;
        foreach (var item in _items)
        {
            pageY += PageHeightContribution(item);
            _pageHeightPrefix.Add(pageY);
        }
    }

    private static void AddSuffixDelta(List<double> prefix, int index, double delta)
    {
        for (var i = index + 1; i < prefix.Count; i++)
        {
            prefix[i] += delta;
        }
    }

    private static double PageHeightContribution(ReaderStripItem item)
        => item.Kind == ReaderStripKind.Page ? Math.Max(0, item.Height) : 0;

    private static double Sanitize(double height)
    {
        if (!double.IsFinite(height) || height < 1)
        {
            return 1;
        }

        return height;
    }
}
