using System.Windows;
using System.Windows.Controls;

namespace Nf10.Desktop;


internal static class UiControls
{
    private const string DefaultProgressBarStyleKey = "ThinProgressBarBaseStyle";
    private const int TooltipInitialShowDelayMs = 320;
    private const int TooltipShowDurationMs = 30000;

    public static void SetTooltip(FrameworkElement element, string? tooltip)
    {
        EnsureUiThread(nameof(SetTooltip));

        if (string.IsNullOrEmpty(tooltip))
        {
            tooltip = null;
        }

        ToolTipService.SetToolTip(element, tooltip);
        ToolTipService.SetInitialShowDelay(element, TooltipInitialShowDelayMs);
        ToolTipService.SetShowDuration(element, TooltipShowDurationMs);
        ToolTipService.SetShowsToolTipOnKeyboardFocus(element, true);
    }

    public static ProgressBar CreateProgressBar(string styleKey, Action<ProgressBar>? configure = null)
    {
        EnsureUiThread(nameof(CreateProgressBar));

        if (Application.Current?.TryFindResource(styleKey) == null)
        {
            styleKey = DefaultProgressBarStyleKey;
        }

        var bar = new ProgressBar();
        bar.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        configure?.Invoke(bar);
        return bar;
    }

    private static void EnsureUiThread(string memberName)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("Application is not initialized.");
        if (!dispatcher.CheckAccess())
        {
            throw new InvalidOperationException($"{nameof(UiControls)}.{memberName} must be called on the UI thread.");
        }
    }
}
