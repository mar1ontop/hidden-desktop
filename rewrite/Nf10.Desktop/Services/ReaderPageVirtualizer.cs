using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Nf10.Desktop.Services;


public sealed class ReaderPageVirtualizer
{
    public const string TopSpacerTag = "VirtualizerTopSpacer";
    public const string BottomSpacerTag = "VirtualizerBottomSpacer";


    public const double DefaultAspect = 1.85;
    public const double DefaultPageMarginBottom = 4;

    private readonly ItemsControl _panel;
    private readonly Func<ReaderStripItem, Border> _createPageBorder;
    private readonly Action<Border>? _onPageDematerialized;
    private readonly Action? _onWindowChanged;

    private readonly Border _topSpacer;
    private readonly Border _bottomSpacer;
    private readonly Dictionary<int, FrameworkElement> _materialized = new();

    private ReaderPageStripModel _model = new();
    private int _windowStart;
    private int _windowEnd = -1;
    private DateTime _lastSyncUtc = DateTime.MinValue;
    private double _lastViewportHeight = 800;
    private bool _enabled = true;


    public int WindowHysteresisPages { get; set; } = 4;
    public int SyncThrottleMs { get; set; } = 48;

    public int SyncThrottleAnimatingMs { get; set; } = 140;

    public int EstimatedDecodePixelWidth { get; set; } = 1200;

    public long MaxAnimatingWindowBytes { get; set; } = 256L * 1024 * 1024;

    public int MinAnimatingWindowPages { get; set; } = 18;

    public ReaderPageStripModel Model => _model;
    public long LayoutRevision => _model.LayoutRevision;
    public bool IsEnabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public int WindowStart => _windowStart;
    public int WindowEnd => _windowEnd;
    public IReadOnlyDictionary<int, FrameworkElement> Materialized => _materialized;

    public ReaderPageVirtualizer(
        ItemsControl panel,
        Func<ReaderStripItem, Border> createPageBorder,
        Action<Border>? onPageDematerialized = null,
        Action? onWindowChanged = null)
    {
        _panel = panel ?? throw new ArgumentNullException(nameof(panel));
        _createPageBorder = createPageBorder ?? throw new ArgumentNullException(nameof(createPageBorder));
        _onPageDematerialized = onPageDematerialized;
        _onWindowChanged = onWindowChanged;

        _topSpacer = CreateSpacer(TopSpacerTag);
        _bottomSpacer = CreateSpacer(BottomSpacerTag);
    }

    public void Clear()
    {
        DematerializeAll();
        _model.Clear();
        _windowStart = 0;
        _windowEnd = -1;
        try
        {
            _panel.Items.Clear();
        }
        catch
        {

        }

        SetHeightIfChanged(_topSpacer, 0);
        SetHeightIfChanged(_bottomSpacer, 0);
    }

    public void Reset(ReaderPageStripModel model)
    {
        DematerializeAll();
        _model = model ?? new ReaderPageStripModel();
        _windowStart = 0;
        _windowEnd = -1;
        try
        {
            _panel.Items.Clear();
        }
        catch { }

        if (!_enabled || _model.Count == 0)
        {
            return;
        }


        var (initialStart, initialEnd) = ComputeDesiredWindow(0, _lastViewportHeight);
        MaterializeWindow(initialStart, initialEnd, force: true);
    }

    public void Append(IEnumerable<ReaderStripItem> items)
    {
        foreach (var item in items)
        {
            _model.Append(item);
        }


        UpdateSpacersOnly();
    }


