using System;
using System.Windows.Media;

namespace Nf10.Desktop.Services.Ambient;


internal static class AmbientColorEngine
{
    // theme-audit-begin: Colours are sampled from artwork or mixed for the ambient shader. They are not shared view tokens.
    internal readonly record struct Hsl(double H, double S, double L);

    public static double Clamp01(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;

    public static double SanitizeFinite(double value, double fallback)
        => double.IsFinite(value) ? value : fallback;

    public static Color FromRgb(double r, double g, double b)
        => Color.FromRgb(
            (byte)Math.Clamp(Math.Round(SanitizeFinite(r, 0)), 0, 255),
            (byte)Math.Clamp(Math.Round(SanitizeFinite(g, 0)), 0, 255),
            (byte)Math.Clamp(Math.Round(SanitizeFinite(b, 0)), 0, 255));

    public static Color WithAlpha(Color color, byte alpha)
        => Color.FromArgb(alpha, color.R, color.G, color.B);

    public static Color LerpRgb(Color from, Color to, double t)
    {
        t = Clamp01(t);
        return Color.FromRgb(
            (byte)Math.Clamp(from.R + ((to.R - from.R) * t), 0, 255),
            (byte)Math.Clamp(from.G + ((to.G - from.G) * t), 0, 255),
            (byte)Math.Clamp(from.B + ((to.B - from.B) * t), 0, 255));
    }

    /// <summary>
    /// Saturation and lightness only. Same math as <see cref="RgbToHsl"/> minus the hue
    /// branch, for the per-pixel sampling loop that never reads the hue.
    /// </summary>
    internal static (double S, double L) RgbToSaturationLightness(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var l = (max + min) / 2.0;

        if (delta <= 0.0001)
            return (0, l);

        var denom = 1.0 - Math.Abs((2.0 * l) - 1.0);
        var s = denom <= 0.0001 ? 0.0 : delta / denom;
        return (Clamp01(s), Clamp01(l));
    }

    public static Hsl RgbToHsl(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var l = (max + min) / 2.0;

        if (delta <= 0.0001)
            return new Hsl(0, 0, l);

        var denom = 1.0 - Math.Abs((2.0 * l) - 1.0);
        var s = denom <= 0.0001 ? 0.0 : delta / denom;
        double h;
        if (max == r)
            h = 60.0 * (((g - b) / delta) % 6);
        else if (max == g)
            h = 60.0 * (((b - r) / delta) + 2.0);
        else
            h = 60.0 * (((r - g) / delta) + 4.0);

        if (h < 0) h += 360.0;
        return new Hsl(SanitizeFinite(h, 0), Clamp01(s), Clamp01(l));
    }

    public static Color HslToRgb(Hsl hsl)
    {
        var h = SanitizeFinite(hsl.H, 0) % 360.0;
        if (h < 0) h += 360.0;
        var s = Clamp01(hsl.S);
        var l = Clamp01(hsl.L);

        var c = (1.0 - Math.Abs((2.0 * l) - 1.0)) * s;
        var x = c * (1.0 - Math.Abs(((h / 60.0) % 2) - 1.0));
        var m = l - (c / 2.0);

        double rP, gP, bP;
        if (h < 60.0) { rP = c; gP = x; bP = 0; }
        else if (h < 120.0) { rP = x; gP = c; bP = 0; }
        else if (h < 180.0) { rP = 0; gP = c; bP = x; }
        else if (h < 240.0) { rP = 0; gP = x; bP = c; }
        else if (h < 300.0) { rP = x; gP = 0; bP = c; }
        else { rP = c; gP = 0; bP = x; }

        return FromRgb((rP + m) * 255.0, (gP + m) * 255.0, (bP + m) * 255.0);
    }


    public const double MaxScrollGlideStep = 1.0;

    /// <summary>
    /// Scroll glide fraction with an absolute OKLab cap, so one frame cannot
    /// jump a visible slice of a panel change.
    /// </summary>
    public static double CappedGlidePull(double elapsedSeconds, double distance)
    {
        var pull = GlideTowardVisible(elapsedSeconds);
        distance = SanitizeFinite(distance, 0.0);
        if (distance <= 0.02 || pull <= 0.0)
            return 0.0;

        var cap = MaxScrollGlideStep / distance;
        return cap >= 1.0 ? pull : Math.Min(pull, cap);
    }

    public static Color TuneForFluidAmbient(Color color, bool isDominant)
    {
        if (color.A == 0) return Colors.Transparent;
        var hsl = RgbToHsl(color);

        var paperLit = Math.Clamp(0.035 + (hsl.L * 0.028), 0.035, 0.07);
        var paper = HslToRgb(new Hsl(0, 0, paperLit));

        var inkLit = Math.Clamp(hsl.L * 0.82, 0.03, 0.12);
        var inkSat = Math.Clamp(hsl.S * 1.05, 0.0, 0.55);
        var ink = HslToRgb(new Hsl(hsl.H, inkSat, inkLit));

        var boostedS = Math.Min(hsl.S * 1.08, 0.90);
        var tunedS = Math.Clamp(Math.Max(hsl.S, boostedS), 0.0, 0.96);
        var mutedL = Math.Clamp(hsl.L * 0.62, isDominant ? 0.14 : 0.11, isDominant ? 0.40 : 0.32);
        var vividL = Math.Clamp(0.36 + (hsl.L * 0.08), isDominant ? 0.40 : 0.32, isDominant ? 0.44 : 0.36);
        var vivid = Smoothstep01((hsl.S - 0.32) / 0.26);
        var chroma = HslToRgb(new Hsl(hsl.H, tunedS, mutedL + ((vividL - mutedL) * vivid)));

        // Paper, ink, and chroma overlap. A hard cut here turned a one-unit
        // source change into a different side colour while the page was moving.
        var brightPaper = Smoothstep01((hsl.L - 0.78) / 0.16) * (1.0 - Smoothstep01((hsl.S - 0.06) / 0.18));
        var chromaAmount = Smoothstep01((hsl.S - 0.02) / 0.36) * (1.0 - brightPaper);
        var inkAmount = chromaAmount * (1.0 - Smoothstep01((hsl.L - 0.12) / 0.12));
        var paperAmount = 1.0 - chromaAmount;
        return MixRgb(paper, ink, chroma, paperAmount, inkAmount, chromaAmount - inkAmount);
    }

    public static Color MixRgb(Color a, Color b, Color c, double weightA, double weightB, double weightC)
    {
        var sum = weightA + weightB + weightC;
        if (sum <= 0.0001)
            return a;

        weightA /= sum;
        weightB /= sum;
        weightC /= sum;
        return FromRgb(
            (a.R * weightA) + (b.R * weightB) + (c.R * weightC),
            (a.G * weightA) + (b.G * weightB) + (c.G * weightC),
            (a.B * weightA) + (b.B * weightB) + (c.B * weightC));
    }

    public static Color BuildDeepAmbient(Color dominant)
    {
        var hsl = RgbToHsl(dominant);
        var deepS = Math.Clamp(hsl.S * 0.72, 0.0, 0.42);
        var deepL = Math.Clamp(hsl.L * 0.28, 0.02, 0.07);
        return HslToRgb(new Hsl(hsl.H, deepS, deepL));
    }

    public static Color ApplyUserTuning(Color color, double saturationMul, double brightnessMul)
    {
        saturationMul = SanitizeFinite(saturationMul, 1.0);
        brightnessMul = SanitizeFinite(brightnessMul, 1.0);
        if (Math.Abs(saturationMul - 1.0) < 0.01 && Math.Abs(brightnessMul - 1.0) < 0.01)
            return color;

        var hsl = RgbToHsl(color);
        var s = Clamp01(hsl.S * saturationMul);
        var l = Clamp01(hsl.L * brightnessMul);
        s = Math.Min(s * 1.25, 1.0);
        l = Math.Clamp(l, 0.06, 0.48);
        return HslToRgb(new Hsl(hsl.H, s, l));
    }

    public static double HueDistance(double a, double b)
    {
        var delta = Math.Abs(a - b) % 360.0;
        return delta > 180.0 ? 360.0 - delta : delta;
    }

    public static double PerceptualDistance(Color a, Color b)
    {
        var dr = (a.R - b.R) * 0.30;
        var dg = (a.G - b.G) * 0.59;
        var db = (a.B - b.B) * 0.11;
        return Math.Sqrt((dr * dr) + (dg * dg) + (db * db));
    }

    public static double PaletteDistance(AmbientPalette a, AmbientPalette b)
    {
        return (PerceptualDistance(a.DominantLeft, b.DominantLeft) * 1.0)
               + (PerceptualDistance(a.DominantRight, b.DominantRight) * 1.0)
               + (PerceptualDistance(a.AccentLeft, b.AccentLeft) * 0.6)
               + (PerceptualDistance(a.AccentRight, b.AccentRight) * 0.6)
               + (PerceptualDistance(a.DeepLeft, b.DeepLeft) * 0.4)
               + (PerceptualDistance(a.DeepRight, b.DeepRight) * 0.4);
    }


    public static double OklabPaletteDistance(AmbientPalette a, AmbientPalette b) =>
        OklabPaletteDistance(ToOklabPalette(a), ToOklabPalette(b));

    internal static double OklabPaletteDistance(OklabPalette a, OklabPalette b)
    {
        static double Dist(Oklab o1, Oklab o2)
        {
            double dL = o1.L - o2.L;
            double dA = o1.A - o2.A;
            double dB = o1.B - o2.B;
            double sumSq = (dL * dL) + (dA * dA) + (dB * dB);
            return double.IsFinite(sumSq) && sumSq > 0 ? Math.Sqrt(sumSq) * 100.0 : 0.0;
        }

        double total = (Dist(a.DominantLeft, b.DominantLeft) * 0.35)
                     + (Dist(a.DominantRight, b.DominantRight) * 0.35)
                     + (Dist(a.AccentLeft, b.AccentLeft) * 0.15)
                     + (Dist(a.AccentRight, b.AccentRight) * 0.15);

        return SanitizeFinite(total, 0.0);
    }


    public static int CalculateAdaptiveDurationMs(AmbientPalette current, AmbientPalette target, double scrollVelocity = 0)
    {
        var deltaE = SanitizeFinite(OklabPaletteDistance(current, target), 0.0);
        var speedNorm = NormalizedScrollSpeed(scrollVelocity);

        double baseDuration;
        if (deltaE < 1.5)
        {
            baseDuration = 150.0;
        }
        else if (deltaE < 8.0)
        {
            double progress = (deltaE - 1.5) / 6.5;
            baseDuration = 300.0 + progress * 200.0;
        }
        else if (deltaE < 22.0)
        {
            double progress = (deltaE - 8.0) / 14.0;
            baseDuration = 500.0 + progress * 400.0;
        }
        else
        {
            double progress = Math.Clamp((deltaE - 22.0) / 30.0, 0.0, 1.0);
            baseDuration = 850.0 + progress * 500.0;
        }

        double duration = baseDuration * (1.0 - speedNorm * 0.45);
        return (int)Math.Clamp(Math.Round(duration), 150.0, 1500.0);
    }


    public static double CalculateAdaptiveMorphRate(AmbientPalette current, AmbientPalette target, double scrollVelocity = 0) =>
        CalculateAdaptiveMorphRate(ToOklabPalette(current), ToOklabPalette(target), scrollVelocity);

    internal static double CalculateAdaptiveMorphRate(OklabPalette current, OklabPalette target, double scrollVelocity = 0)
    {
        var deltaE = SanitizeFinite(OklabPaletteDistance(current, target), 0.0);
        var speedNorm = NormalizedScrollSpeed(scrollVelocity);

        // The rate stays low so shader colour glides, and scroll speed raises it so lag stays short.
        double baseRate;
        if (deltaE < 2.0)
        {
            baseRate = 3.4;
        }
        else if (deltaE < 15.0)
        {
            double p = (deltaE - 2.0) / 13.0;
            baseRate = 3.4 - p * 1.2;
        }
        else
        {
            double p = Math.Clamp((deltaE - 15.0) / 35.0, 0.0, 1.0);
            baseRate = 2.2 - p * 0.6;
        }

        return baseRate + speedNorm * 4.0;
    }

    public static double Smoothstep01(double t)
    {
        t = Clamp01(t);
        return t * t * (3.0 - (2.0 * t));
    }


    /// <summary>
    /// Fraction of the remaining gap to close this tick while the page is moving.
    /// Capped so one sample stays near a just-noticeable step.
    /// </summary>
    public static double GlideTowardVisible(double elapsedSeconds)
    {
        elapsedSeconds = SanitizeFinite(elapsedSeconds, 0.08);
        const double timeConstantSeconds = 0.55;
        var alpha = 1.0 - Math.Exp(-Math.Clamp(elapsedSeconds, 0.001, 0.25) / timeConstantSeconds);
        return Math.Clamp(alpha, 0.0, 0.16);
    }

    /// <summary>
    /// Critically damped spring used after scrolling stops. About three seconds
    /// for a panel-sized colour change, with no step large enough to read as a cut.
    /// </summary>
    public const double SettleColorOmega = 1.35;

    /// <summary>
    /// How long a dynamic-ambient handoff should take. Small shifts still glide;
    /// a chapter-sized jump gets a longer one so the cut is not visible.
    /// </summary>
    public static int GlideHandoffDurationMs(AmbientPalette from, AmbientPalette to)
    {
        var delta = SanitizeFinite(OklabPaletteDistance(from, to), 0.0);
        if (delta < 0.02)
        {
            return 0;
        }

        var travel = Math.Clamp((delta - 0.02) / 24.0, 0.0, 1.0);
        return (int)Math.Round(1600.0 + (travel * 1000.0));
    }

    public static int ScaleResumeDurationMs(
        int originalDurationMs,
        AmbientPalette originalStart,
        AmbientPalette displayed,
        AmbientPalette target)
    {
        var remaining = OklabPaletteDistance(displayed, target);
        if (remaining < 0.4)
            return 0;

        if (originalDurationMs <= 0)
            return Math.Clamp(CalculateAdaptiveDurationMs(displayed, target), 420, 780);

        var original = OklabPaletteDistance(originalStart, target);
        if (original < 0.4)
            return originalDurationMs;

        var fraction = Clamp01(remaining / original);
        return Math.Clamp((int)Math.Round(originalDurationMs * fraction), 120, originalDurationMs);
    }


    internal readonly record struct Oklab(double L, double A, double B);

    internal readonly record struct OklabPalette(Oklab DominantLeft, Oklab DominantRight, Oklab AccentLeft, Oklab AccentRight, Oklab DeepLeft, Oklab DeepRight);

    internal static OklabPalette ToOklabPalette(AmbientPalette palette) => new(
        ColorToOklab(palette.DominantLeft),
        ColorToOklab(palette.DominantRight),
        ColorToOklab(palette.AccentLeft),
        ColorToOklab(palette.AccentRight),
        ColorToOklab(palette.DeepLeft),
        ColorToOklab(palette.DeepRight));

    internal static AmbientPalette ToAmbientPalette(OklabPalette palette) => new(
        OklabToColor(palette.DominantLeft),
        OklabToColor(palette.DominantRight),
        OklabToColor(palette.AccentLeft),
        OklabToColor(palette.AccentRight),
        OklabToColor(palette.DeepLeft),
        OklabToColor(palette.DeepRight));

    internal static Oklab ColorToOklab(Color color)
    {
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;

        r = r > 0.04045 ? Math.Pow((r + 0.055) / 1.055, 2.4) : r / 12.92;
        g = g > 0.04045 ? Math.Pow((g + 0.055) / 1.055, 2.4) : g / 12.92;
        b = b > 0.04045 ? Math.Pow((b + 0.055) / 1.055, 2.4) : b / 12.92;

        double l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        double m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        double s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);

        return new Oklab(
            SanitizeFinite(0.2104542553 * l + 0.7936177850 * m - 0.0040720403 * s, 0.0),
            SanitizeFinite(1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s, 0.0),
            SanitizeFinite(0.0259040371 * l + 0.7827717662 * m - 0.8086757986 * s, 0.0));
    }

