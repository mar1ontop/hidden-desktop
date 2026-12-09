using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Nf10.Desktop;

namespace Nf10.Desktop.Services.Ambient;


internal sealed class ViewportPanelTracker
{
    private readonly Func<object?, bool> _isPageTag;
    private readonly Func<object, string?> _getPageUrl;
    private readonly List<CachedPageLayout> _layouts = new();
    private readonly List<string> _orderedUrls = new();
    private readonly Dictionary<string, List<int>> _urlToIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FrameworkElement> _listenedBorders = new();
    private DispatcherTimer? _layoutDebounceTimer;
    private bool _isValid;

    public ViewportPanelTracker(Func<object?, bool> isPageTag, Func<object, string?> getPageUrl)
    {
        _isPageTag = isPageTag;
        _getPageUrl = getPageUrl;
    }

    public IReadOnlyList<string> OrderedUrls => _orderedUrls;
    public bool IsValid => _isValid && _layouts.Count > 0;

    public event Action? LayoutChanged;
    public event Action<string>? PageResized;

    public void Invalidate() => _isValid = false;

    public void Rebuild(FrameworkElement? pagesPanel)
    {
        UnsubscribeAll();
        ClearLayouts();

        if (pagesPanel == null)
        {
            _isValid = false;
            return;
        }

        double y = 0;
        IEnumerable<UIElement> items = pagesPanel is ItemsControl itemsControl
            ? itemsControl.Items.OfType<UIElement>()
            : (pagesPanel as Panel)?.Children?.Cast<UIElement>() ?? Enumerable.Empty<UIElement>();
        foreach (var child in items.OfType<FrameworkElement>())
        {
            var margin = child.Margin;
            var height = ResolveElementHeight(child);
            if (_isPageTag(child.Tag) && child is Border)
            {
                var url = _getPageUrl(child.Tag);
                if (IsValidPageUrl(url))
                {
                    var top = y + margin.Top;
                    _layouts.Add(new CachedPageLayout(url, top, top + height));
                    _orderedUrls.Add(url);
                    child.SizeChanged += OnPageSizeChanged;
                    _listenedBorders.Add(child);
                }
            }

            y += margin.Top + height + margin.Bottom;
        }

        RebuildUrlIndex();
        _isValid = true;
        LayoutChanged?.Invoke();
    }


    public void RebuildFromLayouts(IReadOnlyList<(string Url, double Top, double Bottom)> layouts)
    {
        UnsubscribeAll();
        ClearLayouts();

        if (layouts is null || layouts.Count == 0)
        {
            _isValid = false;
            LayoutChanged?.Invoke();
            return;
        }

        foreach (var (url, top, bottom) in layouts)
        {
            if (!IsValidPageUrl(url) || !(bottom > top))
            {
                continue;
            }

            _layouts.Add(new CachedPageLayout(url, top, bottom));
            _orderedUrls.Add(url);
        }

        RebuildUrlIndex();
        _isValid = _layouts.Count > 0;
        LayoutChanged?.Invoke();
    }

    private void RebuildUrlIndex()
    {
        _urlToIndex.Clear();
        for (var i = 0; i < _layouts.Count; i++)
        {
            var url = _layouts[i].PageUrl;
            if (!IsValidPageUrl(url))
                continue;
            if (!_urlToIndex.TryGetValue(url, out var indices))
            {
                indices = new List<int>(1);
                _urlToIndex[url] = indices;
            }
            indices.Add(i);
        }
    }

    public void EnsureValid(FrameworkElement? pagesPanel)
    {
        if (!_isValid)
            Rebuild(pagesPanel);
    }

