using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using SkiaSharp;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Services.Ambient;

// theme-audit-begin: Colours are sampled from artwork or mixed for the ambient shader. They are not shared view tokens.


internal static class PanelBlurTextureGenerator
{
    private const int TextureSize = 160;
    private const float BlurSigma = 8.0f;
    private const long MaxFallbackDecodePixels = 4096L * 4096L;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (BitmapSource Bitmap, long LastUsedTick)> TextureCache = new(StringComparer.OrdinalIgnoreCase);
    internal sealed record InFlightTextureRequest(Lazy<Task<BitmapSource?>> Task, CancellationTokenSource CoreLifetime);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, InFlightTextureRequest> InFlight = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsTextureCached(string pageUrl)
        => !string.IsNullOrWhiteSpace(pageUrl)
           && TextureCache.ContainsKey(ImageCacheService.NormalizeImageUrl(pageUrl));

    internal static bool IsTextureInFlight(string pageUrl)
        => !string.IsNullOrWhiteSpace(pageUrl)
           && InFlight.ContainsKey(ImageCacheService.NormalizeImageUrl(pageUrl));

    public static async Task<BitmapSource?> GenerateBlurredTextureAsync(
        string pageUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pageUrl))
            return null;

        var cacheKey = ImageCacheService.NormalizeImageUrl(pageUrl);

        if (TextureCache.TryGetValue(cacheKey, out var cachedEntry))
        {
            TextureCache[cacheKey] = (cachedEntry.Bitmap, Environment.TickCount64);
            return cachedEntry.Bitmap;
        }

        // Join a running generation without allocating a candidate + CTS pair.
        // A completed entry falls through to the loop below, which retires it.
        if (InFlight.TryGetValue(cacheKey, out var joined) && !joined.Task.Value.IsCompleted)
        {
            return await joined.Task.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        while (true)
        {
            var coreLifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var candidate = new InFlightTextureRequest(
                new Lazy<Task<BitmapSource?>>(
                    () => GenerateBlurredTextureCoreAsync(cacheKey, coreLifetime.Token),
                    LazyThreadSafetyMode.ExecutionAndPublication),
                coreLifetime);
            var request = InFlight.GetOrAdd(cacheKey, candidate);

            Task<BitmapSource?> task;
            if (ReferenceEquals(request, candidate))
            {


                var ownerLink = cancellationToken.CanBeCanceled
                    ? cancellationToken.Register(static s =>
                    {
                        try { ((CancellationTokenSource)s!).Cancel(); } catch { }
                    }, coreLifetime)
                    : default;
                task = request.Task.Value;
                _ = task.ContinueWith(
                    static (_, state) =>
                    {
                        var (key, owner, link) = ((string Key, InFlightTextureRequest Owner, CancellationTokenRegistration Link))state!;
                        InFlight.TryRemove(new KeyValuePair<string, InFlightTextureRequest>(key, owner));
                        try { link.Dispose(); } catch { }
                        try { owner.CoreLifetime.Dispose(); } catch { }
                    },
                    (cacheKey, request, ownerLink),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                try { coreLifetime.Dispose(); } catch { }
                task = request.Task.Value;
                if (task.IsCompleted)
                {


                    InFlight.TryRemove(new KeyValuePair<string, InFlightTextureRequest>(cacheKey, request));
                    continue;
                }
            }

            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<BitmapSource?> GenerateBlurredTextureCoreAsync(string pageUrl, CancellationToken cancellationToken)
    {
        try
        {
            var localPath = await ImageCacheService.Instance
                .GetOrDownloadAsync(pageUrl, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                return null;

            var bitmap = await AmbientDecodeScheduler.RunAsync(
                _ => CreateBlurredBitmap(localPath, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (bitmap is not null)
            {


                if (TextureCache.Count > 64)
                {
                    var toRemove = TextureCache
                        .OrderBy(static kv => kv.Value.LastUsedTick)
                        .Take(32)
                        .Select(static kv => kv.Key)
                        .ToArray();
                    foreach (var key in toRemove)
                        TextureCache.TryRemove(key, out _);
                }
                var cacheKey = ImageCacheService.NormalizeImageUrl(pageUrl);
                TextureCache[cacheKey] = (bitmap, Environment.TickCount64);
            }

            return bitmap;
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

    private static volatile BitmapSource? _cachedNeutralSynthetic;
    private static readonly object _syntheticLock = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<AmbientPalette, BitmapSource> SyntheticCache = new();
    private const int MaxSyntheticCacheEntries = 16;

    private static System.Windows.Media.Color FadeBlobColor(System.Windows.Media.Color color, double opacity)
        => System.Windows.Media.Color.FromArgb(
            (byte)(color.A * Math.Clamp(opacity, 0.0, 1.0)),
            color.R, color.G, color.B);

    public static BitmapSource GenerateSyntheticBlobTexture(AmbientPalette palette)
    {
        var isNeutral = palette.Equals(AmbientPalette.Neutral) || palette.Equals(AmbientPalette.Transparent);
        if (isNeutral && _cachedNeutralSynthetic is not null)
            return _cachedNeutralSynthetic;
        if (!isNeutral && SyntheticCache.TryGetValue(palette, out var cachedSynthetic))
            return cachedSynthetic;

        try
        {
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {

                var baseColor = isNeutral
                    ? System.Windows.Media.Color.FromRgb(14, 16, 22)
                    : palette.DeepLeft;
                var domColor = isNeutral
                    ? System.Windows.Media.Color.FromRgb(32, 38, 56)
                    : palette.DominantLeft;
                var accColor = isNeutral
                    ? System.Windows.Media.Color.FromRgb(48, 32, 60)
                    : palette.AccentLeft;
                var rightColor = isNeutral
                    ? System.Windows.Media.Color.FromRgb(24, 46, 52)
                    : palette.DominantRight;

                dc.DrawRectangle(
                    new System.Windows.Media.SolidColorBrush(baseColor),
                    null,
                    new System.Windows.Rect(0, 0, TextureSize, TextureSize));

                var domBrush = new System.Windows.Media.RadialGradientBrush
                {
                    Center = new System.Windows.Point(0.40, 0.20),
                    GradientOrigin = new System.Windows.Point(0.40, 0.20),
                    RadiusX = 0.62,
                    RadiusY = 0.62,
                    GradientStops = new System.Windows.Media.GradientStopCollection
                    {
                        new System.Windows.Media.GradientStop(domColor, 0.0),
                        new System.Windows.Media.GradientStop(FadeBlobColor(domColor, 0.85), 0.62),
                        new System.Windows.Media.GradientStop(FadeBlobColor(domColor, 0.28), 0.80),
                        new System.Windows.Media.GradientStop(System.Windows.Media.Colors.Transparent, 1.0),
                    },
                };
                dc.DrawRectangle(domBrush, null, new System.Windows.Rect(0, 0, TextureSize, TextureSize));

                var accBrush = new System.Windows.Media.RadialGradientBrush
                {
                    Center = new System.Windows.Point(0.30, 0.75),
                    GradientOrigin = new System.Windows.Point(0.30, 0.75),
                    RadiusX = 0.58,
                    RadiusY = 0.58,
                    GradientStops = new System.Windows.Media.GradientStopCollection
                    {
                        new System.Windows.Media.GradientStop(accColor, 0.0),
                        new System.Windows.Media.GradientStop(FadeBlobColor(accColor, 0.85), 0.62),
                        new System.Windows.Media.GradientStop(FadeBlobColor(accColor, 0.28), 0.80),
                        new System.Windows.Media.GradientStop(System.Windows.Media.Colors.Transparent, 1.0),
                    },
                };
                dc.DrawRectangle(accBrush, null, new System.Windows.Rect(0, 0, TextureSize, TextureSize));

                var rightBrush = new System.Windows.Media.RadialGradientBrush
                {
                    Center = new System.Windows.Point(0.80, 0.50),
                    GradientOrigin = new System.Windows.Point(0.80, 0.50),
                    RadiusX = 0.58,
                    RadiusY = 0.58,
                    GradientStops = new System.Windows.Media.GradientStopCollection
                    {
                        new System.Windows.Media.GradientStop(rightColor, 0.0),
                        new System.Windows.Media.GradientStop(FadeBlobColor(rightColor, 0.85), 0.62),
                        new System.Windows.Media.GradientStop(FadeBlobColor(rightColor, 0.28), 0.80),
                        new System.Windows.Media.GradientStop(System.Windows.Media.Colors.Transparent, 1.0),
                    },
                };
                dc.DrawRectangle(rightBrush, null, new System.Windows.Rect(0, 0, TextureSize, TextureSize));
            }

            var rtb = new RenderTargetBitmap(TextureSize, TextureSize, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();

            if (isNeutral)
            {
                lock (_syntheticLock)
                {
                    _cachedNeutralSynthetic = rtb;
                }
            }
            else
            {
                if (SyntheticCache.Count >= MaxSyntheticCacheEntries)
                    SyntheticCache.Clear();
                SyntheticCache[palette] = rtb;
            }
            return rtb;
        }
        catch
        {
            return CreateFallbackSolid(palette.DominantLeft);
        }
    }

    private static BitmapSource CreateFallbackSolid(System.Windows.Media.Color color)
    {
        var pixels = new byte[TextureSize * TextureSize * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(TextureSize, TextureSize, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, TextureSize * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource? CreateBlurredBitmap(string localPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var stream = File.OpenRead(localPath);
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return null;

            cancellationToken.ThrowIfCancellationRequested();


            var sampleSize = 1;
            while (codec.Info.Width / (sampleSize * 2) >= TextureSize || codec.Info.Height / (sampleSize * 2) >= TextureSize)
                sampleSize *= 2;

            var targetWidth = Math.Max(1, codec.Info.Width / sampleSize);
            var targetHeight = Math.Max(1, codec.Info.Height / sampleSize);
            var decodedInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            var subSampledBitmap = new SKBitmap(decodedInfo);

            SKBitmap decodedBitmap;
            if (codec.GetPixels(decodedInfo, subSampledBitmap.GetPixels()) == SKCodecResult.Success)
            {
                decodedBitmap = subSampledBitmap;
            }
            else
            {
                subSampledBitmap.Dispose();
                stream.Seek(0, SeekOrigin.Begin);
                if ((long)codec.Info.Width * codec.Info.Height > MaxFallbackDecodePixels)
                    return null;
                var full = SKBitmap.Decode(stream);
                if (full is null)
                    return null;
                decodedBitmap = full;
            }

            using (decodedBitmap)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var info = new SKImageInfo(TextureSize, TextureSize, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info);
                if (surface is null)
                    return null;

                var canvas = surface.Canvas;

                float scaleX = (float)TextureSize / decodedBitmap.Width;
                float scaleY = (float)TextureSize / decodedBitmap.Height;
                var matrix = SKMatrix.CreateScale(scaleX, scaleY);

                using var bitmapShader = SKShader.CreateBitmap(
                    decodedBitmap,
                    SKShaderTileMode.Clamp,
                    SKShaderTileMode.Clamp,
                    matrix);

                using var blurFilter = SKImageFilter.CreateBlur(BlurSigma, BlurSigma);
                using var paint = new SKPaint
                {
                    Shader = bitmapShader,
                    ImageFilter = blurFilter,
                    FilterQuality = SKFilterQuality.High,
                    IsAntialias = true,
                };

                canvas.DrawRect(0, 0, TextureSize, TextureSize, paint);
                canvas.Flush();

                using var image = surface.Snapshot();
                using var pixmap = image.PeekPixels();
                if (pixmap is null)
                    return null;

                var pixelBytes = new byte[TextureSize * TextureSize * 4];
                System.Runtime.InteropServices.Marshal.Copy(pixmap.GetPixels(), pixelBytes, 0, pixelBytes.Length);

                var bitmapSource = BitmapSource.Create(
                    TextureSize,
                    TextureSize,
                    96,
                    96,
                    System.Windows.Media.PixelFormats.Pbgra32,
                    null,
                    pixelBytes,
                    TextureSize * 4);
                bitmapSource.Freeze();

                return bitmapSource;
        }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }
}