    internal static Color OklabToColor(Oklab lab)
    {
        double l_ = SanitizeFinite(lab.L + 0.3963377774 * lab.A + 0.2158037573 * lab.B, 0.0);
        double m_ = SanitizeFinite(lab.L - 0.1055613458 * lab.A - 0.0638541728 * lab.B, 0.0);
        double s_ = SanitizeFinite(lab.L - 0.0894841775 * lab.A - 1.2914855480 * lab.B, 0.0);


        double l = l_ * l_ * l_;
        double m = m_ * m_ * m_;
        double s = s_ * s_ * s_;

        double r = +4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s;
        double g = -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s;
        double b = -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s;

        r = r > 0.0031308 ? 1.055 * Math.Pow(Math.Max(0.0, r), 1.0 / 2.4) - 0.055 : 12.92 * Math.Max(0.0, r);
        g = g > 0.0031308 ? 1.055 * Math.Pow(Math.Max(0.0, g), 1.0 / 2.4) - 0.055 : 12.92 * Math.Max(0.0, g);
        b = b > 0.0031308 ? 1.055 * Math.Pow(Math.Max(0.0, b), 1.0 / 2.4) - 0.055 : 12.92 * Math.Max(0.0, b);

        return FromRgb(r * 255.0, g * 255.0, b * 255.0);
    }

