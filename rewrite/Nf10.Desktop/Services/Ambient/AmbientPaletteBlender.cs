using System.Buffers;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Services.Ambient;

internal static class AmbientPaletteBlender
{
    private const double AnchorHandoffMargin = 0.02;
    private const double MidpointHandoffProgress = 0.50;
    private const double MinRegionWeight = 0.02;
    private const double VisibilityGamma = 1.05;
    private const double VisibilityWeightBias = 0.01;
    private const double MinPreviewWeight = 0.02;
    private const double PreviewHandoffVisibility = 0.55;
    private const double PreviewBaseWeight = 0.50;
    private const double LookaheadZoneFraction = 0.85;
    private const double DefaultMixAmount = 0.20;
    private const double MinMixAmount = 0.05;
    private const double MaxMixAmount = 0.40;

    public readonly struct BlendResult
    {
        public AmbientPalette Palette { get; init; }
        public string? ResolvedAnchorUrl { get; init; }
    }

    public static BlendResult BlendFromCache(
        IReadOnlyList<VisiblePanelRegion> regions,
        ViewportPanelTracker tracker,
        AmbientPaletteCache cache,
        int scrollDirection,
        string? stableAnchorUrl,
        AmbientPalette displayedFallback,
        double scrollOffset,
        double viewportHeight)
    {
        if (regions.Count == 0 || !IsUsableViewport(scrollOffset, viewportHeight))
            return SafeFallback(displayedFallback, stableAnchorUrl);

        var buffer = ArrayPool<(AmbientPalette Palette, double Weight)>.Shared.Rent(regions.Count + 4);
        try
        {
            return BlendFromCacheCore(
                regions, tracker, cache, scrollDirection, stableAnchorUrl,
                displayedFallback, scrollOffset, viewportHeight, buffer);
        }
        finally
        {
            ArrayPool<(AmbientPalette Palette, double Weight)>.Shared.Return(buffer);
        }
    }

    private static BlendResult BlendFromCacheCore(
        IReadOnlyList<VisiblePanelRegion> regions,
        ViewportPanelTracker tracker,
        AmbientPaletteCache cache,
        int scrollDirection,
        string? stableAnchorUrl,
        AmbientPalette displayedFallback,
        double scrollOffset,
        double viewportHeight,
        (AmbientPalette Palette, double Weight)[] buffer)
    {
        var prefs = UserPreferencesService.Instance;
        var useLookahead = prefs.AmbientUseLookaheadMixing;
        var mixAmount = ClampMixAmount(prefs.AmbientTransitionMixAmount);
        var count = CollectVisibleWeights(regions, cache, buffer);
        var anchorUrl = ResolveAnchorUrl(regions, stableAnchorUrl, tracker);
        // Travel stays with the scroll. Choosing the neighbour that still
        // shows more pixels flips the preview back onto the previous panel.
        var travelDirection = scrollDirection >= 0 ? 1 : -1;
        if (!useLookahead)
            return FinishBlend(buffer, count, displayedFallback, anchorUrl);

        return BlendLookahead(
            buffer, count, regions, tracker, cache, anchorUrl, travelDirection,
            scrollOffset, viewportHeight, mixAmount, displayedFallback);
    }

    private static int CollectVisibleWeights(
        IReadOnlyList<VisiblePanelRegion> regions,
        AmbientPaletteCache cache,
        (AmbientPalette Palette, double Weight)[] buffer)
    {
        var count = 0;
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (!IsValidPageUrl(region.PageUrl))
                continue;

            var weight = region.VisibilityWeight;
            if (!double.IsFinite(weight) || weight < MinRegionWeight)
                continue;

            if (!cache.TryGetRegionPalette(region, out var cached))
                continue;

            var soft = Math.Pow(Math.Max(0, weight - VisibilityWeightBias), VisibilityGamma);
            buffer[count++] = (AmbientPalette.MakeSymmetric(cached), soft);
        }

