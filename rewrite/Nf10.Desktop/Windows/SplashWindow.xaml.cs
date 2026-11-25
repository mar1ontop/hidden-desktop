using System;
using System.ComponentModel;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Windows.Threading;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class SplashWindow : Window
{
    private const string DefaultHeadline = "Preparing your library";
    private static readonly string[] DotFrames = [".", "..", "..."];

    private DispatcherTimer? _dotTimer;
    private int _dotFrame;

    private DateTime _lastProgressAnimationUtc = DateTime.MinValue;
    private double _displayedProgress;
    private bool _isClosed;
    private bool _isClosing;
    private bool _allowClose;
    private TaskCompletionSource? _closedTcs;
    private DispatcherTimer? _closeFallbackTimer;
    private DoubleAnimation? _fadeOutAnimation;
    private DoubleAnimation? _progressAnimation;
    private Storyboard? _startupStoryboard;

    public SplashWindow()
    {
        InitializeComponent();
        Closed += OnClosed;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        ClearProgressAnimation();
        DetachFadeOutAnimation();
        StopStartupAnimation();
        StopDotTimer();
        _closeFallbackTimer?.Stop();
        _closeFallbackTimer = null;
        _isClosed = true;
        _isClosing = false;

        _setupTask?.TrySetResult(false);
        _setupTask = null;
        _closedTcs?.TrySetResult();
        _closedTcs = null;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            _isClosed = true;
            _setupTask?.TrySetResult(false);
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        if (_isClosing)
        {
            return;
        }


        base.OnClosing(e);
        e.Cancel = true;

        BeginFadeOutAndClose();
    }

    private void BeginFadeOutAndClose()
    {
        _isClosing = true;
        _setupTask?.TrySetResult(false);

        StopStartupAnimation();
        StopDotTimer();

        ClearProgressAnimation();
        BeginAnimation(OpacityProperty, null);

        if (UserPreferencesService.Instance.ReduceMotion)
        {
            Opacity = 0;
            _allowClose = true;
            _isClosing = false;
            try { Close(); } catch (InvalidOperationException) { }
            return;
        }

        Topmost = false;
        ShowInTaskbar = false;

        DetachFadeOutAnimation();
        _fadeOutAnimation = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        _fadeOutAnimation.Completed += OnFadeOutCompleted;

        _closeFallbackTimer?.Stop();
        _closeFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _closeFallbackTimer.Tick += (_, _) => OnFadeOutCompleted(null, EventArgs.Empty);
        _closeFallbackTimer.Start();

        BeginAnimation(OpacityProperty, _fadeOutAnimation, HandoffBehavior.SnapshotAndReplace);
    }

    private void DetachFadeOutAnimation()
    {
        if (_fadeOutAnimation is null)
        {
            return;
        }

        _fadeOutAnimation.Completed -= OnFadeOutCompleted;
        _fadeOutAnimation = null;
    }

    private void OnFadeOutCompleted(object? sender, EventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        DetachFadeOutAnimation();
        _closeFallbackTimer?.Stop();
        _closeFallbackTimer = null;

        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        _allowClose = true;

        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {

        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            VersionText.Text = $"Build {GetBuildDisplayVersion()}";
        }
        catch
        {

            if (VersionText != null) VersionText.Text = "Build unknown";
        }

        if (UserPreferencesService.Instance.ReduceMotion)
        {
            SetStartupFinalState();
        }
        else
        {
            StartDotTimer();

            if (TryFindResource("StartupStoryboard") is Storyboard startup)
            {
                _startupStoryboard = startup;
                startup.Completed += OnStartupAnimationCompleted;
                startup.Begin(this);
            }
            else
            {
                SetStartupFinalState();
            }
        }
    }

    private static string GetBuildDisplayVersion()
    {
        var assembly = typeof(SplashWindow).Assembly;

        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var displayVersion = informationalVersion.Trim();
            var metadataSeparator = displayVersion.IndexOf('+');
            if (metadataSeparator > 0)
            {
                displayVersion = displayVersion[..metadataSeparator];
            }

            if (!string.IsNullOrWhiteSpace(displayVersion))
            {
                return displayVersion;
            }
        }

        var fileVersion = assembly
            .GetCustomAttribute<AssemblyFileVersionAttribute>()
            ?.Version;
        if (!string.IsNullOrWhiteSpace(fileVersion))
        {
            return fileVersion;
        }

        return assembly.GetName().Version?.ToString() ?? "unknown";
    }

    public Task WaitForClosedAsync()
    {
        if (_isClosed)
        {
            return Task.CompletedTask;
        }

        _closedTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _closedTcs.Task;
    }


    public void CloseForHandoff()
    {
        if (_isClosed || _isClosing)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            try
            {
                _ = Dispatcher.BeginInvoke(CloseForHandoff);
            }
            catch (TaskCanceledException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        _closeFallbackTimer?.Stop();
        _closeFallbackTimer = null;
        DetachFadeOutAnimation();
        StopStartupAnimation();
        StopDotTimer();
        ClearProgressAnimation();
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        _allowClose = true;
        _isClosing = false;

        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {

        }
    }


    public bool IsUserInteractive => IsInteractive;

    private void OnStartupAnimationCompleted(object? sender, EventArgs e)
    {
        if (sender is Storyboard storyboard && ReferenceEquals(_startupStoryboard, storyboard))
        {
            storyboard.Completed -= OnStartupAnimationCompleted;
            _startupStoryboard = null;
        }

        if (LogoImage is not null)
        {
            LogoImage.BeginAnimation(OpacityProperty, null);
            LogoImage.Opacity = 1;
        }
    }

    private void StopStartupAnimation()
    {
        if (_startupStoryboard is null)
        {
            return;
        }

        _startupStoryboard.Completed -= OnStartupAnimationCompleted;
        try { _startupStoryboard.Stop(this); } catch { }
        _startupStoryboard = null;
    }

    private void SetStartupFinalState()
    {
        StopDotTimer();
        BeginAnimation(OpacityProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LogoImage.BeginAnimation(OpacityProperty, null);
        StatusPanel.BeginAnimation(OpacityProperty, null);
        ProgressTranslate.BeginAnimation(TranslateTransform.YProperty, null);

        Opacity = 1;
        WindowScale.ScaleX = 1;
        WindowScale.ScaleY = 1;
        LogoImage.Opacity = 1;
        StatusPanel.Opacity = 1;
        ProgressTranslate.Y = 0;
    }

    private bool IsInteractive => !_isClosed && !_isClosing;

    private void InvokeOnUiThread(Action action)
    {
        if (!IsInteractive)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            try
            {
                _ = Dispatcher.BeginInvoke(action);
            }
            catch (TaskCanceledException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        if (!IsInteractive)
        {
            return;
        }

        action();
    }

    public void SetStatus(string text)
    {
        InvokeOnUiThread(() =>
        {
            if (!IsInteractive)
            {
                return;
            }

            if (SetupActionPanel.Visibility == Visibility.Visible)
            {
                if (string.Equals(StatusText.Text, text, StringComparison.Ordinal))
                {
                    return;
                }
            }
            else if (string.Equals(StatusText.Text, text, StringComparison.Ordinal))
            {
                return;
            }

            StatusText.Text = text;
        });
    }

    public void SetDetail(string text)
    {
        InvokeOnUiThread(() =>
        {
            if (!IsInteractive)
            {
                return;
            }

            var detail = text ?? string.Empty;
            if (string.Equals(StatusDetailText.Text, detail, StringComparison.Ordinal))
            {
                return;
            }

            StatusDetailText.Text = detail;
        });
    }

    public void SetProgress(double value)
    {
        InvokeOnUiThread(() =>
        {
            if (!IsInteractive)
            {
                return;
            }

            var target = Math.Clamp(value, 0, 100);

            var current = _displayedProgress;
            var delta = Math.Abs(target - current);
            if (delta < 0.1)
            {
                ClearProgressAnimation();
                WarmupProgressBar.Value = target;
                _displayedProgress = target;
                WarmupPercentText.Text = $"{target:0}%";
                return;
            }

            var now = DateTime.UtcNow;
            var shouldAnimate = !UserPreferencesService.Instance.ReduceMotion
                && target < 100 &&
                delta >= 1.2 &&
                (now - _lastProgressAnimationUtc) >= TimeSpan.FromMilliseconds(90);

            if (!shouldAnimate)
            {
                ClearProgressAnimation();
                WarmupProgressBar.Value = target;
                _displayedProgress = target;
                WarmupPercentText.Text = $"{target:0}%";
                return;
            }

            _lastProgressAnimationUtc = now;
            ClearProgressAnimation();
            var durationMs = Math.Clamp(90 + (int)(delta * 5), 100, 220);
            var anim = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            };
            _progressAnimation = anim;
            anim.Completed += OnProgressAnimationCompleted;

            WarmupProgressBar.BeginAnimation(System.Windows.Controls.ProgressBar.ValueProperty, anim, HandoffBehavior.SnapshotAndReplace);
            WarmupPercentText.Text = $"{current:0}%";
        });
    }

    private TaskCompletionSource<bool>? _setupTask;


    public Task<bool> PromptSetupAsync(string title, string instruction, string buttonText, bool showRetry = false)
    {
        if (!IsInteractive)
        {
            return Task.FromResult(false);
        }

        if (!Dispatcher.CheckAccess())
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return Task.FromResult(false);
            }

            try
            {
                return Dispatcher.InvokeAsync(() => PromptSetupAsync(title, instruction, buttonText, showRetry)).Task.Unwrap();
            }
            catch (TaskCanceledException)
            {
                return Task.FromResult(false);
            }
            catch (InvalidOperationException)
            {
                return Task.FromResult(false);
            }
        }

        if (!IsInteractive)
        {
            return Task.FromResult(false);
        }


        _setupTask?.TrySetResult(false);
        _setupTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        StopDotTimer();
        SetupTitle.Text = title;
        SetupInstructionText.Text = instruction;
        SetupActionButton.Content = buttonText;
        SetupRetryButton.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;

        NormalStatusPanel.Visibility = Visibility.Collapsed;
        SetupActionPanel.Visibility = Visibility.Visible;
        Topmost = false;
        SetupActionButton.Focus();

        return _setupTask.Task;
    }

    private void OnSetupActionClick(object sender, RoutedEventArgs e)
    {
        var task = _setupTask;
        _setupTask = null;
        task?.TrySetResult(true);
        RestoreNormalStatusPanel();
    }

    private void OnSetupRetryClick(object sender, RoutedEventArgs e)
    {
        var task = _setupTask;
        _setupTask = null;
        task?.TrySetResult(false);
        RestoreNormalStatusPanel();
    }

    private void RestoreNormalStatusPanel()
    {
        SetupActionPanel.Visibility = Visibility.Collapsed;
        NormalStatusPanel.Visibility = Visibility.Visible;
        SetupTitle.Text = DefaultHeadline + DotFrames[_dotFrame];
        Topmost = true;
    }

    private void ClearProgressAnimation()
    {
        if (_progressAnimation is null)
        {
            WarmupProgressBar.BeginAnimation(System.Windows.Controls.ProgressBar.ValueProperty, null);
            return;
        }

        _progressAnimation.Completed -= OnProgressAnimationCompleted;
        _progressAnimation = null;
        WarmupProgressBar.BeginAnimation(System.Windows.Controls.ProgressBar.ValueProperty, null);
    }

    private void OnProgressAnimationCompleted(object? sender, EventArgs e)
    {
        if (sender is not DoubleAnimation anim || !ReferenceEquals(anim, _progressAnimation))
        {
            return;
        }

        _displayedProgress = anim.To ?? _displayedProgress;
        WarmupPercentText.Text = $"{_displayedProgress:0}%";
        ClearProgressAnimation();
    }


    private void OnDragWindow(object sender, MouseButtonEventArgs e)
    {
        if (!WindowDragHelper.ShouldBeginDrag(e))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {

        }
    }

    private void StartDotTimer()
    {
        if (_dotTimer is not null)
        {
            return;
        }

        _dotFrame = 0;
        SetupTitle.Text = DefaultHeadline + DotFrames[0];
        _dotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _dotTimer.Tick += OnDotTimerTick;
        _dotTimer.Start();
    }

    private void StopDotTimer()
    {
        if (_dotTimer is null)
        {
            return;
        }

        _dotTimer.Stop();
        _dotTimer.Tick -= OnDotTimerTick;
        _dotTimer = null;
    }

    private void OnDotTimerTick(object? sender, EventArgs e)
    {
        if (!IsInteractive)
        {
            StopDotTimer();
            return;
        }

        _dotFrame = (_dotFrame + 1) % DotFrames.Length;
        SetupTitle.Text = DefaultHeadline + DotFrames[_dotFrame];
    }
}