    public double PrunePrefix(int count, double scrollOffsetAfterPrune = 0, double viewportHeight = 800)
    {
        if (count <= 0)
        {
            return 0;
        }


        DematerializeAll();
        var removed = _model.RemovePrefix(count);
        _windowStart = 0;
        _windowEnd = -1;
        if (_model.Count == 0)
        {
            try { _panel.Items.Clear(); } catch { }
            return removed;
        }

        if (!double.IsFinite(scrollOffsetAfterPrune) || scrollOffsetAfterPrune < 0)
        {
            scrollOffsetAfterPrune = 0;
        }

        viewportHeight = SanitizeViewport(viewportHeight);


        try
        {
            var items = _panel.Items;
            var hasSpacers = items.Count >= 2
                && ReferenceEquals(items[0], _topSpacer)
                && ReferenceEquals(items[items.Count - 1], _bottomSpacer);
            if (hasSpacers)
            {
                for (var i = items.Count - 2; i >= 1; i--)
                {
                    items.RemoveAt(i);
                }

                SetHeightIfChanged(_topSpacer, 0);
                SetHeightIfChanged(_bottomSpacer, Math.Max(0, _model.TotalHeight));
            }
            else
            {
                items.Clear();
                SetHeightIfChanged(_topSpacer, 0);
                SetHeightIfChanged(_bottomSpacer, Math.Max(0, _model.TotalHeight));
                items.Add(_topSpacer);
                items.Add(_bottomSpacer);
            }
        }
        catch
        {
            try
            {
                _panel.Items.Clear();
                _panel.Items.Add(_topSpacer);
                _panel.Items.Add(_bottomSpacer);
                SetHeightIfChanged(_topSpacer, 0);
                SetHeightIfChanged(_bottomSpacer, Math.Max(0, _model.TotalHeight));
            }
            catch { }
        }


        SyncWindow(scrollOffsetAfterPrune, viewportHeight, isAnimating: false, force: true);
        return removed;
    }


    public bool SyncWindow(double scrollOffset, double viewportHeight, bool isAnimating, bool force = false)
        => SyncWindowUnion(scrollOffset, scrollOffset, viewportHeight, isAnimating, force);


    public bool SyncWindowUnion(double visibleOffset, double aimOffset, double viewportHeight, bool isAnimating, bool force = false)
    {
        if (!_enabled || _model.Count == 0)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var throttle = isAnimating ? SyncThrottleAnimatingMs : SyncThrottleMs;
        if (!force && (now - _lastSyncUtc).TotalMilliseconds < throttle)
        {
            return false;
        }

        _lastSyncUtc = now;

        visibleOffset = SanitizeOffset(visibleOffset);
        aimOffset = double.IsFinite(aimOffset) && aimOffset >= 0 ? aimOffset : visibleOffset;
        viewportHeight = SanitizeViewport(viewportHeight);

        _lastViewportHeight = viewportHeight;

        var (desiredStart, desiredEnd) = ComputeDesiredWindow(visibleOffset, viewportHeight);
        if (Math.Abs(aimOffset - visibleOffset) > 1)
        {
            var (aimStart, aimEnd) = ComputeDesiredWindow(aimOffset, viewportHeight);
            desiredStart = Math.Min(desiredStart, aimStart);
            desiredEnd = Math.Max(desiredEnd, aimEnd);
        }


        if (!force && _windowEnd >= _windowStart)
        {
            var currentTop = _model.GetTop(_windowStart);
            var currentBottom = _model.GetBottom(_windowEnd);
            var softTop = Math.Min(visibleOffset, aimOffset) - viewportHeight * 0.75;
            var softBottom = Math.Max(visibleOffset, aimOffset) + viewportHeight * 1.75;
            if (currentTop <= softTop + 1 && currentBottom >= softBottom - 1)
            {

                var expandStart = Math.Max(0, desiredStart - WindowHysteresisPages);
                var expandEnd = Math.Min(_model.Count - 1, desiredEnd + WindowHysteresisPages);
                if (_windowStart <= expandStart && _windowEnd >= expandEnd)
                {
                    UpdateSpacersOnly();
                    return false;
                }
            }
        }


        if (isAnimating && !force && _windowEnd >= _windowStart)
        {
            var expandStart = Math.Min(_windowStart, desiredStart);
            var expandEnd = Math.Max(_windowEnd, desiredEnd);
            (expandStart, expandEnd) = ClampRangeToByteBudget(expandStart, expandEnd);

            if (expandStart == _windowStart && expandEnd == _windowEnd)
            {
                UpdateSpacersOnly();
                return false;
            }

            return MaterializeWindow(expandStart, expandEnd, force: false);
        }

        return MaterializeWindow(desiredStart, desiredEnd, force: false);
    }


    public bool ShrinkToSettledWindow(double scrollOffset, double viewportHeight)
        => SyncWindow(scrollOffset, viewportHeight, isAnimating: false, force: true);