    public IReadOnlyList<VisiblePanelRegion> GetVisibleRegions(double scrollOffset, double viewportHeight)
    {
        using var regionScope = PerfTelemetry.Track("ambient.viewport.regions.ms");
        if (!IsValid || !IsValidViewport(scrollOffset, viewportHeight))
            return Array.Empty<VisiblePanelRegion>();

        var viewportTop = scrollOffset;
        var viewportBottom = scrollOffset + viewportHeight;
        var first = FindFirstIntersectingLayout(viewportTop);
        if (first < 0)
            return Array.Empty<VisiblePanelRegion>();

        var results = new List<VisiblePanelRegion>(Math.Min(6, _layouts.Count - first));
        for (var index = first; index < _layouts.Count; index++)
        {
            var layout = _layouts[index];
            if (layout.Top >= viewportBottom)
                break;
            if (!IsValidPageUrl(layout.PageUrl))
                continue;

            var visibleTop = Math.Max(viewportTop, layout.Top);
            var visibleBottom = Math.Min(viewportBottom, layout.Bottom);
            var visiblePixels = visibleBottom - visibleTop;
            if (visiblePixels <= 0)
                continue;

            var pageHeight = layout.Bottom - layout.Top;
            var topFraction = AmbientColorEngine.Clamp01((visibleTop - layout.Top) / pageHeight);
            var bottomFraction = AmbientColorEngine.Clamp01((visibleBottom - layout.Top) / pageHeight);
            if (bottomFraction <= topFraction)
                continue;

            var viewportFraction = visiblePixels / viewportHeight;
            var visibleFraction = visiblePixels / pageHeight;
            if (!double.IsFinite(viewportFraction))
                continue;

            var panelMid = (visibleTop + visibleBottom) * 0.5;
            var viewportMid = scrollOffset + (viewportHeight * 0.5);
            var centerDist = Math.Abs(panelMid - viewportMid) / (viewportHeight * 0.5);
            var centerWeight = Math.Max(0.0, 1.0 - centerDist);
            var focusDistance = viewportMid < layout.Top
                ? layout.Top - viewportMid
                : viewportMid > layout.Bottom ? viewportMid - layout.Bottom : 0;
            var focusWeight = Math.Max(0.0, 1.0 - (focusDistance / viewportHeight));
            var relevance = (viewportFraction * 0.56)
                + (Math.Min(visibleFraction, 1.0) * 0.24)
                + (focusWeight * 0.20);
            var visibilityWeight = viewportFraction * (0.40 + (0.60 * centerWeight));
            var containsViewportCenter = layout.Top <= viewportMid && layout.Bottom >= viewportMid;

            results.Add(new VisiblePanelRegion(
                layout.PageUrl,
                topFraction,
                bottomFraction,
                visibilityWeight,
                visibleFraction,
                viewportFraction,
                relevance,
                containsViewportCenter));
        }

        return results;
    }

    public bool TryGetPanelBounds(
        string pageUrl,
        double scrollOffset,
        double viewportHeight,
        out double top,
        out double bottom)
    {
        top = 0;
        bottom = 0;
        if (string.IsNullOrWhiteSpace(pageUrl))
            return false;

        var index = ResolveAnchorLayoutIndex(pageUrl, scrollOffset, viewportHeight);
        if (index < 0 || index >= _layouts.Count)
            return false;

        var layout = _layouts[index];
        top = layout.Top;
        bottom = layout.Bottom;
        return bottom > top;
    }


    public int ResolveAnchorLayoutIndex(string? anchorUrl, double scrollOffset, double viewportHeight)
    {
        if (!IsValidPageUrl(anchorUrl) || _layouts.Count == 0)
            return -1;

        if (!_urlToIndex.TryGetValue(anchorUrl!, out var candidates) || candidates.Count == 0)
            return -1;

        if (!IsValidViewport(scrollOffset, viewportHeight))
        {
            return candidates[0];
        }

        var viewportMid = scrollOffset + (viewportHeight * 0.5);
        var bestIndex = candidates[0];
        var bestDist = double.MaxValue;

        for (var i = 0; i < candidates.Count; i++)
        {
            var layout = _layouts[candidates[i]];
            var panelMid = (layout.Top + layout.Bottom) * 0.5;
            var dist = Math.Abs(panelMid - viewportMid);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIndex = candidates[i];
            }
        }

