namespace Nf10.Desktop;


internal static class ScrollRestoreHelper
{
    private const double MaxScrollOffset = 1_000_000d;

    internal static bool IsOffsetRestored(
        double extentHeight,
        double viewportHeight,
        double currentOffset,
        double targetOffset,
        double tolerance = 2.0)
    {
        var maxOffset = Math.Max(0.0, extentHeight - viewportHeight);
        if (targetOffset > 0.5 && maxOffset < 1.0 && extentHeight <= viewportHeight)
        {
            return false;
        }

        if (targetOffset > maxOffset + tolerance)
        {
            return false;
        }

        var clampedTarget = Math.Clamp(targetOffset, 0.0, maxOffset);
        return Math.Abs(currentOffset - clampedTarget) < tolerance;
    }

    internal static double SanitizeScrollOffset(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
        {
            return 0;
        }

        return Math.Min(value, MaxScrollOffset);
    }
}
