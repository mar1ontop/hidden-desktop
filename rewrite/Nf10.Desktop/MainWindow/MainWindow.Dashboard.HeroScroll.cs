using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using WinForms = System.Windows.Forms;
using Nf10.Core.Bridge;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private DateTime _heroAutoScrollLastLayoutNudgeUtc = DateTime.MinValue;
    private DateTime _heroAutoScrollSuppressLayoutNudgeUntilUtc = DateTime.MinValue;
    private double _heroAutoScrollLastLayoutScrollableWidth = double.NaN;
    private int _heroAutoScrollLastChildCount = -1;
    private bool _heroAutoScrollLayoutNudgeQueued;
    private DispatcherTimer? _heroAutoScrollEdgeResumeTimer;

    private bool IsHeroManualInteractionCooldownActive()
        => DateTime.UtcNow < _heroManualInteractionUntilUtc;


    private bool TryGetActiveHorizontalAutoScrollRail(
        out ScrollViewer scrollViewer,
        out int itemCount,
        out bool isMouseOver,
        out bool isHomeHeroRail)
    {
        scrollViewer = null!;
        itemCount = 0;
        isMouseOver = false;
        isHomeHeroRail = false;

        if (_isWindowClosed ||
            UserPreferencesService.Instance.ReduceMotion ||
            !IsVisible ||
            WindowState == WindowState.Minimized ||
            !IsActive)
        {
            return false;
        }


        if (_dashboardSection == DashboardSectionMode.Home &&
            !_isSearchModeActive &&
            !_isBookmarksDashboardActive &&
            _heroRailPopulateDepth == 0 &&
            HeroRailContainer is not null &&
            HeroRailScrollViewer is not null &&
            HeroRailPanel is not null &&
            HeroRailContainer.Visibility == Visibility.Visible &&
            HeroRailScrollViewer.IsVisible &&
            HeroRailContainer.IsVisible &&
            HeroRailPanel.Children.Count > 0 &&
            (SeriesScrollViewer is null || SeriesScrollViewer.Visibility != Visibility.Visible))
        {
            scrollViewer = HeroRailScrollViewer;
            itemCount = HeroRailPanel.Children.Count;
            isMouseOver = HeroRailContainer.IsMouseOver;
            isHomeHeroRail = true;
            return true;
        }

        return false;
    }

    private bool IsHeroAutoScrollContextReady()
        => TryGetActiveHorizontalAutoScrollRail(out _, out _, out _, out _);

    private void MarkHeroManualInteraction()
    {
        _heroManualInteractionUntilUtc = DateTime.UtcNow.Add(HeroManualScrollCooldown);
        StopHeroAutoScroll();


        ScheduleHeroAutoScrollEdgeResume(HeroManualScrollCooldown.TotalMilliseconds);
    }

    private void OnHeroRailScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isWindowClosed || _heroRailPopulateDepth > 0)
        {
            return;
        }

        EnsureHeroAutoScrollRunning();
    }

    private void OnHeroRailPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {


        OnHeroRailLayoutUpdated(sender, e);
    }

    private void OnHeroRailLayoutUpdated(object? sender, EventArgs e)
    {
        if (_isWindowClosed ||
            !TryGetActiveHorizontalAutoScrollRail(out var scrollViewer, out var childCount, out _, out var isHomeHero) ||
            (isHomeHero && _heroRailPopulateDepth > 0))
        {
            return;
        }


        if (_heroAutoScrollRenderingActive ||
            DateTime.UtcNow < _heroAutoScrollSuppressLayoutNudgeUntilUtc)
        {
            return;
        }

        var scrollableWidth = scrollViewer.ScrollableWidth;
        if (!double.IsFinite(scrollableWidth) || scrollableWidth <= 1)
        {
            _heroAutoScrollLastLayoutScrollableWidth = scrollableWidth;
            _heroAutoScrollLastChildCount = childCount;
            return;
        }


        if (childCount == _heroAutoScrollLastChildCount &&
            double.IsFinite(_heroAutoScrollLastLayoutScrollableWidth) &&
            Math.Abs(scrollableWidth - _heroAutoScrollLastLayoutScrollableWidth) < 0.5)
        {
            return;
        }

        _heroAutoScrollLastLayoutScrollableWidth = scrollableWidth;
        _heroAutoScrollLastChildCount = childCount;

        var now = DateTime.UtcNow;
        if ((now - _heroAutoScrollLastLayoutNudgeUtc).TotalMilliseconds < 280)
        {
            return;
        }

        if (_heroAutoScrollLayoutNudgeQueued)
        {
            return;
        }

        _heroAutoScrollLayoutNudgeQueued = true;
        _heroAutoScrollLastLayoutNudgeUtc = now;
        Dispatcher.BeginInvoke(() =>
        {
            _heroAutoScrollLayoutNudgeQueued = false;
            if (_isWindowClosed ||
                _heroAutoScrollRenderingActive ||
                !IsHeroAutoScrollContextReady())
            {
                return;
            }

            if (TryGetActiveHorizontalAutoScrollRail(out var sv, out _, out _, out _) &&
                sv.ScrollableWidth > 1)
            {
                EnsureHeroAutoScrollRunning();
            }
        }, DispatcherPriority.ContextIdle);
    }

    private void OnHeroAutoScrollWindowPresentationChanged()
    {
        if (_isWindowClosed)
        {
            return;
        }

        if (!IsHeroAutoScrollContextReady())
        {
            DetachHeroAutoScrollRenderingLoop();
            CancelHeroAutoScrollEdgeResume();
            return;
        }

        EnsureHeroAutoScrollRunning();
    }

    private void PauseHeroAutoScrollForPresentation()
    {
        DetachHeroAutoScrollRenderingLoop();
        CancelHeroAutoScrollEdgeResume();
    }

    private void AttachHeroAutoScrollRenderingLoop()
    {
        if (_heroAutoScrollRenderingActive)
        {
            return;
        }

        _heroAutoScrollRenderingActive = true;
        _heroAutoScrollLastRenderingTime = TimeSpan.MinValue;
        CompositionTarget.Rendering += OnHeroAutoScrollRendering;
    }

    private void DetachHeroAutoScrollRenderingLoop()
    {
        if (!_heroAutoScrollRenderingActive)
        {
            return;
        }

        _heroAutoScrollRenderingActive = false;
        CompositionTarget.Rendering -= OnHeroAutoScrollRendering;
        _heroAutoScrollLastRenderingTime = TimeSpan.MinValue;
    }

    private void CancelHeroAutoScrollEdgeResume()
    {
        if (_heroAutoScrollEdgeResumeTimer is null)
        {
            return;
        }

        _heroAutoScrollEdgeResumeTimer.Stop();
        _heroAutoScrollEdgeResumeTimer.Tick -= OnHeroAutoScrollEdgeResumeTick;
        _heroAutoScrollEdgeResumeTimer = null;
        _heroAutoScrollEdgePauseMs = 0;
    }

    private void ScheduleHeroAutoScrollEdgeResume(double pauseMs)
    {
        CancelHeroAutoScrollEdgeResume();
        if (pauseMs <= 0)
        {
            return;
        }

        _heroAutoScrollEdgePauseMs = pauseMs;
        _heroAutoScrollVelocity = 0;
        _heroAutoScrollLastPhysicsUtc = DateTime.UtcNow;
        DetachHeroAutoScrollRenderingLoop();

        var timer = new DispatcherTimer
        {


            Interval = TimeSpan.FromMilliseconds(Math.Clamp(pauseMs, 80, 10000)),
        };
        _heroAutoScrollEdgeResumeTimer = timer;
        timer.Tick += OnHeroAutoScrollEdgeResumeTick;
        timer.Start();
    }

    private void OnHeroAutoScrollEdgeResumeTick(object? sender, EventArgs e)
    {
        CancelHeroAutoScrollEdgeResume();

        if (!TryGetActiveHorizontalAutoScrollRail(out _, out _, out var isMouseOver, out var isHomeHero))
        {
            return;
        }


        var remainingCooldown = _heroManualInteractionUntilUtc - DateTime.UtcNow;
        if (remainingCooldown > TimeSpan.Zero)
        {
            ScheduleHeroAutoScrollEdgeResume(Math.Max(80, remainingCooldown.TotalMilliseconds + 16));
            return;
        }


        if (!isMouseOver)
        {
            _heroAutoScrollPausedByHover = false;
        }

        if (_heroAutoScrollPausedByHover ||
            isMouseOver ||
            (isHomeHero && (_heroRailDragScrolling || _heroManualScrollTimer is { IsEnabled: true })))
        {
            return;
        }


        _heroAutoScrollVelocity = HeroAutoScrollCruiseSpeed * _heroAutoScrollDirection;
        _heroAutoScrollLastPhysicsUtc = DateTime.UtcNow;
        AttachHeroAutoScrollRenderingLoop();
    }


    private const double HeroAutoScrollCruiseSpeed = 36.0;

    private void OnHeroAutoScrollRendering(object? sender, EventArgs e)
    {
        if (!_heroAutoScrollRenderingActive)
        {
            return;
        }

        if (ShouldPauseGpuRendering())
        {
            StopHeroAutoScroll();
            return;
        }

        if (!TryGetActiveHorizontalAutoScrollRail(out var scrollViewer, out _, out var isMouseOver, out var isHomeHero))
        {
            if (_heroRailPopulateDepth == 0)
            {
                StopHeroAutoScroll();
            }
            else
            {
                _heroAutoScrollLastRenderingTime = TimeSpan.MinValue;
                DetachHeroAutoScrollRenderingLoop();
            }

            return;
        }

        if (_heroAutoScrollPausedByHover ||
            isMouseOver ||
            (isHomeHero && (_heroRailDragScrolling || _heroManualScrollTimer is { IsEnabled: true })) ||
            IsHeroManualInteractionCooldownActive())
        {
            if (isMouseOver)
            {
                _heroAutoScrollPausedByHover = true;
            }

            _heroAutoScrollLastRenderingTime = TimeSpan.MinValue;
            DetachHeroAutoScrollRenderingLoop();
            return;
        }

        double deltaSeconds;
        if (e is RenderingEventArgs renderingArgs)
        {
            if (renderingArgs.RenderingTime == _heroAutoScrollLastRenderingTime)
            {
                return;
            }

            if (_heroAutoScrollLastRenderingTime == TimeSpan.MinValue)
            {
                deltaSeconds = 1.0 / 60.0;
            }
            else
            {
                deltaSeconds = (renderingArgs.RenderingTime - _heroAutoScrollLastRenderingTime).TotalSeconds;

                if (deltaSeconds <= 0)
                {
                    return;
                }
            }

            _heroAutoScrollLastRenderingTime = renderingArgs.RenderingTime;
        }
        else
        {
            deltaSeconds = 1.0 / 60.0;
        }

        deltaSeconds = Math.Clamp(deltaSeconds, 0.001, 0.05);

        var maxOffset = scrollViewer.ScrollableWidth;
        if (!double.IsFinite(maxOffset) || maxOffset <= 1)
        {
            if (_heroRailPopulateDepth == 0)
            {
                StopHeroAutoScroll();
            }
            else
            {
                _heroAutoScrollLastRenderingTime = TimeSpan.MinValue;
                DetachHeroAutoScrollRenderingLoop();
            }

            return;
        }

        const double edgePauseMs = 450.0;
        const double accelSeconds = 0.25;

        var currentOffset = scrollViewer.HorizontalOffset;
        if (!double.IsFinite(currentOffset)) currentOffset = 0.0;
        var targetSpeed = HeroAutoScrollCruiseSpeed * _heroAutoScrollDirection;
        var reachedEdge = false;

        if (_heroAutoScrollDirection > 0)
        {
            if (currentOffset >= maxOffset - 0.5)
            {
                scrollViewer.ScrollToHorizontalOffset(maxOffset);
                _heroAutoScrollSuppressLayoutNudgeUntilUtc = DateTime.UtcNow.AddMilliseconds(140);
                _heroAutoScrollDirection = -1;
                reachedEdge = true;
            }
        }
        else
        {
            if (currentOffset <= 0.5)
            {
                scrollViewer.ScrollToHorizontalOffset(0);
                _heroAutoScrollSuppressLayoutNudgeUntilUtc = DateTime.UtcNow.AddMilliseconds(140);
                _heroAutoScrollDirection = 1;
                reachedEdge = true;
            }
        }

        if (reachedEdge)
        {
            ScheduleHeroAutoScrollEdgeResume(edgePauseMs);
            return;
        }

        var blend = 1.0 - Math.Exp(-deltaSeconds / accelSeconds);
        _heroAutoScrollVelocity += (targetSpeed - _heroAutoScrollVelocity) * blend;

        if (Math.Abs(_heroAutoScrollVelocity) < 0.01 && Math.Abs(targetSpeed) < 0.01)
        {
            DetachHeroAutoScrollRenderingLoop();
            return;
        }

        var nextOffset = Math.Clamp(currentOffset + _heroAutoScrollVelocity * deltaSeconds, 0, maxOffset);
        var appliedDelta = nextOffset - currentOffset;
        if (Math.Abs(appliedDelta) < 0.0001)
        {
            if (Math.Abs(_heroAutoScrollVelocity) < 0.05 && Math.Abs(targetSpeed) < 0.05)
            {
                DetachHeroAutoScrollRenderingLoop();
            }

            return;
        }

        scrollViewer.ScrollToHorizontalOffset(nextOffset);
        SmoothScroll.TrackHorizontalOffset(scrollViewer, nextOffset);
        _heroAutoScrollSuppressLayoutNudgeUntilUtc = DateTime.UtcNow.AddMilliseconds(140);
    }

    private string? _heroCenteredBackdropUrl;

    private void OnHeroRailScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.HorizontalChange == 0 && e.ViewportWidthChange == 0 && e.ExtentWidthChange == 0)
        {
            return;
        }

        UpdateHeroBackdropForCenteredCard();
    }

    private void UpdateHeroBackdropForCenteredCard()
    {
        if (_isWindowClosed ||
            _dashboardSection != DashboardSectionMode.Home ||
            _isSearchModeActive ||
            _isBookmarksDashboardActive ||
            _heroRailPopulateDepth > 0 ||
            HeroRailScrollViewer is null ||
            HeroRailPanel is null ||
            HeroRailPanel.Children.Count == 0 ||
            HeroRailScrollViewer.ViewportWidth <= 1)
        {
            return;
        }

        var centerOffset = HeroRailScrollViewer.HorizontalOffset + (HeroRailScrollViewer.ViewportWidth / 2.0);
        var stride = DashboardCardFactory.HeroCardWidth + 10.0;
        var centeredIndex = (int)Math.Round((centerOffset - (DashboardCardFactory.HeroCardWidth / 2.0)) / stride);
        centeredIndex = Math.Clamp(centeredIndex, 0, HeroRailPanel.Children.Count - 1);

        if (HeroRailPanel.Children[centeredIndex] is not FrameworkElement { Tag: MangaCard card } ||
            string.IsNullOrWhiteSpace(card.ImageUrl) ||
            string.Equals(_heroCenteredBackdropUrl, card.ImageUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _heroCenteredBackdropUrl = card.ImageUrl;
        SetHeroBackdrop(card.ImageUrl);
    }

    private void StartHeroAutoScroll(bool resetMotion = true)
    {
        if (!TryGetActiveHorizontalAutoScrollRail(out var scrollViewer, out _, out var isMouseOver, out var isHomeHero) ||
            isMouseOver ||
            (isHomeHero && (_heroRailDragScrolling || _heroManualScrollTimer is { IsEnabled: true })) ||
            IsHeroManualInteractionCooldownActive())
        {
            return;
        }


        _heroAutoScrollPausedByHover = false;

        var sw = scrollViewer.ScrollableWidth;
        if (!double.IsFinite(sw) || sw <= 1)
        {
            return;
        }

        if (resetMotion || !_heroAutoScrollRenderingActive)
        {
            _heroAutoScrollDirection = scrollViewer.HorizontalOffset >= scrollViewer.ScrollableWidth - 0.5
                ? -1
                : (scrollViewer.HorizontalOffset <= 0.5 ? 1 : _heroAutoScrollDirection);
            if (_heroAutoScrollDirection == 0)
            {
                _heroAutoScrollDirection = 1;
            }


            _heroAutoScrollVelocity = HeroAutoScrollCruiseSpeed * _heroAutoScrollDirection;
            CancelHeroAutoScrollEdgeResume();
            SmoothScroll.ResetTarget(scrollViewer);
        }

        _heroAutoScrollLastPhysicsUtc = DateTime.UtcNow;
        AttachHeroAutoScrollRenderingLoop();
    }

    private void ResumeHeroAutoScroll()
    {
        if (!TryGetActiveHorizontalAutoScrollRail(out _, out _, out var isMouseOver, out var isHomeHero))
        {
            StopHeroAutoScroll();
            return;
        }

        if (isMouseOver ||
            (isHomeHero && (_heroRailPopulateDepth > 0 || _heroRailDragScrolling || _heroManualScrollTimer is { IsEnabled: true })) ||
            IsHeroManualInteractionCooldownActive())
        {
            return;
        }

        _heroAutoScrollPausedByHover = false;
        _heroAutoScrollLastPhysicsUtc = DateTime.UtcNow;
        StartHeroAutoScroll(resetMotion: true);
    }

    private void PauseHeroAutoScrollForHover()
    {
        _heroAutoScrollPausedByHover = true;
        _heroAutoScrollLastPhysicsUtc = DateTime.UtcNow;
        DetachHeroAutoScrollRenderingLoop();
        CancelHeroAutoScrollEdgeResume();
    }
}
