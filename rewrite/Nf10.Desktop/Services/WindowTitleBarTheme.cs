using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Nf10.Desktop.Services;


public static class WindowTitleBarTheme
{

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attribute,
        ref uint attributeValue,
        int attributeSize);


    public static void Apply(Window? window)
    {
        if (window is null)
        {
            return;
        }

        try
        {

            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var caption = ResolveColor(
                "ThemePrimaryBlackBrush",
                "ThemeSurface0A0A0ABrush",
                fallback: ThemeService.ResourceColor("ThemePrimaryBlackColor"));
            var border = ResolveColor(
                "ThemeBorder232323Brush",
                "ThemeSurface181818Brush",
                fallback: ThemeService.ResourceColor("ThemeBorder232323Color"));
            var text = ResolveColor(
                "ThemeTextF2F2F2Brush",
                "ThemeTextE8E8E8Brush",
                fallback: ThemeService.ResourceColor("ThemeTextF2F2F2Color"));


            var dark = 1u;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(uint));

            var captionRef = ToColorRef(caption);
            var borderRef = ToColorRef(border);
            var textRef = ToColorRef(text);


            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionRef, sizeof(uint));
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderRef, sizeof(uint));
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textRef, sizeof(uint));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("theme.titlebar", $"Could not apply title bar theme: {ex.Message}");
        }
    }


    public static void ApplyToOpenWindows()
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        void ApplyAll()
        {
            foreach (Window window in app.Windows)
            {
                if (window.IsLoaded || window.IsVisible)
                {
                    Apply(window);
                }
            }
        }

        if (app.Dispatcher.CheckAccess())
        {
            ApplyAll();
        }
        else
        {
            try
            {
                app.Dispatcher.BeginInvoke(ApplyAll);
            }
            catch
            {

            }
        }
    }

    private static Color ResolveColor(string primaryKey, string fallbackKey, Color fallback)
    {
        try
        {
            var app = Application.Current;
            if (app?.TryFindResource(primaryKey) is SolidColorBrush primary)
            {
                return primary.Color;
            }

            if (app?.TryFindResource(fallbackKey) is SolidColorBrush secondary)
            {
                return secondary.Color;
            }
        }
        catch
        {

        }

        return fallback;
    }


    private static uint ToColorRef(Color color)
        => (uint)(color.R | (color.G << 8) | (color.B << 16));
}