    public (int Start, int End) ComputeDesiredWindow(double scrollOffset, double viewportHeight)
    {
        if (_model.Count == 0)
        {
            return (0, -1);
        }

        if (!double.IsFinite(scrollOffset) || scrollOffset < 0)
        {
            scrollOffset = 0;
        }

        viewportHeight = SanitizeViewport(viewportHeight);

        var needTop = Math.Max(0, scrollOffset - (2 * viewportHeight));
        var needBottom = scrollOffset + viewportHeight + (3 * viewportHeight);
        var start = Math.Max(0, _model.HitTestY(needTop));
        var end = Math.Max(start, _model.HitTestY(needBottom));

        if (scrollOffset < viewportHeight * 0.5)
        {
            start = 0;
        }

        var totalH = _model.TotalHeight;
        if (double.IsFinite(totalH) && totalH > 0
            && scrollOffset + viewportHeight >= totalH - viewportHeight)
        {
            end = _model.Count - 1;
        }

        return (start, end);
    }

    private (int Start, int End) ClampRangeToByteBudget(int start, int end)
    {
        start = Math.Clamp(start, 0, Math.Max(0, _model.Count - 1));
        end = Math.Clamp(end, start, Math.Max(0, _model.Count - 1));
        var decodeWidth = EstimatedDecodePixelWidth > 0 ? EstimatedDecodePixelWidth : 1200;
        if (_model.EstimateDecodedBytes(start, end, decodeWidth) <= MaxAnimatingWindowBytes)
        {
            return (start, end);
        }

        var span = end - start + 1;
        var prefix = new double[span + 1];
        for (var i = 0; i < span; i++)
        {
            var item = _model[start + i];
            var pageHeight = item.Kind == ReaderStripKind.Page ? Math.Max(0, item.Height) : 0;
            prefix[i + 1] = prefix[i] + pageHeight;
        }

        long Estimate(int rangeStart, int rangeEnd)
        {
            var totalHeight = prefix[rangeEnd - start + 1] - prefix[rangeStart - start];
            try
            {
                return checked((long)(totalHeight * decodeWidth * 4.0));
            }
            catch (OverflowException)
            {
                return long.MaxValue;
            }
        }

        var center = (start + end) / 2;
        var lo = center;
        var hi = center;
        var budget = MaxAnimatingWindowBytes;
        while (true)
        {
            var grew = false;
            if (lo > start && Estimate(lo - 1, hi) <= budget)
            {
                lo--;
                grew = true;
            }

            if (hi < end && Estimate(lo, hi + 1) <= budget)
            {
                hi++;
                grew = true;
            }

            if (!grew)
            {
                break;
            }
        }

        var minPages = Math.Max(1, Math.Min(MinAnimatingWindowPages, end - start + 1));
        while (hi - lo + 1 < minPages)
        {
            if (lo > start)
            {
                lo--;
            }
            else if (hi < end)
            {
                hi++;
            }
            else
            {
                break;
            }
        }

        return (lo, hi);
    }


    public void RefreshSpacersFromModel() => UpdateSpacersOnly();

    public double NotifyPageHeight(int index, double newHeight, double? aspectRatio = null)
    {
        if (index < 0 || index >= _model.Count)
        {
            return 0;
        }

        var item = _model[index];
        if (aspectRatio is > 0)
        {
            item.AspectRatio = aspectRatio;
        }

        var delta = _model.SetHeight(index, newHeight);
        if (Math.Abs(delta) < 0.01)
        {
            return 0;
        }

        if (_materialized.TryGetValue(index, out var fe) && fe is Border border)
        {
                try
                {
                    SetHeightIfChanged(border, _model[index].Height);
                }
            catch { }
        }

        UpdateSpacersOnly();
        return delta;
    }

    public bool TryGetMaterializedPage(int index, out Border? border)
    {
        border = null;
        if (_materialized.TryGetValue(index, out var fe) && fe is Border b)
        {
            border = b;
            return true;
        }

        return false;
    }

    public IEnumerable<(int Index, Border Border, ReaderStripItem Item)> EnumerateMaterializedPages()
    {


        if (_materialized.Count == 0)
        {
            yield break;
        }

        var snapshot = _materialized.ToArray();
        foreach (var (index, fe) in snapshot)
        {
            if (fe is not Border border || index < 0 || index >= _model.Count)
            {
                continue;
            }

            var item = _model[index];
            if (item == null || item.Kind != ReaderStripKind.Page)
            {
                continue;
            }

            yield return (index, border, item);
        }
    }

