namespace Nf10.Desktop.Services.Ambient;


internal static class AmbientTransitionPlanner
{
    private const int MinHandoffDurationMs = 420;
    private const int MaxHandoffDurationMs = 780;

    public readonly record struct Plan(
        AmbientPalette TargetPalette,
        double NextMix,
        double DeltaE,
        int DurationMs,
        string Decision);

    public static Plan Create(
        AmbientPanelTrackingDecision tracking,
        AmbientPalette current,
        AmbientPalette next,
        double viewportHeight,
        double velocity)
        => Create(tracking, current, current, next, viewportHeight, velocity);

    public static Plan Create(
        AmbientPanelTrackingDecision tracking,
        AmbientPalette displayed,
        AmbientPalette current,
        AmbientPalette next,
        double viewportHeight,
        double velocity)
    {
        var deltaE = AmbientColorEngine.OklabPaletteDistance(displayed, current);
        var duration = deltaE < 0.4
            ? 0
            : Math.Clamp(
                AmbientColorEngine.CalculateAdaptiveDurationMs(displayed, current),
                MinHandoffDurationMs,
                MaxHandoffDurationMs);
        var decision = tracking.CurrentChanged ? "CENTER_HANDOFF" : "HOLD_VISIBLE_ANCHOR";
        return new Plan(current, 0, deltaE, duration, decision);
    }
}
