namespace Nf10.Desktop;


internal static class ContinuousReadScrollHelper
{


    internal static bool ShouldRestoreViewportAfterExtentGrowth(
        double preOffset,
        double postOffset,
        double oldMax,
        double newMax,
        double viewportHeight,
        double jumpThresholdPx = 48,
        double bigJumpPx = 200)
    {
        if (!IsFiniteNonNeg(preOffset) || !IsFiniteNonNeg(postOffset)
            || !IsFiniteNonNeg(oldMax) || !IsFiniteNonNeg(newMax)
            || !IsFiniteNonNeg(viewportHeight))
        {
            return false;
        }

        if (viewportHeight < 1)
        {
            viewportHeight = 800;
        }


        if (postOffset < 8 && preOffset > 80)
        {
            return true;
        }


        var nearOldEnd = oldMax <= 1
            || preOffset >= oldMax - Math.Max(120, viewportHeight * 1.0);
        var jumpedDown = postOffset > preOffset + jumpThresholdPx;
        var nearNewEnd = newMax > 1
            && postOffset >= newMax - Math.Max(120, viewportHeight * 0.35);
        var largeDownJump = postOffset - preOffset > bigJumpPx;


        return nearOldEnd && jumpedDown && (nearNewEnd || largeDownJump);
    }


    internal static bool AllowHardSnapToChapterSeparator(bool continuousReadAutoAppend)
        => !continuousReadAutoAppend;


    internal static double ComputePruneScrollAfter(double aimBefore, double removedHeight)
    {
        if (!double.IsFinite(aimBefore) || aimBefore < 0)
        {
            aimBefore = 0;
        }

        if (!double.IsFinite(removedHeight) || removedHeight < 0)
        {
            removedHeight = 0;
        }

        return Math.Max(0, aimBefore - removedHeight);
    }


    internal static double ComputePruneScrollDelta(
        double scrollBefore,
        double scrollAfter,
        double currentOffset,
        double removedHeight)
    {
        if (!double.IsFinite(removedHeight) || removedHeight <= 1)
        {
            return 0;
        }

        if (!double.IsFinite(currentOffset) || currentOffset < 0)
        {
            currentOffset = 0;
        }

        if (!double.IsFinite(scrollBefore) || scrollBefore < 0)
        {
            scrollBefore = 0;
        }

        if (!double.IsFinite(scrollAfter) || scrollAfter < 0)
        {
            scrollAfter = 0;
        }

        var fullDelta = -removedHeight;
        var residual = scrollAfter - currentOffset;
        return Math.Abs(currentOffset - scrollBefore) < 2.0
            ? fullDelta
            : residual;
    }

    private static bool IsFiniteNonNeg(double v)
        => double.IsFinite(v) && v >= 0;
}
