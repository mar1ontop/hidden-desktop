using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nf10.Desktop.Services.Ambient;
using SmoothScroll = Nf10.Desktop.SmoothScroll;
using Nf10.Desktop;

namespace Nf10.Desktop.Services;


public sealed class ReaderAmbientBackdropService : IDisposable
{
    public sealed class Host
    {
        public required ScrollViewer ScrollViewer { get; init; }
        public required ItemsControl PagesPanel { get; init; }
        public required Func<bool> IsActive { get; init; }
        public required Func<object?, bool> IsPageTag { get; init; }
        public required Func<object, string?> GetPageUrl { get; init; }
        public required FrameworkElement StaticBackdrop { get; init; }

        public required Border LeftSideA { get; init; }
        public required Border RightSideA { get; init; }
        public required Border LeftSideB { get; init; }
        public required Border RightSideB { get; init; }

        public required GradientStop LeftPrimaryStopA { get; init; }
        public required GradientStop LeftSecondaryStopA { get; init; }
        public required GradientStop LeftAccentStopA { get; init; }
        public required GradientStop LeftEdgeStopA { get; init; }
        public required GradientStop RightPrimaryStopA { get; init; }
        public required GradientStop RightSecondaryStopA { get; init; }
        public required GradientStop RightAccentStopA { get; init; }
        public required GradientStop RightEdgeStopA { get; init; }

        public required GradientStop LeftPrimaryStopB { get; init; }
        public required GradientStop LeftSecondaryStopB { get; init; }
        public required GradientStop LeftAccentStopB { get; init; }
        public required GradientStop LeftEdgeStopB { get; init; }
        public required GradientStop RightPrimaryStopB { get; init; }
        public required GradientStop RightSecondaryStopB { get; init; }
        public required GradientStop RightAccentStopB { get; init; }
        public required GradientStop RightEdgeStopB { get; init; }

        public required UIElement VignetteLayer { get; init; }
        public required UIElement DarkenLayer { get; init; }

        
        public Border? LeftGutterFillA { get; init; }
        public Border? RightGutterFillA { get; init; }
        public Border? LeftGutterFillB { get; init; }
        public Border? RightGutterFillB { get; init; }
        public Canvas? LeftBlobCanvas { get; init; }
        public Canvas? RightBlobCanvas { get; init; }
    }

    private readonly Host _host;
    private readonly ViewportPanelTracker _tracker;
    private readonly AmbientPaletteCache _paletteCache = new();
    private readonly AmbientSideRenderer _sideRenderer;
    

    private DispatcherTimer? _settleTimer;
    private DispatcherTimer? _scrollThrottleTimer;
    private DispatcherTimer? _pagesChangedDebounceTimer;
    private CancellationTokenSource? _updateCts;
    private CancellationTokenSource? _prefetchCts;
    private CancellationTokenSource? _chapterPrimeCts;
    private CancellationTokenSource? _sessionCts;

    private AmbientPalette _displayedPalette = AmbientPalette.Neutral;
    private AmbientPalette _targetPalette = AmbientPalette.Neutral;
    private AmbientColorEngine.OklabPalette _settleDisplayedOklab;
    private AmbientColorEngine.OklabPalette _settleVelocity;
    private bool _settleSpringActive;
    private AmbientPalette _paletteTransitionStart = AmbientPalette.Neutral;
    private IReadOnlyList<string>? _pendingPrimedUrls;
    private IReadOnlyList<(string Url, double Top, double Bottom)>? _externalPageLayouts;
    private bool _disposed;
    private int _disposeStarted;
    private bool _scrollBlendPending;
    private bool _hasCommittedAmbientVisual;
    private bool _ambientFrameLoopAttached;
    private bool _ambientDirty;
    private bool _paletteTransitionPausedByGesture;
    private bool _heldThroughFling;

    private double _scrollOffset;
    private double _previousScrollOffset;
    private double _viewportHeight;
    private double _scrollVelocity;
    private double _peakVelocityGesture;
    private int _scrollDirection = 1;
    private DateTime _lastScrollSampleUtc = DateTime.MinValue;
    private DateTime _lastMotionUtc = DateTime.MinValue;

    private DateTime _lastMaterialScrollUtc = DateTime.MinValue;
    private DateTime _lastUpdateUtc = DateTime.MinValue;
    private DateTime _lastScrollBlendUtc = DateTime.MinValue;
    private DateTime _lastPrefetchUtc = DateTime.MinValue;
    private DateTime _lastFrameUtc = DateTime.MinValue;
    private TimeSpan _lastAmbientRenderingTime = TimeSpan.MinValue;
    private DateTime _paletteTransitionStartedUtc = DateTime.MinValue;
    private int _paletteTransitionDurationMs;
    private string? _lastAnchorUrl;
    private string? _targetPaletteAnchorUrl;
    private string? _pendingTextureAnchorUrl;
    private long _paletteHandoffGeneration;
    private long _pendingTextureHandoffGeneration;
    private long _textureCommitAttemptedForGeneration = -1;
    private int _planningGeneration;
    private DateTime _lastDecisionTelemetryUtc = DateTime.MinValue;
    private DateTime _lastPlanningCancelUtc = DateTime.MinValue;
    private string? _lastDecisionTelemetryKey;
    private double _lastVignetteOpacity = double.NaN;
    private double _lastDarkenOpacity = double.NaN;

    private enum AmbientScrollBand { Idle, Reading, Cruise, Fast, Fling, Warp }
    private AmbientScrollBand _scrollBand = AmbientScrollBand.Idle;

    private const int SettleDebounceMsMin = 160;
    private const int SettleDebounceMsMax = 560;
    private const int PrefetchThrottleMs = 200;
    private const int PagesChangedDebounceMs = 140;
    private const int MaxVisiblePrefetchBatch = 4;

    private const int MinTransitionMs = 180;
    private const int MaxTransitionMs = 1250;
    private const int MinPaletteHandoffMs = 600;
    private const int MaxPaletteHandoffMs = 1200;
    private const int ActiveScrollMotionMs = 220;
    private const int TextureTransitionQuietMs = 420;

    private const double MaterialScrollDeltaThreshold = 0.01;
    private const double VelocityEmaUp = 0.45;
    private const double VelocityEmaDown = 0.18;
    private const double VelocityClamp = 8000;

    private const int MinOverlayAnimMs = 160;
    private const double AmbientVignetteOpacity = 0.05;
    private const double AmbientDarkenOpacity = 0.03;
    private const double DisabledVignetteOpacity = 0.2;
    private const double DisabledDarkenOpacity = 0.15;
    public ReaderAmbientBackdropService(Host host)
    {
        _host = host;
        _tracker = new ViewportPanelTracker(host.IsPageTag, host.GetPageUrl);
        _tracker.LayoutChanged += OnTrackerLayoutChanged;
        _tracker.PageResized += OnTrackerPageResized;
        _sessionCts = new CancellationTokenSource();

        var renderHost = BuildRenderHost(host);
        _sideRenderer = new AmbientSideRenderer(renderHost);
        

        _host.ScrollViewer.ScrollChanged += OnScrollChanged;
        _host.ScrollViewer.SizeChanged += OnViewportSizeChanged;
    }

    public void ApplyPreferences() => RunOnUi(ApplyPreferencesCore);


    public void RefreshPresentationState() => RunOnUi(RefreshPresentationStateCore);

    public void NotifyPagesChanged() => RunOnUi(SchedulePagesChanged);