    public static Color LerpOklab(Color from, Color to, double t)
    {
        t = Clamp01(t);
        if (t <= 0.0) return from;
        if (t >= 1.0) return to;

        return LerpOklab(ColorToOklab(from), ColorToOklab(to), t);
    }

    public static AmbientPalette InterpolatePaletteOklab(AmbientPalette from, AmbientPalette to, double t)
    {
        t = Clamp01(t);
        if (t <= 0.001) return from;
        if (t >= 0.999) return to;
        return InterpolatePaletteOklab(ToOklabPalette(from), ToOklabPalette(to), t);
    }

    internal static Color LerpOklab(Oklab labA, Oklab labB, double t)
    {
        var blended = new Oklab(
            labA.L + (labB.L - labA.L) * t,
            labA.A + (labB.A - labA.A) * t,
            labA.B + (labB.B - labA.B) * t);
        return OklabToColor(blended);
    }

    internal static AmbientPalette InterpolatePaletteOklab(OklabPalette from, OklabPalette to, double t)
    {
        t = Clamp01(t);
        return new AmbientPalette(
            LerpOklab(from.DominantLeft, to.DominantLeft, t),
            LerpOklab(from.DominantRight, to.DominantRight, t),
            LerpOklab(from.AccentLeft, to.AccentLeft, t),
            LerpOklab(from.AccentRight, to.AccentRight, t),
            LerpOklab(from.DeepLeft, to.DeepLeft, t),
            LerpOklab(from.DeepRight, to.DeepRight, t));
    }

