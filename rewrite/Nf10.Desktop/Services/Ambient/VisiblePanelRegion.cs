namespace Nf10.Desktop.Services.Ambient;


internal readonly struct VisiblePanelRegion
{
    public string PageUrl { get; }
    public double TopFraction { get; }
    public double BottomFraction { get; }
    public double VisibilityWeight { get; }
    public double VisibleFraction { get; }
    public double ViewportFraction { get; }
    public double Relevance { get; }
    public bool ContainsViewportCenter { get; }

    public double NormalizedYTop => TopFraction;
    public double NormalizedYBottom => BottomFraction;

    public VisiblePanelRegion(
        string pageUrl,
        double topFraction,
        double bottomFraction,
        double visibilityWeight,
        double visibleFraction = 0,
        double viewportFraction = 0,
        double relevance = 0,
        bool containsViewportCenter = false)
    {
        PageUrl = pageUrl;
        TopFraction = topFraction;
        BottomFraction = bottomFraction;
        VisibilityWeight = visibilityWeight;
        VisibleFraction = visibleFraction;
        ViewportFraction = viewportFraction;
        Relevance = relevance > 0 ? relevance : visibilityWeight;
        ContainsViewportCenter = containsViewportCenter;
    }

    public double VisibleSpan => Math.Max(0, BottomFraction - TopFraction);

    public PanelSubRegion DominantSlice
    {
        get
        {
            var mid = (TopFraction + BottomFraction) * 0.5;
            if (mid < 0.30) return PanelSubRegion.Top;
            if (mid > 0.70) return PanelSubRegion.Bottom;
            return PanelSubRegion.Center;
        }
    }

    public double GetSliceOverlap(PanelSubRegion slice)
    {
        var (sTop, sBottom) = slice switch
        {
            PanelSubRegion.Top => (0.0, 0.3),
            PanelSubRegion.Center => (0.3, 0.7),
            PanelSubRegion.Bottom => (0.7, 1.0),
            _ => (0.0, 1.0)
        };

        var oTop = Math.Max(TopFraction, sTop);
        var oBottom = Math.Min(BottomFraction, sBottom);
        return Math.Max(0.0, oBottom - oTop);
    }
}
