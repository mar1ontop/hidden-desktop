namespace Nf10.Desktop.Services;

public enum ReaderZoomPreset
{
    FitWidth,
    Comfortable,
    Compact,
    FullFocus,
}

public enum ReaderLayoutMode
{
    Standard,
    FullFocus,
}

public static class ReaderLayoutMetrics
{
    public const double MinZoom = 0.05;
    public const double MaxZoom = 3.0;
    private const double BaseReaderWidth = 1000.0;
    public const double MaxReaderViewportFraction = 0.96;
    public const double MinAmbientSideWeight = 0.26;
    public const double FullFocusMinAmbientSideWeight = 0.22;
    public const double MaxAmbientSideWeight = 0.38;

    public readonly record struct Layout(
        double ViewportWidth,
        double Zoom,
        double VisualReaderWidth,
        double SideGutter,
        double CenterColumnWeight,
        double SideColumnWeight);

    public static Layout Compute(double viewportWidth, double zoom, ReaderLayoutMode mode = ReaderLayoutMode.Standard)
    {
        viewportWidth = SanitizeViewportWidth(viewportWidth);
        zoom = SanitizeZoom(zoom);
        var visualReaderWidth = ResolveVisualReaderWidth(viewportWidth, zoom);
        var sideGutter = Math.Max(0, (viewportWidth - visualReaderWidth) / 2.0);
        var centerColumnWeight = Math.Max(visualReaderWidth / viewportWidth, 1.0 / viewportWidth);
        var sideGutterRatio = sideGutter / viewportWidth;
        var minAmbientSideWeight = mode == ReaderLayoutMode.FullFocus
            ? FullFocusMinAmbientSideWeight
            : MinAmbientSideWeight;
        var sideColumnWeight = Math.Max(sideGutterRatio, minAmbientSideWeight * centerColumnWeight);
        var maxSideColumnWeight = MaxAmbientSideWeight * centerColumnWeight;
        sideColumnWeight = Math.Min(sideColumnWeight, maxSideColumnWeight);

        return new Layout(
            viewportWidth,
            zoom,
            visualReaderWidth,
            sideGutter,
            centerColumnWeight,
            sideColumnWeight);
    }

    public static int ComputeDecodePixelWidth(
        double viewportWidth,
        double zoom,
        ReaderLayoutMode mode = ReaderLayoutMode.Standard,
        double dpiScale = 1.0)
    {
        // Ambient mode changes column weights only. Decode width follows the reader column.
        _ = mode;
        var sanitizedZoom = SanitizeZoom(zoom);
        var visualReaderWidth = ResolveVisualReaderWidth(SanitizeViewportWidth(viewportWidth), sanitizedZoom);
        var targetWidth = visualReaderWidth * SanitizeDpiScale(dpiScale) * (sanitizedZoom <= 1.0 ? 1.05 : 1.12);
        if (double.IsNaN(targetWidth) || double.IsInfinity(targetWidth))
        {
            return 1200;
        }

        var minWidth = sanitizedZoom <= 1.0 ? 720 : 960;
        return (int)Math.Clamp(targetWidth, minWidth, 4096);
    }

    public static double ResolvePresetZoom(ReaderZoomPreset preset, double viewportWidth)
    {
        viewportWidth = SanitizeViewportWidth(viewportWidth);
        var zoom = preset switch
        {
            ReaderZoomPreset.FitWidth => (viewportWidth * MaxReaderViewportFraction) / BaseReaderWidth,
            ReaderZoomPreset.Comfortable => 1.0,
            ReaderZoomPreset.Compact => 0.75,
            ReaderZoomPreset.FullFocus => 1.0,
            _ => 1.0,
        };
        return SanitizeZoom(zoom);
    }

    public static double SanitizeZoom(double zoom)
    {
        if (double.IsNaN(zoom) || double.IsInfinity(zoom) || zoom <= 0)
        {
            zoom = 1.0;
        }

        return Math.Clamp(zoom, MinZoom, MaxZoom);
    }

    public static double SanitizeDpiScale(double dpiScale)
    {
        if (double.IsNaN(dpiScale) || double.IsInfinity(dpiScale) || dpiScale <= 0)
        {
            return 1.0;
        }

        return Math.Clamp(dpiScale, 1.0, 4.0);
    }

    private static double ResolveVisualReaderWidth(double viewportWidth, double zoom)
    {
        var visualReaderWidth = BaseReaderWidth * zoom;
        if (visualReaderWidth > viewportWidth && zoom <= 1.0)
        {
            visualReaderWidth = viewportWidth * MaxReaderViewportFraction;
        }

        return visualReaderWidth;
    }

    private static double SanitizeViewportWidth(double viewportWidth)
    {
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0)
        {
            return 1280;
        }

        return viewportWidth;
    }
}