    internal static Oklab SpringStepOklab(Oklab current, Oklab target, ref Oklab velocity, double omega, double dt)
    {
        omega = double.IsFinite(omega) ? Math.Clamp(omega, 0.0001, 100.0) : 10.0;
        dt = double.IsFinite(dt) ? Math.Clamp(dt, 0.0, 0.05) : 0.016;
        if (!double.IsFinite(velocity.L) || !double.IsFinite(velocity.A) || !double.IsFinite(velocity.B))
            velocity = new Oklab(0, 0, 0);

        var stepped = new Oklab(
            SpringStepChannel(current.L, target.L, velocity.L, omega, dt, out var nextVL),
            SpringStepChannel(current.A, target.A, velocity.A, omega, dt, out var nextVA),
            SpringStepChannel(current.B, target.B, velocity.B, omega, dt, out var nextVB));
        velocity = new Oklab(
            SanitizeFinite(nextVL, 0.0),
            SanitizeFinite(nextVA, 0.0),
            SanitizeFinite(nextVB, 0.0));
        return stepped;
    }

    internal static OklabPalette SpringStepOklabPalette(
        OklabPalette current,
        OklabPalette target,
        ref OklabPalette velocity,
        double omega,
        double dt)
    {
        var vDL = velocity.DominantLeft;
        var vDR = velocity.DominantRight;
        var vAL = velocity.AccentLeft;
        var vAR = velocity.AccentRight;
        var vPL = velocity.DeepLeft;
        var vPR = velocity.DeepRight;
        var stepped = new OklabPalette(
            SpringStepOklab(current.DominantLeft, target.DominantLeft, ref vDL, omega, dt),
            SpringStepOklab(current.DominantRight, target.DominantRight, ref vDR, omega, dt),
            SpringStepOklab(current.AccentLeft, target.AccentLeft, ref vAL, omega, dt),
            SpringStepOklab(current.AccentRight, target.AccentRight, ref vAR, omega, dt),
            SpringStepOklab(current.DeepLeft, target.DeepLeft, ref vPL, omega, dt),
            SpringStepOklab(current.DeepRight, target.DeepRight, ref vPR, omega, dt));
        velocity = new OklabPalette(vDL, vDR, vAL, vAR, vPL, vPR);
        return stepped;
    }

    private static double SpringStepChannel(
        double current,
        double target,
        double velocity,
        double omega,
        double dt,
        out double nextVelocity)
    {
        if (!double.IsFinite(current)) current = target;
        if (!double.IsFinite(target)) target = current;
        if (!double.IsFinite(velocity)) velocity = 0.0;
        var displacement = current - target;
        var c1 = displacement;
        var c2 = velocity + (omega * displacement);
        var decay = Math.Exp(-omega * dt);
        var stepped = target + ((c1 + (c2 * dt)) * decay);
        nextVelocity = (c2 - (omega * (c1 + (c2 * dt)))) * decay;
        var newDisplacement = stepped - target;
        if (displacement != 0.0 && newDisplacement * displacement < 0.0)
        {
            stepped = target;
            nextVelocity = 0.0;
        }

        return SanitizeFinite(stepped, target);
    }

    private static double NormalizedScrollSpeed(double scrollVelocity)
        => Math.Clamp(Math.Abs(SanitizeFinite(scrollVelocity, 0.0)) / 2500.0, 0.0, 1.0);
}
