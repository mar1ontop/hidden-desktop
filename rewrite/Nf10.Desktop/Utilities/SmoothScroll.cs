using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Collections.Generic;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public enum ScrollOrientation
{
    Auto,
    Vertical,
    Horizontal
}

public static class SmoothScroll
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScroll),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    public static readonly DependencyProperty AnimateWheelFromFirstStepProperty =
        DependencyProperty.RegisterAttached(
            "AnimateWheelFromFirstStep",
            typeof(bool),
            typeof(SmoothScroll),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetAnimateWheelFromFirstStep(DependencyObject obj) =>
        (bool)obj.GetValue(AnimateWheelFromFirstStepProperty);

    public static void SetAnimateWheelFromFirstStep(DependencyObject obj, bool value) =>
        obj.SetValue(AnimateWheelFromFirstStepProperty, value);

    public static readonly DependencyProperty OrientationProperty =
        DependencyProperty.RegisterAttached(
            "Orientation",
            typeof(ScrollOrientation),
            typeof(SmoothScroll),
            new PropertyMetadata(ScrollOrientation.Auto, OnOrientationChanged));

    public static ScrollOrientation GetOrientation(DependencyObject obj) => (ScrollOrientation)obj.GetValue(OrientationProperty);
    public static void SetOrientation(DependencyObject obj, ScrollOrientation value) => obj.SetValue(OrientationProperty, value);

    private static readonly DependencyProperty DescendantResolverProperty =
        DependencyProperty.RegisterAttached(
            "DescendantResolver",
            typeof(DescendantResolver),
            typeof(SmoothScroll),
            new PropertyMetadata(null));

    private static readonly DependencyProperty MotionControllerProperty =
        DependencyProperty.RegisterAttached(
            "MotionController",
            typeof(ScrollMotionController),
            typeof(SmoothScroll),
            new PropertyMetadata(null));

    private static readonly DependencyProperty CachedPanningModeProperty =
        DependencyProperty.RegisterAttached(
            "CachedPanningMode",
            typeof(PanningMode?),
            typeof(SmoothScroll),
            new PropertyMetadata(null));

    private static readonly DependencyProperty UnloadedHandlerAttachedProperty =
        DependencyProperty.RegisterAttached(
            "UnloadedHandlerAttached",
            typeof(bool),
            typeof(SmoothScroll),
            new PropertyMetadata(false));

    private static readonly DependencyProperty WheelHandlerAttachedProperty =
        DependencyProperty.RegisterAttached(
            "WheelHandlerAttached",
            typeof(bool),
            typeof(SmoothScroll),
            new PropertyMetadata(false));

    private static readonly MouseWheelEventHandler WheelHandler = OnPreviewMouseWheel;

    public static void ResetTarget(ScrollViewer viewer)
    {
        GetOrCreateController(viewer).Reset();
    }

    public static void ForceOffset(ScrollViewer viewer, double verticalOffset, double? horizontalOffset = null)
        => ForceOffset(viewer, verticalOffset, horizontalOffset, maxVerticalOverride: null);


    public static void ForceOffset(
        ScrollViewer viewer,
        double verticalOffset,
        double? horizontalOffset,
        double? maxVerticalOverride)
    {
        GetOrCreateController(viewer).ForceOffset(verticalOffset, horizontalOffset, maxVerticalOverride);
    }


    public static void TrackHorizontalOffset(ScrollViewer viewer, double horizontalOffset)
    {
        if (viewer.GetValue(MotionControllerProperty) is ScrollMotionController controller)
        {
            controller.TrackAppliedHorizontalOffset(horizontalOffset);
        }
    }

    public static void ScrollBy(ScrollViewer viewer, double delta)
    {
        ScrollByInternal(viewer, delta);
    }


    internal static void ScrollByWheel(ScrollViewer viewer, double delta)
    {
        ScrollByWheelInternal(viewer, delta);
    }

    public static bool IsAnimating(ScrollViewer viewer) =>
        viewer.GetValue(MotionControllerProperty) is ScrollMotionController controller && controller.IsAnimating;


    public static bool TryGetVerticalTarget(ScrollViewer viewer, out double target)
    {
        target = 0;
        if (viewer is null)
        {
            return false;
        }

        if (viewer.GetValue(MotionControllerProperty) is not ScrollMotionController controller)
        {
            return false;
        }

        target = controller.GetVerticalTarget();
        return double.IsFinite(target);
    }

    private static bool TryGetHorizontalTarget(ScrollViewer viewer, out double target)
    {
        target = 0;
        if (viewer is null)
        {
            return false;
        }

        if (viewer.GetValue(MotionControllerProperty) is not ScrollMotionController controller)
        {
            return false;
        }

        target = controller.GetHorizontalTarget();
        return double.IsFinite(target);
    }

    public static double GetMaxVerticalOffset(ScrollViewer viewer)
    {
        if (viewer is null) return 0.0;
        double diff = viewer.ExtentHeight - viewer.ViewportHeight;
        return double.IsFinite(diff) ? Math.Max(0.0, diff) : 0.0;
    }

    public static double GetMaxHorizontalOffset(ScrollViewer viewer)
    {
        if (viewer is null) return 0.0;
        double diff = viewer.ExtentWidth - viewer.ViewportWidth;
        return double.IsFinite(diff) ? Math.Max(0.0, diff) : 0.0;
    }

    public static void ScrollByHorizontal(ScrollViewer viewer, double delta)
    {
        ScrollByHorizontalInternal(viewer, delta);
    }

    private static void ScrollByHorizontalWheel(ScrollViewer viewer, double delta)
    {
        if (Math.Abs(delta) < 0.01)
        {
            return;
        }

        if (!UsesSpringMotion())
        {
            GetOrCreateController(viewer).ScrollImmediately(0, delta);
            return;
        }

        var viewport = viewer.ViewportWidth;
        if (!double.IsFinite(viewport) || viewport <= 0)
        {
            viewport = 480.0;
        }

        var maximumTargetLead = Math.Clamp(viewport * 1.5, 360.0, 1400.0);
        GetOrCreateController(viewer).ApplyWheelInput(delta, horizontal: true, maximumTargetLead);
    }


    public static void AdjustTargetForExtentGrowth(ScrollViewer viewer, double previousMax, double newMax)
    {
        if (viewer == null || !double.IsFinite(newMax) || !double.IsFinite(previousMax) || newMax <= previousMax + 0.5) return;
        var controller = (ScrollMotionController?)viewer.GetValue(MotionControllerProperty);
        controller?.AdjustForVerticalExtentGrowth(previousMax, newMax);
    }


    public static void AdjustOffsetsForHeaderChange(ScrollViewer viewer, double delta)
    {
        if (viewer == null || !double.IsFinite(delta) || Math.Abs(delta) < 0.1) return;
        var controller = (ScrollMotionController?)viewer.GetValue(MotionControllerProperty);
        controller?.AdjustOffsetsForHeaderChange(delta);
    }

    private static void ScrollByInternal(ScrollViewer viewer, double delta)
    {
        if (Math.Abs(delta) < 0.01)
        {
            return;
        }

        if (!UsesSpringMotion())
        {
            GetOrCreateController(viewer).ScrollImmediately(delta);
            return;
        }

        GetOrCreateController(viewer).ImpulseVertical(delta);
    }

    private static void ScrollByWheelInternal(ScrollViewer viewer, double delta)
    {
        if (Math.Abs(delta) < 0.01)
        {
            return;
        }

        if (!UsesSpringMotion())
        {
            GetOrCreateController(viewer).ScrollImmediately(delta);
            return;
        }

        var viewport = viewer.ViewportHeight;
        if (!double.IsFinite(viewport) || viewport <= 0)
        {
            viewport = 480.0;
        }


        var maximumTargetLead = Math.Clamp(viewport * 1.5, 360.0, 1400.0);
        GetOrCreateController(viewer).ApplyWheelInput(delta, horizontal: false, maximumTargetLead);
    }

    private static void ScrollByHorizontalInternal(ScrollViewer viewer, double delta)
    {
        if (Math.Abs(delta) < 0.01)
        {
            return;
        }

        if (!UsesSpringMotion())
        {
            GetOrCreateController(viewer).ScrollImmediately(0, delta);
            return;
        }

        GetOrCreateController(viewer).ImpulseHorizontal(delta);
    }

    private static ScrollMotionController GetOrCreateController(ScrollViewer viewer)
    {
        var controller = (ScrollMotionController?)viewer.GetValue(MotionControllerProperty);
        if (controller == null)
        {
            controller = new ScrollMotionController(viewer);
            viewer.SetValue(MotionControllerProperty, controller);
        }

        EnsureUnloadedHandler(viewer);
        return controller;
    }

    private static void EnsureUnloadedHandler(ScrollViewer viewer)
    {
        if (GetUnloadedHandlerAttached(viewer))
        {
            return;
        }

        viewer.Unloaded += OnViewerUnloaded;
        SetUnloadedHandlerAttached(viewer, true);
    }

    private static bool GetUnloadedHandlerAttached(ScrollViewer viewer) =>
        (bool)viewer.GetValue(UnloadedHandlerAttachedProperty);

    private static void SetUnloadedHandlerAttached(ScrollViewer viewer, bool value) =>
        viewer.SetValue(UnloadedHandlerAttachedProperty, value);

    private static void DetachController(ScrollViewer viewer)
    {
        if (viewer.GetValue(MotionControllerProperty) is ScrollMotionController controller)
        {
            controller.Reset();
            viewer.ClearValue(MotionControllerProperty);
        }
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer)
        {
            if ((bool)e.NewValue)
            {
                Attach(viewer);
            }
            else
            {
                Detach(viewer);
            }
        }
        else if (d is FrameworkElement fe)
        {
            var isEnabled = (bool)e.NewValue;
            if (isEnabled)
            {
                var resolver = (DescendantResolver?)fe.GetValue(DescendantResolverProperty);
                if (resolver == null)
                {
                    resolver = new DescendantResolver(fe);
                    fe.SetValue(DescendantResolverProperty, resolver);
                }
                resolver.ResolveAndApply();
            }
            else
            {
                var resolver = (DescendantResolver?)fe.GetValue(DescendantResolverProperty);
                if (resolver != null)
                {
                    resolver.Detach();
                    fe.ClearValue(DescendantResolverProperty);
                }
            }
        }
    }


    private static bool UsesSpringMotion() =>
        UserPreferencesService.Instance.EnableSmoothScrolling
        && !UserPreferencesService.Instance.ReduceMotion;

    private static void Attach(ScrollViewer viewer)
    {

        viewer.ManipulationStarting -= OnManipulationStarting;
        viewer.ManipulationDelta -= OnManipulationDelta;
        viewer.ManipulationInertiaStarting -= OnManipulationInertiaStarting;

        EnsureWheelHandler(viewer);
        viewer.ManipulationStarting += OnManipulationStarting;
        viewer.ManipulationDelta += OnManipulationDelta;
        viewer.ManipulationInertiaStarting += OnManipulationInertiaStarting;
        EnsureUnloadedHandler(viewer);


        if (viewer.GetValue(CachedPanningModeProperty) == null)
        {
            viewer.SetValue(CachedPanningModeProperty, viewer.PanningMode);
        }

        if (viewer.PanningMode != PanningMode.None)
        {
            viewer.PanningMode = PanningMode.None;
        }

        viewer.IsManipulationEnabled = true;

        var dpd = DependencyPropertyDescriptor.FromProperty(ScrollViewer.PanningModeProperty, typeof(ScrollViewer));
        if (dpd != null)
        {
            dpd.RemoveValueChanged(viewer, OnPanningModeChanged);
            dpd.AddValueChanged(viewer, OnPanningModeChanged);
        }
    }

    private static void Detach(ScrollViewer viewer)
    {
        RemoveWheelHandler(viewer);
        viewer.ManipulationStarting -= OnManipulationStarting;
        viewer.ManipulationDelta -= OnManipulationDelta;
        viewer.ManipulationInertiaStarting -= OnManipulationInertiaStarting;
        viewer.Unloaded -= OnViewerUnloaded;
        SetUnloadedHandlerAttached(viewer, false);
        viewer.Loaded -= OnViewerLoadedForReattach;

        var dpd = DependencyPropertyDescriptor.FromProperty(ScrollViewer.PanningModeProperty, typeof(ScrollViewer));
        if (dpd != null)
        {
            dpd.RemoveValueChanged(viewer, OnPanningModeChanged);
        }

        var cached = (PanningMode?)viewer.GetValue(CachedPanningModeProperty);
        if (cached.HasValue)
        {
            viewer.PanningMode = cached.Value;
            viewer.ClearValue(CachedPanningModeProperty);
        }

        viewer.IsManipulationEnabled = false;

        DetachController(viewer);
    }

    private static void OnViewerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        viewer.Unloaded -= OnViewerUnloaded;
        SetUnloadedHandlerAttached(viewer, false);


        Detach(viewer);

        if (GetIsEnabled(viewer))
        {
            viewer.Loaded -= OnViewerLoadedForReattach;
            viewer.Loaded += OnViewerLoadedForReattach;
        }
    }

    private static void OnViewerLoadedForReattach(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        viewer.Loaded -= OnViewerLoadedForReattach;
        if (GetIsEnabled(viewer))
        {
            Attach(viewer);
        }
    }

    private static void OnPanningModeChanged(object? sender, EventArgs e)
    {
        if (sender is ScrollViewer viewer)
        {
            if (viewer.PanningMode == PanningMode.None)
            {
                return;
            }


            viewer.SetValue(CachedPanningModeProperty, viewer.PanningMode);


            viewer.PanningMode = PanningMode.None;
        }
    }

    private static void EnsureWheelHandler(ScrollViewer viewer)
    {
        if (GetWheelHandlerAttached(viewer))
        {
            return;
        }

        if (viewer.IsLoaded)
        {
            RegisterWheelHandler(viewer);
            return;
        }


        viewer.Loaded -= OnViewerLoadedForWheel;
        viewer.Loaded += OnViewerLoadedForWheel;
    }

    private static void OnViewerLoadedForWheel(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        viewer.Loaded -= OnViewerLoadedForWheel;
        RegisterWheelHandler(viewer);
    }

    private static void RegisterWheelHandler(ScrollViewer viewer)
    {
        if (GetWheelHandlerAttached(viewer))
        {
            return;
        }

        viewer.AddHandler(UIElement.PreviewMouseWheelEvent, WheelHandler, handledEventsToo: true);
        SetWheelHandlerAttached(viewer, true);
    }

    private static void RemoveWheelHandler(ScrollViewer viewer)
    {
        viewer.Loaded -= OnViewerLoadedForWheel;

        if (!GetWheelHandlerAttached(viewer))
        {
            return;
        }

        viewer.RemoveHandler(UIElement.PreviewMouseWheelEvent, WheelHandler);
        SetWheelHandlerAttached(viewer, false);
    }

    private static bool GetWheelHandlerAttached(ScrollViewer viewer) =>
        (bool)viewer.GetValue(WheelHandlerAttachedProperty);

    private static void SetWheelHandlerAttached(ScrollViewer viewer, bool value) =>
        viewer.SetValue(WheelHandlerAttachedProperty, value);

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        if (!GetIsEnabled(viewer))
        {
            return;
        }

        if (e.Handled || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0)
        {
            return;
        }

        var orientation = GetOrientation(viewer);
        bool isHorizontal;
        if (orientation == ScrollOrientation.Horizontal)
        {
            isHorizontal = true;
        }
        else if (orientation == ScrollOrientation.Vertical)
        {
            isHorizontal = false;
        }
        else
        {
            isHorizontal = Keyboard.Modifiers == ModifierKeys.Shift;
        }


        if (HasNestedSmoothScrollableViewer(viewer, e.OriginalSource as DependencyObject, e.Delta, isHorizontal))
        {
            return;
        }

        var wheelNotches = -e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        if (Math.Abs(wheelNotches) < 0.001)
        {
            return;
        }


        wheelNotches = Math.Clamp(wheelNotches, -6.0, 6.0);

        if (isHorizontal)
        {
            if (!CanAbsorbHorizontalWheel(viewer, e.Delta))
            {
                return;
            }
        }
        else if (!CanAbsorbVerticalWheel(viewer, e.Delta))
        {
            return;
        }

        e.Handled = true;


        const double VerticalWheelStepFactor = 0.11;
        const double VerticalWheelStepMin = 48.0;
        const double VerticalWheelStepMax = 120.0;
        const double HorizontalWheelStepFactor = 0.10;
        const double HorizontalWheelStepMin = 48.0;
        const double HorizontalWheelStepMax = 150.0;

        if (isHorizontal)
        {
            var viewportWidth = viewer.ViewportWidth;
            if (!double.IsFinite(viewportWidth) || viewportWidth <= 0)
            {
                viewportWidth = 480;
            }
            var step = Math.Clamp(viewportWidth * HorizontalWheelStepFactor, HorizontalWheelStepMin, HorizontalWheelStepMax) * wheelNotches;
            ScrollByHorizontalWheel(viewer, step);
        }
        else
        {
            var viewportHeight = viewer.ViewportHeight;
            if (!double.IsFinite(viewportHeight) || viewportHeight <= 0)
            {
                viewportHeight = 480;
            }
            var step = Math.Clamp(viewportHeight * VerticalWheelStepFactor, VerticalWheelStepMin, VerticalWheelStepMax) * wheelNotches;
            ScrollByWheel(viewer, step);
        }
    }


    private static bool HasNestedSmoothScrollableViewer(
        ScrollViewer self,
        DependencyObject? origin,
        int mouseDelta,
        bool isHorizontal)
    {
        if (origin is null || mouseDelta == 0)
        {
            return false;
        }

        for (var d = origin; d is not null; d = GetVisualOrLogicalParent(d))
        {
            if (ReferenceEquals(d, self))
            {
                break;
            }

            if (d is not ScrollViewer nested || ReferenceEquals(nested, self) || !GetIsEnabled(nested))
            {
                continue;
            }

            if (isHorizontal)
            {
                if (CanAbsorbHorizontalWheel(nested, mouseDelta))
                {
                    return true;
                }
            }
            else if (CanAbsorbVerticalWheel(nested, mouseDelta))
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? GetVisualOrLogicalParent(DependencyObject d)
    {
        if (d is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(d);
            if (visualParent is not null)
            {
                return visualParent;
            }
        }

        return LogicalTreeHelper.GetParent(d);
    }


    private static bool CanAbsorbVerticalWheel(ScrollViewer viewer, int mouseDelta)
    {
        var max = GetMaxVerticalOffset(viewer);
        if (max <= 0.5)
        {
            return false;
        }

        var presentedOffset = Math.Clamp(viewer.VerticalOffset, 0.0, max);
        if (TryGetVerticalTarget(viewer, out var target))
        {
            target = Math.Clamp(target, 0.0, max);


            presentedOffset = mouseDelta > 0
                ? Math.Min(presentedOffset, target)
                : Math.Max(presentedOffset, target);
        }

        if (mouseDelta > 0)
        {
            return presentedOffset > 0.5;
        }

        if (mouseDelta < 0)
        {
            return presentedOffset < max - 0.5;
        }

        return false;
    }

    private static bool CanAbsorbHorizontalWheel(ScrollViewer viewer, int mouseDelta)
    {
        var max = GetMaxHorizontalOffset(viewer);
        if (max <= 0.5)
        {
            return false;
        }

        var presentedOffset = Math.Clamp(viewer.HorizontalOffset, 0.0, max);
        if (TryGetHorizontalTarget(viewer, out var target))
        {
            target = Math.Clamp(target, 0.0, max);
            presentedOffset = mouseDelta > 0
                ? Math.Min(presentedOffset, target)
                : Math.Max(presentedOffset, target);
        }

        if (mouseDelta > 0)
        {
            return presentedOffset > 0.5;
        }

        if (mouseDelta < 0)
        {
            return presentedOffset < max - 0.5;
        }

        return false;
    }

    private static void OnManipulationStarting(object? sender, ManipulationStartingEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        var orientation = GetOrientation(viewer);
        var cachedPanningMode = (PanningMode?)viewer.GetValue(CachedPanningModeProperty) ?? PanningMode.Both;

        ManipulationModes mode = ManipulationModes.None;
        switch (cachedPanningMode)
        {
            case PanningMode.None:

                return;
            case PanningMode.HorizontalOnly:
                mode = ManipulationModes.TranslateX;
                break;
            case PanningMode.VerticalOnly:
                mode = ManipulationModes.TranslateY;
                break;
            case PanningMode.Both:
            case PanningMode.HorizontalFirst:
            case PanningMode.VerticalFirst:
                mode = ManipulationModes.Translate;
                break;
            default:
                mode = ManipulationModes.None;
                break;
        }

        if (orientation == ScrollOrientation.Vertical)
        {
            if (mode == ManipulationModes.Translate || mode == ManipulationModes.TranslateY)
            {
                mode = ManipulationModes.TranslateY;
            }
            else
            {
                mode = ManipulationModes.None;
            }
        }
        else if (orientation == ScrollOrientation.Horizontal)
        {
            if (mode == ManipulationModes.Translate || mode == ManipulationModes.TranslateX)
            {
                mode = ManipulationModes.TranslateX;
            }
            else
            {
                mode = ManipulationModes.None;
            }
        }

        if (mode == ManipulationModes.None)
        {

            return;
        }

        e.Mode = mode;
        e.ManipulationContainer = viewer;
        GetOrCreateController(viewer).Reset();
        e.Handled = true;
    }

    private static void OnManipulationDelta(object? sender, ManipulationDeltaEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        var deltaY = -e.DeltaManipulation.Translation.Y;
        var deltaX = -e.DeltaManipulation.Translation.X;

        var controller = GetOrCreateController(viewer);


        if (controller.ScrollImmediately(deltaY, deltaX))
        {
            e.Handled = true;
        }
    }

    private static void OnManipulationInertiaStarting(object? sender, ManipulationInertiaStartingEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        var velocityX = -e.InitialVelocities.LinearVelocity.X * 1000.0;
        var velocityY = -e.InitialVelocities.LinearVelocity.Y * 1000.0;
        var controller = GetOrCreateController(viewer);

        if (!UsesSpringMotion())
        {
            ApplyInertialScroll(viewer, velocityX, velocityY);
            e.Cancel();
            e.Handled = true;
            return;
        }

        controller.FeedVelocity(velocityX, velocityY);

        e.Cancel();
        e.Handled = true;
    }

    private static void ApplyInertialScroll(ScrollViewer viewer, double velocityX, double velocityY)
    {
        const double inertiaSeconds = 0.22;
        var orientation = GetOrientation(viewer);
        var vertical = orientation is ScrollOrientation.Vertical or ScrollOrientation.Auto ? velocityY * inertiaSeconds : 0;
        var horizontal = orientation is ScrollOrientation.Horizontal or ScrollOrientation.Auto ? velocityX * inertiaSeconds : 0;
        GetOrCreateController(viewer).ScrollImmediately(vertical, horizontal);
    }

    internal sealed class ScrollMotionController : FrameworkElement
    {
        private const double UserDragResyncThreshold = 8.0;
        private const double InertiaSeconds = 0.22;
        private const double OffsetComparisonEpsilon = 0.0001;

        private readonly ScrollViewer _viewer;
        private readonly ChromiumWheelScrollAnimator _verticalAnimator = new();
        private readonly ChromiumWheelScrollAnimator _horizontalAnimator = new();
        private readonly WheelScrollGesture _verticalWheelGesture = new();
        private readonly WheelScrollGesture _horizontalWheelGesture = new();
        private static readonly long WheelClockOrigin = Stopwatch.GetTimestamp();
        private bool _renderingActive;
        private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
        private double _lastAppliedVerticalOffset;
        private double _lastAppliedHorizontalOffset;
        private DispatcherOperation? _offsetCommitOperation;
        private double _lastKnownMaxVertical = double.NaN;
        private double _lastKnownMaxHorizontal = double.NaN;

        public ScrollMotionController(ScrollViewer viewer)
        {
            _viewer = viewer;
            Reset();
        }

        public void Reset()
        {
            _verticalWheelGesture.Reset();
            _horizontalWheelGesture.Reset();
            if (HasPendingOffsetCommit)
            {

                _viewer.ScrollToVerticalOffset(_viewer.VerticalOffset);
                _viewer.ScrollToHorizontalOffset(_viewer.HorizontalOffset);
                _offsetCommitOperation?.Abort();
                _offsetCommitOperation = null;
            }
            _verticalAnimator.SetOffsetImmediate(_viewer.VerticalOffset, GetMaxVerticalOffset(_viewer));
            _horizontalAnimator.SetOffsetImmediate(_viewer.HorizontalOffset, GetMaxHorizontalOffset(_viewer));
            _lastAppliedVerticalOffset = _viewer.VerticalOffset;
            _lastAppliedHorizontalOffset = _viewer.HorizontalOffset;
            _lastKnownMaxVertical = GetMaxVerticalOffset(_viewer);
            _lastKnownMaxHorizontal = GetMaxHorizontalOffset(_viewer);
            StopRendering();
        }

        public void ForceOffset(double verticalOffset, double? horizontalOffset = null, double? maxVerticalOverride = null)
        {
            _verticalWheelGesture.Reset();
            _horizontalWheelGesture.Reset();
            var layoutMax = GetMaxVerticalOffset(_viewer);
            var maxVertical = layoutMax;
            if (maxVerticalOverride is double mo && double.IsFinite(mo) && mo >= 0)
            {

                maxVertical = Math.Max(layoutMax, mo);
            }

            _verticalAnimator.SetOffsetImmediate(verticalOffset, maxVertical);
            _lastAppliedVerticalOffset = _verticalAnimator.CurrentOffset;
            _viewer.ScrollToVerticalOffset(_lastAppliedVerticalOffset);

            if (horizontalOffset.HasValue)
            {
                var maxHorizontal = GetMaxHorizontalOffset(_viewer);
                _horizontalAnimator.SetOffsetImmediate(horizontalOffset.Value, maxHorizontal);
                _lastAppliedHorizontalOffset = _horizontalAnimator.CurrentOffset;
                _viewer.ScrollToHorizontalOffset(_lastAppliedHorizontalOffset);
            }
            else
            {
                var horizontal = HasPendingOffsetCommit ? _lastAppliedHorizontalOffset : _viewer.HorizontalOffset;
                _horizontalAnimator.SetOffsetImmediate(horizontal, GetMaxHorizontalOffset(_viewer));
                _lastAppliedHorizontalOffset = horizontal;
            }

            MarkOffsetCommitPending();
            _lastKnownMaxVertical = maxVertical;
            _lastKnownMaxHorizontal = horizontalOffset.HasValue
                ? GetMaxHorizontalOffset(_viewer)
                : _lastKnownMaxHorizontal;
            StopRendering();
        }

        public bool ScrollImmediately(double verticalDelta, double horizontalDelta = 0)
        {
            if (!double.IsFinite(verticalDelta) || !double.IsFinite(horizontalDelta))
                return false;

            var vertical = HasPendingOffsetCommit ? _lastAppliedVerticalOffset : _viewer.VerticalOffset;
            var horizontal = HasPendingOffsetCommit ? _lastAppliedHorizontalOffset : _viewer.HorizontalOffset;
            var nextVertical = Math.Clamp(vertical + verticalDelta, 0, MaxVerticalOffset());
            var nextHorizontal = Math.Clamp(horizontal + horizontalDelta, 0, MaxHorizontalOffset());
            ForceOffset(nextVertical, nextHorizontal);
            return Math.Abs(nextVertical - vertical) > OffsetComparisonEpsilon
                || Math.Abs(nextHorizontal - horizontal) > OffsetComparisonEpsilon;
        }

        private bool HasPendingOffsetCommit => _offsetCommitOperation is
            { Status: DispatcherOperationStatus.Pending or DispatcherOperationStatus.Executing }
            && (Math.Abs(_viewer.VerticalOffset - _lastAppliedVerticalOffset) > OffsetComparisonEpsilon
                || Math.Abs(_viewer.HorizontalOffset - _lastAppliedHorizontalOffset) > OffsetComparisonEpsilon);

        private void MarkOffsetCommitPending()
        {
            if (HasPendingOffsetCommit || _viewer.Dispatcher.HasShutdownStarted)
                return;


            _offsetCommitOperation = _viewer.Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded, new Action(static () => { }));
        }

        public void TrackAppliedHorizontalOffset(double horizontalOffset)
        {
            if (!TryClampHorizontalOffset(horizontalOffset, out var clamped))
            {
                return;
            }

            var maxHorizontal = MaxHorizontalOffset();
            _horizontalAnimator.SetOffsetImmediate(clamped, maxHorizontal);
            _lastAppliedHorizontalOffset = clamped;
            _lastKnownMaxHorizontal = maxHorizontal;
        }

        public bool IsAnimating =>
            _renderingActive
            || _verticalAnimator.IsAnimating
            || _horizontalAnimator.IsAnimating;


        public double GetVerticalTarget()
        {
            if (!_verticalAnimator.IsAnimating && !HasPendingOffsetCommit)
                return _viewer.VerticalOffset;

            var t = _verticalAnimator.AccumulatedTarget;
            if (!double.IsFinite(t))
            {
                t = _viewer.VerticalOffset;
            }

            return t;
        }

        public double GetHorizontalTarget()
        {
            if (!_horizontalAnimator.IsAnimating && !HasPendingOffsetCommit)
                return _viewer.HorizontalOffset;

            var t = _horizontalAnimator.AccumulatedTarget;
            if (!double.IsFinite(t))
            {
                t = _viewer.HorizontalOffset;
            }

            return t;
        }

        public void ApplyWheelInput(double delta, bool horizontal, double maximumTargetLead)
        {
            if (!double.IsFinite(delta) || Math.Abs(delta) < 0.01)
                return;

            var gesture = horizontal ? _horizontalWheelGesture : _verticalWheelGesture;
            var isAlreadyAnimating = horizontal ? _horizontalAnimator.IsAnimating : _verticalAnimator.IsAnimating;


            var animate = isAlreadyAnimating
                || (GetAnimateWheelFromFirstStep(_viewer)
                    ? Math.Abs(delta) > 8.0
                    : gesture.ShouldAnimate(delta, Stopwatch.GetElapsedTime(WheelClockOrigin)));
            if (animate)
            {
                if (horizontal) ImpulseHorizontal(delta, maximumTargetLead);
                else ImpulseVertical(delta, maximumTargetLead);
                return;
            }


            var animator = horizontal ? _horizontalAnimator : _verticalAnimator;
            var position = horizontal
                ? (HasPendingOffsetCommit ? _lastAppliedHorizontalOffset : _viewer.HorizontalOffset)
                : (HasPendingOffsetCommit ? _lastAppliedVerticalOffset : _viewer.VerticalOffset);
            var max = horizontal ? MaxHorizontalOffset() : MaxVerticalOffset();
            var next = Math.Clamp(position + delta, 0, max);
            animator.SetOffsetImmediate(next, max);
            if (horizontal)
            {
                _lastAppliedHorizontalOffset = next;
                _lastKnownMaxHorizontal = max;
                _viewer.ScrollToHorizontalOffset(next);
            }
            else
            {
                _lastAppliedVerticalOffset = next;
                _lastKnownMaxVertical = max;
                _viewer.ScrollToVerticalOffset(next);
            }
            MarkOffsetCommitPending();
            if (!_verticalAnimator.IsAnimating && !_horizontalAnimator.IsAnimating)
                StopRendering();
        }

        public void ImpulseVertical(double delta, double maximumTargetLead = double.NaN)
        {
            ResyncVerticalIfUserDragged();
            var maxVertical = GetMaxVerticalOffset(_viewer);
            if (!_verticalAnimator.IsAnimating)
            {
                _verticalAnimator.SetOffsetImmediate(
                    HasPendingOffsetCommit ? _lastAppliedVerticalOffset : _viewer.VerticalOffset, maxVertical);
            }

            _verticalAnimator.AddWheelDelta(delta, maxVertical, maximumTargetLead);
            if (_verticalAnimator.IsAnimating) EnsureRendering();
        }

        public void ImpulseHorizontal(double delta, double maximumTargetLead = double.NaN)
        {
            ResyncHorizontalIfUserDragged();
            var maxHorizontal = GetMaxHorizontalOffset(_viewer);
            if (!_horizontalAnimator.IsAnimating)
            {
                _horizontalAnimator.SetOffsetImmediate(
                    HasPendingOffsetCommit ? _lastAppliedHorizontalOffset : _viewer.HorizontalOffset, maxHorizontal);
            }

            _horizontalAnimator.AddWheelDelta(delta, maxHorizontal, maximumTargetLead);
            if (_horizontalAnimator.IsAnimating) EnsureRendering();
        }

        public void AdjustForVerticalExtentGrowth(double oldMax, double newMax)
        {
            _verticalAnimator.AdjustForExtentGrowth(oldMax, newMax);

            if (double.IsFinite(newMax))
            {
                _lastAppliedVerticalOffset = Math.Min(_lastAppliedVerticalOffset, newMax);
                _lastKnownMaxVertical = newMax;
            }
        }

        public void AdjustOffsetsForHeaderChange(double delta)
        {
            if (!double.IsFinite(delta) || Math.Abs(delta) < 0.1) return;


            var maxV = GetMaxVerticalOffset(_viewer);
            if (double.IsFinite(_lastKnownMaxVertical) && maxV > _lastKnownMaxVertical + 0.5)
            {
                _verticalAnimator.AdjustForExtentGrowth(_lastKnownMaxVertical, maxV);
            }
            else if (double.IsFinite(maxV) && maxV >= 0)
            {

                _verticalAnimator.AdjustForExtentGrowth(0, maxV);
            }


            var shiftMax = Math.Max(maxV, _lastKnownMaxVertical);
            if (delta > 0)
            {
                shiftMax = Math.Max(shiftMax, maxV + delta);
            }

            _verticalAnimator.ShiftOffsets(delta, shiftMax);
            maxV = Math.Max(GetMaxVerticalOffset(_viewer), shiftMax);
            var previous = HasPendingOffsetCommit ? _lastAppliedVerticalOffset : _viewer.VerticalOffset;
            double synced = Math.Clamp(previous + delta, 0, maxV);
            _viewer.ScrollToVerticalOffset(synced);
            _lastAppliedVerticalOffset = synced;
            MarkOffsetCommitPending();
            _lastKnownMaxVertical = maxV;
        }

        public void FeedVelocity(double velocityX, double velocityY)
        {
            var orientation = GetOrientation(_viewer);

            if (orientation == ScrollOrientation.Vertical || orientation == ScrollOrientation.Auto)
            {
                if (Math.Abs(velocityY) > 0.001)
                {
                    ImpulseVertical(velocityY * InertiaSeconds);
                }
            }

            if (orientation == ScrollOrientation.Horizontal || orientation == ScrollOrientation.Auto)
            {
                if (Math.Abs(velocityX) > 0.001)
                {
                    ImpulseHorizontal(velocityX * InertiaSeconds);
                }
            }
        }

        private void ResyncVerticalIfUserDragged()
        {
            if (HasPendingOffsetCommit) return;
            var offset = _viewer.VerticalOffset;
            double diff = Math.Abs(offset - _lastAppliedVerticalOffset);
            if (diff <= UserDragResyncThreshold)
            {
                return;
            }

            var currentMax = GetMaxVerticalOffset(_viewer);

            bool isUserDragging = IsUserDraggingScrollbar(_viewer);
            var extentGrew = double.IsFinite(_lastKnownMaxVertical)
                             && currentMax > _lastKnownMaxVertical + 0.5;
            var extentShrunk = double.IsFinite(_lastKnownMaxVertical)
                               && currentMax < _lastKnownMaxVertical - 0.5;

            if (isUserDragging || !_verticalAnimator.IsAnimating)
            {
                _verticalAnimator.SetOffsetImmediate(offset, currentMax);
                _lastAppliedVerticalOffset = offset;
            }
            else if (extentGrew)
            {
                _verticalAnimator.AdjustForExtentGrowth(_lastKnownMaxVertical, currentMax);
                _verticalAnimator.UpdateCurrentOffsetOnly(offset, currentMax);
                _lastAppliedVerticalOffset = offset;
            }
            else if (extentShrunk)
            {
                _verticalAnimator.AdjustForExtentGrowth(0, Math.Max(currentMax, _lastKnownMaxVertical));
            }

            _lastKnownMaxVertical = extentShrunk
                ? Math.Max(currentMax, _lastKnownMaxVertical)
                : currentMax;
        }

        private void ResyncHorizontalIfUserDragged()
        {
            if (HasPendingOffsetCommit) return;
            var offset = _viewer.HorizontalOffset;
            double diff = Math.Abs(offset - _lastAppliedHorizontalOffset);
            if (diff <= UserDragResyncThreshold)
            {
                return;
            }

            var currentMax = GetMaxHorizontalOffset(_viewer);
            bool isUserDragging = IsUserDraggingScrollbar(_viewer);

            if (isUserDragging || !_horizontalAnimator.IsAnimating)
            {
                _horizontalAnimator.SetOffsetImmediate(offset, currentMax);
                _lastAppliedHorizontalOffset = offset;
            }

            _lastKnownMaxHorizontal = currentMax;
        }

        private double MaxVerticalOffset() => GetMaxVerticalOffset(_viewer);
        private double MaxHorizontalOffset() => GetMaxHorizontalOffset(_viewer);

        private void EnsureRendering()
        {
            if (_renderingActive)
            {
                return;
            }

            _renderingActive = true;
            _lastRenderingTime = TimeSpan.MinValue;
            CompositionTarget.Rendering += OnRendering;
        }

        private void StopRendering()
        {
            if (!_renderingActive)
            {
                return;
            }

            _renderingActive = false;
            CompositionTarget.Rendering -= OnRendering;
            _lastRenderingTime = TimeSpan.MinValue;
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (e is not RenderingEventArgs renderingArgs)
            {
                return;
            }

            if (renderingArgs.RenderingTime == _lastRenderingTime)
            {
                return;
            }

            _lastRenderingTime = renderingArgs.RenderingTime;

            if (!_viewer.IsLoaded || !_viewer.IsVisible)
            {
                SyncTargetsToCurrentOffset();
                StopRendering();
                return;
            }

            if (!UsesSpringMotion())
            {
                SyncTargetsToCurrentOffset();
                StopRendering();
                return;
            }

            try
            {
                if (IsUserDraggingScrollbar(_viewer))
                {
                    Reset();
                    return;
                }

                if (HasPendingOffsetCommit)
                {
                    return;
                }

                ResyncVerticalIfUserDragged();
                ResyncHorizontalIfUserDragged();

                var maxVertical = MaxVerticalOffset();
                var maxHorizontal = MaxHorizontalOffset();
                ApplyExtentGrowthIfNeeded(maxVertical, maxHorizontal);
                var verticalWasAnimating = _verticalAnimator.IsAnimating;
                var horizontalWasAnimating = _horizontalAnimator.IsAnimating;
                var nextVertical = _verticalAnimator.Tick(renderingArgs.RenderingTime, maxVertical);
                var nextHorizontal = _horizontalAnimator.Tick(renderingArgs.RenderingTime, maxHorizontal);

                if (verticalWasAnimating)
                {
                    TryApplyVerticalOffset(nextVertical);
                }

                if (horizontalWasAnimating)
                {
                    TryApplyHorizontalOffset(nextHorizontal);
                }

                if (!_verticalAnimator.IsAnimating && !_horizontalAnimator.IsAnimating)
                {


                    StopRendering();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("smoothscroll", "OnRendering failed; syncing to current offset.", ex);
                SyncTargetsToCurrentOffset();
                StopRendering();
            }
        }

        private bool TryApplyVerticalOffset(double value)
        {
            if (!TryClampVerticalOffset(value, out var clamped))
            {
                return false;
            }

            if (Math.Abs(clamped - _lastAppliedVerticalOffset) < OffsetComparisonEpsilon)
            {
                return false;
            }

            _viewer.ScrollToVerticalOffset(clamped);
            _lastAppliedVerticalOffset = clamped;
            MarkOffsetCommitPending();
            return true;
        }

        private bool TryApplyHorizontalOffset(double value)
        {
            if (!TryClampHorizontalOffset(value, out var clamped))
            {
                return false;
            }

            if (Math.Abs(clamped - _lastAppliedHorizontalOffset) < OffsetComparisonEpsilon)
            {
                return false;
            }

            _viewer.ScrollToHorizontalOffset(clamped);
            _lastAppliedHorizontalOffset = clamped;
            MarkOffsetCommitPending();
            return true;
        }

        private bool TryClampVerticalOffset(double value, out double clamped)
        {
            clamped = 0;
            if (!_viewer.IsLoaded || double.IsNaN(value) || double.IsInfinity(value))
            {
                return false;
            }

            var max = MaxVerticalOffset();
            if (double.IsNaN(max) || double.IsInfinity(max))
            {
                return false;
            }

            clamped = Math.Clamp(value, 0, max);
            return !double.IsNaN(clamped) && !double.IsInfinity(clamped);
        }

        private bool TryClampHorizontalOffset(double value, out double clamped)
        {
            clamped = 0;
            if (!_viewer.IsLoaded || double.IsNaN(value) || double.IsInfinity(value))
            {
                return false;
            }

            var max = MaxHorizontalOffset();
            if (double.IsNaN(max) || double.IsInfinity(max))
            {
                return false;
            }

            clamped = Math.Clamp(value, 0, max);
            return !double.IsNaN(clamped) && !double.IsInfinity(clamped);
        }

        private void SyncTargetsToCurrentOffset()
        {
            _verticalAnimator.SetOffsetImmediate(_viewer.VerticalOffset, GetMaxVerticalOffset(_viewer));
            _horizontalAnimator.SetOffsetImmediate(_viewer.HorizontalOffset, GetMaxHorizontalOffset(_viewer));
            _lastAppliedVerticalOffset = _viewer.VerticalOffset;
            _lastAppliedHorizontalOffset = _viewer.HorizontalOffset;
            _lastKnownMaxVertical = GetMaxVerticalOffset(_viewer);
            _lastKnownMaxHorizontal = GetMaxHorizontalOffset(_viewer);
        }

        private void ApplyExtentGrowthIfNeeded(double maxVertical, double maxHorizontal)
        {
            if (double.IsFinite(_lastKnownMaxVertical) && maxVertical > _lastKnownMaxVertical + 0.5)
            {
                _verticalAnimator.AdjustForExtentGrowth(_lastKnownMaxVertical, maxVertical);
                _lastAppliedVerticalOffset = Math.Min(_lastAppliedVerticalOffset, maxVertical);
            }

            if (double.IsFinite(_lastKnownMaxHorizontal) && maxHorizontal > _lastKnownMaxHorizontal + 0.5)
            {
                _horizontalAnimator.AdjustForExtentGrowth(_lastKnownMaxHorizontal, maxHorizontal);
                _lastAppliedHorizontalOffset = Math.Min(_lastAppliedHorizontalOffset, maxHorizontal);
            }

            _lastKnownMaxVertical = maxVertical;
            _lastKnownMaxHorizontal = maxHorizontal;
        }
    }

    private static void OnOrientationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer)
        {

        }
        else if (d is FrameworkElement fe)
        {
            var resolver = (DescendantResolver?)fe.GetValue(DescendantResolverProperty);
            if (resolver != null && resolver.ResolvedViewer != null)
            {
                SetOrientation(resolver.ResolvedViewer, (ScrollOrientation)e.NewValue);
            }
        }
    }

    private static bool IsUserDraggingScrollbar(ScrollViewer viewer)
    {


        if (Mouse.Captured is Thumb thumb && thumb.IsDragging)
        {
            return IsDescendantOf(thumb, viewer);
        }

        return false;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    internal static List<T> FindDescendants<T>(DependencyObject? root)
        where T : DependencyObject
    {
        var result = new List<T>();
        if (root == null) return result;

        var stack = new Stack<DependencyObject>();
        PushChildrenReversed(stack, root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is T match)
            {
                result.Add(match);
            }

            PushChildrenReversed(stack, current);
        }

        return result;
    }

    private static void PushChildrenReversed(Stack<DependencyObject> stack, DependencyObject parent)
    {
        var childrenCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = childrenCount - 1; i >= 0; i--)
        {
            stack.Push(VisualTreeHelper.GetChild(parent, i));
        }
    }

    internal static T? FindDescendant<T>(DependencyObject? root)
        where T : DependencyObject
    {
        if (root is null)
            return null;


        var queue = new System.Collections.Generic.Queue<DependencyObject>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is T match)
                return match;

            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int i = 0; i < count; i++)
            {
                queue.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
        }
        return null;
    }

    private class DescendantResolver
    {
        private readonly FrameworkElement _element;
        private ScrollViewer? _resolvedViewer;
        private readonly DependencyPropertyDescriptor? _templateDescriptor;

        public ScrollViewer? ResolvedViewer => _resolvedViewer;

        public DescendantResolver(FrameworkElement element)
        {
            _element = element;
            _element.Loaded += OnLoaded;
            _element.Unloaded += OnUnloaded;

            if (_element is Control control)
            {
                _templateDescriptor = DependencyPropertyDescriptor.FromProperty(Control.TemplateProperty, typeof(Control));
                _templateDescriptor?.AddValueChanged(control, OnTemplateChanged);
            }
        }

        public void ResolveAndApply()
        {
            var viewer = FindDescendant<ScrollViewer>(_element);
            if (viewer != _resolvedViewer)
            {
                if (_resolvedViewer != null)
                {
                    SetIsEnabled(_resolvedViewer, false);
                }
                _resolvedViewer = viewer;
                if (_resolvedViewer != null)
                {
                    SetIsEnabled(_resolvedViewer, true);

                    var parentOrientation = GetOrientation(_element);
                    if (parentOrientation != ScrollOrientation.Auto)
                    {
                        SetOrientation(_resolvedViewer, parentOrientation);
                    }
                }
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ResolveAndApply();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_resolvedViewer is null)
            {
                return;
            }

            SetIsEnabled(_resolvedViewer, false);
            _resolvedViewer = null;
        }

        private void OnTemplateChanged(object? sender, EventArgs e)
        {
            _element.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_element.IsLoaded || !GetIsEnabled(_element))
                {
                    return;
                }

                ResolveAndApply();
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        public void Detach()
        {
            _element.Loaded -= OnLoaded;
            _element.Unloaded -= OnUnloaded;
            if (_element is Control control && _templateDescriptor != null)
            {
                _templateDescriptor.RemoveValueChanged(control, OnTemplateChanged);
            }
            if (_resolvedViewer != null)
            {
                SetIsEnabled(_resolvedViewer, false);
                _resolvedViewer = null;
            }
        }
    }
}
