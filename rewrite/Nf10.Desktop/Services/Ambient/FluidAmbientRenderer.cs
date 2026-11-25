using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Nf10.Desktop.Services.Ambient;

internal sealed class FluidAmbientRenderer : IDisposable
{
    private const double MinimumFrameIntervalMs = (1000.0 / 30.0) - 0.5;
    private const int EffectColorUpdateThrottleMs = 32;
    private const double FastScrollFreezeVelocity = 220.0;
    private const double ScrollUniformIntervalMs = 50.0;
    internal const double ScrollFluidTimeIntervalMs = 66.0;
    private const double TimeAdvanceRate = 1.2;
    private const double ScrollVelocityIdleDelayMs = 48.0;
    private const double ScrollVelocityDecaySeconds = 0.16;

    private readonly Canvas _leftCanvas;
    private readonly Canvas _rightCanvas;
    private readonly Func<bool>? _isPresentationActive;
    private readonly FluidAmbientEffect _leftEffect;
    private readonly FluidAmbientEffect _rightEffect;
    private readonly PanelTextureCrossfade _crossfade = new();

    private bool _isRenderingAttached;
    private bool _disposed;
    private bool _pendingSizeReattach;
    private double _targetOpacity;
    private double _currentOpacity;
    private double _time;
    private DateTime _frameLoopAttachedUtc = DateTime.MinValue;
    private bool _firstFrameLoggedForAttach;
    private DateTime _lastFrameTime = DateTime.UtcNow;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private double? _renderDtOverrideSeconds;

    private AmbientPalette _currentPalette = AmbientPalette.Neutral;
    private AmbientPalette _targetPalette = AmbientPalette.Neutral;
    private AmbientPalette _oklabTargetSource = AmbientPalette.Neutral;
    private AmbientColorEngine.OklabPalette _targetPaletteOklab = AmbientColorEngine.ToOklabPalette(AmbientPalette.Neutral);
    private AmbientColorEngine.OklabPalette _currentPaletteOklab = AmbientColorEngine.ToOklabPalette(AmbientPalette.Neutral);
    private AmbientColorEngine.OklabPalette _morphVelocity;
    private AmbientPalette _lastRenderedSyntheticPalette = AmbientPalette.Neutral;

    private string? _inFlightTextureUrl;
    private DateTime _textureLoadStartedUtc = DateTime.MinValue;
    private Brush? _nextTextureBrush;
    private bool _textureTransitionPaused;
    private CancellationTokenSource? _textureCts;
    private int _textureRequestVersion;
    private int _visibilityTransitionVersion;

    private AmbientPalette _lastEffectPalette = AmbientPalette.Transparent;
    private double _lastEffectIntensity = double.NaN;
    private double _lastEffectShapeStyle = double.NaN;
    private bool _hasAppliedEffectColors;
    private DateTime _lastEffectColorUpdateUtc = DateTime.MinValue;

    private double _scrollOffset;
    private double _targetScrollVelocity;
    private DateTime _lastScrollInputUtc = DateTime.MinValue;
    private DateTime _lastScrollUniformPushUtc = DateTime.MinValue;
    private DateTime _lastFluidTimePushUtc = DateTime.MinValue;
    private double _lastPushedScrollOffset = double.NaN;
    private double _lastPushedScrollVelocity = double.NaN;

    internal int EffectColorUpdateCount { get; private set; }

    public FluidAmbientRenderer(Canvas leftCanvas, Canvas rightCanvas, Func<bool>? isPresentationActive = null)
    {
        _leftCanvas = leftCanvas ?? throw new ArgumentNullException(nameof(leftCanvas));
        _rightCanvas = rightCanvas ?? throw new ArgumentNullException(nameof(rightCanvas));
        _isPresentationActive = isPresentationActive;

        _leftEffect = new FluidAmbientEffect();
        _rightEffect = new FluidAmbientEffect();

        UpdateEffectColors(_currentPalette);

        _leftCanvas.Effect = _leftEffect;
        _leftCanvas.Opacity = 0.0;

        _rightCanvas.Effect = _rightEffect;
        _rightCanvas.Opacity = 0.0;

        AppLogger.Info("ambient.diag", $"FluidAmbientRenderer CTOR: LeftCanvas=({_leftCanvas.ActualWidth}x{_leftCanvas.ActualHeight}), RightCanvas=({_rightCanvas.ActualWidth}x{_rightCanvas.ActualHeight}), Visibility={_leftCanvas.Visibility}");

        EnsureSyntheticBackground(AmbientPalette.Neutral);
    }

