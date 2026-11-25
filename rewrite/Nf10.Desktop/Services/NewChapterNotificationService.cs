using System.Collections.Concurrent;
using System.IO;
using System.Runtime.Versioning;
using Nf10.Desktop.Utilities;
using SkiaSharp;

namespace Nf10.Desktop.Services;


[SupportedOSPlatform("windows")]
public sealed class NewChapterNotificationService
{
    private static readonly Lazy<NewChapterNotificationService> InstanceLazy =
        new(() => new NewChapterNotificationService());

    public static NewChapterNotificationService Instance => InstanceLazy.Value;

    private readonly ConcurrentDictionary<string, byte> _seenKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<PendingBalloon> _pending = new();
    private const int MaxSeenKeys = 4_096;
    private const int MaxPendingNotifications = 256;
    private readonly object _balloonGate = new();
    private System.Windows.Forms.NotifyIcon? _ownedIcon;
    private System.Drawing.Icon? _baseIcon;
    private DateTime _lastBalloonUtc = DateTime.MinValue;
    private int _drainScheduled;
    private int _pendingCount;
    private long _iconGeneration;

    private NewChapterNotificationService()
    {
    }

    public bool IsEnabled
    {
        get
        {
            try
            {
                return UserPreferencesService.Instance.EnableNewChapterNotifications;
            }
            catch
            {
                return true;
            }
        }
    }


