using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Nf10.Desktop.Services.Ambient;

// theme-audit-begin: Colours are sampled from artwork or mixed for the ambient shader. They are not shared view tokens.

internal sealed class AmbientSideRenderer : IDisposable
{
    private readonly AmbientRenderHost _host;
    private readonly FluidAmbientRenderer? _fluidRenderer;
    private double _lastRootIntensity = double.NaN;
    private AmbientPalette _lastAppliedPalette = AmbientPalette.Transparent;
    private AmbientPalette _lastUntunedInput;
    private AmbientPalette _lastTunedOutput;
    private double _lastTuneSaturation = double.NaN;
    private double _lastTuneBrightness = double.NaN;
    private AmbientPalette _lastStaticGradientPalette = AmbientPalette.Transparent;
    private DateTime _lastStaticGradientUpdateUtc = DateTime.MinValue;
    private bool _hasCommittedVisual;
    private int _renderRetryVersion;
    private string? _lastRequestedPanelUrl;
    private string? _pendingPanelUrl;
    private string? _desiredPanelUrl;
    private string? _retryPanelUrl;
    private bool _panelTextureTransitionPaused;
    private int _panelTextureRequestVersion;
    private int _panelTextureRetryCount;
    private DispatcherTimer? _panelTextureRetryTimer;
    private bool _dynamicLayerVisible;
    private bool _disposed;

    private const byte SideOuterAlpha = 40;
    private const byte SideDeepAlpha = 85;
    private const byte SideAccentAlpha = 142;
    private const byte SideDominantAlpha = 188;
    private const byte GutterOuterAlpha = 50;
    private const byte GutterMidAlpha = 100;
    private const byte GutterAlpha = 156;

    private const int DynamicStaticGradientMinimumIntervalMs = 32;
    private const int DynamicStaticGradientMaximumIntervalMs = 90;
    private const double DynamicStaticGradientMinimumDelta = 0.5;
    private const int StaticGradientRelaxedIntervalMs = 48;
    private const int StaticGradientTightIntervalMs = 16;
    private const double StaticGradientTightDistance = 0.15;

    private sealed class AnimationVersionBox
    {
        public int Version;
    }

    private static readonly SpringEase SharedSpringEase = SpringEase.Shared;
    private static readonly ConditionalWeakTable<GradientStop, AnimationVersionBox> _stopAnimationVersions = new();
    private static int _nextStopAnimationVersion;
    private static readonly ConditionalWeakTable<UIElement, AnimationVersionBox> _elementAnimationVersions = new();
    private static int _nextElementAnimationVersion;

    public AmbientSideRenderer(AmbientRenderHost host)
    {
        _host = host;
        if (_host.LeftBlobCanvas is not null && _host.RightBlobCanvas is not null)
        {
            _fluidRenderer = new FluidAmbientRenderer(
                _host.LeftBlobCanvas,
                _host.RightBlobCanvas,
                _host.IsPresentationActive);
        }
    }

    public void SnapToTransparent()
    {
        ClearAllAnimations();
        var isStaticEnabled = UserPreferencesService.Instance.EnableReaderAmbientMode;
        var isDynamicEnabled = UserPreferencesService.Instance.EnableDynamicAmbientMotion;
        var isAnyAmbient = isStaticEnabled || isDynamicEnabled;
        var intensity = isAnyAmbient ? UserPreferencesService.Instance.AmbientIntensity : 0.0;

        SetLayerColors(_host.LayerA, isAnyAmbient ? AmbientPalette.Neutral : AmbientPalette.Transparent);
        SetLayerColors(_host.LayerB, isAnyAmbient ? AmbientPalette.Neutral : AmbientPalette.Transparent);
        NormalizeCommittedLayerState();
        _hasCommittedVisual = false;
        _lastRootIntensity = double.NaN;
        _lastAppliedPalette = AmbientPalette.Transparent;
        _lastStaticGradientPalette = AmbientPalette.Transparent;
        _lastStaticGradientUpdateUtc = DateTime.MinValue;
        _lastRequestedPanelUrl = null;
        _pendingPanelUrl = null;
        _desiredPanelUrl = null;
        StopPanelTextureRetry();
        _panelTextureRetryCount = 0;
        _panelTextureTransitionPaused = false;
        Interlocked.Increment(ref _panelTextureRequestVersion);
        _dynamicLayerVisible = false;
        _host.Root.BeginAnimation(UIElement.OpacityProperty, null);
        _host.Root.Opacity = intensity;
        _fluidRenderer?.SnapToTransparent();
    }