    private void ApplyStripStateToBorder(int index, Border border)
    {
        if (index < 0 || index >= _model.Count)
        {
            return;
        }

        var item = _model[index];
        if (border.Tag is ReaderWindowPageState state)
        {
            state.HasDecodedContent = item.HasDecodedContent;
            state.LastDecodePixelWidth = item.LastDecodePixelWidth;
            state.DecodeWidthCapped = item.DecodeWidthCapped;
            if (item.Height > 0)
            {
                state.LastHeight = item.Height;
            }

            state.ChapterPageNumber = item.ChapterPageNumber;
            state.ChapterPageCount = item.ChapterPageCount;
            state.ChapterLabel = item.ChapterLabel;
            state.ChapterId = item.ChapterId;
            if (item.AspectRatio is > 0)
            {
                state.AspectRatio = item.AspectRatio;
            }
        }
    }

    private bool MaterializeWindow(int start, int end, bool force)
    {
        start = Math.Clamp(start, 0, Math.Max(0, _model.Count - 1));
        end = Math.Clamp(end, start, Math.Max(0, _model.Count - 1));

        if (!force && start == _windowStart && end == _windowEnd && _materialized.Count > 0)
        {
            UpdateSpacersOnly();
            return false;
        }


        List<KeyValuePair<int, FrameworkElement>>? stale = null;
        foreach (var pair in _materialized)
        {
            if (pair.Key >= start && pair.Key <= end)
            {
                continue;
            }

            stale ??= new List<KeyValuePair<int, FrameworkElement>>();
            stale.Add(pair);
        }

        if (stale is not null)
        {
            foreach (var (index, fe) in stale)
            {
                if (fe is Border border)
                {
                    PersistBorderToStrip(index, border);
                    try { _onPageDematerialized?.Invoke(border); } catch { }
                }

                _materialized.Remove(index);
            }
        }

        _windowStart = start;
        _windowEnd = end;


        var items = _panel.Items;
        var hasSpacers = items.Count >= 2
            && ReferenceEquals(items[0], _topSpacer)
            && ReferenceEquals(items[items.Count - 1], _bottomSpacer);

        if (!hasSpacers)
        {
            items.Clear();
            SetHeightIfChanged(_topSpacer, _model.SumFootprint(0, start));
            items.Add(_topSpacer);
            for (var i = start; i <= end; i++)
            {
                var element = EnsureMaterialized(i);
                if (element is not null)
                {
                    items.Add(element);
                }
            }

            SetHeightIfChanged(_bottomSpacer, _model.SumFootprint(end + 1, _model.Count));
            items.Add(_bottomSpacer);
        }
        else
        {


            for (var i = items.Count - 2; i >= 1; i--)
            {
                if (items[i] is not FrameworkElement fe)
                {
                    items.RemoveAt(i);
                    continue;
                }

                var stripIndex = GetStripIndex(fe);
                if (stripIndex < start || stripIndex > end || !_materialized.ContainsKey(stripIndex))
                {
                    items.RemoveAt(i);
                }
            }


            var insertAt = 1;
            for (var i = start; i <= end; i++)
            {
                var element = EnsureMaterialized(i);
                if (element is null)
                {
                    continue;
                }


                var found = false;
                for (var j = insertAt; j < items.Count - 1; j++)
                {
                    if (ReferenceEquals(items[j], element))
                    {

                        if (j != insertAt)
                        {
                            items.RemoveAt(j);
                            items.Insert(insertAt, element);
                        }

                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    items.Insert(insertAt, element);
                }

                insertAt++;
            }

            SetHeightIfChanged(_topSpacer, _model.SumFootprint(0, start));
            SetHeightIfChanged(_bottomSpacer, _model.SumFootprint(end + 1, _model.Count));
        }

        try { _onWindowChanged?.Invoke(); } catch { }
        return true;
    }

    private FrameworkElement? EnsureMaterialized(int index)
    {
        if (_materialized.TryGetValue(index, out var existing))
        {
            return existing;
        }

        if (index < 0 || index >= _model.Count)
        {
            return null;
        }

        var item = _model[index];
        FrameworkElement element;
        if (item.Kind == ReaderStripKind.Page)
        {
            var border = _createPageBorder(item);
            border.Height = item.Height > 0 ? item.Height : border.Height;
            border.Margin = new Thickness(0, 0, 0, item.MarginBottom);
            ApplyStripStateToBorder(index, border);

            border.SetValue(StripIndexProperty, index);
            element = border;
        }
        else if (item.ChromeElement is not null)
        {
            element = item.ChromeElement;
            element.SetValue(StripIndexProperty, index);
        }
        else
        {

            element = CreateSpacer($"ChromePlaceholder_{index}");
            element.Height = item.Height;
            element.Margin = new Thickness(0, 0, 0, item.MarginBottom);
            element.SetValue(StripIndexProperty, index);
        }

        _materialized[index] = element;
        return element;
    }

    private void PersistBorderToStrip(int index, Border border)
    {
        if (index < 0 || index >= _model.Count)
        {
            return;
        }

        var item = _model[index];
        if (item.Kind != ReaderStripKind.Page)
        {
            return;
        }


        double? preferredHeight = null;
        if (border.Tag is ReaderWindowPageState state)
        {
            item.HasDecodedContent = state.HasDecodedContent;
            item.LastDecodePixelWidth = state.LastDecodePixelWidth;
            item.DecodeWidthCapped = state.DecodeWidthCapped;
            if (state.LastHeight > 0)
            {
                preferredHeight = state.LastHeight;
            }

            if (state.AspectRatio is > 0 && (state.HasDecodedContent || item.AspectRatio is null or <= 0))
            {
                item.AspectRatio = state.AspectRatio;
            }
        }

        var h = preferredHeight
            ?? (border.ActualHeight > 0 ? border.ActualHeight : border.Height);
        if (double.IsFinite(h) && h > 1)
        {
            _model.SetHeight(index, h);
        }

        if (border.Tag is not ReaderWindowPageState
            && border.Child is Image { Source: System.Windows.Media.Imaging.BitmapSource bs }
                 && !bs.IsDownloading
                 && bs.PixelWidth > 1 && bs.PixelHeight > 1)
        {
            item.HasDecodedContent = true;
            item.LastDecodePixelWidth = bs.PixelWidth;
            item.AspectRatio = bs.PixelHeight / (double)bs.PixelWidth;
        }
    }

    private void DematerializeAll()
    {
        foreach (var (index, fe) in _materialized.ToList())
        {
            if (fe is Border border)
            {
                PersistBorderToStrip(index, border);
                try { _onPageDematerialized?.Invoke(border); } catch { }
            }
        }

        _materialized.Clear();
    }

    private void UpdateSpacersOnly()
    {
        if (_model.Count == 0)
        {
            SetHeightIfChanged(_topSpacer, 0);
            SetHeightIfChanged(_bottomSpacer, 0);
            return;
        }

        if (_windowEnd < _windowStart)
        {
            SetHeightIfChanged(_topSpacer, 0);
            SetHeightIfChanged(_bottomSpacer, Math.Max(0, _model.TotalHeight));
            return;
        }

        SetHeightIfChanged(_topSpacer, _model.SumFootprint(0, _windowStart));
        SetHeightIfChanged(_bottomSpacer, _model.SumFootprint(_windowEnd + 1, _model.Count));
    }

    private static void SetHeightIfChanged(FrameworkElement element, double height)
    {
        if (element.Height != height)
        {
            element.Height = height;
        }
    }

    private static double SanitizeOffset(double value)
        => double.IsFinite(value) && value >= 0 ? value : 0;

    private static double SanitizeViewport(double value)
        => double.IsFinite(value) && value > 0 ? value : 800;

    private static Border CreateSpacer(string tag)
    {
        var b = new Border
        {
            Tag = tag,
            Height = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
        };
        return b;
    }

    public static readonly DependencyProperty StripIndexProperty =
        DependencyProperty.RegisterAttached(
            "StripIndex",
            typeof(int),
            typeof(ReaderPageVirtualizer),
            new PropertyMetadata(-1));

    public static int GetStripIndex(DependencyObject obj)
        => (int)obj.GetValue(StripIndexProperty);

    public static void SetStripIndex(DependencyObject obj, int value)
        => obj.SetValue(StripIndexProperty, value);
}


public interface ReaderWindowPageState
{
    bool HasDecodedContent { get; set; }
    int LastDecodePixelWidth { get; set; }
    bool DecodeWidthCapped { get; set; }
    double LastHeight { get; set; }
    double? AspectRatio { get; set; }
    int ChapterPageNumber { get; set; }
    int ChapterPageCount { get; set; }
    string ChapterLabel { get; set; }
    string ChapterId { get; set; }
}