    public bool TryNotify(
        string? site,
        string? mangaId,
        string? mangaTitle,
        string? latestChapterName,
        string? coverUrl,
        bool hasUpdate,
        Action<string, string, string?>? showBalloon)
    {
        if (!hasUpdate)
        {
            return false;
        }

        var key = NewChapterNotificationPolicy.BuildDedupeKey(site, mangaId, latestChapterName);

        if (!NewChapterNotificationPolicy.TryClaimNotify(IsEnabled, key, _seenKeys, hasUpdate: true))
        {
            return false;
        }

        TrimSeenKeys();

        var title = NewChapterNotificationPolicy.BuildTitle();
        var body = NewChapterNotificationPolicy.BuildBody(
            mangaTitle,
            latestChapterName,
            isAnimeEpisode: Nf10.Desktop.SiteNameHelper.IsAnimeSite(site));

        var coverPath = TryResolveCoverLocalPath(coverUrl);
        var pending = new PendingBalloon(key, title, body, coverPath, showBalloon);

        try
        {
            lock (_balloonGate)
            {
                var now = DateTime.UtcNow;
                if (NewChapterNotificationPolicy.IsWithinThrottleWindow(
                        _lastBalloonUtc,
                        now,
                        NewChapterNotificationPolicy.DefaultMinBalloonIntervalMs))
                {
                    EnqueueBounded(pending);
                    ScheduleDrain();
                    return true;
                }
            }

            if (!TryShowNow(pending))
            {
                NewChapterNotificationPolicy.AbandonNotify(_seenKeys, key);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            NewChapterNotificationPolicy.AbandonNotify(_seenKeys, key);
            AppLogger.Warn("notify.newchapter", $"TryNotify failed: {ex.Message}");
            return false;
        }
    }


    public void ResetDedupeForTests()
    {
        _seenKeys.Clear();
        _pending.Clear();
        Interlocked.Exchange(ref _pendingCount, 0);

        lock (_balloonGate)
        {
            _lastBalloonUtc = DateTime.MinValue;
        }
    }


    internal int SeenKeyCountForTests => _seenKeys.Count;


    internal int PendingCountForTests => _pending.Count;

    private void ScheduleDrain()
    {
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(DrainPendingAsync);
    }

    private async Task DrainPendingAsync()
    {
        while (true)
        {
            try
            {
                PendingBalloon? next = null;
                int delayMs = 0;

                lock (_balloonGate)
                {
                    if (!_pending.TryPeek(out var peeked))
                    {
                        Interlocked.Exchange(ref _drainScheduled, 0);

                        if (!_pending.IsEmpty
                            && Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0)
                        {
                            continue;
                        }

                        return;
                    }

                    var now = DateTime.UtcNow;
                    delayMs = NewChapterNotificationPolicy.ThrottleDelayMs(
                        _lastBalloonUtc,
                        now,
                        NewChapterNotificationPolicy.DefaultMinBalloonIntervalMs);
                    if (delayMs <= 0)
                    {
                        if (_pending.TryDequeue(out var dequeued))
                        {
                            Interlocked.Decrement(ref _pendingCount);
                            next = dequeued;
                        }
                    }
                }

                if (next is null)
                {
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs).ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                    }

                    continue;
                }

                if (!TryShowNow(next))
                {
                    NewChapterNotificationPolicy.AbandonNotify(_seenKeys, next.DedupeKey);
                }
            }
            catch (OperationCanceledException)
            {

                return;
            }
            catch (Exception ex)
            {

                AppLogger.Warn("notify.newchapter", $"DrainPendingAsync iteration failed: {ex.Message}");
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }


    private bool TryShowNow(PendingBalloon pending)
    {
        try
        {
            try
            {
                NewChapterCoverToast.Show(pending.Title, pending.Body, pending.CoverPath);
            }
            catch (Exception toastEx)
            {
                AppLogger.Warn("notify.newchapter", $"Cover toast failed: {toastEx.Message}");
            }

            if (pending.ShowBalloon is not null)
            {
                pending.ShowBalloon(pending.Title, pending.Body, pending.CoverPath);
            }
            else
            {
                ShowStandaloneBalloon(pending.Title, pending.Body, pending.CoverPath);
            }

            lock (_balloonGate)
            {
                _lastBalloonUtc = DateTime.UtcNow;
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"Show balloon failed: {ex.Message}");
            return false;
        }
    }

    private void ShowStandaloneBalloon(string title, string body, string? coverPath)
    {
        var app = System.Windows.Application.Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.InvokeAsync(() => ShowStandaloneBalloon(title, body, coverPath));
            return;
        }

        System.Drawing.Icon? coverIcon = null;
        try
        {
            coverIcon = TryCreateCoverIcon(coverPath);
            long iconGeneration;
            lock (_balloonGate)
            {
                _baseIcon ??= AppIconService.LoadAppIcon();
                _ownedIcon ??= new System.Windows.Forms.NotifyIcon
                {
                    Visible = true,
                    Icon = _baseIcon,
                    Text = "Hidden",
                };

                iconGeneration = Interlocked.Increment(ref _iconGeneration);
                if (coverIcon is not null)
                {
                    _ownedIcon.Icon = coverIcon;
                }
                else if (_baseIcon is not null)
                {
                    _ownedIcon.Icon = _baseIcon;
                }

                _ownedIcon.BalloonTipTitle = title;
                _ownedIcon.BalloonTipText = body;
                _ownedIcon.ShowBalloonTip(4500);
            }

            if (coverIcon is not null)
            {
                var iconToDispose = coverIcon;
                coverIcon = null;
                var uiDispatcher = app?.Dispatcher;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(5000).ConfigureAwait(false);
                        void RestoreBaseIcon()
                        {
                            lock (_balloonGate)
                            {
                                if (_ownedIcon is not null
                                    && _baseIcon is not null
                                    && Interlocked.Read(ref _iconGeneration) == iconGeneration)
                                {
                                    _ownedIcon.Icon = _baseIcon;
                                }
                            }
                        }

                        if (uiDispatcher is not null
                            && !uiDispatcher.HasShutdownStarted
                            && !uiDispatcher.HasShutdownFinished)
                        {
                            try
                            {
                                _ = uiDispatcher.BeginInvoke(() => RestoreBaseIcon());
                            }
                            catch (InvalidOperationException)
                            {
                                RestoreBaseIcon();
                            }
                            catch (TaskCanceledException)
                            {
                                RestoreBaseIcon();
                            }
                        }
                        else
                        {
                            RestoreBaseIcon();
                        }
                    }
                    catch { }
                    finally
                    {
                        try { iconToDispose.Dispose(); } catch { }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"Standalone balloon failed: {ex.Message}");
            try { coverIcon?.Dispose(); } catch { }
            throw;
        }
    }