    public bool HasCommittedPanelTexture => _crossfade.HasCommittedTexture;

    public async Task<bool> SetPanelTextureAsync(string? pageUrl)
    {
        if (!IsTextureLoadAllowed() || string.IsNullOrWhiteSpace(pageUrl))
            return false;

        if (string.Equals(_crossfade.CurrentUrl, pageUrl, StringComparison.OrdinalIgnoreCase)
            && !_crossfade.IsCrossfading
            && _leftCanvas.Background is ImageBrush)
            return true;

        if (string.Equals(_crossfade.NextUrl, pageUrl, StringComparison.OrdinalIgnoreCase) && _crossfade.IsCrossfading)
            return true;

        if (string.Equals(_inFlightTextureUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
        {
            AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync: Already in-flight for {DescribeTextureSource(pageUrl)}, skipping duplicate kick");
            return true;
        }

        var requestVersion = Interlocked.Increment(ref _textureRequestVersion);
        _inFlightTextureUrl = pageUrl;
        var textureSource = DescribeTextureSource(pageUrl);
        _textureLoadStartedUtc = DateTime.UtcNow;
        AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync: Starting texture load for {textureSource}");

        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _textureCts, cts);
        oldCts?.Cancel();

        try
        {
            var blurredTexture = await PanelBlurTextureGenerator
                .GenerateBlurredTextureAsync(pageUrl, cts.Token)
                .ConfigureAwait(true);

            if (cts.Token.IsCancellationRequested
                || requestVersion != Volatile.Read(ref _textureRequestVersion)
                || !IsTextureLoadAllowed())
            {
                AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync: Cancelled for {textureSource}");
                return false;
            }

            if (blurredTexture is null)
            {
                AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync: Blurred texture was null, keeping presented background");
                EnsureSyntheticBackgroundIfMissing(VisiblePalette(_targetPalette));
                EnsureFrameLoopActive();
                return false;
            }

            StartTextureCrossfade(pageUrl, blurredTexture, textureSource);
            EnsureFrameLoopActive();
            return true;
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync: OperationCanceledException for {textureSource}");
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync failed for {textureSource} ({ex.GetType().Name})");
            return false;
        }
        finally
        {
            CompleteTextureRequest(pageUrl, requestVersion, cts);
        }
    }

    public void ApplyPalette(AmbientPalette targetPalette, int durationMs = 1200, bool refreshSurface = true)
    {
        var target = VisiblePalette(targetPalette);
        if (durationMs <= 0 && !ShouldReduceMotion())
        {
            CommitShownPalette(target);
            if (refreshSurface)
                EnsureSyntheticBackgroundIfMissing(target);

            EnsureFrameLoopActive();
            return;
        }

        SetGlideTarget(target);

        if (_currentPalette.Equals(AmbientPalette.Transparent))
            SnapCurrentPaletteToTarget();

        if (refreshSurface)
            EnsureSyntheticBackgroundIfMissing(_targetPalette);

        if (ShouldReduceMotion())
        {
            SnapCurrentPaletteToTarget();
            UpdateStaticFrame();
            DetachFrameLoop();
            return;
        }

        EnsureFrameLoopActive();
    }

    /// <summary>
    /// Shows an already-eased palette. A non-opening frame cannot jump farther than one glide step; the first paint from an empty field is applied whole.
    /// </summary>
    public void PresentEasedPalette(AmbientPalette palette)
    {
        var target = VisiblePalette(palette);
        var opening = _currentPalette.Equals(AmbientPalette.Transparent)
            || _currentPalette.Equals(AmbientPalette.Neutral);
        if (!opening)
        {
            var distance = AmbientColorEngine.OklabPaletteDistance(_currentPalette, target);
            if (distance > AmbientColorEngine.MaxScrollGlideStep)
            {
                var pull = AmbientColorEngine.MaxScrollGlideStep / distance;
                target = AmbientPalette.MakeSymmetric(
                    AmbientColorEngine.InterpolatePaletteOklab(_currentPalette, target, pull));
            }
        }

        CommitShownPalette(target);
        UpdateEffectColors(target);
        EnsureFrameLoopActive();
    }

    internal AmbientPalette PresentedPalette => _currentPalette;

    public void SeedPalette(AmbientPalette palette)
    {
        var seed = VisiblePalette(palette);
        _currentPalette = seed;
        _targetPalette = seed;
        _currentPaletteOklab = AmbientColorEngine.ToOklabPalette(seed);
        _morphVelocity = default;
        UpdateEffectColors(seed);
        EnsureSyntheticBackgroundIfMissing(seed);
    }

    public void SetVisibility(bool visible, int transitionMs = 0)
    {
        var wasVisible = _targetOpacity > 0.001;
        if (wasVisible == visible)
        {
            if (visible && !ShouldReduceMotion() && IsPresentationActive())
            {
                EnsureCanvasSizeMonitoring();
                EnsureFrameLoopActive();
            }
            return;
        }

        _targetOpacity = visible ? 1.0 : 0.0;
        var transitionVersion = ++_visibilityTransitionVersion;
        AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetVisibility({visible}): LeftSize=({_leftCanvas.ActualWidth}x{_leftCanvas.ActualHeight}), RightSize=({_rightCanvas.ActualWidth}x{_rightCanvas.ActualHeight}), IsAttached={_isRenderingAttached}");

        if (!visible)
        {
            CancelPendingTextureLoad();
            SetCanvasOpacity(0.0, transitionMs, transitionVersion, detachWhenHidden: true);
            InvalidateCanvases();
            return;
        }

        if (_currentPalette.Equals(AmbientPalette.Transparent))
        {
            _currentPalette = AmbientPalette.Neutral;
            _targetPalette = AmbientPalette.Neutral;
            _currentPaletteOklab = AmbientColorEngine.ToOklabPalette(_currentPalette);
            UpdateEffectColors(_currentPalette);
            EnsureSyntheticBackgroundIfMissing(AmbientPalette.Neutral);
        }

        SetCanvasOpacity(1.0, transitionMs, transitionVersion, detachWhenHidden: false);
        if (ShouldReduceMotion())
        {
            UpdateStaticFrame();
            DetachFrameLoop();
            return;
        }

        if (IsPresentationActive())
        {
            EnsureCanvasSizeMonitoring();
            EnsureFrameLoopActive();
        }

        InvalidateCanvases();
    }

    public void SetTextureTransitionPaused(bool paused)
    {
        if (_disposed || _textureTransitionPaused == paused)
            return;

        _textureTransitionPaused = paused;
        if (paused)
        {
            CancelPendingTextureLoad();
            return;
        }

        if (_targetOpacity > 0.001
            && !ShouldReduceMotion()
            && IsPresentationActive())
        {
            EnsureFrameLoopActive();
        }
    }

    public void SnapToTransparent()
    {
        AppLogger.Info("ambient.diag", "FluidAmbientRenderer.SnapToTransparent");
        _visibilityTransitionVersion++;
        _currentPalette = AmbientPalette.Transparent;
        _targetPalette = AmbientPalette.Transparent;
        _currentPaletteOklab = AmbientColorEngine.ToOklabPalette(AmbientPalette.Transparent);
        _morphVelocity = default;
        _currentOpacity = 0.0;
        _targetOpacity = 0.0;
        _textureTransitionPaused = false;
        CancelPendingTextureLoad();
        _crossfade.Reset();
        _nextTextureBrush = null;
        _leftEffect.TextureBlend = 0.0;
        _rightEffect.TextureBlend = 0.0;
        _leftCanvas.Background = null;
        _rightCanvas.Background = null;
        _leftEffect.SecondaryInput = null;
        _rightEffect.SecondaryInput = null;
        _lastRenderedSyntheticPalette = AmbientPalette.Transparent;
        _leftCanvas.BeginAnimation(UIElement.OpacityProperty, null);
        _rightCanvas.BeginAnimation(UIElement.OpacityProperty, null);
        _leftCanvas.Opacity = _currentOpacity;
        _rightCanvas.Opacity = _currentOpacity;
        UpdateEffectColors(_currentPalette);
        DetachFrameLoop();
        DetachCanvasSizeMonitoring();
    }

    public void SetScrollOffset(double scrollOffset, double scrollVelocity)
    {
        if (!HasRenderableSurface())
        {
            DetachFrameLoop();
            return;
        }

        _scrollOffset = AmbientColorEngine.SanitizeFinite(scrollOffset, 0.0);
        _targetScrollVelocity = AmbientColorEngine.SanitizeFinite(scrollVelocity, 0.0);
        _lastScrollInputUtc = DateTime.UtcNow;
        EnsureFrameLoopActive();
    }

    public void SetGlideTarget(AmbientPalette targetPalette)
    {
        var target = VisiblePalette(targetPalette);
        var changed = !target.Equals(_targetPalette);
        _targetPalette = target;
        if (changed || !_targetPalette.Equals(_oklabTargetSource))
        {
            _oklabTargetSource = target;
            _targetPaletteOklab = AmbientColorEngine.ToOklabPalette(target);
        }

        if (_currentPalette.Equals(AmbientPalette.Transparent))
        {
            _currentPalette = target;
            _currentPaletteOklab = _targetPaletteOklab;
            _morphVelocity = default;
        }

        EnsureFrameLoopActive();
    }

    public void RefreshPresentationState()
    {
        if (!IsPresentationActive())
        {
            CancelPendingTextureLoad();
            DetachFrameLoop();
            return;
        }

        if (_targetOpacity > 0.001
            && UserPreferencesService.Instance.EnableDynamicAmbientMotion
            && !ShouldReduceMotion())
        {
            EnsureFrameLoopActive();
        }
    }

    public void CancelPendingTextureLoad()
    {
        if (_disposed)
            return;

        Interlocked.Increment(ref _textureRequestVersion);
        var cts = Interlocked.Exchange(ref _textureCts, null);
        cts?.Cancel();
        _inFlightTextureUrl = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DetachFrameLoop();
        _textureCts?.Cancel();
        _textureCts?.Dispose();
        DetachCanvasSizeMonitoring();

        _leftCanvas.Effect = null;
        _rightCanvas.Effect = null;
        _leftCanvas.Background = null;
        _rightCanvas.Background = null;
        _leftEffect.Input = null;
        _leftEffect.SecondaryInput = null;
        _rightEffect.Input = null;
        _rightEffect.SecondaryInput = null;
        _nextTextureBrush = null;
    }

    private bool IsTextureLoadAllowed()
        => !_disposed
           && !ShouldReduceMotion()
           && _targetOpacity > 0.001
           && UserPreferencesService.Instance.EnableDynamicAmbientMotion
           && IsPresentationActive()
           && !_textureTransitionPaused;

    private void StartTextureCrossfade(string pageUrl, ImageSource blurredTexture, string textureSource)
    {
        var brush = new ImageBrush(blurredTexture)
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center,
        };
        brush.Freeze();

        _crossfade.Begin(pageUrl);
        _nextTextureBrush = brush;
        _leftEffect.SecondaryInput = brush;
        _rightEffect.SecondaryInput = brush;
        _leftEffect.TextureBlend = 0.0;
        _rightEffect.TextureBlend = 0.0;
        AppLogger.Info("ambient.diag", $"FluidAmbientRenderer.SetPanelTextureAsync: Started crossfade for {textureSource} after {(DateTime.UtcNow - _textureLoadStartedUtc).TotalMilliseconds:0}ms.");
    }