    public void ApplyExternalPageLayouts(IReadOnlyList<(string Url, double Top, double Bottom)> layouts)
    {
        _externalPageLayouts = layouts;
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_externalPageLayouts is { Count: > 0 })
                {
                    _tracker.RebuildFromLayouts(_externalPageLayouts);
                }
                else
                {
                    _tracker.Rebuild(_host.PagesPanel);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("reader.ambient", "ApplyExternalPageLayouts failed.", ex);
            }
        });
    }


    public void NotifyChapterReady() => RunOnUi(NotifyChapterReadyCore);

    public string GetCacheDiagnostics()
    {
        var (cached, inFlight, pinned, hits, misses) = _paletteCache.GetStats();
        return $"ambient cache {cached}/{pinned} ready, {inFlight} extracting, +{hits}/-{misses}";
    }


    public void PrimeChapterPalettes(IReadOnlyList<string> pageUrls, CancellationToken chapterCancellation)
    {
        if (_disposed || !IsEnabled())
            return;


        CancelPendingAmbientWork(rotateSession: true);
        StopDebounceTimers();

        var urls = pageUrls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(UserPreferencesService.Instance.EnableDynamicAmbientMotion ? 3 : 10)
            .ToList();

        _displayedPalette = AmbientPalette.Neutral;
        _targetPalette = AmbientPalette.Neutral;
        InitializeScrollTelemetryBaseline(
            SanitizeScrollOffset(_host.ScrollViewer.VerticalOffset),
            SanitizeViewportHeight(_host.ScrollViewer.ViewportHeight));
        _heldThroughFling = false;
        _lastAnchorUrl = urls.Count > 0 ? urls[0] : null;
        ResetPaletteHandoff();
        _pendingPrimedUrls = urls;
        _paletteCache.Clear();
        _paletteCache.SetChapterScope(urls);


        _ambientDirty = true;
        EnsureAmbientFrameLoop();


        if (!string.IsNullOrWhiteSpace(_lastAnchorUrl))
        {
            CommitTextureAnchorIfQuiescent(_lastAnchorUrl);
        }

        var primeCts = CancellationTokenSource.CreateLinkedTokenSource(
            chapterCancellation, _sessionCts!.Token);
        UiCts.CancelAndReplace(ref _chapterPrimeCts, primeCts);
        var token = primeCts.Token;

        var primeTask = Task.Run(async () =>
        {
            using var primeScope = PerfTelemetry.Track("ambient.prime.ms");
            var primeStartedUtc = DateTime.UtcNow;
            try
            {
                var primeUrls = urls.Take(Math.Min(3, urls.Count)).ToArray();
                try
                {
                    await _paletteCache.PrefetchUrlsUrgentAsync(primeUrls, token)
                        .WaitAsync(TimeSpan.FromSeconds(3), token)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    AppLogger.Info("ambient.diag", "PrimeChapterPalettes: prefetch exceeded 3s; applying partial opening palette and settling in background.");
                }

                if (token.IsCancellationRequested || _disposed)
                    return;

                RunOnUi(() =>
                {
                    if (_disposed || token.IsCancellationRequested || !IsEnabled())
                        return;

                    var applied = TryApplyPrimedOpeningPalette(urls);
                    if (!applied)
                        _pendingPrimedUrls = urls;
                    AppLogger.Info("ambient.diag", $"PrimeChapterPalettes: opening palette applied={applied} in {(DateTime.UtcNow - primeStartedUtc).TotalMilliseconds:0}ms.");

                    ScheduleScrollBlend();
                    ScheduleSettledUpdate(force: true);
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Error("reader.ambient", "PrimeChapterPalettes prefetch failed.", ex);
            }
        }, token);
        _ = primeTask.ContinueWith(static t =>
        {
            if (t.IsFaulted)
            {
                AppLogger.Error("reader.ambient", "Prime ambient task faulted.", t.Exception?.GetBaseException());
            }
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    public void ResetSession()
    {
        CancelPendingAmbientWork(rotateSession: true);
        StopDebounceTimers();

        _sideRenderer.SnapToTransparent();

        _tracker.Reset();
        _paletteCache.Clear();
        _displayedPalette = AmbientPalette.Neutral;
        _targetPalette = AmbientPalette.Neutral;
        _lastAnchorUrl = null;
        ResetPaletteHandoff();
        _lastDecisionTelemetryKey = null;
        _lastDecisionTelemetryUtc = DateTime.MinValue;
        Interlocked.Increment(ref _planningGeneration);
        _pendingPrimedUrls = null;
        _lastVignetteOpacity = double.NaN;
        _lastDarkenOpacity = double.NaN;
        _scrollOffset = 0;
        _previousScrollOffset = 0;
        _viewportHeight = 0;
        _scrollVelocity = 0;
        _peakVelocityGesture = 0;
        _scrollDirection = 1;
        _lastScrollSampleUtc = DateTime.MinValue;
        _lastMotionUtc = DateTime.MinValue;
        _lastMaterialScrollUtc = DateTime.MinValue;
        _lastScrollBlendUtc = DateTime.MinValue;
        _scrollBand = AmbientScrollBand.Idle;
        _heldThroughFling = false;
        _scrollBlendPending = false;
        _ambientDirty = false;
        _hasCommittedAmbientVisual = false;
        DetachAmbientFrameLoop();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _disposed = true;
        StopAndDetachDebounceTimers();

        _updateCts?.Cancel();
        _prefetchCts?.Cancel();
        _chapterPrimeCts?.Cancel();

        try
        {
            _host.ScrollViewer.ScrollChanged -= OnScrollChanged;
            _host.ScrollViewer.SizeChanged -= OnViewportSizeChanged;
        }
        catch { }

        DetachTrackerHandlers();
        _tracker.UnsubscribeAll();

        var dispatcher = _host.ScrollViewer.Dispatcher;
        if (!dispatcher.HasShutdownStarted)
        {
            if (dispatcher.CheckAccess())
                DisposeUi();
            else
            {


                try { dispatcher.BeginInvoke(DisposeUi, DispatcherPriority.Normal); }
                catch (TaskCanceledException) { }
                catch (InvalidOperationException) { }
            }
        }


        var update = _updateCts;
        var prefetch = _prefetchCts;
        var prime = _chapterPrimeCts;
        var session = _sessionCts;
        _updateCts = null;
        _prefetchCts = null;
        _chapterPrimeCts = null;
        _sessionCts = null;
        try { session?.Cancel(); } catch { }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000).ConfigureAwait(false);
                try { update?.Dispose(); } catch { }
                try { prefetch?.Dispose(); } catch { }
                try { prime?.Dispose(); } catch { }
                try { session?.Dispose(); } catch { }
            }
            catch { }
        });

        _paletteCache.Dispose();
    }

    private void DisposeUi()
    {
        StopAndDetachDebounceTimers();
        DetachAmbientFrameLoop();
        _sideRenderer.ClearAllAnimations();
        _sideRenderer.Dispose();
    }

    private void CancelPendingAmbientWork(bool rotateSession)
    {
        UiCts.CancelAndClear(ref _updateCts);
        UiCts.CancelAndClear(ref _prefetchCts);
        UiCts.CancelAndClear(ref _chapterPrimeCts);

        if (!rotateSession)
            return;

        UiCts.CancelAndReplace(ref _sessionCts, new CancellationTokenSource());
    }

    private void DetachTrackerHandlers()
    {
        _tracker.LayoutChanged -= OnTrackerLayoutChanged;
        _tracker.PageResized -= OnTrackerPageResized;
    }

    private void StopDebounceTimers()
    {
        _settleTimer?.Stop();
        _scrollThrottleTimer?.Stop();
        _pagesChangedDebounceTimer?.Stop();
        _scrollBlendPending = false;
    }

    private void StopAndDetachDebounceTimers()
    {
        if (_settleTimer is not null)
        {
            _settleTimer.Stop();
            _settleTimer.Tick -= OnSettleTimerTick;
            _settleTimer = null;
        }

        if (_scrollThrottleTimer is not null)
        {
            _scrollThrottleTimer.Stop();
            _scrollThrottleTimer.Tick -= OnScrollThrottleTick;
            _scrollThrottleTimer = null;
        }

        if (_pagesChangedDebounceTimer is not null)
        {
            _pagesChangedDebounceTimer.Stop();
            _pagesChangedDebounceTimer.Tick -= OnPagesChangedDebounceTick;
            _pagesChangedDebounceTimer = null;
        }

        _scrollBlendPending = false;
    }


    private AmbientRenderHost BuildRenderHost(Host host)
    {
        var layerA = CreateSideLayer(
            host.LeftSideA, host.RightSideA,
            host.LeftPrimaryStopA, host.LeftSecondaryStopA, host.LeftAccentStopA, host.LeftEdgeStopA,
            host.RightPrimaryStopA, host.RightSecondaryStopA, host.RightAccentStopA, host.RightEdgeStopA,
            host.LeftGutterFillA, host.RightGutterFillA);

        var layerB = CreateSideLayer(
            host.LeftSideB, host.RightSideB,
            host.LeftPrimaryStopB, host.LeftSecondaryStopB, host.LeftAccentStopB, host.LeftEdgeStopB,
            host.RightPrimaryStopB, host.RightSecondaryStopB, host.RightAccentStopB, host.RightEdgeStopB,
            host.LeftGutterFillB, host.RightGutterFillB);

        return new AmbientRenderHost
        {
            Root = host.StaticBackdrop,
            LayerA = layerA,
            LayerB = layerB,
            VignetteLayer = host.VignetteLayer,
            DarkenLayer = host.DarkenLayer,
            LeftBlobCanvas = host.LeftBlobCanvas,
            RightBlobCanvas = host.RightBlobCanvas,
            IsPresentationActive = host.IsActive,
        };
    }

    // theme-audit-begin: Empty transparent fills. The ambient renderer paints sampled artwork into them.
    private static AmbientSideLayer CreateSideLayer(
        Border left, Border right,
        GradientStop leftOuter, GradientStop leftMid, GradientStop leftInner, GradientStop leftEdge,
        GradientStop rightOuter, GradientStop rightMid, GradientStop rightInner, GradientStop rightEdge,
        Border? leftGutter, Border? rightGutter)
    {
        SolidColorBrush? leftBrush = null;
        SolidColorBrush? rightBrush = null;

        LinearGradientBrush? leftGb = null;
        LinearGradientBrush? rightGb = null;

        if (leftGutter is not null)
        {


            leftBrush = new SolidColorBrush(Colors.Transparent);
            leftGb = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                {
                    new GradientStop(Colors.Transparent, 0),
                    new GradientStop(Colors.Transparent, 0.55),
                    new GradientStop(Colors.Transparent, 1),
                }
            };
            leftGutter.Background = leftGb;
        }
        if (rightGutter is not null)
        {
            rightBrush = new SolidColorBrush(Colors.Transparent);
            rightGb = new LinearGradientBrush
            {
                StartPoint = new Point(1, 0.5),
                EndPoint = new Point(0, 0.5),
                GradientStops =
                {
                    new GradientStop(Colors.Transparent, 0),
                    new GradientStop(Colors.Transparent, 0.55),
                    new GradientStop(Colors.Transparent, 1),
                }
            };
            rightGutter.Background = rightGb;
        }

        if (UserPreferencesService.Instance.EnableHardwareAcceleration)
        {
            try
            {
                RenderOptions.SetBitmapScalingMode(left, BitmapScalingMode.LowQuality);
                RenderOptions.SetBitmapScalingMode(right, BitmapScalingMode.LowQuality);
                RenderOptions.SetCachingHint(left, CachingHint.Cache);
                RenderOptions.SetCachingHint(right, CachingHint.Cache);
                if (leftGutter is not null)
                {
                    RenderOptions.SetCachingHint(leftGutter, CachingHint.Cache);
                }
                if (rightGutter is not null)
                {
                    RenderOptions.SetCachingHint(rightGutter, CachingHint.Cache);
                }
            }
            catch { }
        }

        return new AmbientSideLayer
        {
            LeftSide = left,
            RightSide = right,
            LeftDominant = leftOuter,
            LeftSecondary = leftMid,
            LeftAccent = leftInner,
            LeftEdge = leftEdge,
            RightDominant = rightOuter,
            RightSecondary = rightMid,
            RightAccent = rightInner,
            RightEdge = rightEdge,
            LeftGutter = leftGutter,
            RightGutter = rightGutter,
            LeftGutterBrush = leftBrush,
            RightGutterBrush = rightBrush,
            LeftGutterBrushRef = leftGb,
            RightGutterBrushRef = rightGb,
        };
    }
    // theme-audit-end


    private void ApplyPreferencesCore()
    {
        if (_disposed) return;

        if (!IsEnabled())
        {
            ResetSession();
            FadeDisabled();
            return;
        }

        EnsureBackdropVisible();
        SetOverlayStrength(enabled: true, UserPreferencesService.Instance.AmbientBlurStrength, crossfadeDurationMs: 280);

        if (HasRenderablePalette(_displayedPalette))
        {


            RenderPaletteContinuous(_displayedPalette, blendMs: 0, force: true);
        }
        else
        {
            _displayedPalette = AmbientPalette.Transparent;
            _targetPalette = AmbientPalette.Transparent;
            _sideRenderer.SnapToTransparent();
        }


        _ambientDirty = true;
        EnsureAmbientFrameLoop();

        if (_host.IsActive())
            ScheduleSettledUpdate(force: true);
    }

    private void RefreshPresentationStateCore()
    {
        if (_disposed)
            return;

        _sideRenderer.RefreshPresentationState();
        if (!_host.IsActive())
        {
            DetachAmbientFrameLoop();
        }
    }

    private bool IsEnabled()
    {
        var prefs = UserPreferencesService.Instance;
        return prefs.EnableReaderAmbientMode || prefs.EnableDynamicAmbientMotion;
    }

    private static bool ShouldAnimate()
        => !UserPreferencesService.Instance.ReduceMotion
           && !IsSystemReduceMotion();

    private static bool IsSystemReduceMotion()
    {
        try { return !SystemParameters.ClientAreaAnimation; }
        catch { return false; }
    }

    private void EnsureBackdropVisible()
    {
        if (_host.StaticBackdrop.Visibility != Visibility.Visible)
            _host.StaticBackdrop.Visibility = Visibility.Visible;
    }

    private static bool HasRenderablePalette(AmbientPalette palette)
        => !palette.Equals(AmbientPalette.Transparent);

    internal void CompleteExitFade()
    {
        ResetSession();
        FadeDisabled();
    }

    private void FadeDisabled()
    {


        _sideRenderer.SnapToTransparent();
        SnapOverlayOpacitiesToDisabled();
        _hasCommittedAmbientVisual = false;
        _displayedPalette = AmbientPalette.Transparent;
        ResetPaletteHandoff();
    }

    private void SnapOverlayOpacitiesToDisabled()
    {
        var v = _host.VignetteLayer;
        var d = _host.DarkenLayer;
        v.BeginAnimation(UIElement.OpacityProperty, null);
        d.BeginAnimation(UIElement.OpacityProperty, null);
        v.Opacity = DisabledVignetteOpacity;
        d.Opacity = DisabledDarkenOpacity;
        _lastVignetteOpacity = DisabledVignetteOpacity;
        _lastDarkenOpacity = DisabledDarkenOpacity;
    }

    private void SetOverlayStrength(bool enabled, double blurStrength = 95.0, int crossfadeDurationMs = 280)
    {

        double blurFactor = Math.Clamp(blurStrength / 95.0, 0.6, 1.3);
        var vignetteOpacity = enabled ? AmbientVignetteOpacity * blurFactor : DisabledVignetteOpacity;
        var darkenOpacity = enabled ? AmbientDarkenOpacity * blurFactor : DisabledDarkenOpacity;

        if (Math.Abs(vignetteOpacity - _lastVignetteOpacity) < 0.001
            && Math.Abs(darkenOpacity - _lastDarkenOpacity) < 0.001)
            return;

        _lastVignetteOpacity = vignetteOpacity;
        _lastDarkenOpacity = darkenOpacity;

        if (!enabled)
        {

            _host.VignetteLayer.BeginAnimation(UIElement.OpacityProperty, null);
            _host.DarkenLayer.BeginAnimation(UIElement.OpacityProperty, null);
            _host.VignetteLayer.Opacity = vignetteOpacity;
            _host.DarkenLayer.Opacity = darkenOpacity;
            return;
        }


        int overlayDur = Math.Max(crossfadeDurationMs, MinOverlayAnimMs);
        AnimateOverlayOpacity(_host.VignetteLayer, vignetteOpacity, overlayDur);
        AnimateOverlayOpacity(_host.DarkenLayer, darkenOpacity, overlayDur);
    }

    private static void AnimateOverlayOpacity(UIElement layer, double to, int durationMs)
    {
        var current = (double)layer.GetValue(UIElement.OpacityProperty);
        if (!double.IsFinite(current))
            current = 0.0;
        else
            current = Math.Clamp(current, 0.0, 1.0);

        if (durationMs <= 0 || Math.Abs(current - to) < 0.005)
        {
            layer.BeginAnimation(UIElement.OpacityProperty, null);
            layer.Opacity = to;
            return;
        }

        int animDur = Math.Max(durationMs, MinOverlayAnimMs);
        var anim = new DoubleAnimation(current, to, TimeSpan.FromMilliseconds(animDur))
        {
            EasingFunction = SpringEase.Shared,
            FillBehavior = FillBehavior.HoldEnd,
        };
        anim.Completed += (_, _) =>
        {
            try
            {
                layer.Opacity = to;
                layer.BeginAnimation(UIElement.OpacityProperty, null);
            }
            catch { }
        };
        layer.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }


    private void NotifyChapterReadyCore()
    {
        if (_disposed || !IsEnabled() || !_host.IsActive())
            return;

        EnsureBackdropVisible();
        _tracker.Invalidate();
        var chapterOffset = SanitizeScrollOffset(_host.ScrollViewer.VerticalOffset);
        var chapterViewport = SanitizeViewportHeight(_host.ScrollViewer.ViewportHeight);
        _scrollOffset = chapterOffset;
        _viewportHeight = chapterViewport;
        if (_lastScrollSampleUtc == DateTime.MinValue)
        {


            InitializeScrollTelemetryBaseline(chapterOffset, chapterViewport);
        }
        RebuildTrackerPreferringStrip();

        if (_pendingPrimedUrls is { Count: > 0 })
        {
            if (!TryApplyPrimedOpeningPalette(_pendingPrimedUrls))
            {
                if (!_displayedPalette.Equals(AmbientPalette.Transparent))
                    RenderPaletteContinuous(_displayedPalette, blendMs: 0);
                ScheduleScrollBlend();
            }

            _pendingPrimedUrls = null;
        }
        else
        {
            if (!_displayedPalette.Equals(AmbientPalette.Transparent))
                RenderPaletteContinuous(_displayedPalette, blendMs: 0);
            ScheduleScrollBlend();
        }

        _ambientDirty = true;
        EnsureAmbientFrameLoop();
        ScheduleSettledUpdate(force: true);
    }

    private bool TryApplyPrimedOpeningPalette(IReadOnlyList<string> primedUrls)
    {
        try
        {
            if (_disposed || !IsEnabled() || primedUrls.Count == 0)
                return false;

            if (!_host.IsActive())
                return false;

            EnsureBackdropVisible();
            EnsureTrackerValidPreferringStrip();
            _scrollOffset = SanitizeScrollOffset(_host.ScrollViewer.VerticalOffset);
            _viewportHeight = SanitizeViewportHeight(_host.ScrollViewer.ViewportHeight);

            if (_tracker.IsValid && _viewportHeight > 0)
            {
                var regions = _tracker.GetVisibleRegions(_scrollOffset, _viewportHeight);
                if (regions.Count > 0)
                {
                    var tracking = _tracker.EvaluateReadingState(
                        regions, _lastAnchorUrl, _scrollDirection, _scrollOffset, _viewportHeight);
                    var currentRegion = regions.FirstOrDefault(
                        r => string.Equals(r.PageUrl, tracking.CurrentUrl, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(tracking.CurrentUrl)
                        && _paletteCache.TryGetRegionPalette(currentRegion, out var palette))
                    {
                        _lastAnchorUrl = tracking.CurrentUrl;
                        SetPaletteTarget(
                            AmbientPalette.MakeSymmetric(palette),
                            tracking.CurrentUrl);
                        CommitTextureAnchorIfQuiescent(tracking.CurrentUrl);
                        return true;
                    }
                }
            }

            foreach (var url in primedUrls)
            {
                if (string.IsNullOrWhiteSpace(url) || !_paletteCache.TryGetPagePalette(url, out var palette))
                    continue;

                _lastAnchorUrl = url;
                SetPaletteTarget(
                    AmbientPalette.MakeSymmetric(palette),
                    url);
                CommitTextureAnchorIfQuiescent(url);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "TryApplyPrimedOpeningPalette failed.", ex);
            return false;
        }
    }

    private void SchedulePagesChanged()
    {
        if (_disposed || !IsEnabled() || !_host.IsActive())
            return;

        if (_pagesChangedDebounceTimer is null)
        {
            _pagesChangedDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(PagesChangedDebounceMs),
            };
            _pagesChangedDebounceTimer.Tick += OnPagesChangedDebounceTick;
        }

        _pagesChangedDebounceTimer.Stop();
        _pagesChangedDebounceTimer.Start();
    }

    private void OnPagesChangedDebounceTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        try
        {
            _pagesChangedDebounceTimer?.Stop();
            NotifyPagesChangedCore();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "OnPagesChangedDebounceTick failed.", ex);
        }
    }

    private void NotifyPagesChangedCore()
    {
        try
        {
            if (_disposed || !IsEnabled() || !_host.IsActive())
                return;


            _tracker.Invalidate();

            try
            {
                _scrollOffset = SanitizeScrollOffset(_host.ScrollViewer?.VerticalOffset ?? 0);
                _viewportHeight = SanitizeViewportHeight(_host.ScrollViewer?.ViewportHeight ?? 0);
            }
            catch { _viewportHeight = 0; }

            try { RebuildTrackerPreferringStrip(); } catch (Exception ex) { AppLogger.Error("reader.ambient", "Tracker Rebuild failed during pages change.", ex); return; }

            var sinceMotion = (DateTime.UtcNow - _lastMotionUtc).TotalMilliseconds;
            if (sinceMotion < 350 && SanitizeScrollVelocity(_scrollVelocity) > 120)
                return;

            QueueChapterContinuationPrefetch();
            ScheduleScrollBlend();
            ScheduleSettledUpdate(force: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "NotifyPagesChangedCore failed.", ex);
        }
    }

    private void OnTrackerLayoutChanged()
    {
        try
        {
            if (_disposed || !IsEnabled() || !_host.IsActive())
                return;

            if (IsAmbientGestureActive())
            {
                return;
            }

            ScheduleScrollBlend();
            ScheduleSettledUpdate(force: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "OnTrackerLayoutChanged failed.", ex);
        }
    }

    private void OnTrackerPageResized(string url)
    {
        if (_disposed || !IsEnabled() || !_host.IsActive()) return;
        if (IsAmbientGestureActive()) return;

        ScheduleScrollBlend();
        ScheduleSettledUpdate(force: false);
    }

    private void RebuildTrackerPreferringStrip()
    {
        if (_externalPageLayouts is { Count: > 0 })
        {
            _tracker.RebuildFromLayouts(_externalPageLayouts);
            return;
        }

        _tracker.Rebuild(_host.PagesPanel);
    }

    private void EnsureTrackerValidPreferringStrip()
    {
        if (_tracker.IsValid) return;
        
        _tracker.LayoutChanged -= OnTrackerLayoutChanged;
        try
        {
            if (_externalPageLayouts is { Count: > 0 })
            {
                _tracker.RebuildFromLayouts(_externalPageLayouts);
                return;
            }

            try { _tracker.EnsureValid(_host.PagesPanel); }
            catch { _tracker.Invalidate(); }
        }
        finally
        {
            _tracker.LayoutChanged += OnTrackerLayoutChanged;
        }
    }


    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        try
        {
            if (_disposed || !IsEnabled() || !_host.IsActive())
                return;

            _scrollOffset = SanitizeScrollOffset(e.VerticalOffset);
            _viewportHeight = SanitizeViewportHeight(e.ViewportHeight);
            var hasMaterialScroll = Math.Abs(e.VerticalChange) > MaterialScrollDeltaThreshold;

            if (hasMaterialScroll)
            {
                var now = DateTime.UtcNow;
                _lastMotionUtc = now;
                _lastMaterialScrollUtc = now;
                UpdateScrollTelemetry(_scrollOffset);
                _paletteTransitionPausedByGesture |= _ambientDirty;

                // Cancelling settle work on every pixel allocates and aborts on the UI thread.
                if ((now - _lastPlanningCancelUtc).TotalMilliseconds >= 250)
                {
                    _lastPlanningCancelUtc = now;
                    Interlocked.Increment(ref _planningGeneration);
                    UiCts.CancelAndClear(ref _updateCts);
                }

                _sideRenderer.SetPanelTextureTransitionPaused(true);
            }
            else
            {
                _previousScrollOffset = _scrollOffset;
                _lastScrollSampleUtc = DateTime.UtcNow;

                _sideRenderer.SetScrollOffset(_scrollOffset, _scrollVelocity * _scrollDirection);
                return;
            }
            _sideRenderer.SetScrollOffset(_scrollOffset, _scrollVelocity * _scrollDirection);

            ScheduleScrollBlend();

            // Image extracts wait until the gesture slows. Cached colours still blend live.
            if (_scrollBand <= AmbientScrollBand.Reading)
                QueueBackgroundPrefetch();

            ScheduleSettledUpdate(force: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "OnScrollChanged failed.", ex);
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        try
        {
            if (_disposed || (!e.HeightChanged && !e.WidthChanged))
                return;

            _viewportHeight = SanitizeViewportHeight(_host.ScrollViewer.ViewportHeight);
            _tracker.Invalidate();
            ScheduleSettledUpdate(force: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "OnViewportSizeChanged failed.", ex);
        }
    }

    private void UpdateScrollTelemetry(double offset)
    {
        offset = SanitizeScrollOffset(offset);
        var now = DateTime.UtcNow;
        if (_lastScrollSampleUtc != DateTime.MinValue)
        {
            var elapsed = (now - _lastScrollSampleUtc).TotalSeconds;
            if (elapsed > 0.001 && elapsed < 2.0)
            {
                var delta = offset - _previousScrollOffset;
                if (double.IsFinite(delta))
                {
                    var inst = Math.Min(SanitizeScrollVelocity(Math.Abs(delta / elapsed)), VelocityClamp);
                    var a = inst > _scrollVelocity ? VelocityEmaUp : VelocityEmaDown;
                    _scrollVelocity = double.IsNaN(_scrollVelocity) ? inst : (_scrollVelocity * (1.0 - a)) + (inst * a);
                    if (_scrollVelocity > _peakVelocityGesture)
                        _peakVelocityGesture = _scrollVelocity;
                    _scrollDirection = delta > 0.5 ? 1 : delta < -0.5 ? -1 : _scrollDirection;
                    UpdateScrollBand();
                }
            }
        }

        _previousScrollOffset = offset;
        _lastScrollSampleUtc = now;
    }

    private void InitializeScrollTelemetryBaseline(double offset, double viewportHeight)
    {
        _scrollOffset = SanitizeScrollOffset(offset);
        _previousScrollOffset = _scrollOffset;
        _viewportHeight = SanitizeViewportHeight(viewportHeight);
        _scrollVelocity = 0;
        _peakVelocityGesture = 0;
        _scrollDirection = 1;
        _scrollBand = AmbientScrollBand.Idle;
        _lastScrollSampleUtc = DateTime.UtcNow;
        _lastMotionUtc = DateTime.MinValue;
        _lastMaterialScrollUtc = DateTime.MinValue;
        _lastScrollBlendUtc = DateTime.MinValue;
    }

    private void UpdateScrollBand()
    {
        var previousBand = _scrollBand;
        var v = _scrollVelocity;
        _scrollBand = _scrollBand switch
        {
            AmbientScrollBand.Warp => v < 2800 ? AmbientScrollBand.Fling : AmbientScrollBand.Warp,
            AmbientScrollBand.Fling => v >= 3200 ? AmbientScrollBand.Warp
                : v < 1250 ? AmbientScrollBand.Fast : AmbientScrollBand.Fling,
            AmbientScrollBand.Fast => v >= 1400 ? AmbientScrollBand.Fling
                : v < 500 ? AmbientScrollBand.Cruise : AmbientScrollBand.Fast,
            AmbientScrollBand.Cruise => v >= 550 ? AmbientScrollBand.Fast
                : v < 160 ? AmbientScrollBand.Reading : AmbientScrollBand.Cruise,
            AmbientScrollBand.Reading => v >= 180 ? AmbientScrollBand.Cruise
                : v < 35 ? AmbientScrollBand.Idle : AmbientScrollBand.Reading,
            _ => v >= 3200 ? AmbientScrollBand.Warp
                : v >= 1400 ? AmbientScrollBand.Fling
                : v >= 550 ? AmbientScrollBand.Fast
                : v >= 180 ? AmbientScrollBand.Cruise
                : v >= 40 ? AmbientScrollBand.Reading
                : AmbientScrollBand.Idle,
        };

        if (_scrollBand >= AmbientScrollBand.Fast)
            _heldThroughFling = true;

        if (previousBand > AmbientScrollBand.Reading && _scrollBand <= AmbientScrollBand.Reading)
        {
            ScheduleSettledUpdate(force: true);
        }
    }

    private static int GetBandThrottleMs(AmbientScrollBand band) => band switch
    {
        AmbientScrollBand.Reading => 72,
        AmbientScrollBand.Cruise => 96,
        AmbientScrollBand.Fast => 110,
        AmbientScrollBand.Fling => 140,
        AmbientScrollBand.Warp => 180,
        _ => 56,
    };

    private int GetSettleDebounceMs()
    {
        var t = Math.Clamp((_peakVelocityGesture - 120) / 2800.0, 0, 1);
        return (int)(SettleDebounceMsMin + (t * (SettleDebounceMsMax - SettleDebounceMsMin)));
    }

    private bool IsActivelyScrolling()
    {
        if (SmoothScroll.IsAnimating(_host.ScrollViewer) && _scrollBand >= AmbientScrollBand.Cruise)
            return true;

        var sinceMotion = (DateTime.UtcNow - _lastMotionUtc).TotalMilliseconds;
        if (sinceMotion < ActiveScrollMotionMs)
            return true;

        return false;
    }

    private bool IsDynamicTextureGestureActive()
        => IsDynamicTextureGestureActive(DateTime.UtcNow);

    private bool IsDynamicTextureGestureActive(DateTime utcNow)
    {
        if (!UserPreferencesService.Instance.EnableDynamicAmbientMotion)
            return false;

        if (SmoothScroll.IsAnimating(_host.ScrollViewer))
            return true;

        var sinceMaterialScroll = (utcNow - _lastMaterialScrollUtc).TotalMilliseconds;
        return sinceMaterialScroll >= 0 && sinceMaterialScroll < TextureTransitionQuietMs;
    }

    private bool IsAmbientGestureActive()
        => IsActivelyScrolling() || IsDynamicTextureGestureActive();

    private static double SanitizeScrollOffset(double offset)
        => double.IsNaN(offset) || double.IsInfinity(offset) || offset < 0 ? 0 : offset;

    private double SanitizeViewportHeight(double viewportHeight)
    {
        if (double.IsFinite(viewportHeight) && viewportHeight > 0)
            return viewportHeight;

        try
        {
            var actual = _host.ScrollViewer?.ActualHeight ?? 0;
            if (double.IsFinite(actual) && actual > 0)
                return actual;
        }
        catch { }

        return 900;
    }

    private static double SanitizeScrollVelocity(double velocity)
        => double.IsNaN(velocity) || double.IsInfinity(velocity) || velocity < 0 ? 0 : velocity;


    private void ScheduleScrollBlend()
    {
        if (_disposed || !_host.IsActive() || !IsEnabled())
            return;

        _scrollBlendPending = true;
        var throttleMs = GetBandThrottleMs(_scrollBand);

        if (_scrollThrottleTimer is null)
        {
            _scrollThrottleTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(throttleMs),
            };
            _scrollThrottleTimer.Tick += OnScrollThrottleTick;
        }

        // Never blend inside the scroll handler. A running timer keeps its cadence.
        if (_scrollThrottleTimer.IsEnabled)
            return;

        _scrollThrottleTimer.Interval = TimeSpan.FromMilliseconds(throttleMs);
        _scrollThrottleTimer.Start();
    }

    private void OnScrollThrottleTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        try
        {
            _scrollThrottleTimer?.Stop();
            if (!_scrollBlendPending) return;
            ApplyScrollBlendSync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "OnScrollThrottleTick failed.", ex);
        }
    }

    private void ApplyScrollBlendSync()
    {
        using var scrollBlendScope = PerfTelemetry.Track("ambient.scrollblend.ms");
        try
        {
            if (_disposed || !_host.IsActive() || !IsEnabled())
                return;


            var dynamicGlide = UserPreferencesService.Instance.EnableDynamicAmbientMotion && ShouldAnimate();

            if (dynamicGlide)
                _heldThroughFling = true;

            if (!_tracker.IsValid)
            {
                if (_scrollBand >= AmbientScrollBand.Fast)
                    return;

                EnsureTrackerValidPreferringStrip();
            }

            if (!_tracker.IsValid || _viewportHeight <= 0)
                return;


            var regions = _tracker.GetVisibleRegions(_scrollOffset, _viewportHeight);
            if (regions.Count == 0)
                return;

            var tracking = _tracker.EvaluateReadingState(
                regions, _lastAnchorUrl, _scrollDirection, _scrollOffset, _viewportHeight);
            if (string.IsNullOrWhiteSpace(tracking.CurrentUrl))
                return;

            var hasCurrentPalette = _paletteCache.TryGetPagePalette(tracking.CurrentUrl, out _);
            if (hasCurrentPalette)
                _lastAnchorUrl = tracking.CurrentUrl;

            // Colour of what is on screen now: visible slices blended by area.
            var current = AmbientPaletteBlender.BlendFromCache(
                regions, _tracker, _paletteCache, _scrollDirection,
                _lastAnchorUrl, _displayedPalette, _scrollOffset, _viewportHeight).Palette;
            if (dynamicGlide)
            {
                // The frame loop eases toward this target; stepping here jumped the side colour by a whole throttle interval.
                _targetPalette = AmbientPalette.MakeSymmetric(current);
                _ambientDirty = true;
                EnsureAmbientFrameLoop();
                _lastScrollBlendUtc = DateTime.UtcNow;
                return;
            }

            var next = _paletteCache.TryGetPagePalette(tracking.NextUrl, out var nextPalette)
                ? AmbientPalette.MakeSymmetric(nextPalette)
                : current;
            var plan = AmbientTransitionPlanner.Create(
                tracking, _displayedPalette, current, next, _viewportHeight, _scrollVelocity);


            var hasActiveUnpausedSettleTransition = _ambientDirty
                && !_paletteTransitionPausedByGesture
                && !IsAmbientGestureActive();
            var scrollBlendDistance = hasCurrentPalette && !hasActiveUnpausedSettleTransition
                ? AmbientColorEngine.OklabPaletteDistance(_displayedPalette, current)
                : 0;
            if (scrollBlendDistance >= 0.4)
            {
                var elapsedSeconds = _lastScrollBlendUtc == DateTime.MinValue
                    ? 0.08
                    : (DateTime.UtcNow - _lastScrollBlendUtc).TotalSeconds;
                var pull = AmbientColorEngine.CappedGlidePull(
                    elapsedSeconds,
                    scrollBlendDistance);
                _displayedPalette = AmbientPalette.MakeSymmetric(
                    AmbientColorEngine.InterpolatePaletteOklab(_displayedPalette, current, pull));
                RenderPaletteContinuous(_displayedPalette, blendMs: 0, pageUrl: tracking.CurrentUrl);
            }

            RecordTrackingDecisionIfNeeded(tracking, plan);
            _lastScrollBlendUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "ApplyScrollBlendSync failed.", ex);
        }
        finally
        {
            _scrollBlendPending = false;
        }
    }

    private void EnsureAmbientFrameLoop()
    {
        if (_ambientFrameLoopAttached || _disposed)
            return;
        AmbientFrameTicker.Subscribe(OnAmbientFrame);
        _ambientFrameLoopAttached = true;
        _lastFrameUtc = DateTime.UtcNow;
    }

    private void DetachAmbientFrameLoop()
    {
        if (!_ambientFrameLoopAttached)
            return;
        AmbientFrameTicker.Unsubscribe(OnAmbientFrame);
        _ambientFrameLoopAttached = false;
    }

    private void OnAmbientFrame(object? sender, EventArgs e)
    {
        double? renderDt = null;
        if (e is RenderingEventArgs renderingEventArgs)
        {
            if (renderingEventArgs.RenderingTime == _lastAmbientRenderingTime)
                return;

            if (_lastAmbientRenderingTime != TimeSpan.MinValue)
            {
                var renderDelta = (renderingEventArgs.RenderingTime - _lastAmbientRenderingTime).TotalSeconds;
                if (double.IsFinite(renderDelta) && renderDelta > 0.0)
                    renderDt = Math.Clamp(renderDelta, 0.001, 0.05);
            }

            _lastAmbientRenderingTime = renderingEventArgs.RenderingTime;
        }

        if (_disposed || !_host.IsActive() || !IsEnabled())
        {
            DetachAmbientFrameLoop();
            return;
        }

        var now = DateTime.UtcNow;
        var rawDt = _lastFrameUtc == DateTime.MinValue
            ? 0.016
            : Math.Max(0.001, (now - _lastFrameUtc).TotalSeconds);
        var dt = Math.Clamp(rawDt, 0.001, 0.05);
        _lastFrameUtc = now;

        if ((now - _lastScrollSampleUtc).TotalMilliseconds > 80)
        {
            _scrollVelocity *= Math.Exp(-(renderDt ?? dt) / 0.18);
            UpdateScrollBand();
        }

        if (!_ambientDirty)
        {
            DetachAmbientFrameLoop();
            return;
        }

        if (IsAmbientGestureActive() || _paletteTransitionPausedByGesture)
        {
            if (UserPreferencesService.Instance.EnableDynamicAmbientMotion && ShouldAnimate())
            {
                EaseDisplayedTowardTarget(dt);
            }
            else if (_paletteTransitionStartedUtc != DateTime.MinValue)
            {
                _paletteTransitionStartedUtc = _paletteTransitionStartedUtc.AddSeconds(rawDt);
            }
            return;
        }

        if (_paletteTransitionStartedUtc != DateTime.MinValue && rawDt > dt)
        {
            _paletteTransitionStartedUtc = _paletteTransitionStartedUtc.AddSeconds(rawDt - dt);
        }

        var durationMs = _paletteTransitionDurationMs;
        var elapsedMs = _paletteTransitionStartedUtc == DateTime.MinValue
            ? durationMs
            : Math.Max(0, (now - _paletteTransitionStartedUtc).TotalMilliseconds);
        var progress = durationMs <= 0
            ? 1.0
            : Math.Clamp(elapsedMs / durationMs, 0.0, 1.0);

        if (!(UserPreferencesService.Instance.EnableDynamicAmbientMotion && ShouldAnimate())
            && progress >= 0.5
            && _textureCommitAttemptedForGeneration != _paletteHandoffGeneration)
        {
            _textureCommitAttemptedForGeneration = _paletteHandoffGeneration;
            TryCommitTextureAnchorIfReady();
        }

        if (UserPreferencesService.Instance.EnableDynamicAmbientMotion && ShouldAnimate())
        {
            var targetOklab = AmbientColorEngine.ToOklabPalette(_targetPalette);
            if (!_settleSpringActive)
            {
                _settleDisplayedOklab = AmbientColorEngine.ToOklabPalette(_displayedPalette);
                _settleVelocity = default;
                _settleSpringActive = true;
            }

            var remaining = AmbientColorEngine.OklabPaletteDistance(_settleDisplayedOklab, targetOklab);
            if (remaining < 0.05)
            {
                _displayedPalette = _targetPalette;
                ResetSettleSpring();
                _sideRenderer.SetFluidGlideTarget(_displayedPalette);
                _ambientDirty = false;
                TryCommitTextureAnchorIfReady();
                DetachAmbientFrameLoop();
                return;
            }

            _settleDisplayedOklab = AmbientColorEngine.SpringStepOklabPalette(
                _settleDisplayedOklab,
                targetOklab,
                ref _settleVelocity,
                AmbientColorEngine.SettleColorOmega,
                dt);
            _displayedPalette = AmbientPalette.MakeSymmetric(
                AmbientColorEngine.ToAmbientPalette(_settleDisplayedOklab));
            _sideRenderer.SetFluidGlideTarget(_displayedPalette);
            return;
        }

        if (!ShouldAnimate() || progress >= 1.0)
        {
            var targetOklab = AmbientColorEngine.ToOklabPalette(_targetPalette);
            if (!ShouldAnimate())
            {
                _displayedPalette = _targetPalette;
                ResetSettleSpring();
                RenderPaletteContinuous(_displayedPalette, blendMs: 0, force: true);
                _ambientDirty = false;
                TryCommitTextureAnchorIfReady();
                DetachAmbientFrameLoop();
                return;
            }

            if (!_settleSpringActive)
            {
                _settleDisplayedOklab = AmbientColorEngine.ToOklabPalette(_displayedPalette);
                _settleVelocity = default;
                _settleSpringActive = true;
            }

            var remaining = AmbientColorEngine.OklabPaletteDistance(_settleDisplayedOklab, targetOklab);
            if (remaining < 0.05)
            {
                _displayedPalette = _targetPalette;
                ResetSettleSpring();
                RenderPaletteContinuous(_displayedPalette, blendMs: 0, force: true);
                _ambientDirty = false;
                TryCommitTextureAnchorIfReady();
                DetachAmbientFrameLoop();
                return;
            }

            _settleDisplayedOklab = AmbientColorEngine.SpringStepOklabPalette(
                _settleDisplayedOklab,
                targetOklab,
                ref _settleVelocity,
                AmbientColorEngine.SettleColorOmega,
                dt);
            _displayedPalette = AmbientPalette.MakeSymmetric(
                AmbientColorEngine.ToAmbientPalette(_settleDisplayedOklab));
            RenderPaletteContinuous(_displayedPalette, blendMs: 0);
            return;
        }

        ResetSettleSpring();
        var eased = SpringEase.Evaluate(progress, 4.0);
        var nextDisplay = AmbientColorEngine.InterpolatePaletteOklab(
            _paletteTransitionStart,
            _targetPalette,
            eased);

        _displayedPalette = nextDisplay;
        RenderPaletteContinuous(nextDisplay, blendMs: 0);
    }

    private void EaseDisplayedTowardTarget(double elapsedSeconds)
    {
        var distance = AmbientColorEngine.OklabPaletteDistance(_displayedPalette, _targetPalette);
        var pull = AmbientColorEngine.CappedGlidePull(elapsedSeconds, distance);
        if (pull <= 0.0)
            return;

        _displayedPalette = AmbientPalette.MakeSymmetric(
            AmbientColorEngine.InterpolatePaletteOklab(_displayedPalette, _targetPalette, pull));
        ResetSettleSpring();
        _sideRenderer.SetFluidGlideTarget(_displayedPalette);
    }

    private void ResetSettleSpring()
    {
        _settleSpringActive = false;
        _settleVelocity = default;
    }


    private void ScheduleSettledUpdate(bool force)
    {
        if (_disposed || !_host.IsActive()) return;

        if (!IsEnabled())
        {
            ApplyPreferencesCore();
            return;
        }

        if (_settleTimer is null)
        {
            _settleTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(SettleDebounceMsMin),
            };
            _settleTimer.Tick += OnSettleTimerTick;
        }

        _settleTimer.Interval = TimeSpan.FromMilliseconds(GetSettleDebounceMs());

        if (force && !IsAmbientGestureActive())
        {
            _settleTimer.Stop();
            _ = UpdateAmbientAsync();
            return;
        }

        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private void OnSettleTimerTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        try
        {
            _settleTimer?.Stop();
            _ = UpdateAmbientAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "OnSettleTimerTick failed.", ex);
        }
    }

    private async Task UpdateAmbientAsync()
    {
        using var updateScope = PerfTelemetry.Track("ambient.update.ms");
        if (_disposed || !_host.IsActive() || !IsEnabled())
        {
            if (!IsEnabled()) RunOnUi(ApplyPreferencesCore);
            return;
        }

        if (IsAmbientGestureActive())
        {
            ScheduleSettledUpdate(force: false);
            return;
        }

        try
        {
            EnsureTrackerValidPreferringStrip();
            if (!_tracker.IsValid || _viewportHeight <= 0)
                return;

            var regions = _tracker.GetVisibleRegions(_scrollOffset, _viewportHeight);
            if (regions.Count == 0)
                return;

            var tracking = _tracker.EvaluateReadingState(
                regions, _lastAnchorUrl, _scrollDirection, _scrollOffset, _viewportHeight);
            if (tracking.CurrentUrl is null)
                return;

            var generation = Interlocked.Increment(ref _planningGeneration);
            var updateCts = new CancellationTokenSource();
            UiCts.CancelAndReplace(ref _updateCts, updateCts);
            var token = updateCts.Token;

            if (_disposed || token.IsCancellationRequested || !_host.IsActive())
                return;


            var ensureTargets = new List<string>(3) { tracking.CurrentUrl };
            foreach (var url in new[] { tracking.NextUrl, tracking.NextNextUrl })
            {
                if (!string.IsNullOrWhiteSpace(url) && !ensureTargets.Contains(url, StringComparer.OrdinalIgnoreCase))
                    ensureTargets.Add(url);
            }

            foreach (var url in ensureTargets)
            {
                if (token.IsCancellationRequested || _disposed)
                    return;
                if (!_paletteCache.HasPage(url))
                {
                    try
                    {
                        await _paletteCache.EnsurePageAsync(url, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        AppLogger.Error("reader.ambient", $"Settle EnsurePageAsync failed for {url}.", ex);
                    }
                }
            }

            if (token.IsCancellationRequested || _disposed)
                return;


            await _host.ScrollViewer.Dispatcher.InvokeAsync(
                () =>
                {
                    if (_disposed || token.IsCancellationRequested || generation != _planningGeneration) return;
                    if (!_host.IsActive() || IsAmbientGestureActive()) return;

                    EnsureTrackerValidPreferringStrip();
                    if (!_tracker.IsValid || _viewportHeight <= 0)
                        return;

                    var freshRegions = _tracker.GetVisibleRegions(_scrollOffset, _viewportHeight);
                    if (freshRegions.Count == 0)
                        return;

                    var freshTracking = _tracker.EvaluateReadingState(
                        freshRegions, _lastAnchorUrl, _scrollDirection, _scrollOffset, _viewportHeight);
                    if (freshTracking.CurrentUrl is null)
                        return;

                    // Settle on the blended colour of the visible slices, anchored to the panel that owns the reading position.
                    var blend = AmbientPaletteBlender.BlendFromCache(
                        freshRegions, _tracker, _paletteCache, _scrollDirection,
                        _lastAnchorUrl, _displayedPalette, _scrollOffset, _viewportHeight);
                    var current = blend.Palette;
                    var hasCurrentPalette = freshRegions.Any(
                        r => _paletteCache.TryGetRegionPalette(r, out _));
                    var next = _paletteCache.TryGetPagePalette(freshTracking.NextUrl, out var nextPalette)
                        ? AmbientPalette.MakeSymmetric(nextPalette)
                        : current;
                    var plan = AmbientTransitionPlanner.Create(
                        freshTracking, _displayedPalette, current, next, _viewportHeight, _scrollVelocity);
                    var resolvedAnchor = blend.ResolvedAnchorUrl ?? freshTracking.CurrentUrl;
                    var now = DateTime.UtcNow;

                    if (!_heldThroughFling
                        && _hasCommittedAmbientVisual
                        && AmbientColorEngine.PaletteDistance(_displayedPalette, current) < 10
                        && string.Equals(resolvedAnchor, _targetPaletteAnchorUrl, StringComparison.OrdinalIgnoreCase)
                        && (now - _lastUpdateUtc).TotalMilliseconds < 400)
                    {
                        _peakVelocityGesture = 0;
                        ResumePaletteTransitionIfNeeded();
                        CommitTextureAnchorIfQuiescent(resolvedAnchor);
                        return;
                    }

                    if (hasCurrentPalette)
                    {
                        _lastAnchorUrl = resolvedAnchor;
                        if (!SetPaletteTarget(current, resolvedAnchor))
                            ResumePaletteTransitionIfNeeded();
                        CommitTextureAnchorIfQuiescent(resolvedAnchor);
                    }
                    _lastUpdateUtc = now;
                    _scrollBand = AmbientScrollBand.Idle;
                    _heldThroughFling = false;
                    _peakVelocityGesture = 0;
                    RecordTrackingDecisionIfNeeded(freshTracking, plan);
                },
                DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "UpdateAmbientAsync failed.", ex);
        }
        finally
        {
            RunOnUi(ResumeTextureTransitionAfterQuietSettle);
        }
    }

    private void QueueBackgroundPrefetch()
    {
        try
        {
            if (_disposed || _sessionCts?.IsCancellationRequested == true)
                return;

            if (SmoothScroll.IsAnimating(_host.ScrollViewer) || IsAmbientGestureActive())
                return;

            var sincePrefetch = (DateTime.UtcNow - _lastPrefetchUtc).TotalMilliseconds;
            if (sincePrefetch < Math.Max(180, PrefetchThrottleMs))
                return;
            _lastPrefetchUtc = DateTime.UtcNow;

            EnsureTrackerValidPreferringStrip();
            if (!_tracker.IsValid || _viewportHeight <= 0)
                return;

            var regions = _tracker.GetVisibleRegions(_scrollOffset, _viewportHeight);
            var decision = _tracker.EvaluateReadingState(regions, _lastAnchorUrl, _scrollDirection, _scrollOffset, _viewportHeight);
            var anchor = decision.CurrentUrl ?? _lastAnchorUrl;
            if (string.IsNullOrWhiteSpace(anchor))
                return;

            var prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts!.Token);
            UiCts.CancelAndReplace(ref _prefetchCts, prefetchCts);
            var token = prefetchCts.Token;
            _paletteCache.PrefetchAhead(anchor, _tracker.OrderedUrls, decision.Direction, token);

            var visibleTargets = new List<string>(MaxVisiblePrefetchBatch);
            foreach (var region in regions)
            {
                if (string.IsNullOrWhiteSpace(region.PageUrl)
                    || _paletteCache.HasPage(region.PageUrl)
                    || _paletteCache.IsPageInFlight(region.PageUrl))
                    continue;

                visibleTargets.Add(region.PageUrl);
                if (visibleTargets.Count >= MaxVisiblePrefetchBatch)
                    break;
            }

            if (visibleTargets.Count == 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    var completed = new List<string>(visibleTargets.Count);
                    foreach (var url in visibleTargets)
                    {
                        if (token.IsCancellationRequested || _disposed)
                            return;

                        await _paletteCache.EnsurePageAsync(url, token).ConfigureAwait(false);
                        completed.Add(url);
                    }

                    if (!token.IsCancellationRequested && !_disposed && completed.Count > 0)
                    {
                        RunOnUi(() =>
                        {
                            foreach (var url in completed)
                            {
                                RefreshBlendIfPageVisible(url);
                            }
                        });
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    AppLogger.Error("reader.ambient", "QueueBackgroundPrefetch batch failed.", ex);
                }
            }, token);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "QueueBackgroundPrefetch failed.", ex);
        }
    }

    private void QueueChapterContinuationPrefetch()
    {
        if (_disposed || _sessionCts?.IsCancellationRequested == true)
            return;

        var prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts!.Token);
        UiCts.CancelAndReplace(ref _prefetchCts, prefetchCts);
        var token = prefetchCts.Token;

        var urls = _tracker.OrderedUrls;
        if (urls.Count == 0)
            return;

        var startIndex = 0;
        if (!string.IsNullOrWhiteSpace(_lastAnchorUrl))
        {
            for (var i = 0; i < urls.Count; i++)
            {
                if (string.Equals(urls[i], _lastAnchorUrl, StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = i;
                    break;
                }
            }
        }

        var maxTargets = UserPreferencesService.Instance.EnableDynamicAmbientMotion ? 4 : 12;
        var targets = new List<string>(maxTargets);
        for (var i = startIndex; i < urls.Count && targets.Count < maxTargets; i++)
        {
            var url = urls[i];
            if (!string.IsNullOrWhiteSpace(url))
                targets.Add(url);
        }

        _paletteCache.PrefetchUrls(targets, token);
    }

    private void RefreshBlendIfPageVisible(string pageUrl)
    {
        try
        {
            if (_disposed || !_host.IsActive() || !IsEnabled() || string.IsNullOrWhiteSpace(pageUrl))
                return;


            if (_scrollBand is AmbientScrollBand.Fast or AmbientScrollBand.Fling or AmbientScrollBand.Warp)
            {
                _ambientDirty = true;
                EnsureAmbientFrameLoop();
                return;
            }

            EnsureTrackerValidPreferringStrip();
            if (!_tracker.IsValid || _viewportHeight <= 0)
                return;

            var regions = _tracker.GetVisibleRegions(_scrollOffset, _viewportHeight);


            if (!regions.Any(r =>
                    string.Equals(r.PageUrl, pageUrl, StringComparison.OrdinalIgnoreCase)
                    && r.VisibilityWeight >= 0.12))
                return;

            ApplyScrollBlendSync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "RefreshBlendIfPageVisible failed.", ex);
        }
    }


    private bool SetPaletteTarget(AmbientPalette palette, string? anchorUrl)
    {
        if (string.IsNullOrWhiteSpace(anchorUrl))
            return false;

        palette = AmbientPalette.MakeSymmetric(palette);
        var anchorChanged = !string.Equals(_targetPaletteAnchorUrl, anchorUrl, StringComparison.OrdinalIgnoreCase);
        var paletteChanged = AmbientColorEngine.OklabPaletteDistance(_targetPalette, palette) >= 0.4;
        if (!anchorChanged && !paletteChanged)
            return false;

        if (UserPreferencesService.Instance.EnableDynamicAmbientMotion && IsAmbientGestureActive())
        {
            _targetPalette = palette;
            _targetPaletteAnchorUrl = anchorUrl;
            _paletteTransitionStart = _displayedPalette;
            _paletteTransitionPausedByGesture = true;
            _ambientDirty = true;
            ResetSettleSpring();
            return true;
        }

        ResetSettleSpring();
        _paletteTransitionStart = _displayedPalette;
        _targetPalette = palette;
        _targetPaletteAnchorUrl = anchorUrl;
        _paletteTransitionDurationMs = GetPaletteHandoffDurationMs(_paletteTransitionStart, palette);
        var now = DateTime.UtcNow;
        _paletteTransitionStartedUtc = now;
        _lastFrameUtc = now;
        _paletteTransitionPausedByGesture = false;
        _paletteHandoffGeneration++;
        if (!string.Equals(_pendingTextureAnchorUrl, anchorUrl, StringComparison.OrdinalIgnoreCase))
        {
            _pendingTextureAnchorUrl = null;
            _pendingTextureHandoffGeneration = 0;
        }

        _ambientDirty = true;
        EnsureAmbientFrameLoop();
        return true;
    }

    private void ResetPaletteHandoff()
    {
        _targetPaletteAnchorUrl = null;
        _pendingTextureAnchorUrl = null;
        _pendingTextureHandoffGeneration = 0;
        _paletteTransitionStart = _displayedPalette;
        _paletteTransitionStartedUtc = DateTime.MinValue;
        _paletteTransitionDurationMs = 0;
        _paletteTransitionPausedByGesture = false;
        _paletteHandoffGeneration++;
    }

    private void ResumePaletteTransitionIfNeeded()
    {
        if (!_paletteTransitionPausedByGesture)
            return;

        _paletteTransitionPausedByGesture = false;
        ResetSettleSpring();
        if (!_ambientDirty || AmbientColorEngine.OklabPaletteDistance(_displayedPalette, _targetPalette) < 0.05)
            return;


        _paletteTransitionDurationMs = AmbientColorEngine.ScaleResumeDurationMs(
            _paletteTransitionDurationMs, _paletteTransitionStart, _displayedPalette, _targetPalette);
        _paletteTransitionStart = _displayedPalette;
        var now = DateTime.UtcNow;
        _paletteTransitionStartedUtc = now;
        _lastFrameUtc = now;
        EnsureAmbientFrameLoop();
    }

    private static int GetPaletteHandoffDurationMs(AmbientPalette from, AmbientPalette to)
    {
        if (UserPreferencesService.Instance.EnableDynamicAmbientMotion)
            return AmbientColorEngine.GlideHandoffDurationMs(from, to);

        if (AmbientColorEngine.OklabPaletteDistance(from, to) < 0.4)
            return 0;

        return Math.Clamp(
            AmbientColorEngine.CalculateAdaptiveDurationMs(from, to),
            MinPaletteHandoffMs,
            MaxPaletteHandoffMs);
    }

    private double GetPaletteTransitionProgress()
    {
        if (_paletteTransitionStartedUtc == DateTime.MinValue || _paletteTransitionDurationMs <= 0)
            return 1.0;

        var elapsedMs = Math.Max(0, (DateTime.UtcNow - _paletteTransitionStartedUtc).TotalMilliseconds);
        return Math.Clamp(elapsedMs / _paletteTransitionDurationMs, 0.0, 1.0);
    }

    private void RenderPaletteContinuous(AmbientPalette palette, int? blendMs = null, bool force = false, string? pageUrl = null, bool liveScrollTint = false)
    {
        try
        {
            RenderPaletteContinuousCore(palette, blendMs, force, pageUrl, liveScrollTint);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "RenderPaletteContinuous failed.", ex);
        }
    }

    private void RenderPaletteContinuousCore(AmbientPalette palette, int? blendMs = null, bool force = false, string? pageUrl = null, bool liveScrollTint = false)
    {
        using var coreRenderScope = PerfTelemetry.Track("ambient.render.core.ms");
        var prefs = UserPreferencesService.Instance;
        var intensity = prefs.AmbientIntensity;
        var blur = prefs.AmbientBlurStrength;
        var isOff = palette.Equals(AmbientPalette.Transparent);
        var durationMs = 0;
        if (ShouldAnimate())
        {
            if (blendMs is int explicitMs)
            {
                durationMs = explicitMs <= 0
                    ? 0
                    : Math.Clamp(explicitMs, MinTransitionMs, MaxTransitionMs);
            }
            else
            {
                var durationVelocity = UserPreferencesService.Instance.AmbientReactsToScroll ? _scrollVelocity : 0.0;
                durationMs = AmbientColorEngine.CalculateAdaptiveDurationMs(_displayedPalette, palette, durationVelocity);
            }
        }

        if (!isOff)
            EnsureBackdropVisible();

        if (prefs.EnableDynamicAmbientMotion
            && ShouldAnimate()
            && !isOff
            && _hasCommittedAmbientVisual
            && durationMs <= 0
            && !liveScrollTint)
        {
            var retarget = AmbientPalette.MakeSymmetric(palette);
            _targetPalette = retarget;
            _ambientDirty = true;
            EnsureAmbientFrameLoop();
            return;
        }

        _sideRenderer.ApplyPaletteContinuous(palette, isOff ? 0 : intensity, durationMs, pageUrl, forceStaticUpdate: force, liveScrollTint: liveScrollTint);

        if (durationMs > 0 || isOff || !_hasCommittedAmbientVisual)
            SetOverlayStrength(!isOff, blur, durationMs > 0 ? Math.Min(durationMs, 200) : 0);
        _hasCommittedAmbientVisual = !isOff;

        if (isOff)
        {
            _displayedPalette = AmbientPalette.Transparent;
            _targetPalette = AmbientPalette.Transparent;
        }
        else
        {
            var painted = AmbientPalette.MakeSymmetric(palette);
            if (blendMs == 0)
            {

                _displayedPalette = painted;
            }
            else
            {

                _targetPalette = painted;
                _ambientDirty = true;
                EnsureAmbientFrameLoop();
            }
        }
    }

    private void CommitTextureAnchorIfQuiescent(string? pageUrl)
    {
        if (!UserPreferencesService.Instance.EnableDynamicAmbientMotion
            || string.IsNullOrWhiteSpace(pageUrl))
        {
            return;
        }

        if (IsAmbientGestureActive())
        {
            _sideRenderer.SetPanelTextureTransitionPaused(true);
            return;
        }

        if (!string.Equals(pageUrl, _targetPaletteAnchorUrl, StringComparison.OrdinalIgnoreCase))
            return;

        _pendingTextureAnchorUrl = pageUrl;
        _pendingTextureHandoffGeneration = _paletteHandoffGeneration;
        TryCommitTextureAnchorIfReady();
    }

    private void TryCommitTextureAnchorIfReady()
    {
        var dynamicSettle = UserPreferencesService.Instance.EnableDynamicAmbientMotion && ShouldAnimate();
        if (!UserPreferencesService.Instance.EnableDynamicAmbientMotion
            || string.IsNullOrWhiteSpace(_pendingTextureAnchorUrl)
            || IsAmbientGestureActive()
            || _pendingTextureHandoffGeneration != _paletteHandoffGeneration
            || !string.Equals(_pendingTextureAnchorUrl, _targetPaletteAnchorUrl, StringComparison.OrdinalIgnoreCase)
            || (!dynamicSettle && GetPaletteTransitionProgress() < 0.5))
        {
            return;
        }

        var pageUrl = _pendingTextureAnchorUrl;
        _pendingTextureAnchorUrl = null;
        _pendingTextureHandoffGeneration = 0;
        _sideRenderer.SetPanelTextureTransitionPaused(false);
        _sideRenderer.SetPanelUrl(pageUrl);
    }

    private void ResumeTextureTransitionAfterQuietSettle()
    {
        try
        {
            if (_disposed || IsAmbientGestureActive())
            {
                return;
            }

            _sideRenderer.SetPanelTextureTransitionPaused(false);
            TryCommitTextureAnchorIfReady();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.ambient", "Resume texture transition after settle failed.", ex);
        }
    }

    private void RecordTrackingDecisionIfNeeded(
        AmbientPanelTrackingDecision tracking,
        AmbientTransitionPlanner.Plan plan)
    {
        var key = $"{tracking.CurrentUrl}|{tracking.NextUrl}|{tracking.Direction}|{plan.Decision}";
        var now = DateTime.UtcNow;
        if (string.Equals(key, _lastDecisionTelemetryKey, StringComparison.Ordinal)
            && (now - _lastDecisionTelemetryUtc).TotalMilliseconds < 800)
        {
            return;
        }

        _lastDecisionTelemetryKey = key;
        _lastDecisionTelemetryUtc = now;
        AmbientTelemetryLogger.Instance.RecordPanelDecision(
            tracking, plan.Decision, plan.DeltaE, plan.DurationMs, _scrollOffset, _scrollVelocity);
    }


    private void RunOnUi(Action action)
    {
        if (_disposed) return;
        var dispatcher = _host.ScrollViewer.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;

        void InvokeSafe()
        {
            if (_disposed) return;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppLogger.Error("reader.ambient", "RunOnUi action failed.", ex);
            }
        }

        if (dispatcher.CheckAccess())
            InvokeSafe();
        else
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)InvokeSafe);
    }
}