    public static string? TryResolveCoverLocalPath(string? coverUrl)
        => TryResolveOrFetchCoverLocalPath(coverUrl, siteHint: null, allowDownload: false);


    public static string? TryResolveOrFetchCoverLocalPath(
        string? coverUrl,
        string? siteHint = null,
        bool allowDownload = true)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            return null;
        }

        try
        {


            if (ImageCacheService.Instance.TryGetCachedFilePath(coverUrl, out var cached)
                && !string.IsNullOrWhiteSpace(cached)
                && File.Exists(cached))
            {
                return cached;
            }

            if (!allowDownload)
            {
                return null;
            }


            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var path = ImageCacheService.Instance
                .GetOrDownloadAsync(coverUrl, siteHint, cts.Token)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"Cover resolve failed: {ex.Message}");
        }

        return null;
    }

    internal static System.Drawing.Icon? TryCreateCoverIcon(string? coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return null;
        }

        try
        {
            const int size = 32;
            using var src = SKBitmap.Decode(coverPath);
            if (src is null || src.Width <= 0 || src.Height <= 0)
            {
                return null;
            }

            using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surface is null)
            {
                return null;
            }

            var canvas = surface.Canvas;
            canvas.Clear(new SKColor(24, 24, 28, 255));
            var scale = Math.Max((float)size / src.Width, (float)size / src.Height);
            var drawWidth = src.Width * scale;
            var drawHeight = src.Height * scale;
            var destination = SKRect.Create(
                (size - drawWidth) * 0.5f,
                (size - drawHeight) * 0.5f,
                drawWidth,
                drawHeight);
            using (var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
            {
                canvas.DrawBitmap(src, destination, paint);
            }
            canvas.Flush();

            using var image = surface.Snapshot();
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            if (png is null)
            {
                return null;
            }

            using var stream = new MemoryStream(png.ToArray(), writable: false);
            using var square = new System.Drawing.Bitmap(stream);
            var hIcon = square.GetHicon();
            try
            {
                using var temp = System.Drawing.Icon.FromHandle(hIcon);
                return (System.Drawing.Icon)temp.Clone();
            }
            finally
            {
                try { DestroyIcon(hIcon); } catch { }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"Cover icon failed: {ex.Message}");
            return null;
        }
    }

    public void Shutdown()
    {
        lock (_balloonGate)
        {
            _pending.Clear();
            Interlocked.Exchange(ref _pendingCount, 0);
            Interlocked.Increment(ref _iconGeneration);
            if (_ownedIcon is not null)
            {
                try
                {
                    _ownedIcon.Visible = false;
                    _ownedIcon.Dispose();
                }
                catch { }
                _ownedIcon = null;
            }

            try { _baseIcon?.Dispose(); } catch { }
            _baseIcon = null;
        }
    }

    private void EnqueueBounded(PendingBalloon pending)
    {
        _pending.Enqueue(pending);
        Interlocked.Increment(ref _pendingCount);
        while (Volatile.Read(ref _pendingCount) > MaxPendingNotifications
               && _pending.TryDequeue(out var dropped))
        {
            Interlocked.Decrement(ref _pendingCount);
            NewChapterNotificationPolicy.AbandonNotify(_seenKeys, dropped.DedupeKey);
        }
    }

    private void TrimSeenKeys()
    {
        var excess = _seenKeys.Count - MaxSeenKeys;
        if (excess <= 0)
        {
            return;
        }

        foreach (var key in _seenKeys.Keys.Take(excess))
        {
            _seenKeys.TryRemove(key, out _);
        }
    }

    private sealed record PendingBalloon(
        string DedupeKey,
        string Title,
        string Body,
        string? CoverPath,
        Action<string, string, string?>? ShowBalloon);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