        return bestIndex;
    }


    public double ComputePanelTransitionProgress(
        string? anchorUrl,
        double scrollOffset,
        double viewportHeight,
        int scrollDirection,
        double blendZoneFraction = 0.35)
    {
        if (!IsValidPageUrl(anchorUrl)
            || !IsValidViewport(scrollOffset, viewportHeight)
            || !TryGetPanelBounds(anchorUrl!, scrollOffset, viewportHeight, out var top, out var bottom))
            return 0;

        var panelHeight = bottom - top;
        if (panelHeight <= 1)
            return 0;


        blendZoneFraction = AmbientColorEngine.Clamp01(Math.Max(0.40, blendZoneFraction));
        var blendStart = 1.0 - blendZoneFraction;

        if (scrollDirection >= 0)
        {
            var viewportBottom = scrollOffset + viewportHeight;
            var panelProgress = (viewportBottom - top) / panelHeight;
            if (panelProgress <= blendStart)
                return 0;

            var raw = (panelProgress - blendStart) / blendZoneFraction;
            return AmbientColorEngine.Clamp01(raw);
        }

        var viewportTop = scrollOffset;
        var progressFromTop = (viewportTop - top) / panelHeight;
        if (progressFromTop >= blendZoneFraction)
            return 0;

        var rawUp = (blendZoneFraction - progressFromTop) / blendZoneFraction;
        return AmbientColorEngine.Clamp01(rawUp);
    }

    public string? FindDominantUrl(IReadOnlyList<VisiblePanelRegion> regions)
    {
        string? best = null;
        var bestWeight = 0.0;
        var bestSpan = 0.0;
        var hasBest = false;
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (!IsValidPageUrl(region.PageUrl))
                continue;
            if (!hasBest || CompareDominant(region, bestWeight, bestSpan) > 0)
            {
                hasBest = true;
                best = region.PageUrl;
                bestWeight = region.VisibilityWeight;
                bestSpan = region.VisibleSpan;
            }
        }

        return best;
    }

    private static int CompareDominant(VisiblePanelRegion candidate, double bestWeight, double bestSpan)
    {
        var byWeight = Comparer<double>.Default.Compare(candidate.VisibilityWeight, bestWeight);
        if (byWeight != 0) return byWeight;
        return Comparer<double>.Default.Compare(candidate.VisibleSpan, bestSpan);
    }

    private static VisiblePanelRegion FindMaxRelevanceRegion(IReadOnlyList<VisiblePanelRegion> regions, bool requireViewportCenter)
    {
        var best = default(VisiblePanelRegion);
        var hasBest = false;
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (!IsValidPageUrl(region.PageUrl))
                continue;
            if (requireViewportCenter && !region.ContainsViewportCenter)
                continue;
            if (!hasBest || CompareRelevance(region, best) > 0)
            {
                best = region;
                hasBest = true;
            }
        }

        return best;
    }

    private static int CompareRelevance(VisiblePanelRegion candidate, VisiblePanelRegion best)
    {
        var byRelevance = Comparer<double>.Default.Compare(candidate.Relevance, best.Relevance);
        if (byRelevance != 0) return byRelevance;
        return Comparer<double>.Default.Compare(candidate.ViewportFraction, best.ViewportFraction);
    }

    private static VisiblePanelRegion FindRegionByUrl(IReadOnlyList<VisiblePanelRegion> regions, string? pageUrl)
    {
        // Explicit loop instead of FirstOrDefault: this runs per scroll update and
        // the lambda + iterator previously allocated on every call.
        if (string.IsNullOrWhiteSpace(pageUrl))
            return default;
        for (var i = 0; i < regions.Count; i++)
        {
            if (string.Equals(regions[i].PageUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
                return regions[i];
        }

        return default;
    }

    public AmbientPanelTrackingDecision EvaluateReadingState(
        IReadOnlyList<VisiblePanelRegion> regions,
        string? stableCurrentUrl,
        int scrollDirection,
        double scrollOffset,
        double viewportHeight)
    {
        if (regions.Count == 0 || !IsValidViewport(scrollOffset, viewportHeight))
            return new AmbientPanelTrackingDecision(stableCurrentUrl, null, null, 0, 0, 0, 0, scrollDirection >= 0 ? 1 : -1, false);

        var direction = scrollDirection >= 0 ? 1 : -1;
        var stable = FindRegionByUrl(regions, stableCurrentUrl);
        var hasStable = IsValidPageUrl(stable.PageUrl);
        var challenger = FindMaxRelevanceRegion(regions, requireViewportCenter: true);
        if (!IsValidPageUrl(challenger.PageUrl))
        {
            if (IsValidPageUrl(stableCurrentUrl))
            {
                var stableNext = GetAdjacentUrl(stableCurrentUrl, direction, scrollOffset, viewportHeight);
                var stableNextNext = GetAdjacentUrl(stableNext, direction, scrollOffset, viewportHeight);
                var stableNextRegion = FindRegionByUrl(regions, stableNext);
                return new AmbientPanelTrackingDecision(
                    stableCurrentUrl,
                    stableNext,
                    stableNextNext,
                    hasStable ? stable.Relevance : 0,
                    hasStable ? stable.VisibleFraction : 0,
                    stableNextRegion.VisibleFraction,
                    DistanceToPanel(stableNext, scrollOffset, viewportHeight, direction),
                    direction,
                    false);
            }

            challenger = FindMaxRelevanceRegion(regions, requireViewportCenter: false);
        }
        if (!IsValidPageUrl(challenger.PageUrl))
            return new AmbientPanelTrackingDecision(stableCurrentUrl, null, null, 0, 0, 0, 0, direction, false);

        var current = challenger;
        var changed = !hasStable;
        if (hasStable && !string.Equals(challenger.PageUrl, stable.PageUrl, StringComparison.OrdinalIgnoreCase))
        {
            var handoffMargin = Math.Max(0.16, stable.Relevance * 0.28);
            var challengerLimit = stable.ViewportFraction >= 0.35 ? 0.60 : 0.55;
            var holdStable = stable.ViewportFraction >= 0.25
                && challenger.ViewportFraction < challengerLimit
                && challenger.Relevance < stable.Relevance + handoffMargin;
            if (holdStable)
                current = stable;
            else
                changed = true;
        }

        var next = GetAdjacentUrl(current.PageUrl, direction, scrollOffset, viewportHeight);
        var nextNext = GetAdjacentUrl(next, direction, scrollOffset, viewportHeight);
        var nextRegion = FindRegionByUrl(regions, next);
        var distance = DistanceToPanel(next, scrollOffset, viewportHeight, direction);

        return new AmbientPanelTrackingDecision(
            current.PageUrl,
            next,
            nextNext,
            current.Relevance,
            current.VisibleFraction,
            nextRegion.VisibleFraction,
            distance,
            direction,
            changed);
    }

    public string? GetAdjacentUrl(
        string? anchorUrl,
        int scrollDirection,
        double scrollOffset = double.NaN,
        double viewportHeight = 0)
    {
        if (!IsValidPageUrl(anchorUrl) || _orderedUrls.Count == 0)
            return null;

        var anchorIndex = ResolveAnchorLayoutIndex(anchorUrl, scrollOffset, viewportHeight);
        if (anchorIndex < 0)
            return null;

        var step = scrollDirection >= 0 ? 1 : -1;
        var targetIndex = anchorIndex + step;
        if (targetIndex < 0 || targetIndex >= _orderedUrls.Count)
            return null;

        return _orderedUrls[targetIndex];
    }

    public void UnsubscribeAll()
    {
        _layoutDebounceTimer?.Stop();
        foreach (var border in _listenedBorders)
        {
            try { border.SizeChanged -= OnPageSizeChanged; } catch { }
        }
        _listenedBorders.Clear();
    }

    public void Reset()
    {
        if (_layoutDebounceTimer is not null)
        {
            _layoutDebounceTimer.Stop();
            _layoutDebounceTimer = null;
        }
        UnsubscribeAll();
        ClearLayouts();
        _isValid = false;
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        try
        {
            if (!e.HeightChanged || sender is not FrameworkElement fe)
                return;

            var url = _getPageUrl(fe.Tag);
            if (!IsValidPageUrl(url))
                return;

            var index = ResolveLayoutIndexForBorder(fe, url);
            if (index < 0 || index >= _layouts.Count)
                return;

            var cur = _layouts[index];
            var oldHeight = cur.Bottom - cur.Top;

            var newHeight = ResolveElementHeight(fe);
            var delta = newHeight - oldHeight;
            if (Math.Abs(delta) < 0.25)
                return;

            _layouts[index] = new CachedPageLayout(url, cur.Top, cur.Top + newHeight);
            if (index < _orderedUrls.Count)
            {
                _orderedUrls[index] = url;
            }
            for (var j = index + 1; j < _layouts.Count; j++)
            {
                var later = _layouts[j];
                _layouts[j] = new CachedPageLayout(later.PageUrl, later.Top + delta, later.Bottom + delta);
            }

            PageResized?.Invoke(url);
            ScheduleLayoutChangedDebounced();
        }
        catch
        {
        }
    }

    private void ScheduleLayoutChangedDebounced()
    {
        if (_layoutDebounceTimer is null)
        {
            _layoutDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(80),
            };
            _layoutDebounceTimer.Tick += (_, _) =>
            {
                _layoutDebounceTimer?.Stop();
                LayoutChanged?.Invoke();
            };
        }

        _layoutDebounceTimer.Stop();
        _layoutDebounceTimer.Start();
    }

    private int ResolveLayoutIndexForBorder(FrameworkElement fe, string url)
    {
        var listenIndex = _listenedBorders.IndexOf(fe);
        if (listenIndex >= 0 && listenIndex < _layouts.Count
            && string.Equals(_layouts[listenIndex].PageUrl, url, StringComparison.OrdinalIgnoreCase))
        {
            return listenIndex;
        }

        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < _layouts.Count; i++)
        {
            if (!string.Equals(_layouts[i].PageUrl, url, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (listenIndex < 0)
            {
                return i;
            }

            var dist = Math.Abs(i - listenIndex);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }

        return best;
    }

    private static double ResolveElementHeight(FrameworkElement child)
    {
        if (IsPositiveFinite(child.ActualHeight))
            return child.ActualHeight;

        if (IsPositiveFinite(child.RenderSize.Height))
            return child.RenderSize.Height;

        if (child is Border { Height: >= 0 and var explicitHeight } && double.IsFinite(explicitHeight))
            return explicitHeight;

        if (IsPositiveFinite(child.DesiredSize.Height))
            return child.DesiredSize.Height;

        if (IsPositiveFinite(child.MinHeight))
            return child.MinHeight;

        return 600;
    }

    private static bool IsPositiveFinite(double value)
        => value > 0 && double.IsFinite(value);

    private void ClearLayouts()
    {
        _layouts.Clear();
        _orderedUrls.Clear();
        _urlToIndex.Clear();
    }

    private static bool IsValidPageUrl([NotNullWhen(true)] string? pageUrl)
        => !string.IsNullOrWhiteSpace(pageUrl);

    private static bool IsValidViewport(double scrollOffset, double viewportHeight)
        => double.IsFinite(scrollOffset)
           && double.IsFinite(viewportHeight)
           && viewportHeight > 0;

    private int FindFirstIntersectingLayout(double viewportTop)
    {
        var lo = 0;
        var hi = _layouts.Count - 1;
        var result = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_layouts[mid].Bottom > viewportTop)
            {
                result = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return result;
    }

    private double DistanceToPanel(string? pageUrl, double scrollOffset, double viewportHeight, int direction)
    {
        if (!TryGetPanelBounds(pageUrl ?? string.Empty, scrollOffset, viewportHeight, out var top, out var bottom))
            return double.PositiveInfinity;

        var distance = direction >= 0
            ? top - (scrollOffset + viewportHeight)
            : scrollOffset - bottom;
        return Math.Max(0, distance);
    }

    private readonly record struct CachedPageLayout(string PageUrl, double Top, double Bottom);
}
