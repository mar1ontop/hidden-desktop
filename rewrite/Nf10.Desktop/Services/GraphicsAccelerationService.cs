using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nf10.Desktop.Services;

public static class GraphicsAccelerationService
{
    public readonly record struct GraphicsAccelerationApplyResult(
        bool HardwareRequested,
        bool HardwareApplied,
        int RenderingTier,
        string Detail);

    public static GraphicsAccelerationApplyResult LastApplyResult { get; private set; } =
        new(
            HardwareRequested: true,
            HardwareApplied: false,
            RenderingTier: GetRenderingTier(),
            Detail: "Render mode has not been applied yet.");


    public static bool? StartupHardwareRequested { get; private set; }

    public static GraphicsAccelerationApplyResult ApplyProcessRenderMode(bool hardwareRequested)
    {
        var tier = GetRenderingTier();
        var isRemoteSession = SystemParameters.IsRemoteSession;
        var isStartupApply = StartupHardwareRequested is null;

        try
        {


            RenderMode mode;
            string detail;
            if (!hardwareRequested)
            {
                mode = RenderMode.SoftwareOnly;
                detail = "GPU off; software renderer active.";
            }
            else if (tier <= 0)
            {
                mode = RenderMode.SoftwareOnly;
                detail = "Tier 0 detected; software fallback active.";
            }
            else if (isRemoteSession)
            {
                mode = RenderMode.SoftwareOnly;
                detail = "Remote session detected; software fallback active.";
            }
            else
            {
                mode = RenderMode.Default;
                detail = string.Empty;
            }

            RenderOptions.ProcessRenderMode = mode;
            tier = GetRenderingTier();
            if (isStartupApply) StartupHardwareRequested = hardwareRequested;

            var hardwareApplied = false;
            if (mode == RenderMode.Default)
            {
                hardwareApplied = tier > 0;
                detail = tier >= 2
                    ? "Tier 2 GPU rendering active."
                    : tier > 0
                        ? "Tier 1 GPU rendering active."
                        : "Software fallback active after render mode apply.";
            }

            return LastApplyResult = new GraphicsAccelerationApplyResult(
                HardwareRequested: hardwareRequested,
                HardwareApplied: hardwareApplied,
                RenderingTier: tier,
                Detail: detail);
        }
        catch (Exception ex)
        {
            try
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            }
            catch
            {

            }

            tier = GetRenderingTier();
            if (isStartupApply) StartupHardwareRequested = hardwareRequested;
            return LastApplyResult = new GraphicsAccelerationApplyResult(
                HardwareRequested: hardwareRequested,
                HardwareApplied: false,
                RenderingTier: tier,
                Detail: $"Could not apply render mode: {ex.Message}");
        }
    }

    public static int GetRenderingTier()
    {
        try
        {
            return RenderCapability.Tier >> 16;
        }
        catch
        {
            return 0;
        }
    }

    public static string BuildSettingsSummary(bool hardwareEnabled)
    {
        var tier = GetRenderingTier();
        var remote = SystemParameters.IsRemoteSession;
        var tierLabel = $"Tier {Math.Max(0, tier)}";
        var restartHint = StartupHardwareRequested is bool startupPref && startupPref != hardwareEnabled
            ? " Restart Hidden to apply."
            : string.Empty;

        if (!hardwareEnabled)
        {
            return $"GPU: Off. {tierLabel}.{restartHint}";
        }

        if (remote)
        {
            return $"GPU: On, but remote session is active ({tierLabel}).{restartHint}";
        }

        if (tier <= 0)
        {
            return $"GPU: On, but Tier 0 detected (software fallback).{restartHint}";
        }

        var activeLabel = tier >= 2
            ? "GPU: On (Tier 2)."
            : "GPU: On (Tier 1).";
        return activeLabel + restartHint;
    }
}