    public void ClearAllAnimations()
    {
        _host.Root.BeginAnimation(UIElement.OpacityProperty, null);
        ClearLayerAnimations(_host.LayerA);
        ClearLayerAnimations(_host.LayerB);
    }

    public void EnsureBackdropIntensity(double intensity)
    {
        if (!double.IsFinite(intensity))
            intensity = 0;
        intensity = Math.Clamp(intensity, 0.0, 1.0);
        ApplyGutterColors(AmbientPalette.Neutral);

        if (!CanRenderBackdrop())
        {
            ScheduleRenderRetry(() => EnsureBackdropIntensity(intensity));
            return;
        }

        if (Math.Abs(_host.Root.Opacity - intensity) < 0.02
            && Math.Abs(_lastRootIntensity - intensity) < 0.02
            && _hasCommittedVisual)
            return;

        ApplyPaletteInPlace(AmbientPalette.Neutral, intensity);
    }

    public void ApplyPaletteContinuous(AmbientPalette palette, double intensity, int durationMs = 0, string? pageUrl = null, bool forceStaticUpdate = false, bool liveScrollTint = false)
    {
        var isOff = palette.Equals(AmbientPalette.Transparent);
        var tuned = isOff ? palette : TunePaletteCached(palette);
        var targetRootOpacity = isOff ? 0.0 : Math.Clamp(intensity, 0.0, 1.0);
        var dynamicModeNeedsSync = _dynamicLayerVisible != UserPreferencesService.Instance.EnableDynamicAmbientMotion;
        var updateStaticGradients = !liveScrollTint && (forceStaticUpdate || ShouldUpdateStaticGradients(tuned, dynamicModeNeedsSync));

        if (_hasCommittedVisual
            && Math.Abs(targetRootOpacity - _lastRootIntensity) < 0.02
            && tuned.Equals(_lastAppliedPalette)
            && isOff == (_lastRootIntensity < 0.01)
            && !dynamicModeNeedsSync
            && !updateStaticGradients)
        {
            if (liveScrollTint)
                return;

            _fluidRenderer?.RefreshPresentationState();
            if (!string.IsNullOrWhiteSpace(pageUrl))
                SetPanelUrl(pageUrl);
            return;
        }

        if (!CanRenderBackdrop())
        {
            AppLogger.Info("ambient.diag", "AmbientSideRenderer.ApplyPaletteContinuous: CanRenderBackdrop=false, scheduling retry");
            ScheduleRenderRetry(() => ApplyPaletteContinuous(palette, intensity, durationMs, pageUrl, forceStaticUpdate, liveScrollTint));
            return;
        }

        var animateColors = !liveScrollTint && durationMs > 0 && ShouldAnimateStops() && !isOff && _hasCommittedVisual;
        ApplyPaletteInPlace(
            tuned,
            targetRootOpacity,
            animateColors ? durationMs : 0,
            liveScrollTint ? null : pageUrl,
            updateStaticGradients,
            refreshSurface: !liveScrollTint);
    }

    public void SetFluidGlideTarget(AmbientPalette palette)
    {
        if (_disposed || palette.Equals(AmbientPalette.Transparent))
            return;

        var tuned = TunePaletteCached(palette);
        _fluidRenderer?.PresentEasedPalette(tuned);
        var shown = _fluidRenderer?.PresentedPalette ?? tuned;
        PaintEasedSideStops(shown);
        _lastAppliedPalette = shown;
    }

