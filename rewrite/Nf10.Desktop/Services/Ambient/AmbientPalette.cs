using System.Buffers;
using System.Windows.Media;

namespace Nf10.Desktop.Services.Ambient;

// theme-audit-begin: Colours are sampled from artwork or mixed for the ambient shader. They are not shared view tokens.

internal readonly struct AmbientPalette : IEquatable<AmbientPalette>
{
    public Color DominantLeft { get; }
    public Color DominantRight { get; }
    public Color AccentLeft { get; }
    public Color AccentRight { get; }
    public Color DeepLeft { get; }
    public Color DeepRight { get; }

    public AmbientPalette(Color dominantLeft, Color dominantRight, Color accentLeft, Color accentRight, Color deepLeft, Color deepRight)
    {
        DominantLeft = dominantLeft;
        DominantRight = dominantRight;
        AccentLeft = accentLeft;
        AccentRight = accentRight;
        DeepLeft = deepLeft;
        DeepRight = deepRight;
    }

    public static AmbientPalette FromUnified(Color dominant, Color accent, Color deep)
        => new(dominant, dominant, accent, accent, deep, deep);

    public static AmbientPalette MakeSymmetric(AmbientPalette palette)
    {
        if (palette.Equals(Transparent))
            return Transparent;

        // Hot path: extracted palettes are usually unified, so averaging is a no-op.
        if (palette.DominantLeft.Equals(palette.DominantRight)
            && palette.AccentLeft.Equals(palette.AccentRight)
            && palette.DeepLeft.Equals(palette.DeepRight))
            return palette;

        var dominant = AmbientColorEngine.LerpOklab(palette.DominantLeft, palette.DominantRight, 0.5);
        var accent = AmbientColorEngine.LerpOklab(palette.AccentLeft, palette.AccentRight, 0.5);
        var deep = AmbientColorEngine.LerpOklab(palette.DeepLeft, palette.DeepRight, 0.5);
        return FromUnified(dominant, accent, deep);
    }

    public bool Equals(AmbientPalette other)
        => DominantLeft.Equals(other.DominantLeft)
           && DominantRight.Equals(other.DominantRight)
           && AccentLeft.Equals(other.AccentLeft)
           && AccentRight.Equals(other.AccentRight)
           && DeepLeft.Equals(other.DeepLeft)
           && DeepRight.Equals(other.DeepRight);

    public override bool Equals(object? obj) => obj is AmbientPalette other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(DominantLeft, DominantRight, AccentLeft, AccentRight, DeepLeft, DeepRight);

    private static Color _cachedThemeBase = Color.FromRgb(0x0A, 0x0A, 0x0A);
    private static long _cachedThemeBaseTick;

    public static AmbientPalette Neutral => FromThemeBase(GetThemeBase());

    internal static AmbientPalette FromThemeBase(Color themeBase)
        => new(
            LiftThemeBase(themeBase, 28, 22, 38),
            LiftThemeBase(themeBase, 28, 22, 38),
            LiftThemeBase(themeBase, 38, 30, 48),
            LiftThemeBase(themeBase, 38, 30, 48),
            LiftThemeBase(themeBase, 8, 4, 14),
            LiftThemeBase(themeBase, 8, 4, 14));

    private static Color LiftThemeBase(Color themeBase, byte r, byte g, byte b)
        => Color.FromRgb(
            (byte)Math.Min(255, themeBase.R + r),
            (byte)Math.Min(255, themeBase.G + g),
            (byte)Math.Min(255, themeBase.B + b));

    private static Color GetThemeBase()
    {
        var now = Environment.TickCount64;
        if (_cachedThemeBaseTick != 0 && now >= _cachedThemeBaseTick && now - _cachedThemeBaseTick < 1000)
            return _cachedThemeBase;

        var resolved = ResolveThemeBaseColor();
        _cachedThemeBase = resolved;
        _cachedThemeBaseTick = now == 0 ? 1 : now;
        return resolved;
    }

    private static Color ResolveThemeBaseColor()
    {
        try
        {
            if (System.Windows.Application.Current?.TryFindResource("ThemePrimaryBlackColor") is Color theme)
                return theme;
        }
        catch
        {
        }

        return Color.FromRgb(0x0A, 0x0A, 0x0A);
    }

    public static AmbientPalette Transparent { get; } = new(
        Colors.Transparent,
        Colors.Transparent,
        Colors.Transparent,
        Colors.Transparent,
        Colors.Transparent,
        Colors.Transparent);

    public static AmbientPalette Lerp(AmbientPalette from, AmbientPalette to, double t)
    {
        t = AmbientColorEngine.Clamp01(t);
        return AmbientColorEngine.InterpolatePaletteOklab(from, to, t);
    }

    public static AmbientPalette BlendWeighted(IReadOnlyList<(AmbientPalette Palette, double Weight)> entries)
    {
        if (entries.Count == 0) return Neutral;
        if (entries.Count == 1) return entries[0].Palette;

        // Blends carry a handful of visible panels; keep those on the stack and
        // only rent from the pool for unexpectedly large callers.
        const int StackLimit = 32;
        if (entries.Count <= StackLimit)
        {
            Span<(AmbientPalette Palette, double Weight)> span = stackalloc (AmbientPalette Palette, double Weight)[entries.Count];
            for (var i = 0; i < entries.Count; i++)
                span[i] = entries[i];
            return BlendWeighted(span);
        }

        var rented = ArrayPool<(AmbientPalette Palette, double Weight)>.Shared.Rent(entries.Count);
        try
        {
            for (var i = 0; i < entries.Count; i++)
                rented[i] = entries[i];
            return BlendWeighted(new ReadOnlySpan<(AmbientPalette Palette, double Weight)>(rented, 0, entries.Count));
        }
        finally
        {
            ArrayPool<(AmbientPalette Palette, double Weight)>.Shared.Return(rented);
        }
    }

    public static AmbientPalette BlendWeighted(ReadOnlySpan<(AmbientPalette Palette, double Weight)> entries)
    {
        if (entries.Length == 0) return Neutral;
        if (entries.Length == 1) return entries[0].Palette;

        double total = 0;
        for (var i = 0; i < entries.Length; i++)
            total += entries[i].Weight;
        if (total <= 0.001) return entries[0].Palette;

        double domLL = 0, domLA = 0, domLB = 0;
        double domRL = 0, domRA = 0, domRB = 0;
        double accLL = 0, accLA = 0, accLB = 0;
        double accRL = 0, accRA = 0, accRB = 0;
        double deepLL = 0, deepLA = 0, deepLB = 0;
        double deepRL = 0, deepRA = 0, deepRB = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            var (palette, weight) = entries[i];
            var w = weight / total;
            AccumulateWeighted(palette.DominantLeft, w, ref domLL, ref domLA, ref domLB);
            AccumulateWeighted(palette.DominantRight, w, ref domRL, ref domRA, ref domRB);
            AccumulateWeighted(palette.AccentLeft, w, ref accLL, ref accLA, ref accLB);
            AccumulateWeighted(palette.AccentRight, w, ref accRL, ref accRA, ref accRB);
            AccumulateWeighted(palette.DeepLeft, w, ref deepLL, ref deepLA, ref deepLB);
            AccumulateWeighted(palette.DeepRight, w, ref deepRL, ref deepRA, ref deepRB);
        }

        return new AmbientPalette(
            AmbientColorEngine.OklabToColor(new AmbientColorEngine.Oklab(domLL, domLA, domLB)),
            AmbientColorEngine.OklabToColor(new AmbientColorEngine.Oklab(domRL, domRA, domRB)),
            AmbientColorEngine.OklabToColor(new AmbientColorEngine.Oklab(accLL, accLA, accLB)),
            AmbientColorEngine.OklabToColor(new AmbientColorEngine.Oklab(accRL, accRA, accRB)),
            AmbientColorEngine.OklabToColor(new AmbientColorEngine.Oklab(deepLL, deepLA, deepLB)),
            AmbientColorEngine.OklabToColor(new AmbientColorEngine.Oklab(deepRL, deepRA, deepRB)));
    }

    private static void AccumulateWeighted(Color color, double weight, ref double sumL, ref double sumA, ref double sumB)
    {
        var lab = AmbientColorEngine.ColorToOklab(color);
        sumL += lab.L * weight;
        sumA += lab.A * weight;
        sumB += lab.B * weight;
    }
}