    private void CompleteTextureRequest(string pageUrl, int requestVersion, CancellationTokenSource cts)
    {
        if (requestVersion == Volatile.Read(ref _textureRequestVersion)
            && string.Equals(_inFlightTextureUrl, pageUrl, StringComparison.OrdinalIgnoreCase))
        {
            _inFlightTextureUrl = null;
        }

        Interlocked.CompareExchange(ref _textureCts, null, cts);
        try { cts.Dispose(); } catch { }
    }

    private static string DescribeTextureSource(string? pageUrl)
    {
        if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        return "external-image";
    }

    private static AmbientPalette VisiblePalette(AmbientPalette palette)
        => palette.Equals(AmbientPalette.Transparent) ? AmbientPalette.Neutral : palette;

    private void CommitShownPalette(AmbientPalette target)
    {
        _targetPalette = target;
        _currentPalette = target;
        _currentPaletteOklab = AmbientColorEngine.ToOklabPalette(target);
        _targetPaletteOklab = _currentPaletteOklab;
        _oklabTargetSource = target;
        _morphVelocity = default;
    }

    private void SnapCurrentPaletteToTarget()
    {
        _currentPalette = _targetPalette;
        _currentPaletteOklab = AmbientColorEngine.ToOklabPalette(_currentPalette);
        _morphVelocity = default;
    }

