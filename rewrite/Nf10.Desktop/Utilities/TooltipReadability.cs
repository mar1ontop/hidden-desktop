using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using WinFormsScreen = System.Windows.Forms.Screen;

namespace Nf10.Desktop.Utilities;

/// <summary>
/// App-wide tooltip presentation: full text, dark theme, on screen, readable duration, keyboard focus.
/// </summary>
internal static class TooltipReadability
{
    private const int ReadableShowDurationMs = 30000;
    private const double WrapWidth = 280;
    private const double ScreenMargin = 8;
    private static readonly ConditionalWeakTable<ToolTip, NudgeState> Nudged = new();
    private static int _applied;

    public static void Apply()
    {
        if (Interlocked.Exchange(ref _applied, 1) != 0)
        {
            return;
        }

        TryOverride(ToolTipService.ShowDurationProperty, ReadableShowDurationMs);
        TryOverride(ToolTipService.ShowsToolTipOnKeyboardFocusProperty, true);
        EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent, new ToolTipEventHandler(OnOpening));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler(OnOpened));
    }

    private static void OnOpening(object sender, ToolTipEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source) || sender is not FrameworkElement owner)
        {
            return;
        }

        // The show timer reads this after the opening event. A long tip stays up long enough to read.
        ToolTipService.SetShowDuration(owner, ReadableShowDurationMs);
        ToolTipService.SetShowsToolTipOnKeyboardFocus(owner, true);
        var maxHeight = 320d;
        if (TryRoom(owner, out var room, out _))
        {
            maxHeight = Math.Max(48, Math.Min(320, room));
        }

        if (owner.ToolTip is ToolTip existing)
        {
            Arm(owner, existing, maxHeight);
            return;
        }

        // A bound tip must keep its binding. A literal string is wrapped before the popup measures,
        // so the first layout is not one long line that the screen then clips.
        if (owner.ToolTip is string text
            && !string.IsNullOrEmpty(text)
            && !BindingOperations.IsDataBound(owner, FrameworkElement.ToolTipProperty))
        {
            var tip = new ToolTip
            {
                Content = WrappingText(text),
                MaxHeight = maxHeight,
            };
            Arm(owner, tip, maxHeight);
            owner.ToolTip = tip;
        }
    }

    /// <summary>
    /// Offset from the target's top-left so the whole tooltip stays inside the work area.
    /// Units are device-independent pixels. A tip that would run off the right or the bottom is shifted.
    /// </summary>
    internal static Point TooltipOffset(double screenLeft, double screenTop, double screenRight, double screenBottom, Point targetOrigin, Size targetSize, Size popupSize)
    {
        var left = screenLeft + ScreenMargin;
        var top = screenTop + ScreenMargin;
        var right = screenRight - ScreenMargin;
        var bottom = screenBottom - ScreenMargin;
        if (right < left)
        {
            right = left;
        }

        if (bottom < top)
        {
            bottom = top;
        }

        var x = 0d;
        var popupRight = targetOrigin.X + popupSize.Width;
        if (popupRight > right)
        {
            x = right - popupRight;
        }

        if (targetOrigin.X + x < left)
        {
            x = left - targetOrigin.X;
        }

        var below = targetSize.Height + 2;
        var above = -popupSize.Height - 2;
        var roomBelow = bottom - (targetOrigin.Y + targetSize.Height);
        var roomAbove = targetOrigin.Y - top;
        var y = roomBelow + 0.5 >= popupSize.Height || roomBelow >= roomAbove ? below : above;
        var popupTop = targetOrigin.Y + y;
        var popupBottom = popupTop + popupSize.Height;
        if (popupBottom > bottom)
        {
            y -= popupBottom - bottom;
        }

        if (targetOrigin.Y + y < top)
        {
            y += top - (targetOrigin.Y + y);
        }

        return new Point(x, y);
    }

    private static void Arm(FrameworkElement owner, ToolTip tip, double maxHeight)
    {
        tip.MaxHeight = maxHeight;
        tip.MaxWidth = 320;
        PrepareContent(tip.Content);
        tip.CustomPopupPlacementCallback = (popupSize, targetSize, _) => Place(owner, popupSize, targetSize);
        // The owner's value wins once the service owns the tip, so set that before the tip's own placement.
        ToolTipService.SetPlacement(owner, PlacementMode.Custom);
        tip.Placement = PlacementMode.Custom;
    }

    private static CustomPopupPlacement[] Place(FrameworkElement owner, Size popupSize, Size targetSize)
    {
        var below = new CustomPopupPlacement(new Point(0, targetSize.Height + 2), PopupPrimaryAxis.Horizontal);
        var above = new CustomPopupPlacement(new Point(0, -popupSize.Height - 2), PopupPrimaryAxis.Horizontal);
        if (!TryScreen(owner, out var origin, out var screenLeft, out var screenTop, out var screenRight, out var screenBottom))
        {
            return [below, above];
        }

        var offset = TooltipOffset(screenLeft, screenTop, screenRight, screenBottom, origin, targetSize, popupSize);
        var alternateY = offset.Y < 0 ? targetSize.Height + 2 : -popupSize.Height - 2;
        return
        [
            new CustomPopupPlacement(offset, PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(offset.X, alternateY), PopupPrimaryAxis.Horizontal),
        ];
    }

    private static TextBlock WrappingText(string text)
    {
        return new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            MaxWidth = WrapWidth,
        };
    }

    private static void PrepareContent(object? content)
    {
        switch (content)
        {
            case TextBlock block:
                block.TextWrapping = TextWrapping.Wrap;
                block.TextTrimming = TextTrimming.None;
                if (double.IsNaN(block.MaxWidth) || block.MaxWidth > WrapWidth)
                {
                    block.MaxWidth = WrapWidth;
                }

                break;
            case Panel panel:
                foreach (UIElement child in panel.Children)
                {
                    PrepareContent(child);
                }

                break;
            case Decorator decorator:
                PrepareContent(decorator.Child);
                break;
            case ContentControl control:
                PrepareContent(control.Content);
                break;
        }
    }

    private static bool TryRoom(FrameworkElement owner, out double room, out bool placeTop)
    {
        room = 320;
        placeTop = false;
        if (!owner.IsVisible)
        {
            return false;
        }

        Point origin;
        try
        {
            origin = owner.PointToScreen(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        var source = PresentationSource.FromVisual(owner);
        var toDevice = source?.CompositionTarget?.TransformToDevice;
        var scaleY = toDevice?.M22 ?? 1d;
        if (scaleY < 0.1)
        {
            scaleY = 1d;
        }

        var screen = WinFormsScreen.FromPoint(new System.Drawing.Point(
            (int)Math.Round(origin.X),
            (int)Math.Round(origin.Y)));
        var area = screen.WorkingArea;
        var anchorHeight = owner.ActualHeight > 1 ? owner.ActualHeight * scaleY : 24d;
        const double margin = 12d;
        var below = area.Bottom - (origin.Y + anchorHeight) - margin;
        var above = origin.Y - area.Top - margin;
        placeTop = above > below + 40;
        room = Math.Max(48, Math.Max(below, above) / scaleY);
        return true;
    }

    private static bool TryScreen(
        FrameworkElement owner,
        out Point originDip,
        out double left,
        out double top,
        out double right,
        out double bottom)
    {
        originDip = default;
        left = 0;
        top = 0;
        right = 0;
        bottom = 0;
        if (!owner.IsVisible)
        {
            return false;
        }

        Point device;
        try
        {
            device = owner.PointToScreen(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        var source = PresentationSource.FromVisual(owner);
        var toDevice = source?.CompositionTarget?.TransformToDevice;
        var scaleX = toDevice?.M11 ?? 1d;
        var scaleY = toDevice?.M22 ?? 1d;
        if (scaleX < 0.1)
        {
            scaleX = 1d;
        }

        if (scaleY < 0.1)
        {
            scaleY = 1d;
        }

        originDip = new Point(device.X / scaleX, device.Y / scaleY);
        var screen = WinFormsScreen.FromPoint(new System.Drawing.Point(
            (int)Math.Round(device.X),
            (int)Math.Round(device.Y)));
        var area = screen.WorkingArea;
        left = area.Left / scaleX;
        top = area.Top / scaleY;
        right = area.Right / scaleX;
        bottom = area.Bottom / scaleY;
        return right > left && bottom > top;
    }

    private static void TryOverride(DependencyProperty property, object value)
    {
        try
        {
            property.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(value));
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void OnOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ToolTip tip)
        {
            return;
        }

        // Bound tips stay strings, so the service builds the popup after OnOpening. Arm it here too.
        if (tip.PlacementTarget is FrameworkElement owner)
        {
            var maxHeight = tip.MaxHeight;
            if (double.IsNaN(maxHeight) || maxHeight > 320)
            {
                maxHeight = 320;
            }

            Arm(owner, tip, maxHeight);
        }

        tip.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Prepare(tip));
    }

    private static void Prepare(ToolTip tip)
    {
        var state = Nudged.GetOrCreateValue(tip);
        WrapText(tip);
        var owner = tip.PlacementTarget;
        if (owner != null)
        {
            ToolTipService.SetShowDuration(owner, ReadableShowDurationMs);
            ToolTipService.SetShowsToolTipOnKeyboardFocus(owner, true);
        }

        FitToScreen(tip);
        tip.InvalidateMeasure();
        tip.UpdateLayout();
        if (tip.ActualWidth < 1 || tip.ActualHeight < 1)
        {
            if (state.Tries >= 3)
            {
                return;
            }

            state.Tries++;
            tip.Dispatcher.BeginInvoke(DispatcherPriority.Render, () => Prepare(tip));
            return;
        }

        if (state.Placed)
        {
            return;
        }

        state.Placed = true;
        // Custom placement already keeps the popup inside the work area. A later offset would stack on top of it.
        if (tip.Placement != PlacementMode.Custom)
        {
            KeepOnScreen(tip);
        }
    }

    private static void WrapText(DependencyObject node)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(node, index);
            if (child is TextBlock block)
            {
                block.TextWrapping = TextWrapping.Wrap;
                block.TextTrimming = TextTrimming.None;
                if (double.IsNaN(block.MaxWidth) || block.MaxWidth > WrapWidth)
                {
                    block.MaxWidth = WrapWidth;
                }
            }

            WrapText(child);
        }
    }

    private static void FitToScreen(ToolTip tip)
    {
        var anchor = tip.PlacementTarget as Visual ?? tip;
        Point origin;
        try
        {
            origin = anchor.PointToScreen(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var source = PresentationSource.FromVisual(anchor);
        var toDevice = source?.CompositionTarget?.TransformToDevice;
        var scaleY = toDevice?.M22 ?? 1d;
        if (scaleY < 0.1)
        {
            scaleY = 1d;
        }

        var screen = WinFormsScreen.FromPoint(new System.Drawing.Point(
            (int)Math.Round(origin.X),
            (int)Math.Round(origin.Y)));
        var area = screen.WorkingArea;
        var anchorHeight = 24d;
        if (tip.PlacementTarget is FrameworkElement element && element.ActualHeight > 1)
        {
            anchorHeight = element.ActualHeight * scaleY;
        }

        const double margin = 12d;
        var below = area.Bottom - (origin.Y + anchorHeight) - margin;
        var above = origin.Y - area.Top - margin;
        var room = Math.Max(below, above);
        var fitted = Math.Max(48, room / scaleY);
        if (double.IsNaN(tip.MaxHeight) || tip.MaxHeight > fitted)
        {
            tip.MaxHeight = fitted;
        }
    }

    private static void KeepOnScreen(ToolTip tip)
    {
        if (tip.ActualWidth < 1 || tip.ActualHeight < 1)
        {
            return;
        }

        PresentationSource? source;
        Point origin;
        try
        {
            source = PresentationSource.FromVisual(tip);
            origin = tip.PointToScreen(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var toDevice = source?.CompositionTarget?.TransformToDevice;
        var scaleX = toDevice?.M11 ?? 1d;
        var scaleY = toDevice?.M22 ?? 1d;
        if (scaleX < 0.1)
        {
            scaleX = 1d;
        }

        if (scaleY < 0.1)
        {
            scaleY = 1d;
        }

        var pixelWidth = tip.ActualWidth * scaleX;
        var pixelHeight = tip.ActualHeight * scaleY;
        var screen = WinFormsScreen.FromPoint(new System.Drawing.Point(
            (int)Math.Round(origin.X),
            (int)Math.Round(origin.Y)));
        var area = screen.WorkingArea;
        const int margin = 8;
        var dx = 0d;
        var dy = 0d;
        if (origin.X + pixelWidth > area.Right - margin)
        {
            dx = area.Right - margin - (origin.X + pixelWidth);
        }

        if (origin.X + dx < area.Left + margin)
        {
            dx = area.Left + margin - origin.X;
        }

        if (origin.Y + pixelHeight > area.Bottom - margin)
        {
            dy = area.Bottom - margin - (origin.Y + pixelHeight);
        }

        if (origin.Y + dy < area.Top + margin)
        {
            dy = area.Top + margin - origin.Y;
        }

        if (Math.Abs(dx) < 1 && Math.Abs(dy) < 1)
        {
            return;
        }

        tip.HorizontalOffset += dx / scaleX;
        tip.VerticalOffset += dy / scaleY;
    }

    private sealed class NudgeState
    {
        public int Tries { get; set; }
        public bool Placed { get; set; }
    }
}