        return count;
    }

    private static BlendResult BlendLookahead(
        (AmbientPalette Palette, double Weight)[] buffer,
        int count,
        IReadOnlyList<VisiblePanelRegion> regions,
        ViewportPanelTracker tracker,
        AmbientPaletteCache cache,
        string? anchorUrl,
        int travelDirection,
        double scrollOffset,
        double viewportHeight,
        double mixAmount,
        AmbientPalette displayedFallback)
    {
        // Preview follows the viewport edge and fades as that panel's own slices
        // take over. Keying it off the reading anchor drops the preview when the
        // anchor moves, which snaps the side colour back to the previous page.
        var leadingUrl = travelDirection >= 0 ? regions[^1].PageUrl : regions[0].PageUrl;
        var beyondUrl = tracker.GetAdjacentUrl(leadingUrl, travelDirection, scrollOffset, viewportHeight);
        var enteringSlice = travelDirection >= 0 ? PanelSubRegion.Top : PanelSubRegion.Bottom;
        count = AddIncomingPreview(
            buffer, count, cache, tracker, regions, leadingUrl, travelDirection,
            scrollOffset, viewportHeight, mixAmount, enteringSlice);
        count = AddIncomingPreview(
            buffer, count, cache, tracker, regions, beyondUrl, travelDirection,
            scrollOffset, viewportHeight, mixAmount, enteringSlice);

        var resolved = ResolveLookaheadAnchor(
            cache, tracker, anchorUrl, leadingUrl, travelDirection, scrollOffset, viewportHeight);
        return FinishBlend(buffer, count, displayedFallback, resolved);
    }

    private static BlendResult FinishBlend(
        (AmbientPalette Palette, double Weight)[] buffer,
        int count,
        AmbientPalette displayedFallback,
        string? anchorUrl)
    {
        if (count == 0)
            return SafeFallback(displayedFallback, anchorUrl);

        return new BlendResult
        {
            Palette = AmbientPalette.BlendWeighted(buffer.AsSpan(0, count)),
            ResolvedAnchorUrl = anchorUrl,
        };
    }

    private static BlendResult SafeFallback(AmbientPalette displayedFallback, string? anchor)
        => new()
        {
            Palette = AmbientPalette.MakeSymmetric(displayedFallback),
            ResolvedAnchorUrl = anchor,
        };

    private static int AddIncomingPreview(
        (AmbientPalette Palette, double Weight)[] buffer,
        int count,
        AmbientPaletteCache cache,
        ViewportPanelTracker tracker,
        IReadOnlyList<VisiblePanelRegion> regions,
        string? panelUrl,
        int travelDirection,
        double scrollOffset,
        double viewportHeight,
        double mixAmount,
        PanelSubRegion enteringSlice)
    {
        if (!IsValidPageUrl(panelUrl)
            || !cache.TryGetExactSlicePalette(panelUrl, enteringSlice, out var incoming))
        {
            return count;
        }

        var preview = IncomingPreviewWeight(
            tracker, panelUrl!, regions, travelDirection, scrollOffset, viewportHeight, mixAmount);
        if (preview <= MinPreviewWeight)
            return count;

        buffer[count] = (AmbientPalette.MakeSymmetric(incoming), preview);
        return count + 1;
    }

    private static double IncomingPreviewWeight(
        ViewportPanelTracker tracker,
        string panelUrl,
        IReadOnlyList<VisiblePanelRegion> regions,
        int travelDirection,
        double scrollOffset,
        double viewportHeight,
        double mixAmount)
    {
        if (!tracker.TryGetPanelBounds(panelUrl, scrollOffset, viewportHeight, out var top, out var bottom))
            return 0;

        var gap = travelDirection >= 0
            ? top - (scrollOffset + viewportHeight)
            : scrollOffset - bottom;
        var zone = Math.Max(1.0, viewportHeight * LookaheadZoneFraction);
        double approach;
        if (gap >= zone)
            approach = 0;
        else if (gap <= 0)
            approach = 1;
        else
            approach = SmootherStep(1.0 - (gap / zone));

        // Preview weight stays continuous: a sliver of the incoming panel must
        // not replace it, and the visible-slice weight takes over across the same scroll.
        var handoff = SmootherStep(AmbientColorEngine.Clamp01(SumVisibility(regions, panelUrl) / PreviewHandoffVisibility));
        return Math.Max(0, approach * (PreviewBaseWeight + mixAmount) * (1.0 - handoff));
    }

    private static string? ResolveLookaheadAnchor(
        AmbientPaletteCache cache,
        ViewportPanelTracker tracker,
        string? anchorUrl,
        string? leadingUrl,
        int travelDirection,
        double scrollOffset,
        double viewportHeight)
    {
        var progressAnchor = IsValidPageUrl(anchorUrl) ? anchorUrl : leadingUrl;
        var rawProgress = tracker.ComputePanelTransitionProgress(
            progressAnchor, scrollOffset, viewportHeight, travelDirection, blendZoneFraction: LookaheadZoneFraction);
        var progress = SmootherStep(AmbientColorEngine.Clamp01(rawProgress));
        var incomingForAnchor = tracker.GetAdjacentUrl(
            progressAnchor, travelDirection, scrollOffset, viewportHeight);
        return progress >= MidpointHandoffProgress
            && IsValidPageUrl(incomingForAnchor)
            && cache.TryGetPagePalette(incomingForAnchor, out _)
            ? incomingForAnchor
            : progressAnchor;
    }

    private static double SmootherStep(double t)
    {
        t = AmbientColorEngine.Clamp01(t);
        return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
    }

    private static double ClampMixAmount(double mixAmount)
        => Math.Clamp(
            double.IsFinite(mixAmount) ? mixAmount : DefaultMixAmount,
            MinMixAmount,
            MaxMixAmount);

    private static string? ResolveAnchorUrl(
        IReadOnlyList<VisiblePanelRegion> regions,
        string? stableAnchorUrl,
        ViewportPanelTracker tracker)
    {
        var dominant = tracker.FindDominantUrl(regions);
        if (!IsValidPageUrl(dominant))
            return stableAnchorUrl;

        if (!IsValidPageUrl(stableAnchorUrl)
            || string.Equals(dominant, stableAnchorUrl, StringComparison.OrdinalIgnoreCase))
            return dominant;

        var stableWeight = SumVisibility(regions, stableAnchorUrl);
        var dominantWeight = SumVisibility(regions, dominant);
        return dominantWeight > stableWeight + AnchorHandoffMargin ? dominant : stableAnchorUrl;
    }

    private static double SumVisibility(IReadOnlyList<VisiblePanelRegion> regions, string? pageUrl)
    {
        if (!IsValidPageUrl(pageUrl))
            return 0;

        var sum = 0.0;
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (!IsValidPageUrl(region.PageUrl))
                continue;
            if (string.Equals(region.PageUrl, pageUrl, StringComparison.OrdinalIgnoreCase)
                && double.IsFinite(region.VisibilityWeight)
                && region.VisibilityWeight > 0)
            {
                sum += region.VisibilityWeight;
            }
        }

        return sum;
    }

    private static bool IsUsableViewport(double scrollOffset, double viewportHeight)
        => double.IsFinite(scrollOffset)
           && double.IsFinite(viewportHeight)
           && viewportHeight > 0;

    private static bool IsValidPageUrl(string? pageUrl)
        => !string.IsNullOrWhiteSpace(pageUrl);
}