    public void SetPanelUrl(string? pageUrl)
    {
        if (_disposed
            || !UserPreferencesService.Instance.EnableDynamicAmbientMotion
            || string.IsNullOrWhiteSpace(pageUrl))
            return;

        if (!string.Equals(_desiredPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
        {
            _desiredPanelUrl = pageUrl;
            _panelTextureRetryCount = 0;
            StopPanelTextureRetry();
        }

        if (_panelTextureTransitionPaused)
            return;

        if (string.Equals(_lastRequestedPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase)
            || string.Equals(_pendingPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
            return;

        _pendingPanelUrl = pageUrl;
        var requestVersion = Interlocked.Increment(ref _panelTextureRequestVersion);
        _ = RequestPanelTextureAsync(pageUrl, requestVersion);
    }

    public bool HasCommittedPanelTexture
        => _fluidRenderer?.HasCommittedPanelTexture == true;

    public void SetPanelTextureTransitionPaused(bool paused)
    {
        if (_panelTextureTransitionPaused == paused)
            return;

        _panelTextureTransitionPaused = paused;
        if (paused)
        {
            Interlocked.Increment(ref _panelTextureRequestVersion);
            _pendingPanelUrl = null;
            _fluidRenderer?.SetTextureTransitionPaused(true);
            return;
        }

        _fluidRenderer?.SetTextureTransitionPaused(false);
        var desired = _desiredPanelUrl;
        if (!string.IsNullOrWhiteSpace(desired)
            && !string.Equals(_lastRequestedPanelUrl, desired, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(_pendingPanelUrl, desired, StringComparison.OrdinalIgnoreCase))
        {
            SetPanelUrl(desired);
        }
    }

    public void SetScrollOffset(double scrollOffset, double scrollVelocity)
    {
        if (double.IsNaN(scrollOffset) || double.IsNaN(scrollVelocity))
            return;

        _fluidRenderer?.SetScrollOffset(scrollOffset, scrollVelocity);
    }

    public void RefreshPresentationState()
    {
        if (!IsPresentationActive())
        {
            if (!string.IsNullOrWhiteSpace(_pendingPanelUrl))
            {
                Interlocked.Increment(ref _panelTextureRequestVersion);
                _pendingPanelUrl = null;
            }

            _fluidRenderer?.CancelPendingTextureLoad();
        }

        _fluidRenderer?.RefreshPresentationState();
    }

    public void Dispose()
    {
        _disposed = true;
        StopPanelTextureRetry();
        if (_panelTextureRetryTimer is not null)
        {
            _panelTextureRetryTimer.Tick -= OnPanelTextureRetryTick;
            _panelTextureRetryTimer = null;
        }

        _fluidRenderer?.Dispose();
    }

    private async Task RequestPanelTextureAsync(string pageUrl, int requestVersion)
    {
        var accepted = false;
        try
        {
            accepted = _fluidRenderer is not null
                && await _fluidRenderer.SetPanelTextureAsync(pageUrl).ConfigureAwait(true);
        }
        catch
        {
            accepted = false;
        }
        finally
        {
            if (requestVersion == Volatile.Read(ref _panelTextureRequestVersion))
            {
                if (string.Equals(_pendingPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
                    _pendingPanelUrl = null;

                if (accepted)
                {
                    _lastRequestedPanelUrl = pageUrl;
                    _panelTextureRetryCount = 0;
                    StopPanelTextureRetry();
                }
                else if (string.Equals(_lastRequestedPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
                {
                    _lastRequestedPanelUrl = null;
                }

                if (!accepted
                    && string.Equals(_desiredPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
                {
                    SchedulePanelTextureRetry(pageUrl);
                }
            }
        }
    }

    private void SchedulePanelTextureRetry(string pageUrl)
    {
        if (_disposed
            || _panelTextureTransitionPaused
            || !UserPreferencesService.Instance.EnableDynamicAmbientMotion
            || !string.Equals(_desiredPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase)
            || _panelTextureRetryCount >= 3)
        {
            return;
        }

        _panelTextureRetryCount++;
        _retryPanelUrl = pageUrl;
        _panelTextureRetryTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(750),
        };
        _panelTextureRetryTimer.Tick -= OnPanelTextureRetryTick;
        _panelTextureRetryTimer.Tick += OnPanelTextureRetryTick;
        _panelTextureRetryTimer.Interval = TimeSpan.FromMilliseconds(750 * (1 << (_panelTextureRetryCount - 1)));
        _panelTextureRetryTimer.Stop();
        _panelTextureRetryTimer.Start();
    }

    private void OnPanelTextureRetryTick(object? sender, EventArgs e)
    {
        _panelTextureRetryTimer?.Stop();
        var pageUrl = _retryPanelUrl;
        _retryPanelUrl = null;
        if (_disposed
            || _panelTextureTransitionPaused
            || !IsPresentationActive()
            || string.IsNullOrWhiteSpace(pageUrl)
            || !string.Equals(_desiredPanelUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastRequestedPanelUrl = null;
        _pendingPanelUrl = null;
        SetPanelUrl(pageUrl);
    }

    private void StopPanelTextureRetry()
    {
        _panelTextureRetryTimer?.Stop();
        _retryPanelUrl = null;
    }

    private void ReleaseDynamicPanelTexture()
    {
        Interlocked.Increment(ref _panelTextureRequestVersion);
        _lastRequestedPanelUrl = null;
        _pendingPanelUrl = null;
        _desiredPanelUrl = null;
        StopPanelTextureRetry();
        _panelTextureRetryCount = 0;
        _panelTextureTransitionPaused = false;
        _fluidRenderer?.SetTextureTransitionPaused(false);
    }

    private void PaintEasedSideStops(AmbientPalette tuned)
    {
        try
        {
            SetSideGradientColors(_host.LayerA, tuned, durationMs: 0, trackSmallSteps: true);
            ApplyGutterColorsToLayer(_host.LayerA, tuned, durationMs: 0, trackSmallSteps: true);
        }
        catch
        {
            // Gradient stops exist only after the first full paint; until then the fluid layer carries the colour.
        }
    }

    private bool ShouldUpdateStaticGradients(AmbientPalette palette, bool dynamicModeNeedsSync)
    {
        if (dynamicModeNeedsSync
            || !_hasCommittedVisual
            || _lastStaticGradientUpdateUtc == DateTime.MinValue)
        {
            return true;
        }

        if (palette.Equals(_lastStaticGradientPalette))
            return false;

        var elapsedMs = (DateTime.UtcNow - _lastStaticGradientUpdateUtc).TotalMilliseconds;
        if (!UserPreferencesService.Instance.EnableDynamicAmbientMotion)
        {
            return elapsedMs >= StaticGradientRelaxedIntervalMs
                || (elapsedMs >= StaticGradientTightIntervalMs
                    && AmbientColorEngine.OklabPaletteDistance(_lastStaticGradientPalette, palette) >= StaticGradientTightDistance);
        }

        if (elapsedMs >= DynamicStaticGradientMaximumIntervalMs)
            return true;

        return elapsedMs >= DynamicStaticGradientMinimumIntervalMs
            && AmbientColorEngine.OklabPaletteDistance(_lastStaticGradientPalette, palette)
                >= DynamicStaticGradientMinimumDelta;
    }

    private void ApplyPaletteInPlace(
        AmbientPalette tuned,
        double targetRootOpacity,
        int durationMs = 0,
        string? pageUrl = null,
        bool updateStaticGradients = true,
        bool refreshSurface = true)
    {
        var visible = _host.LayerA;
        if (updateStaticGradients)
        {
            SetSideGradientColors(visible, tuned, durationMs);
            ApplyGutterColorsToLayer(visible, tuned, durationMs);
            _lastStaticGradientPalette = tuned;
            _lastStaticGradientUpdateUtc = DateTime.UtcNow;
        }

        if (Math.Abs(targetRootOpacity - _lastRootIntensity) > 0.012
            || Math.Abs(_host.Root.Opacity - targetRootOpacity) > 0.02)
        {
            ApplyRootOpacity(targetRootOpacity, durationMs > 0 ? Math.Min(durationMs, 220) : 0);
        }

        var isStaticEnabled = UserPreferencesService.Instance.EnableReaderAmbientMode;
        var isDynamicEnabled = UserPreferencesService.Instance.EnableDynamicAmbientMotion;
        var dynamicModeChanged = isDynamicEnabled != _dynamicLayerVisible;
        var modeTransitionMs = dynamicModeChanged && ShouldAnimateStops() ? 180 : 0;

        if (!isDynamicEnabled)
            ReleaseDynamicPanelTexture();

        if (targetRootOpacity <= 0.001 || tuned.Equals(AmbientPalette.Transparent))
        {
            SetLayerOpacity(visible, 0);
            _fluidRenderer?.SetVisibility(false, modeTransitionMs);
            _dynamicLayerVisible = false;
        }
        else
        {
            SetLayerOpacity(visible, StaticLayerOpacity(isStaticEnabled, isDynamicEnabled), modeTransitionMs);
            if (isDynamicEnabled)
            {
                if (!_dynamicLayerVisible)
                    _fluidRenderer?.SeedPalette(_hasCommittedVisual ? _lastAppliedPalette : AmbientPalette.Neutral);

                _fluidRenderer?.SetVisibility(true, modeTransitionMs);
                _fluidRenderer?.ApplyPalette(tuned, durationMs, refreshSurface);
                if (refreshSurface)
                    SetPanelUrl(pageUrl);
            }
            else if (_dynamicLayerVisible)
            {
                _fluidRenderer?.SetVisibility(false, modeTransitionMs);
            }

            _dynamicLayerVisible = isDynamicEnabled;
        }

        _lastAppliedPalette = tuned;
        _hasCommittedVisual = targetRootOpacity > 0.001
            && !tuned.Equals(AmbientPalette.Transparent)
            && (isStaticEnabled || isDynamicEnabled);
    }

    private static double StaticLayerOpacity(bool staticEnabled, bool dynamicEnabled)
    {
        if (staticEnabled)
            return dynamicEnabled ? 0.6 : 1.0;

        return dynamicEnabled ? 0.40 : 0.0;
    }

    private void ApplyRootOpacity(double targetRootOpacity, int durationMs)
    {
        var current = _host.Root.Opacity;
        if (!double.IsFinite(current))
            current = 0;

        _host.Root.BeginAnimation(UIElement.OpacityProperty, null);
        _host.Root.Opacity = current;

        if (Math.Abs(targetRootOpacity - _lastRootIntensity) < 0.015
            && Math.Abs(current - targetRootOpacity) < 0.015)
        {
            _host.Root.Opacity = targetRootOpacity;
            _lastRootIntensity = targetRootOpacity;
            return;
        }

        _lastRootIntensity = targetRootOpacity;
        if (durationMs <= 0 || !ShouldAnimateStops())
        {
            _host.Root.Opacity = targetRootOpacity;
            return;
        }

        var animDur = Math.Clamp(durationMs, 80, 280);
        _host.Root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
        {
            From = current,
            To = targetRootOpacity,
            Duration = TimeSpan.FromMilliseconds(animDur),
            EasingFunction = SharedSpringEase,
            FillBehavior = FillBehavior.HoldEnd,
        });
        _host.Root.Opacity = targetRootOpacity;
    }

    private void NormalizeCommittedLayerState()
    {
        SetLayerOpacity(_host.LayerA, 1);
        SetLayerOpacity(_host.LayerB, 0);
    }

    private AmbientPalette TunePaletteCached(AmbientPalette palette)
    {
        var prefs = UserPreferencesService.Instance;
        if (palette.Equals(_lastUntunedInput)
            && prefs.AmbientSaturation == _lastTuneSaturation
            && prefs.AmbientBrightness == _lastTuneBrightness)
        {
            return _lastTunedOutput;
        }

        var tuned = TunePalette(palette);
        _lastUntunedInput = palette;
        _lastTuneSaturation = prefs.AmbientSaturation;
        _lastTuneBrightness = prefs.AmbientBrightness;
        _lastTunedOutput = tuned;
        return tuned;
    }

    private static AmbientPalette TunePalette(AmbientPalette palette)
    {
        var prefs = UserPreferencesService.Instance;
        var domL = AmbientColorEngine.ApplyUserTuning(palette.DominantLeft, prefs.AmbientSaturation, prefs.AmbientBrightness);
        var domR = AmbientColorEngine.ApplyUserTuning(palette.DominantRight, prefs.AmbientSaturation, prefs.AmbientBrightness);
        var accL = AmbientColorEngine.ApplyUserTuning(palette.AccentLeft, prefs.AmbientSaturation, prefs.AmbientBrightness);
        var accR = AmbientColorEngine.ApplyUserTuning(palette.AccentRight, prefs.AmbientSaturation, prefs.AmbientBrightness);
        var deepL = AmbientColorEngine.ApplyUserTuning(palette.DeepLeft, prefs.AmbientSaturation, prefs.AmbientBrightness);
        var deepR = AmbientColorEngine.ApplyUserTuning(palette.DeepRight, prefs.AmbientSaturation, prefs.AmbientBrightness);
        return new AmbientPalette(domL, domR, accL, accR, deepL, deepR);
    }

    private void ApplyGutterColors(AmbientPalette palette)
    {
        ApplyGutterColorsToLayer(_host.LayerA, palette, 0);
        ApplyGutterColorsToLayer(_host.LayerB, palette, 0);
    }

    private static void SetLayerColors(AmbientSideLayer layer, AmbientPalette palette)
    {
        SetSideGradientColors(layer, palette, 0);
        ApplyGutterColorsToLayer(layer, palette, 0);
    }

    private static void SetSideGradientColors(AmbientSideLayer layer, AmbientPalette palette, int durationMs = 0, bool trackSmallSteps = false)
    {
        var alphas = GetScaledAlphas();
        ApplySideGradient(
            layer.LeftDominant, layer.LeftSecondary, layer.LeftAccent, layer.LeftEdge,
            palette.DeepLeft, palette.DominantLeft, palette.AccentLeft, palette.DominantLeft, alphas, durationMs, trackSmallSteps);
        ApplySideGradient(
            layer.RightDominant, layer.RightSecondary, layer.RightAccent, layer.RightEdge,
            palette.DeepRight, palette.DominantRight, palette.AccentRight, palette.DominantRight, alphas, durationMs, trackSmallSteps);
    }

    private readonly record struct ScaledSideAlphas(
        byte SideOuter, byte SideDeep, byte SideAccent, byte SideDominant,
        byte GutterOuter, byte GutterMid, byte Gutter);

    private static ScaledSideAlphas GetScaledAlphas()
    {
        // One preference read + factor per paint instead of one per gradient stop.
        var intensity = UserPreferencesService.Instance.AmbientIntensity;
        var factor = Math.Clamp(intensity / 0.55, 0.25, 1.6);
        static byte Scale(byte baseAlpha, double factor)
            => (byte)Math.Clamp((int)Math.Round(baseAlpha * factor), 0, 255);
        return new ScaledSideAlphas(
            Scale(SideOuterAlpha, factor),
            Scale(SideDeepAlpha, factor),
            Scale(SideAccentAlpha, factor),
            Scale(SideDominantAlpha, factor),
            Scale(GutterOuterAlpha, factor),
            Scale(GutterMidAlpha, factor),
            Scale(GutterAlpha, factor));
    }

    private static void ApplySideGradient(
        GradientStop outer, GradientStop mid, GradientStop inner, GradientStop edge,
        Color deep, Color midColor, Color accent, Color dominant, ScaledSideAlphas alphas, int durationMs = 0, bool trackSmallSteps = false)
    {
        SetStop(outer, AmbientColorEngine.WithAlpha(deep, alphas.SideOuter), durationMs, trackSmallSteps);
        SetStop(mid, AmbientColorEngine.WithAlpha(midColor, alphas.SideDeep), durationMs, trackSmallSteps);
        SetStop(inner, AmbientColorEngine.WithAlpha(accent, alphas.SideAccent), durationMs, trackSmallSteps);
        SetStop(edge, AmbientColorEngine.WithAlpha(dominant, alphas.SideDominant), durationMs, trackSmallSteps);
    }

    private static void ApplyGutterColorsToLayer(AmbientSideLayer layer, AmbientPalette palette, int durationMs = 0, bool trackSmallSteps = false)
    {
        var alphas = GetScaledAlphas();
        PaintGutter(layer.LeftGutter, isLeft: true, palette.DeepLeft, palette.DominantLeft, palette.AccentLeft, alphas, durationMs, trackSmallSteps);
        PaintGutter(layer.RightGutter, isLeft: false, palette.DeepRight, palette.DominantRight, palette.AccentRight, alphas, durationMs, trackSmallSteps);
    }

    private static void PaintGutter(
        Border? gutter,
        bool isLeft,
        Color deep,
        Color mid,
        Color accent,
        ScaledSideAlphas alphas,
        int durationMs,
        bool trackSmallSteps)
    {
        if (gutter is null)
            return;

        var brush = EnsureAndGetGutterBrush(gutter, isLeft);
        if (brush.GradientStops.Count < 3)
            return;

        SetStop(brush.GradientStops[0], AmbientColorEngine.WithAlpha(deep, alphas.GutterOuter), durationMs, trackSmallSteps);
        SetStop(brush.GradientStops[1], AmbientColorEngine.WithAlpha(mid, alphas.GutterMid), durationMs, trackSmallSteps);
        SetStop(brush.GradientStops[2], AmbientColorEngine.WithAlpha(accent, alphas.Gutter), durationMs, trackSmallSteps);
    }

    private static LinearGradientBrush EnsureAndGetGutterBrush(Border gutter, bool isLeft)
    {
        if (gutter.Background is LinearGradientBrush lg && lg.GradientStops.Count >= 3)
            return lg;

        var brush = new LinearGradientBrush
        {
            StartPoint = isLeft ? new Point(0, 0.5) : new Point(1, 0.5),
            EndPoint = isLeft ? new Point(1, 0.5) : new Point(0, 0.5),
            GradientStops =
            {
                new GradientStop(Colors.Transparent, 0),
                new GradientStop(Colors.Transparent, 0.55),
                new GradientStop(Colors.Transparent, 1),
            },
        };
        gutter.Background = brush;
        return brush;
    }

    private static void SetLayerOpacity(AmbientSideLayer layer, double opacity, int durationMs = 0)
    {
        SetElementOpacity(layer.LeftSide, opacity, durationMs);
        SetElementOpacity(layer.RightSide, opacity, durationMs);
        if (layer.LeftGutter is not null)
            SetElementOpacity(layer.LeftGutter, opacity, durationMs);
        if (layer.RightGutter is not null)
            SetElementOpacity(layer.RightGutter, opacity, durationMs);
    }

    private static void SetElementOpacity(UIElement element, double target, int durationMs)
    {
        target = Math.Clamp(target, 0.0, 1.0);
        var current = ReadElementOpacity(element);
        var withinTolerance = Math.Abs(current - target) < 0.01;
        var animate = durationMs > 0 && ShouldAnimateStops();
        if (!animate && withinTolerance)
        {
            element.Opacity = target;
            return;
        }

        var version = Interlocked.Increment(ref _nextElementAnimationVersion);
        _elementAnimationVersions.GetOrCreateValue(element).Version = version;
        if (!animate || withinTolerance)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = target;
            return;
        }

        var animation = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 120, 220)))
        {
            EasingFunction = SharedSpringEase,
            FillBehavior = FillBehavior.HoldEnd,
        };
        animation.Completed += (_, _) =>
        {
            try
            {
                if (_elementAnimationVersions.TryGetValue(element, out var box) && box.Version == version)
                {
                    element.Opacity = target;
                    element.BeginAnimation(UIElement.OpacityProperty, null);
                }
            }
            catch { }
        };
        element.BeginAnimation(UIElement.OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static double ReadElementOpacity(UIElement element)
    {
        var current = (double)element.GetValue(UIElement.OpacityProperty);
        return double.IsFinite(current) ? Math.Clamp(current, 0.0, 1.0) : 0.0;
    }

    private static void ClearLayerAnimations(AmbientSideLayer layer)
    {
        layer.LeftSide.BeginAnimation(UIElement.OpacityProperty, null);
        layer.RightSide.BeginAnimation(UIElement.OpacityProperty, null);
        layer.LeftGutter?.BeginAnimation(UIElement.OpacityProperty, null);
        layer.RightGutter?.BeginAnimation(UIElement.OpacityProperty, null);

        layer.LeftGutterBrush?.BeginAnimation(SolidColorBrush.ColorProperty, null);
        layer.RightGutterBrush?.BeginAnimation(SolidColorBrush.ColorProperty, null);

        if (layer.LeftGutter?.Background is LinearGradientBrush leftGb)
        {
            foreach (var stop in leftGb.GradientStops)
                ClearStopAnimation(stop);
        }

        if (layer.RightGutter?.Background is LinearGradientBrush rightGb)
        {
            foreach (var stop in rightGb.GradientStops)
                ClearStopAnimation(stop);
        }

        ClearStopAnimation(layer.LeftDominant);
        ClearStopAnimation(layer.LeftSecondary);
        ClearStopAnimation(layer.LeftAccent);
        ClearStopAnimation(layer.LeftEdge);
        ClearStopAnimation(layer.RightDominant);
        ClearStopAnimation(layer.RightSecondary);
        ClearStopAnimation(layer.RightAccent);
        ClearStopAnimation(layer.RightEdge);
    }

    private static void ClearStopAnimation(GradientStop stop)
    {
        try
        {
            _stopAnimationVersions.GetOrCreateValue(stop).Version = Interlocked.Increment(ref _nextStopAnimationVersion);
            var current = (Color)stop.GetValue(GradientStop.ColorProperty);
            stop.BeginAnimation(GradientStop.ColorProperty, null);
            stop.Color = current;
        }
        catch
        {
            try { stop.BeginAnimation(GradientStop.ColorProperty, null); } catch { }
        }
    }

    private static void SetStop(GradientStop stop, Color color, int durationMs = 0, bool trackSmallSteps = false)
    {
        if (stop is null)
            return;

        var current = (Color)stop.GetValue(GradientStop.ColorProperty);
        if (trackSmallSteps)
        {
            if (current.A == color.A && current.R == color.R && current.G == color.G && current.B == color.B)
                return;
        }
        else if (ColorsNearlyEqual(current, color))
        {
            return;
        }

        var version = Interlocked.Increment(ref _nextStopAnimationVersion);
        _stopAnimationVersions.GetOrCreateValue(stop).Version = version;

        if (trackSmallSteps || durationMs <= 0 || !ShouldAnimateStops())
        {
            stop.BeginAnimation(GradientStop.ColorProperty, null);
            stop.Color = color;
            return;
        }

        var from = current;
        if (from.A == 0 && color.A > 0)
            from = Color.FromArgb(Math.Max((byte)1, color.A), color.R, color.G, color.B);

        var animDur = Math.Clamp(durationMs, 240, 900);
        var anim = new ColorAnimation
        {
            From = from,
            To = color,
            Duration = TimeSpan.FromMilliseconds(animDur),
            EasingFunction = SharedSpringEase,
            FillBehavior = FillBehavior.HoldEnd,
        };
        anim.Completed += (_, _) =>
        {
            try
            {
                if (_stopAnimationVersions.TryGetValue(stop, out var box) && box.Version == version)
                {
                    stop.Color = color;
                    stop.BeginAnimation(GradientStop.ColorProperty, null);
                }
            }
            catch { }
        };
        stop.BeginAnimation(GradientStop.ColorProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static bool ColorsNearlyEqual(Color a, Color b)
        => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) + Math.Abs(a.A - b.A) < 6;

    private static bool ShouldAnimateStops()
        => !UserPreferencesService.Instance.ReduceMotion
           && SystemParameters.ClientAreaAnimation;

    private void ScheduleRenderRetry(Action retry)
    {
        if (!_host.Root.CheckAccess())
            return;
        if (_disposed)
            return;

        var dispatcher = _host.Root.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        var version = ++_renderRetryVersion;
        try
        {
            dispatcher.BeginInvoke(() =>
            {
                if (_disposed || version != _renderRetryVersion)
                    return;
                retry();
            }, DispatcherPriority.Loaded);
        }
        catch (InvalidOperationException) { }
    }

    private bool CanRenderBackdrop()
    {
        try
        {
            if (!_host.Root.CheckAccess())
                return false;

            if (_host.Root.IsLoaded)
                return true;

            if (PresentationSource.FromVisual(_host.Root) is not null)
                return true;

            return Window.GetWindow(_host.Root) is not null;
        }
        catch
        {
            return false;
        }
    }

    private bool IsPresentationActive()
    {
        try
        {
            return _host.IsPresentationActive?.Invoke() ?? true;
        }
        catch
        {
            return false;
        }
    }
}
