using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Utilities;


internal static class CardFocusRing
{
    public static readonly DependencyProperty IsPointerHoldFocusProperty =
        DependencyProperty.RegisterAttached(
            "IsPointerHoldFocus",
            typeof(bool),
            typeof(CardFocusRing),
            new FrameworkPropertyMetadata(false));

    public static bool GetIsPointerHoldFocus(DependencyObject element)
        => element.GetValue(IsPointerHoldFocusProperty) is true;

    public static void SetIsPointerHoldFocus(DependencyObject element, bool value)
        => element.SetValue(IsPointerHoldFocusProperty, value);

    internal static bool ShouldShowFocusRing(bool isKeyboardFocused, bool isPointerHoldFocus, bool pointerRingEnabled)
        => isKeyboardFocused && (!isPointerHoldFocus || pointerRingEnabled);

    private static WeakReference<Button>? s_pointerFocusedButton;
    private static bool s_preferenceHookInstalled;

    public static void Attach(Button button)
    {
        EnsurePreferenceHook();
        button.PreviewMouseDown += OnPreviewMouseDown;
        button.GotKeyboardFocus += OnGotKeyboardFocus;
        button.PreviewKeyDown += OnPreviewKeyDown;
        button.LostKeyboardFocus += OnLostKeyboardFocus;
    }

    private static void EnsurePreferenceHook()
    {
        if (s_preferenceHookInstalled)
            return;
        s_preferenceHookInstalled = true;
        UserPreferencesService.Instance.PreferencesChanged += () =>
        {
            if (!UserPreferencesService.Instance.ShowCardPointerFocusRing)
                return;
            if (s_pointerFocusedButton?.TryGetTarget(out var button) == true)
            {
                try { button.ClearValue(IsPointerHoldFocusProperty); }
                catch { }
            }
            s_pointerFocusedButton = null;
        };
    }

    private static void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {

        if (sender is Button button)
        {
            SetIsPointerHoldFocus(button, true);
            s_pointerFocusedButton = new WeakReference<Button>(button);
        }
    }

    private static void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Button button || !GetIsPointerHoldFocus(button))
            return;

        SetIsPointerHoldFocus(button, !UserPreferencesService.Instance.ShowCardPointerFocusRing);
        s_pointerFocusedButton = new WeakReference<Button>(button);
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {

        if (sender is Button button)
            SetIsPointerHoldFocus(button, false);
        s_pointerFocusedButton = null;
    }

    private static void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Button button)
            SetIsPointerHoldFocus(button, false);
        s_pointerFocusedButton = null;
    }
}
