using System.Windows;
using System.Windows.Media;

namespace Nf10.Desktop;


internal static class StreakPresentation
{
    public readonly record struct Tier(
        int MinDays,
        string Name,
        Color Accent,
        Color Glow,
        string Subtitle);

    public static readonly Tier[] Tiers =
    [
        new(1, "Spark", ThemeColor("ThemeStreakSparkAccentColor", 0x7A, 0xA2, 0xC2), ThemeColor("ThemeStreakSparkGlowColor", 0x4A, 0x7A, 0xA0), "Every fire starts with a spark"),
        new(3, "Ember", ThemeColor("ThemeStreakEmberAccentColor", 0xE0, 0xA0, 0x40), ThemeColor("ThemeStreakEmberGlowColor", 0xC0, 0x70, 0x20), "Warming up. Keep going."),
        new(7, "Flame", ThemeColor("ThemeStreakFlameAccentColor", 0xF0, 0x7A, 0x28), ThemeColor("ThemeStreakFlameGlowColor", 0xE0, 0x50, 0x10), "A full week of reading"),
        new(14, "Blaze", ThemeColor("ThemeStreakBlazeAccentColor", 0xF1, 0xC4, 0x0F), ThemeColor("ThemeStreakBlazeGlowColor", 0xE0, 0x90, 0x00), "Two weeks strong"),
        new(30, "Inferno", ThemeColor("ThemeStreakInfernoAccentColor", 0xE7, 0x4C, 0x3C), ThemeColor("ThemeStreakInfernoGlowColor", 0xC0, 0x20, 0x20), "A month of dedication"),
        new(60, "Legend", ThemeColor("ThemeStreakLegendAccentColor", 0xC0, 0x3A, 0xD0), ThemeColor("ThemeStreakLegendGlowColor", 0x90, 0x20, 0xB0), "Legendary consistency"),
    ];

    private static Color ThemeColor(string resourceKey, byte r, byte g, byte b)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Color themed)
        {
            return themed;
        }

        return Color.FromRgb(r, g, b);
    }

    public static Tier Resolve(int currentStreakDays)
    {
        var days = Math.Max(0, currentStreakDays);
        var tier = Tiers[0];
        foreach (var t in Tiers)
        {
            if (days >= t.MinDays)
                tier = t;
        }

        return tier;
    }

    public static SolidColorBrush AccentBrush(int days)
    {
        var b = new SolidColorBrush(Resolve(days).Accent);
        b.Freeze();
        return b;
    }

    public static SolidColorBrush GlowBrush(int days, double opacity = 0.55)
    {
        var c = Resolve(days).Glow;
        var b = new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(opacity, 0, 1) * 255), c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    public static string DayLabel(int days)
        => days == 1 ? "1 day" : $"{days} days";
}
