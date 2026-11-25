using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nf10.Desktop.Services;

internal static class SourceIconService
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Uri AllSourcesIconUri = new("pack://application:,,,/Assets/Sources/all.png", UriKind.Absolute);
    private static readonly Uri HiddenMarkIconUri = new("pack://application:,,,/Assets/hidden_mark.png", UriKind.Absolute);
    private static readonly Lazy<ImageSource?> FallbackPlaceholder = new(
        () => TryLoadPackUri(HiddenMarkIconUri) ?? TryLoadPackUri(AllSourcesIconUri),
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static ImageSource? GetIcon(string? siteTag, bool allowAdult = true)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            var key = SiteNameHelper.NormalizeLooseTag(siteTag);
            if (string.IsNullOrWhiteSpace(key))
            {
                return null;
            }

            if (Cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (!IsResolvableIconTag(key, allowAdult))
            {
                return null;
            }

            var frozen = TryLoadPackIconForTag(key);
            if (frozen is not null)
            {
                Cache.TryAdd(key, frozen);
                return frozen;
            }

            try
            {
                dispatcher.BeginInvoke(() => GetIcon(siteTag, allowAdult));
            }
            catch (InvalidOperationException)
            {

            }

            return FallbackPlaceholder.Value;
        }

        var normalized = SiteNameHelper.NormalizeLooseTag(siteTag);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return Cache.GetOrAdd("all", _ => TryLoadPackUri(AllSourcesIconUri) ?? CreateLetterAvatar("All"));
        }

        if (string.Equals(normalized, "community_pulse", StringComparison.OrdinalIgnoreCase) || string.Equals(normalized, "community", StringComparison.OrdinalIgnoreCase))
        {
            return Cache.GetOrAdd("community_pulse", _ => TryLoadPackUri(HiddenMarkIconUri) ?? CreateLetterAvatar("Hidden"));
        }

        if (!SiteNameHelper.IsBrowsableSite(normalized, allowAdult)
            && !SiteNameHelper.IsLightNovelSite(normalized))
        {
            return null;
        }

        return Cache.GetOrAdd(normalized, tag =>
        {
            if (!IsAsciiAlphanumericTag(tag))
            {
                return CreateLetterAvatar(SiteNameHelper.FormatDisplayName(tag));
            }

            var packUri = new Uri($"pack://application:,,,/Assets/Sources/{tag}.png", UriKind.Absolute);
            return TryLoadPackUri(packUri) ?? CreateLetterAvatar(SiteNameHelper.FormatDisplayName(tag));
        });
    }

    private static bool IsResolvableIconTag(string normalized, bool allowAdult)
    {
        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "community_pulse", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "community", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return SiteNameHelper.IsBrowsableSite(normalized, allowAdult)
            || SiteNameHelper.IsLightNovelSite(normalized);
    }

    private static ImageSource? TryLoadPackIconForTag(string normalized)
    {
        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return TryLoadPackUri(AllSourcesIconUri);
        }

        if (string.Equals(normalized, "community_pulse", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "community", StringComparison.OrdinalIgnoreCase))
        {
            return TryLoadPackUri(HiddenMarkIconUri);
        }

        if (!IsAsciiAlphanumericTag(normalized))
        {
            return null;
        }

        return TryLoadPackUri(new Uri($"pack://application:,,,/Assets/Sources/{normalized}.png", UriKind.Absolute));
    }

    private static bool IsAsciiAlphanumericTag(string tag)
    {
        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        foreach (var ch in tag)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static ImageSource? TryLoadPackUri(Uri uri)
    {
        try
        {
            var stream = Application.GetResourceStream(uri)?.Stream;
            if (stream is null)
            {
                return null;
            }

            using (stream)
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 64;
                image.DecodePixelHeight = 64;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Info("source.icon", $"Failed to load pack icon '{uri}': {ex.Message}");
            return null;
        }
    }

    private static ImageSource CreateLetterAvatar(string label)
    {
        var text = string.IsNullOrWhiteSpace(label) ? "?" : label.Trim();
        if (text.Length > 2)
        {
            text = text[..2].ToUpperInvariant();
        }

        const int size = 64;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(ThemeColor("ThemeBorder2A2A2AColor", 0x2A, 0x2A, 0x2A)), null, new Rect(0, 0, size, size));
            var dpi = VisualTreeHelper.GetDpi(visual);
            var formatted = new FormattedText(
                text,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"),
                22,
                new SolidColorBrush(ThemeColor("ThemeTextF2F2F2Color", 0xF2, 0xF2, 0xF2)),
                dpi.PixelsPerDip);
            dc.DrawText(formatted, new Point((size - formatted.Width) / 2, (size - formatted.Height) / 2));
        }

        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    private static Color ThemeColor(string key, byte r, byte g, byte b)
    {
        if (Application.Current?.TryFindResource(key) is Color color)
        {
            return color;
        }

        return Color.FromRgb(r, g, b);
    }
}
