using System.IO;
using System.Windows.Media;
using SkiaSharp;
using Nf10.Desktop.Services;
using Nf10.Desktop;

namespace Nf10.Desktop.Services.Ambient;

// theme-audit-begin: Colours are sampled from artwork or mixed for the ambient shader. They are not shared view tokens.

internal static class PanelColorExtractor
{
    private const int DecodeTargetWidth = 160;
    private const int MaxDecodeHeight = 960;
    private const long MaxSourceFileBytes = 48L * 1024 * 1024;
    private const double MinSampleWeight = 0.04;
    private const double MinBucketWeight = 0.25;
    private const int MaxCandidates = 10;

    public static async Task<AmbientPalette?> ExtractAsync(
        string pageUrl,
        VisiblePanelRegion region,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pageUrl))
            return null;

        try
        {
            var localPath = await ImageCacheService.Instance
                .GetOrDownloadAsync(pageUrl, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                return null;

            return await AmbientDecodeScheduler.RunAsync(
                _ =>
                {
                    try
                    {
                        return ExtractFromFile(localPath, region, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        return null;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static AmbientPalette? ExtractFromFile(
        string localPath,
        VisiblePanelRegion region,
        CancellationToken cancellationToken)
    {
        using var extractScope = PerfTelemetry.Track("ambient.panel.extract.ms");
        cancellationToken.ThrowIfCancellationRequested();

        using var bitmap = DecodeDownscaled(localPath, cancellationToken);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return null;

        return ExtractFromBitmapRegion(bitmap, region, cancellationToken);
    }

    [ThreadStatic] private static ColorAccumulator[]? t_buckets;
    [ThreadStatic] private static int[]? t_activeKeys;

    public static AmbientPalette? ExtractFromBitmapRegion(
        SKBitmap bitmap,
        VisiblePanelRegion region,
        CancellationToken cancellationToken)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return null;

        lock (bitmap)
        {
            var (topFraction, bottomFraction, visibilityWeight) = NormalizeRegion(region);

            var topY = (int)Math.Floor(topFraction * bitmap.Height);
            var bottomY = (int)Math.Ceiling(bottomFraction * bitmap.Height);
            topY = Math.Clamp(topY, 0, bitmap.Height - 1);
            bottomY = Math.Clamp(bottomY, topY + 1, bitmap.Height);

            var startX = 0;
            var endX = bitmap.Width;

            var sampleH = Math.Max(1, bottomY - topY);
            var sampleW = Math.Max(1, endX - startX);

            var stepX = Math.Max(1, sampleW / 48);
            var stepY = Math.Max(1, sampleH / 42);

            var buckets = t_buckets ??= new ColorAccumulator[4096];
            var activeKeys = t_activeKeys ??= new int[4096];
            var activeCount = 0;
            var sampleCount = 0;

            var pixelSpan = bitmap.GetPixelSpan();
            var useBgraSpan = bitmap.Info.ColorType == SKColorType.Bgra8888 && bitmap.BytesPerPixel == 4;
            var useRgbaSpan = bitmap.Info.ColorType == SKColorType.Rgba8888 && bitmap.BytesPerPixel == 4;
            var rowBytes = (int)bitmap.RowBytes;
            var useSpan = (useBgraSpan || useRgbaSpan)
                && rowBytes > 0
                && pixelSpan.Length >= rowBytes * bitmap.Height;

            try
            {
                for (var y = topY; y < bottomY; y += stepY)
                {
                    var ny = (y - topY) / (double)sampleH;
                    var bandWeight = VerticalBandWeight(ny);
                    var rowOffset = y * rowBytes;

                    for (var x = startX; x < endX; x += stepX)
                    {
                        if ((sampleCount++ & 127) == 0)
                            cancellationToken.ThrowIfCancellationRequested();

                        SKColor pixel;
                        if (useSpan)
                        {
                            var o = rowOffset + x * 4;
                            if (useBgraSpan)
                            {
                                pixel = new SKColor(pixelSpan[o + 2], pixelSpan[o + 1], pixelSpan[o], pixelSpan[o + 3]);
                            }
                            else
                            {
                                pixel = new SKColor(pixelSpan[o], pixelSpan[o + 1], pixelSpan[o + 2], pixelSpan[o + 3]);
                            }
                        }
                        else
                        {
                            pixel = bitmap.GetPixel(x, y);
                        }

                        var nx = (x - startX) / (double)sampleW;
                        var weight = ComputeSampleWeight(pixel, nx, ny, visibilityWeight) * bandWeight;
                        if (weight < MinSampleWeight)
                            continue;

                        var key = Quantize(pixel);
                        if (buckets[key].Weight <= 0)
                        {
                            activeKeys[activeCount++] = key;
                        }

                        buckets[key].Accumulate(pixel, weight);
                    }
                }

                if (activeCount == 0)
                    return null;

                var candidates = new List<ColorCandidate>(Math.Min(activeCount, MaxCandidates));
                for (var i = 0; i < activeCount; i++)
                {
                    var key = activeKeys[i];
                    if (buckets[key].Weight >= MinBucketWeight)
                    {
                        candidates.Add(buckets[key].ToCandidate());
                    }
                }

                if (candidates.Count == 0)
                {
                    for (var i = 0; i < activeCount; i++)
                    {
                        candidates.Add(buckets[activeKeys[i]].ToCandidate());
                    }
                }

                if (candidates.Count == 0)
                    return null;

                candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
                if (candidates.Count > MaxCandidates)
                {
                    candidates.RemoveRange(MaxCandidates, candidates.Count - MaxCandidates);
                }

                return BuildUnifiedPalette(candidates);
            }
            finally
            {
                for (var i = 0; i < activeCount; i++)
                {
                    buckets[activeKeys[i]] = default;
                }
            }
        }
    }

    public static (float TopFraction, float BottomFraction) GetSliceFractions(PanelSubRegion slice)
        => slice switch
        {
            PanelSubRegion.Top => (0.0f, 0.3f),
            PanelSubRegion.Center => (0.3f, 0.7f),
            PanelSubRegion.Bottom => (0.7f, 1.0f),
            _ => (0.0f, 1.0f)
        };

    public static AmbientPalette ExtractSubRegionPalette(SKBitmap bitmap, float topFraction, float bottomFraction)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return AmbientPalette.Neutral;

        var top = Math.Clamp(topFraction, 0.0f, 1.0f);
        var bottom = Math.Clamp(bottomFraction, 0.0f, 1.0f);
        if (bottom <= top)
        {
            top = 0.0f;
            bottom = 1.0f;
        }

        var dummyRegion = new VisiblePanelRegion(string.Empty, top, bottom, 1.0);
        return ExtractFromBitmapRegion(bitmap, dummyRegion, CancellationToken.None) ?? AmbientPalette.Neutral;
    }

    internal static AmbientPalette? ExtractFullPageFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        using var bitmap = SKBitmap.Decode(path);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return null;

        return ExtractSubRegionPalette(bitmap, PanelSubRegion.Full);
    }

    public static AmbientPalette ExtractSubRegionPalette(SKBitmap bitmap, PanelSubRegion slice)
    {
        var (t, b) = GetSliceFractions(slice);
        return ExtractSubRegionPalette(bitmap, t, b);
    }

    public static async Task<Dictionary<PanelSubRegion, AmbientPalette>> ExtractAllSlicesAsync(
        string pageUrl,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<PanelSubRegion, AmbientPalette>();
        if (string.IsNullOrWhiteSpace(pageUrl))
            return results;

        var localPath = await ImageCacheService.Instance
            .GetOrDownloadAsync(pageUrl, cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            return results;

        return await AmbientDecodeScheduler.RunAsync(_ =>
        {
            using var bitmap = DecodeDownscaled(localPath, cancellationToken);
            if (bitmap is null) return results;

            results[PanelSubRegion.Full] = ExtractSubRegionPalette(bitmap, PanelSubRegion.Full);
            results[PanelSubRegion.Top] = ExtractSubRegionPalette(bitmap, PanelSubRegion.Top);
            results[PanelSubRegion.Center] = ExtractSubRegionPalette(bitmap, PanelSubRegion.Center);
            results[PanelSubRegion.Bottom] = ExtractSubRegionPalette(bitmap, PanelSubRegion.Bottom);
            return results;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static double VerticalBandWeight(double ny)
    {
        var dist = Math.Abs(ny - 0.5);
        return 0.72 + (0.55 * (1.0 - Math.Min(1.0, dist * 2.2)));
    }

    private static (double TopFraction, double BottomFraction, double VisibilityWeight) NormalizeRegion(
        VisiblePanelRegion region)
    {
        var top = AmbientColorEngine.Clamp01(region.TopFraction);
        var bottom = AmbientColorEngine.Clamp01(region.BottomFraction);
        if (bottom <= top)
        {
            top = 0;
            bottom = 1;
        }

        var weight = AmbientColorEngine.Clamp01(region.VisibilityWeight);
        if (weight <= 0)
            weight = 1;

        return (top, bottom, weight);
    }

    private static SKBitmap? DecodeDownscaled(string localPath, CancellationToken cancellationToken)
    {
        using var decodeScope = PerfTelemetry.Track("ambient.decode.ms");
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var fileInfo = new FileInfo(localPath);
            if (!fileInfo.Exists || fileInfo.Length <= 0 || fileInfo.Length > MaxSourceFileBytes)
                return null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        try
        {
            using var stream = File.OpenRead(localPath);
            using var codec = SKCodec.Create(stream);
            if (codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0)
            {
                var sampleSize = 1;
                while (codec.Info.Width / (sampleSize * 2) >= DecodeTargetWidth
                       || codec.Info.Height / sampleSize > MaxDecodeHeight)
                    sampleSize *= 2;

                var targetWidth = Math.Max(1, codec.Info.Width / sampleSize);
                var targetHeight = Math.Min(MaxDecodeHeight, Math.Max(1, codec.Info.Height / sampleSize));

                var info = new SKImageInfo(targetWidth, targetHeight);
                var bitmap = new SKBitmap(info);
                bool success = false;
                try
                {
                    success = codec.GetPixels(info, bitmap.GetPixels()) == SKCodecResult.Success;
                }
                finally
                {
                    if (!success) bitmap.Dispose();
                }
                if (success) return bitmap;


                stream.Seek(0, SeekOrigin.Begin);
                using var fullBitmap = SKBitmap.Decode(stream);
                if (fullBitmap is not null)
                {
                    var scaled = new SKBitmap(info);
                    if (fullBitmap.ScalePixels(scaled, SKFilterQuality.High))
                    {
                        return scaled;
                    }
                    scaled.Dispose();
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        return null;
    }

    private static double ComputeSampleWeight(
        SKColor color,
        double normalizedX,
        double normalizedY,
        double visibilityWeight)
    {
        visibilityWeight = AmbientColorEngine.Clamp01(visibilityWeight);
        if (visibilityWeight <= 0)
            return 0;

        if (color.Alpha < 150)
            return 0;

        var rgb = Color.FromRgb(color.Red, color.Green, color.Blue);
        var hsl = AmbientColorEngine.RgbToHsl(rgb);
        var lum = hsl.L;
        var sat = hsl.S;

        // Area decides the colour. Chroma is a bonus, not a reason to ignore the panel.
        var paper = lum > 0.90 && sat < 0.08;
        var emptyInk = lum < 0.045 && sat < 0.08;
        var presence = paper ? 0.12 : emptyInk ? 0.40 : 1.0;
        var chroma = 1.0 + (sat * 0.65);

        var edgeDist = Math.Abs(normalizedX - 0.5) * 2.0;
        var edgeBoost = 0.88 + (0.18 * edgeDist);
        var yFrame = (normalizedY < 0.04 || normalizedY > 0.96) ? 0.70 : 1.0;

        return visibilityWeight * presence * chroma * edgeBoost * yFrame;
    }

    private static int Quantize(SKColor color)
    {
        var r = color.Red >> 4;
        var g = color.Green >> 4;
        var b = color.Blue >> 4;
        return (r << 8) | (g << 4) | b;
    }

    private static AmbientPalette BuildUnifiedPalette(List<ColorCandidate> candidates)
    {
        var primary = SelectDominant(candidates);
        var accentSource = SelectAccent(candidates, primary);
        var (dominant, accent, deep) = ComposeAmbientTrio(primary.Color, accentSource.Color);
        return AmbientPalette.FromUnified(dominant, accent, deep);
    }

    private static ColorCandidate SelectDominant(List<ColorCandidate> candidates)
    {
        ColorCandidate best = candidates[0];
        var bestScore = double.MinValue;
        foreach (var c in candidates)
        {
            var hsl = AmbientColorEngine.RgbToHsl(c.Color);
            var ambientFit = AmbientSuitability(hsl);
            var score = c.Score * ambientFit;
            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        return best;
    }

    private static ColorCandidate SelectAccent(List<ColorCandidate> candidates, ColorCandidate primary)
    {
        var primaryHsl = AmbientColorEngine.RgbToHsl(primary.Color);
        ColorCandidate? best = null;
        var bestScore = double.MinValue;

        foreach (var c in candidates)
        {
            if (c.Color.Equals(primary.Color))
                continue;

            var hsl = AmbientColorEngine.RgbToHsl(c.Color);
            var hueDist = AmbientColorEngine.HueDistance(primaryHsl.H, hsl.H);
            var rgbDist = RgbDistance(c.Color, primary.Color);

            if (rgbDist < 28 || hueDist < 12)
                continue;
            if (hueDist > 110 && rgbDist > 90)
                continue;

            var harmony = hueDist is >= 18 and <= 55
                ? 1.35
                : hueDist is > 55 and <= 95
                    ? 1.05
                    : 0.75;

            var fit = AmbientSuitability(hsl) * harmony * (0.55 + (0.45 * Math.Min(1.0, rgbDist / 90.0)));
            var score = c.Score * fit;
            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        if (best.HasValue)
            return best.Value;

        // No second hue in the panel. Darken the same hue instead of inventing one.
        var synthS = Math.Clamp(primaryHsl.S * 0.85, 0.0, 0.70);
        var synthL = Math.Clamp(primaryHsl.L * 0.72, 0.08, 0.28);
        var synth = AmbientColorEngine.HslToRgb(new AmbientColorEngine.Hsl(primaryHsl.H, synthS, synthL));
        return new ColorCandidate(synth, primary.Score * 0.5);
    }

    private static double AmbientSuitability(AmbientColorEngine.Hsl hsl)
    {
        var sat = hsl.S;
        var lit = hsl.L;

        var satScore = sat < 0.05 ? 0.55 : 1.0;
        var litScore = lit > 0.94 && sat < 0.08 ? 0.40 : 1.0;
        return satScore * litScore;
    }

    private static (Color Dominant, Color Accent, Color Deep) ComposeAmbientTrio(Color primary, Color accentRaw)
    {
        var dominant = AmbientColorEngine.TuneForFluidAmbient(primary, isDominant: true);
        var accent = AmbientColorEngine.TuneForFluidAmbient(accentRaw, isDominant: false);

        var dHsl = AmbientColorEngine.RgbToHsl(dominant);
        var aHsl = AmbientColorEngine.RgbToHsl(accent);
        if (AmbientColorEngine.HueDistance(dHsl.H, aHsl.H) > 110)
        {
            var pull = AmbientColorEngine.LerpRgb(accent, dominant, 0.18);
            accent = AmbientColorEngine.TuneForFluidAmbient(pull, isDominant: false);
            aHsl = AmbientColorEngine.RgbToHsl(accent);
        }

        var targetAccentL = dHsl.L < 0.16
            ? Math.Clamp(dHsl.L + 0.03, 0.03, 0.15)
            : Math.Clamp(aHsl.L, 0.10, 0.36);

        aHsl = new AmbientColorEngine.Hsl(
            aHsl.H,
            Math.Clamp(aHsl.S, 0.0, 0.78),
            targetAccentL);
        accent = AmbientColorEngine.HslToRgb(aHsl);

        var deep = AmbientColorEngine.BuildDeepAmbient(dominant);
        return (dominant, accent, deep);
    }

    private static double RgbDistance(Color a, Color b)
    {
        var dr = a.R - b.R;
        var dg = a.G - b.G;
        var db = a.B - b.B;
        return Math.Sqrt((dr * dr) + (dg * dg) + (db * db));
    }

    private readonly record struct ColorCandidate(Color Color, double Score);

    private struct ColorAccumulator
    {
        public double R;
        public double G;
        public double B;
        public double Weight;

        public void Accumulate(SKColor color, double weight)
        {
            if (!double.IsFinite(weight) || weight <= 0)
                return;

            R += color.Red * weight;
            G += color.Green * weight;
            B += color.Blue * weight;
            Weight += weight;
        }

        public readonly ColorCandidate ToCandidate()
        {
            var w = Math.Max(0.001, Weight);
            var color = AmbientColorEngine.FromRgb(R / w, G / w, B / w);
            var hsl = AmbientColorEngine.RgbToHsl(color);
            var sat = hsl.S;
            var lum = hsl.L;
            var vibrancy = sat * (1.0 - Math.Abs(lum - 0.40));
            var presence = Math.Pow(w, 0.78);

            var quality = 0.55 + (vibrancy * 2.4);
            if (lum is < 0.08 or > 0.88)
                quality *= 0.45;
            return new ColorCandidate(color, presence * quality);
        }
    }
}