    private void EnsureSyntheticBackgroundIfMissing(AmbientPalette palette)
    {
        if (_leftCanvas.Background is ImageBrush && _rightCanvas.Background is ImageBrush)
            return;

        EnsureSyntheticBackground(palette);
    }

    private void EnsureSyntheticBackground(AmbientPalette palette)
    {
        try
        {
            var effectivePalette = VisiblePalette(palette);
            if (_crossfade.HasCommittedTexture
                && _leftCanvas.Background is ImageBrush
                && _rightCanvas.Background is ImageBrush)
            {
                return;
            }

            if (_leftCanvas.Background is not null
                && _rightCanvas.Background is not null
                && effectivePalette.Equals(_lastRenderedSyntheticPalette))
                return;

            var synthetic = PanelBlurTextureGenerator.GenerateSyntheticBlobTexture(effectivePalette);
            var brush = new ImageBrush(synthetic)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };
            brush.Freeze();

            _lastRenderedSyntheticPalette = effectivePalette;
            _leftCanvas.Background = brush;
            _rightCanvas.Background = brush;
            _leftEffect.SecondaryInput = brush;
            _rightEffect.SecondaryInput = brush;
        }
        catch { }
    }

    private void SetCanvasOpacity(double target, int durationMs, int transitionVersion, bool detachWhenHidden)
    {
        var leftCurrent = SanitizeOpacity(_leftCanvas.Opacity);
        var rightCurrent = SanitizeOpacity(_rightCanvas.Opacity);

        _leftCanvas.BeginAnimation(UIElement.OpacityProperty, null);
        _rightCanvas.BeginAnimation(UIElement.OpacityProperty, null);

        if (durationMs <= 0 || ShouldReduceMotion())
        {
            _leftCanvas.Opacity = target;
            _rightCanvas.Opacity = target;
            _currentOpacity = target;
            if (detachWhenHidden)
                FinishHiddenVisibilityTransition(transitionVersion);
            return;
        }

        _currentOpacity = target;

        var duration = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 120, 220));
        var leftFade = new DoubleAnimation(leftCurrent, target, duration)
        {
            EasingFunction = SpringEase.Shared,
            FillBehavior = FillBehavior.HoldEnd,
        };
        var rightFade = new DoubleAnimation(rightCurrent, target, duration)
        {
            EasingFunction = SpringEase.Shared,
            FillBehavior = FillBehavior.HoldEnd,
        };
        leftFade.Completed += (_, _) =>
        {
            if (transitionVersion != _visibilityTransitionVersion)
                return;

            _leftCanvas.Opacity = target;
            _rightCanvas.Opacity = target;
            _leftCanvas.BeginAnimation(UIElement.OpacityProperty, null);
            _rightCanvas.BeginAnimation(UIElement.OpacityProperty, null);

            if (detachWhenHidden)
                FinishHiddenVisibilityTransition(transitionVersion);
        };

        _leftCanvas.BeginAnimation(UIElement.OpacityProperty, leftFade, HandoffBehavior.SnapshotAndReplace);
        _rightCanvas.BeginAnimation(UIElement.OpacityProperty, rightFade, HandoffBehavior.SnapshotAndReplace);
    }

    private void FinishHiddenVisibilityTransition(int transitionVersion)
    {
        if (transitionVersion != _visibilityTransitionVersion || _targetOpacity > 0.001)
            return;

        DetachFrameLoop();
        DetachCanvasSizeMonitoring();
    }

    private static double SanitizeOpacity(double opacity)
        => double.IsFinite(opacity) ? Math.Clamp(opacity, 0.0, 1.0) : 0.0;

    private void AttachFrameLoop()
    {
        if (_isRenderingAttached || _disposed)
            return;

        _isRenderingAttached = true;
        _lastFrameTime = DateTime.UtcNow;
        _frameLoopAttachedUtc = _lastFrameTime;
        _firstFrameLoggedForAttach = false;
        AmbientFrameTicker.Subscribe(OnCompositionRendering);
        AppLogger.Info("ambient.diag", $"FluidAmbientRenderer: Frame loop ATTACHED. LeftSize=({_leftCanvas.ActualWidth}x{_leftCanvas.ActualHeight})");
        InvalidateCanvases();
    }

    private void DetachFrameLoop()
    {
        if (!_isRenderingAttached)
            return;

        _isRenderingAttached = false;
        AmbientFrameTicker.Unsubscribe(OnCompositionRendering);
        AppLogger.Info("ambient.diag", "FluidAmbientRenderer: Frame loop DETACHED");
    }

    private void EnsureFrameLoopActive()
    {
        if (IsSoftwareRendering())
        {
            UpdateStaticFrame();
            return;
        }

        if (!_isRenderingAttached
            && _targetOpacity > 0.001
            && HasRenderableSurface()
            && IsPresentationActive())
            AttachFrameLoop();
    }

    private double ConsumeFrameDt(DateTime now)
    {
        var dateDt = Math.Clamp((now - _lastFrameTime).TotalSeconds, 0.001, 0.05);
        var dt = _renderDtOverrideSeconds is double renderDt && double.IsFinite(renderDt)
            ? Math.Clamp(renderDt, 0.001, 0.05)
            : dateDt;
        _renderDtOverrideSeconds = null;
        return dt;
    }

    private bool HasRenderableSurface()
        => (_leftCanvas.ActualWidth > 1 && _leftCanvas.ActualHeight > 1)
           || (_rightCanvas.ActualWidth > 1 && _rightCanvas.ActualHeight > 1);

    private void EnsureCanvasSizeMonitoring()
    {
        if (_pendingSizeReattach)
            return;

        _pendingSizeReattach = true;
        _leftCanvas.SizeChanged += OnCanvasSizeChanged;
        _rightCanvas.SizeChanged += OnCanvasSizeChanged;
    }

    private void DetachCanvasSizeMonitoring()
    {
        if (!_pendingSizeReattach)
            return;

        _leftCanvas.SizeChanged -= OnCanvasSizeChanged;
        _rightCanvas.SizeChanged -= OnCanvasSizeChanged;
        _pendingSizeReattach = false;
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!HasRenderableSurface())
        {
            DetachFrameLoop();
            return;
        }

        EnsureSyntheticBackgroundIfMissing(VisiblePalette(_currentPalette));
        EnsureFrameLoopActive();
        InvalidateCanvases();
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!TryBeginCompositionFrame(e))
            return;

        if (!IsPresentationActive())
        {
            DetachFrameLoop();
            return;
        }

        if (ShouldReduceMotion())
        {
            UpdateStaticFrame();
            DetachFrameLoop();
            return;
        }

        RenderFrame(DateTime.UtcNow);
    }

    private bool TryBeginCompositionFrame(EventArgs e)
    {
        if (e is not RenderingEventArgs rendering)
        {
            _renderDtOverrideSeconds = null;
            return true;
        }

        if (rendering.RenderingTime == _lastRenderingTime)
            return false;

        if (_lastRenderingTime != TimeSpan.MinValue)
        {
            var renderDt = AmbientColorEngine.SanitizeFinite(
                (rendering.RenderingTime - _lastRenderingTime).TotalSeconds, 0.0);
            _renderDtOverrideSeconds = renderDt > 0.0 ? Math.Clamp(renderDt, 0.001, 0.05) : null;
        }
        else
        {
            _renderDtOverrideSeconds = null;
        }

        _lastRenderingTime = rendering.RenderingTime;
        return true;
    }

    private void RenderFrame(DateTime now)
    {
        var hasCompositionStep = _renderDtOverrideSeconds is > 0;
        if (!hasCompositionStep && (now - _lastFrameTime).TotalMilliseconds < MinimumFrameIntervalMs)
            return;

        var dt = ConsumeFrameDt(now);
        _lastFrameTime = now;
        if (!_firstFrameLoggedForAttach)
        {
            _firstFrameLoggedForAttach = true;
            AppLogger.Info("ambient.diag", $"FluidAmbientRenderer: first frame {(now - _frameLoopAttachedUtc).TotalMilliseconds:0}ms after attach.");
        }

        _targetScrollVelocity = DecayStaleScrollVelocity(
            _targetScrollVelocity,
            now - _lastScrollInputUtc,
            dt);
        AdvanceFluidClock(dt);

        var scrollingFast = Math.Abs(_targetScrollVelocity) >= FastScrollFreezeVelocity;
        var reactsToScroll = UserPreferencesService.Instance.AmbientReactsToScroll;
        var parallaxOffset = reactsToScroll ? _scrollOffset * 0.12 : 0.0;
        var pushedVelocity = reactsToScroll ? _targetScrollVelocity : 0.0;
        PushScrollUniforms(now, parallaxOffset, pushedVelocity);

        if (Math.Abs(_leftCanvas.Opacity - _currentOpacity) > 0.0005)
            _leftCanvas.Opacity = _currentOpacity;
        if (Math.Abs(_rightCanvas.Opacity - _currentOpacity) > 0.0005)
            _rightCanvas.Opacity = _currentOpacity;

        if (_currentOpacity <= 0.001)
            return;

        MorphCurrentPalette(dt);
        AdvanceTextureCrossfade(dt);

        if (_leftCanvas.Background is null)
            EnsureSyntheticBackground(AmbientPalette.Neutral);

        var sinceTimePush = _lastFluidTimePushUtc == DateTime.MinValue
            ? ScrollFluidTimeIntervalMs
            : (now - _lastFluidTimePushUtc).TotalMilliseconds;
        if (ShouldPushFluidTime(sinceTimePush, scrollingFast))
        {
            _leftEffect.Time = _time;
            _rightEffect.Time = _time;
            _lastFluidTimePushUtc = now;
        }

        if (IsEffectColorUpdateDue(now))
            UpdateEffectColors(_currentPalette);
    }

    private void AdvanceFluidClock(double dt)
    {
        var animationSpeed = Math.Clamp(
            AmbientColorEngine.SanitizeFinite(UserPreferencesService.Instance.AmbientAnimationSpeed, 1.0),
            0.0,
            3.0);
        if (animationSpeed <= 0.001)
            return;

        _time = (_time + (dt * TimeAdvanceRate * animationSpeed)) % 12566.370614359172;
    }

    private void PushScrollUniforms(DateTime now, double parallaxOffset, double pushedVelocity)
    {
        // Scroll uniforms invalidate the shader, so they are written on a fixed cadence.
        var due = (now - _lastScrollUniformPushUtc).TotalMilliseconds >= ScrollUniformIntervalMs
            && (double.IsNaN(_lastPushedScrollOffset)
                || Math.Abs(_lastPushedScrollOffset - parallaxOffset) > 0.75
                || Math.Abs(_lastPushedScrollVelocity - pushedVelocity) > 8.0);
        if (!due)
            return;

        _leftEffect.ScrollOffset = parallaxOffset;
        _leftEffect.ScrollVelocity = pushedVelocity;
        _rightEffect.ScrollOffset = parallaxOffset;
        _rightEffect.ScrollVelocity = pushedVelocity;
        _lastPushedScrollOffset = parallaxOffset;
        _lastPushedScrollVelocity = pushedVelocity;
        _lastScrollUniformPushUtc = now;
    }

    private void MorphCurrentPalette(double dt)
    {
        if (_currentPalette.Equals(_targetPalette))
            return;

        if (!_targetPalette.Equals(_oklabTargetSource))
        {
            _oklabTargetSource = _targetPalette;
            _targetPaletteOklab = AmbientColorEngine.ToOklabPalette(_targetPalette);
        }

        // Omega 6 is the shared critically-damped colour spring.
        var nextOklab = AmbientColorEngine.SpringStepOklabPalette(
            _currentPaletteOklab, _targetPaletteOklab, ref _morphVelocity, 6.0, dt);
        if (AmbientColorEngine.OklabPaletteDistance(nextOklab, _targetPaletteOklab) < 0.02)
        {
            _currentPalette = _targetPalette;
            _currentPaletteOklab = _targetPaletteOklab;
            _morphVelocity = default;
            return;
        }

        _currentPalette = AmbientColorEngine.ToAmbientPalette(nextOklab);
        _currentPaletteOklab = nextOklab;
    }

    private void AdvanceTextureCrossfade(double dt)
    {
        if (_textureTransitionPaused || !_crossfade.IsCrossfading || _nextTextureBrush is null)
            return;

        var completedUrl = _crossfade.Advance(dt);
        if (Math.Abs(_leftEffect.TextureBlend - _crossfade.Blend) > 0.0005)
        {
            _leftEffect.TextureBlend = _crossfade.Blend;
            _rightEffect.TextureBlend = _crossfade.Blend;
        }

        if (completedUrl is null)
            return;

        _leftCanvas.Background = _nextTextureBrush;
        _rightCanvas.Background = _nextTextureBrush;
        _leftEffect.SecondaryInput = _nextTextureBrush;
        _rightEffect.SecondaryInput = _nextTextureBrush;
        _leftEffect.TextureBlend = 0.0;
        _rightEffect.TextureBlend = 0.0;
        _nextTextureBrush = null;
    }

    // The fluid clock advances on every presented frame, including while scrolling.
    internal static bool ShouldPushFluidTime(double sinceLastPushMs, bool scrolling)
    {
        _ = sinceLastPushMs;
        _ = scrolling;
        return true;
    }

    private static double DecayStaleScrollVelocity(double velocity, TimeSpan timeSinceInput, double elapsedSeconds)
    {
        velocity = AmbientColorEngine.SanitizeFinite(velocity, 0.0);
        if (timeSinceInput.TotalMilliseconds <= ScrollVelocityIdleDelayMs)
            return velocity;

        var seconds = Math.Clamp(elapsedSeconds, 0.0, 0.05);
        var decayed = velocity * Math.Exp(-seconds / ScrollVelocityDecaySeconds);
        return Math.Abs(decayed) < 1.0 ? 0.0 : decayed;
    }

    internal static bool IsSoftwareRendering()
    {
        try
        {
            if ((RenderCapability.Tier >> 16) == 0)
                return true;
        }
        catch
        {
            return true;
        }

        try
        {
            return RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly;
        }
        catch
        {
            return false;
        }
    }

    private static bool ShouldReduceMotion()
    {
        if (UserPreferencesService.Instance.ReduceMotion)
            return true;

        try
        {
            return !SystemParameters.ClientAreaAnimation;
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
            return _isPresentationActive?.Invoke() ?? true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateStaticFrame()
    {
        _currentOpacity = _targetOpacity;
        _leftCanvas.Opacity = _currentOpacity;
        _rightCanvas.Opacity = _currentOpacity;

        if (_currentOpacity <= 0.001)
            return;

        _leftEffect.Time = _time;
        _rightEffect.Time = _time;
        UpdateEffectColors(_targetPalette);
    }

    private void UpdateEffectColors(AmbientPalette palette)
    {
        var style = (double)UserPreferencesService.Instance.DynamicAmbientShapeStyle;
        var intensity = UserPreferencesService.Instance.AmbientIntensity;
        if (_hasAppliedEffectColors
            && _lastEffectPalette.Equals(palette)
            && Math.Abs(_lastEffectShapeStyle - style) < 0.0001
            && Math.Abs(_lastEffectIntensity - intensity) < 0.0001)
        {
            return;
        }

        _leftEffect.DominantColor = palette.DominantLeft;
        _leftEffect.AccentColor = palette.AccentLeft;
        _leftEffect.DeepColor = palette.DeepLeft;
        _leftEffect.ShapeStyle = style;
        _leftEffect.Intensity = intensity;

        _rightEffect.DominantColor = palette.DominantRight;
        _rightEffect.AccentColor = palette.AccentRight;
        _rightEffect.DeepColor = palette.DeepRight;
        _rightEffect.ShapeStyle = style;
        _rightEffect.Intensity = intensity;

        _lastEffectPalette = palette;
        _lastEffectShapeStyle = style;
        _lastEffectIntensity = intensity;
        _hasAppliedEffectColors = true;
        _lastEffectColorUpdateUtc = DateTime.UtcNow;
        EffectColorUpdateCount++;
    }

    private bool IsEffectColorUpdateDue(DateTime now)
    {
        if (!_hasAppliedEffectColors || _lastEffectColorUpdateUtc == DateTime.MinValue)
            return true;

        return (now - _lastEffectColorUpdateUtc).TotalMilliseconds >= EffectColorUpdateThrottleMs;
    }

    private void InvalidateCanvases()
    {
        try
        {
            _leftCanvas.InvalidateVisual();
            _rightCanvas.InvalidateVisual();
        }
        catch { }
    }
}
