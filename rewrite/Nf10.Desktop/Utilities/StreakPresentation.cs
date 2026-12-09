using System.Windows.Media;
using Nf10.Desktop.Services;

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
        new(1, "Spark", ThemeColor("ThemeStreakSparkAccentColor"), ThemeColor("ThemeStreakSparkGlowColor"), "Every fire starts with a spark"),
        new(3, "Ember", ThemeColor("ThemeStreakEmberAccentColor"), ThemeColor("ThemeStreakEmberGlowColor"), "Warming up. Keep going."),
        new(7, "Flame", ThemeColor("ThemeStreakFlameAccentColor"), ThemeColor("ThemeStreakFlameGlowColor"), "A full week of reading"),
        new(14, "Blaze", ThemeColor("ThemeStreakBlazeAccentColor"), ThemeColor("ThemeStreakBlazeGlowColor"), "Two weeks strong"),
        new(30, "Inferno", ThemeColor("ThemeStreakInfernoAccentColor"), ThemeColor("ThemeStreakInfernoGlowColor"), "A month of dedication"),
        new(60, "Legend", ThemeColor("ThemeStreakLegendAccentColor"), ThemeColor("ThemeStreakLegendGlowColor"), "Legendary consistency"),
    ];

    private static Color ThemeColor(string resourceKey) => ThemeService.ResourceColor(resourceKey);

    public static Tier Resolve(int currentStreakDays)
    {
        var days = Math.Max(0, currentStreakDays);
        for (var i = Tiers.Length - 1; i >= 0; i--)
        {
            if (days >= Tiers[i].MinDays)
            {
                return Tiers[i];
            }
        }

        return Tiers[0];
    }

    // theme-audit: Frozen copy of the streak token so the shared resource brush is not mutated.
    public static SolidColorBrush AccentBrush(int days)
    {
        var b = new SolidColorBrush(Resolve(days).Accent);
        b.Freeze();
        return b;
    }

    // theme-audit-begin: Same streak colour with the caller's opacity.
    public static SolidColorBrush GlowBrush(int days, double opacity = 0.55)
    {
        var c = Resolve(days).Glow;
        var b = new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(opacity, 0, 1) * 255), c.R, c.G, c.B));
        b.Freeze();
        return b;
    }
    // theme-audit-end

    public static string DayLabel(int days)
        => days == 1 ? "1 day" : $"{days} days";
}
