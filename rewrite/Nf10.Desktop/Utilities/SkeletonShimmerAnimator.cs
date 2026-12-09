using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Utilities;


internal static class SkeletonShimmerAnimator
{
    // theme-audit-begin: Shimmer sweep colours are derived from the skeleton token so the highlight stays on that hue.
    public const int SweepDurationMs = 1200;
    public const int RestPauseMs = 600;
    public const int TotalCycleDurationMs = SweepDurationMs + RestPauseMs;
    public const int SlideDurationMs = SweepDurationMs;
    public const string OverlayTag = "nf10-shimmer-overlay";
    public const string CoverShimmerTag = "nf10-cover-shimmer";

    public const string CoverSweepTag = "nf10-cover-sweep";

    private static readonly long EpochMs = Environment.TickCount64;
    private static LinearGradientBrush _sharedBandBrush = CreateFrozenBandBrush();
    internal static Brush BandBrush => _sharedBandBrush;


    private static readonly SineEase SharedSweepEase = CreateFrozenSweepEase();

    private static SineEase CreateFrozenSweepEase()
    {
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        ease.Freeze();
        return ease;
    }

    private static readonly HashSet<Border> _activeShimmers = new();
    private static readonly object _shimmerGate = new();
    public const string ShimmerPanelHero = "hero";
    public const string ShimmerPanelLatest = "latest";
    public const string ShimmerPanelPopular = "popular";
    public const string ShimmerPanelHistory = "history";
    public const string ShimmerPanelBookmark = "bookmark";

    private static int _pauseRequestCount;
    private static readonly HashSet<string> _pausedPanels = new(StringComparer.Ordinal);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, ShimmerSizeTracking> _sizeTracking = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, RoundedClipTracking> _roundedClipTracking = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, RoundedClipOwner> _roundedClipOwners = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, ShimmerMetadata> _shimmerMetadata = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, object?> _bandBrushConsumers = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ScrollViewer, ScrollCullState> _scrollCullWatchers = new();
    private static int _unbalancedResumeWarnings;

    private sealed class ShimmerSizeTracking
    {
        public FrameworkElement? Host { get; set; }
        public SizeChangedEventHandler? Handler { get; set; }
        public bool RefreshQueued { get; set; }
        public double LastHostWidth { get; set; }
        public double LastBandWidth { get; set; }
    }

    private sealed class RoundedClipTracking
    {
        public CornerRadius EffectiveRadius { get; set; }
        public Geometry? PriorClip { get; set; }
        public Geometry? Geometry { get; set; }
        public SizeChangedEventHandler? Handler { get; set; }
        public int OwnerCount { get; set; }
        public bool LayoutRetryHooked { get; set; }
    }

    private sealed class ShimmerMetadata
    {
        public string? PanelTag { get; set; }
        public CornerRadius ExpectedRadius { get; set; }
        public ScrollViewer? Viewer { get; set; }
    }

    private sealed class ScrollCullState
    {
        public bool RefreshQueued { get; set; }
    }

    private sealed class RoundedClipOwner
    {
        public Border? Host { get; set; }
    }

    static SkeletonShimmerAnimator()
    {
        ThemeService.ThemeChanged += RefreshSharedBandBrushForTheme;
    }

    private static void RegisterActiveShimmer(Border shimmer)
    {
        lock (_shimmerGate)
        {
            _activeShimmers.Add(shimmer);
        }
    }

    private static void UnregisterActiveShimmer(Border shimmer)
    {
        lock (_shimmerGate)
        {
            _activeShimmers.Remove(shimmer);
        }
    }

    public static void ResumeAllActiveShimmers()
    {
        lock (_shimmerGate)
        {
            if (_pauseRequestCount > 0)
            {
                _pauseRequestCount--;
            }
            else if (_unbalancedResumeWarnings < 3)
            {


                _unbalancedResumeWarnings++;
                try { AppLogger.Warn("shimmer", "ResumeAllActiveShimmers called without a matching PauseAllActiveShimmers; ignoring."); } catch { }
            }

            if (_pauseRequestCount > 0)
            {
                return;
            }
        }

        if (Nf10.Desktop.MainWindow.GlobalAnimationsPaused || UserPreferencesService.Instance.ReduceMotion)
        {
            return;
        }

        List<Border> targets;
        lock (_shimmerGate)
        {
            _activeShimmers.RemoveWhere(b => !b.IsLoaded);
            targets = _activeShimmers.ToList();
        }

        foreach (var shimmer in targets)
        {
            try
            {
                if (!shimmer.IsLoaded || !shimmer.IsVisible)
                {
                    continue;
                }

                RefreshShimmerLayout(shimmer);
            }
            catch { }
        }
    }


    public static void PauseAllActiveShimmers()
    {


        lock (_shimmerGate)
        {
            _pauseRequestCount++;
            if (_pauseRequestCount > 1)
            {
                return;
            }
        }

        List<Border> targets;
        lock (_shimmerGate)
        {
            _activeShimmers.RemoveWhere(b => !b.IsLoaded);
            targets = _activeShimmers.ToList();
        }

        foreach (var shimmer in targets)
        {
            try
            {
                ParkShimmer(shimmer);
            }
            catch { }
        }
    }

    private static void ParkShimmer(Border shimmer)
    {
        if (shimmer.RenderTransform is not TranslateTransform translate)
        {
            return;
        }

        translate.BeginAnimation(TranslateTransform.XProperty, null);

        translate.X = ResolveHostWidth(shimmer) + Math.Max(1, shimmer.Width);
    }

    private static bool IsGloballyPaused()
    {
        lock (_shimmerGate)
        {
            return _pauseRequestCount > 0;
        }
    }

    private static bool IsShimmerPausedForPanel(Border shimmer)
    {
        if (!_shimmerMetadata.TryGetValue(shimmer, out var meta) || meta.PanelTag is null)
        {
            return false;
        }

        lock (_shimmerGate)
        {
            return _pausedPanels.Contains(meta.PanelTag);
        }
    }

    private static List<Border> GetPanelShimmers(string panelTag)
    {
        List<Border> snapshot;
        lock (_shimmerGate)
        {
            _activeShimmers.RemoveWhere(b => !b.IsLoaded);
            snapshot = _activeShimmers.ToList();
        }

        var targets = new List<Border>(snapshot.Count);
        foreach (var shimmer in snapshot)
        {
            if (_shimmerMetadata.TryGetValue(shimmer, out var meta)
                && string.Equals(meta.PanelTag, panelTag, StringComparison.Ordinal))
            {
                targets.Add(shimmer);
            }
        }

        return targets;
    }

    public static void SetShimmerPanel(Border shimmer, string panelTag)
    {
        if (string.IsNullOrWhiteSpace(panelTag))
        {
            return;
        }

        _shimmerMetadata.GetOrCreateValue(shimmer).PanelTag = panelTag;
    }


    public static void PauseShimmersForPanel(string panelTag)
    {
        if (string.IsNullOrWhiteSpace(panelTag))
        {
            return;
        }

        lock (_shimmerGate)
        {
            if (!_pausedPanels.Add(panelTag))
            {
                return;
            }
        }

        foreach (var shimmer in GetPanelShimmers(panelTag))
        {
            try
            {
                ParkShimmer(shimmer);
            }
            catch { }
        }
    }


    public static void ResumeShimmersForPanel(string panelTag)
    {
        if (string.IsNullOrWhiteSpace(panelTag))
        {
            return;
        }

        lock (_shimmerGate)
        {
            if (!_pausedPanels.Remove(panelTag))
            {
                return;
            }
        }

        foreach (var shimmer in GetPanelShimmers(panelTag))
        {
            try
            {
                if (!shimmer.IsLoaded || !shimmer.IsVisible)
                {
                    continue;
                }

                RefreshShimmerLayout(shimmer);
            }
            catch { }
        }
    }


    public static void RegisterBandBrushConsumer(Border band)
    {
        _bandBrushConsumers.GetOrCreateValue(band);
    }


    public static Border CreateSlidingOverlay(
        CornerRadius cornerRadius,
        double estimatedWidth,
        double opacity = 0.55,
        string? tag = null,
        string? panelTag = null)
    {
        estimatedWidth = double.IsFinite(estimatedWidth) && estimatedWidth > 0 ? estimatedWidth : 80;
        var bandWidth = ResolveBandWidth(estimatedWidth);


        var elementOpacity = Math.Clamp(opacity, 0.15, 0.75);

        var shimmer = new Border
        {
            Tag = string.IsNullOrWhiteSpace(tag) ? OverlayTag : tag,
            Width = bandWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,


            CornerRadius = new CornerRadius(0),
            Opacity = elementOpacity,
            Background = _sharedBandBrush,
            IsHitTestVisible = false,
            RenderTransform = new TranslateTransform(-bandWidth, 0),
            RenderTransformOrigin = new Point(0, 0.5),
            SnapsToDevicePixels = false,
            UseLayoutRounding = false,
            ClipToBounds = true,
        };

        var meta = _shimmerMetadata.GetOrCreateValue(shimmer);
        meta.ExpectedRadius = cornerRadius;
        if (!string.IsNullOrWhiteSpace(panelTag))
        {
            meta.PanelTag = panelTag;
        }

        SetSweepToRestingPosition(shimmer, estimatedWidth, bandWidth);
        shimmer.Loaded += OnShimmerLoaded;
        shimmer.Unloaded += OnShimmerUnloaded;
        shimmer.IsVisibleChanged += OnShimmerVisibilityChanged;
        return shimmer;
    }


    public static Border CreateCoverLoadingShimmer(double estimatedWidth = 140, CornerRadius? cornerRadius = null)
    {

        var explicitRadius = cornerRadius;
        var radius = explicitRadius ?? new CornerRadius(6);
        var root = new Border
        {
            Tag = CoverShimmerTag,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            CornerRadius = radius,
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
        };


        var sweep = CreateSlidingOverlay(
            radius,
            estimatedWidth,
            opacity: 0.55,
            tag: CoverSweepTag);
        root.Child = sweep;
        BindRoundedClip(root);
        root.Loaded += (_, _) =>
        {
            try
            {
                SyncCoverRadius(root, sweep);
            }
            catch { }
        };

        return root;
    }

    private static void SyncCoverRadius(Border root, Border sweep)
    {
        var host = FindRoundedClipHost(root);
        if (host is not null && !host.CornerRadius.Equals(root.CornerRadius))
        {
            root.CornerRadius = host.CornerRadius;
            if (_shimmerMetadata.TryGetValue(sweep, out var sweepMeta))
            {
                sweepMeta.ExpectedRadius = host.CornerRadius;
            }

            EnsureRoundedClip(sweep);
        }

        ApplyRoundedClip(root);
    }

    public static void RemoveCoverLoadingShimmer(Panel? host)
    {
        if (host is null || host.Children.Count == 0)
        {
            return;
        }

        for (var i = host.Children.Count - 1; i >= 0; i--)
        {
            if (host.Children[i] is FrameworkElement { Tag: string tag }
                && string.Equals(tag, CoverShimmerTag, StringComparison.Ordinal))
            {
                if (host.Children[i] is Border { Child: UIElement nested })
                {
                    StopShimmerAnimation(nested);
                }

                if (host.Children[i] is UIElement el)
                {
                    StopShimmerAnimation(el);
                }

                host.Children.RemoveAt(i);
            }
        }
    }

    public static bool HostHasCoverShimmer(Panel host)
    {
        foreach (var child in host.Children)
        {
            if (child is FrameworkElement { Tag: string tag }
                && string.Equals(tag, CoverShimmerTag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }


    public static void EnsureCoverShimmerRunning(Panel host)
    {
        foreach (var child in host.Children)
        {
            if (child is not FrameworkElement { Tag: string tag } fe
                || !string.Equals(tag, CoverShimmerTag, StringComparison.Ordinal))
            {
                continue;
            }

            var sweep = fe is Border { Child: Border nested } ? nested : fe as Border;
            if (sweep is null)
            {
                continue;
            }

            var hostWidth = fe.ActualWidth > 1
                ? fe.ActualWidth
                : (host.RenderSize.Width > 1 ? host.RenderSize.Width : 0);

            if (hostWidth < 1)
            {
                continue;
            }

            BindSweepToHostWidth(sweep, hostWidth);
        }
    }

    private static void BindSweepToHostWidth(Border sweep, double hostWidth)
    {
        if (!double.IsFinite(hostWidth) || hostWidth <= 0)
        {
            hostWidth = 80;
        }

        var band = ResolveBandWidth(hostWidth);
        if (_sizeTracking.TryGetValue(sweep, out var tracking)
            && Math.Abs(tracking.LastHostWidth - hostWidth) < 0.5
            && Math.Abs(tracking.LastBandWidth - band) < 0.5
            && !Nf10.Desktop.MainWindow.GlobalAnimationsPaused
            && !UserPreferencesService.Instance.ReduceMotion
            && sweep.RenderTransform is TranslateTransform { HasAnimatedProperties: true })
        {
            return;
        }

        sweep.Width = band;
        tracking ??= _sizeTracking.GetOrCreateValue(sweep);
        tracking.LastHostWidth = hostWidth;
        tracking.LastBandWidth = band;

        AttachSyncedSlide(sweep, hostWidth, band);
    }

    private static void SetSweepToRestingPosition(UIElement target, double hostWidth, double bandWidth)
    {
        var translate = target.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform();
            target.RenderTransform = translate;
        }

        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.X = Nf10.Desktop.MainWindow.GlobalAnimationsPaused || UserPreferencesService.Instance.ReduceMotion
            ? Math.Max(80, hostWidth) + (bandWidth * 0.15)
            : -bandWidth;
    }

    private static void StopShimmerAnimation(UIElement el)
    {
        try
        {
            if (el is Border b)
            {
                UnregisterActiveShimmer(b);
            }

            if (el.RenderTransform is TranslateTransform tt)
            {
                tt.BeginAnimation(TranslateTransform.XProperty, null);
            }
        }
        catch
        {

        }
    }

    private static void OnShimmerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border shimmer)
        {
            return;
        }

        EnsureSizeTracking(shimmer);
        EnsureRoundedClip(shimmer);

        if (!shimmer.IsVisible)
        {
            return;
        }

        RegisterActiveShimmer(shimmer);
        RefreshShimmerLayout(shimmer);
    }

    private static void OnShimmerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border shimmer)
        {
            return;
        }

        DetachSizeTracking(shimmer);
        DetachRoundedClip(shimmer);
        StopShimmerAnimation(shimmer);
    }

    private static void OnShimmerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Border shimmer || !shimmer.IsLoaded)
        {
            return;
        }

        if (shimmer.IsVisible)
        {
            if (shimmer.Tag is string tag
                && (string.Equals(tag, OverlayTag, StringComparison.Ordinal)
                    || string.Equals(tag, CoverSweepTag, StringComparison.Ordinal)
                    || tag.StartsWith(CoverSweepTag + "|", StringComparison.Ordinal)))
            {
                shimmer.Background = _sharedBandBrush;
            }
            EnsureSizeTracking(shimmer);
            EnsureRoundedClip(shimmer);
            RegisterActiveShimmer(shimmer);
            RefreshShimmerLayout(shimmer);
            return;
        }

        DetachSizeTracking(shimmer);
        DetachRoundedClip(shimmer);
        StopShimmerAnimation(shimmer);
    }

    private static void EnsureSizeTracking(Border shimmer)
    {
        var host = ResolveSizeHost(shimmer);
        // A Width constraint is available before measurement, and a measured
        // host still needs tracking for later resizes. Keep this hook for the
        // shimmer's visible lifetime so both transitions refresh its sweep.
        if (host is null)
        {
            return;
        }

        var tracking = _sizeTracking.GetOrCreateValue(shimmer);
        if (ReferenceEquals(tracking.Host, host) && tracking.Handler is not null)
        {
            return;
        }

        DetachSizeTracking(shimmer);
        tracking = _sizeTracking.GetOrCreateValue(shimmer);

        SizeChangedEventHandler handler = (_, args) =>
        {
            if (args.WidthChanged)
            {
                QueueShimmerLayoutRefresh(shimmer);
            }
        };
        tracking.Host = host;
        tracking.Handler = handler;
        host.SizeChanged += handler;
    }

    private static void DetachSizeTracking(Border shimmer)
    {
        if (!_sizeTracking.TryGetValue(shimmer, out var tracking))
        {
            return;
        }

        if (tracking.Host is not null && tracking.Handler is not null)
        {
            tracking.Host.SizeChanged -= tracking.Handler;
        }

        _sizeTracking.Remove(shimmer);
    }

    private static void QueueShimmerLayoutRefresh(Border shimmer)
    {
        if (!_sizeTracking.TryGetValue(shimmer, out var tracking) || tracking.RefreshQueued)
        {
            return;
        }

        tracking.RefreshQueued = true;
        try
        {
            shimmer.Dispatcher.BeginInvoke(
                () =>
                {
                    if (_sizeTracking.TryGetValue(shimmer, out var current))
                    {
                        current.RefreshQueued = false;
                    }

                    RefreshShimmerLayout(shimmer);
                },
                System.Windows.Threading.DispatcherPriority.Render);
        }
        catch
        {
            tracking.RefreshQueued = false;
        }
    }

    private static void RefreshShimmerLayout(Border shimmer)
    {
        if (!shimmer.IsLoaded || !shimmer.IsVisible)
        {
            return;
        }

        EnsureViewportCulling(shimmer);

        if (IsGloballyPaused() || IsShimmerPausedForPanel(shimmer) || !IsShimmerInViewport(shimmer))
        {
            ParkShimmer(shimmer);
            return;
        }

        shimmer.Background = _sharedBandBrush;
        EnsureRoundedClip(shimmer);
        var hostWidth = ResolveHostWidth(shimmer);
        if (hostWidth >= 1)
        {
            BindSweepToHostWidth(shimmer, hostWidth);
        }
    }

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element);
             current is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollViewer viewer)
            {
                return viewer;
            }
        }

        return null;
    }

    private static bool IsShimmerInViewport(Border shimmer)
    {
        try
        {
            var viewer = FindAncestorScrollViewer(shimmer);
            if (viewer is null)
            {
                return true;
            }

            if (shimmer.RenderSize.Width < 1 || shimmer.RenderSize.Height < 1)
            {
                return true;
            }

            var viewportWidth = viewer.ViewportWidth > 1 ? viewer.ViewportWidth : viewer.RenderSize.Width;
            var viewportHeight = viewer.ViewportHeight > 1 ? viewer.ViewportHeight : viewer.RenderSize.Height;
            if (viewportWidth < 1 || viewportHeight < 1)
            {
                return true;
            }

            var bounds = shimmer.TransformToAncestor(viewer)
                .TransformBounds(new Rect(new Point(0, 0), shimmer.RenderSize));
            bounds.Intersect(new Rect(0, 0, viewportWidth, viewportHeight));
            return !bounds.IsEmpty;
        }
        catch
        {
            return true;
        }
    }

    private static void EnsureViewportCulling(Border shimmer)
    {
        ScrollViewer? viewer;
        try
        {
            viewer = FindAncestorScrollViewer(shimmer);
        }
        catch
        {
            return;
        }

        if (viewer is not null)
        {
            _shimmerMetadata.GetOrCreateValue(shimmer).Viewer = viewer;
        }

        if (viewer is null || _scrollCullWatchers.TryGetValue(viewer, out _))
        {
            return;
        }

        var state = _scrollCullWatchers.GetOrCreateValue(viewer);
        ScrollChangedEventHandler handler = (_, _) =>
        {
            if (state.RefreshQueued)
            {
                return;
            }

            state.RefreshQueued = true;
            try
            {
                viewer.Dispatcher.BeginInvoke(
                    () =>
                    {
                        state.RefreshQueued = false;
                        CullScrollViewerShimmers(viewer);
                    },
                    System.Windows.Threading.DispatcherPriority.Render);
            }
            catch
            {
                state.RefreshQueued = false;
            }
        };
        viewer.ScrollChanged += handler;
    }

    private static bool IsShimmerUnderViewer(Border shimmer, ScrollViewer viewer)
    {
        if (_shimmerMetadata.TryGetValue(shimmer, out var meta)
            && ReferenceEquals(meta.Viewer, viewer))
        {
            return true;
        }

        var current = FindAncestorScrollViewer(shimmer);
        if (current is not null)
        {
            _shimmerMetadata.GetOrCreateValue(shimmer).Viewer = current;
        }

        return ReferenceEquals(current, viewer);
    }

    private static void CullScrollViewerShimmers(ScrollViewer viewer)
    {
        List<Border> targets;
        lock (_shimmerGate)
        {
            _activeShimmers.RemoveWhere(b => !b.IsLoaded);
            targets = _activeShimmers.ToList();
        }

        foreach (var shimmer in targets)
        {
            try
            {
                if (!shimmer.IsLoaded || !shimmer.IsVisible)
                {
                    continue;
                }

                if (!IsShimmerUnderViewer(shimmer, viewer))
                {
                    continue;
                }

                RefreshShimmerLayout(shimmer);
            }
            catch { }
        }
    }

    private static void EnsureRoundedClip(Border shimmer)
    {
        var (roundedHost, nearestHost) = FindClipHosts(shimmer);
        var host = roundedHost;
        CornerRadius effectiveRadius;
        if (host is not null)
        {
            effectiveRadius = host.CornerRadius;
        }
        else
        {


            host = nearestHost;
            if (host is null || !host.ClipToBounds
                || !_shimmerMetadata.TryGetValue(shimmer, out var meta)
                || !HasRoundedCorners(meta.ExpectedRadius))
            {
                DetachRoundedClip(shimmer);
                return;
            }

            effectiveRadius = meta.ExpectedRadius;
        }

        var owner = _roundedClipOwners.GetOrCreateValue(shimmer);
        if (ReferenceEquals(owner.Host, host))
        {
            if (_roundedClipTracking.TryGetValue(host, out var existing))
            {
                existing.EffectiveRadius = effectiveRadius;
                UpdateRoundedClip(host, existing, host.RenderSize);
            }

            return;
        }

        DetachRoundedClip(shimmer);

        if (!_roundedClipTracking.TryGetValue(host, out var tracking))
        {
            tracking = new RoundedClipTracking { EffectiveRadius = effectiveRadius };


            if (host.Clip is not null)
            {
                tracking.PriorClip = host.Clip;
            }

            _roundedClipTracking.Add(host, tracking);
            host.ClipToBounds = true;
            tracking.Handler = (_, args) => UpdateRoundedClip(host, tracking, args.NewSize);
            host.SizeChanged += tracking.Handler;
        }
        else
        {
            tracking.EffectiveRadius = effectiveRadius;
        }

        owner = _roundedClipOwners.GetOrCreateValue(shimmer);
        owner.Host = host;
        tracking.OwnerCount++;
        UpdateRoundedClip(host, tracking, host.RenderSize);
    }

    private static void DetachRoundedClip(Border shimmer)
    {
        if (!_roundedClipOwners.TryGetValue(shimmer, out var owner) || owner.Host is not Border host)
        {
            return;
        }

        owner.Host = null;
        _roundedClipOwners.Remove(shimmer);

        if (!_roundedClipTracking.TryGetValue(host, out var tracking))
        {
            return;
        }

        tracking.OwnerCount = Math.Max(0, tracking.OwnerCount - 1);
        if (tracking.OwnerCount != 0)
        {
            return;
        }

        if (tracking.Handler is not null)
        {
            host.SizeChanged -= tracking.Handler;
        }

        if (ReferenceEquals(host.Clip, tracking.Geometry))
        {
            host.Clip = tracking.PriorClip;
        }

        _roundedClipTracking.Remove(host);
    }

    private static Border? FindRoundedClipHost(FrameworkElement shimmer) =>
        FindClipHosts(shimmer).Rounded;

    private static Border? FindNearestBorderHost(FrameworkElement shimmer) =>
        FindClipHosts(shimmer).Nearest;

    private static (Border? Rounded, Border? Nearest) FindClipHosts(FrameworkElement shimmer)
    {
        Border? nearest = null;
        foreach (var current in EnumerateAncestors(shimmer))
        {
            if (current is not Border border)
            {
                continue;
            }

            nearest ??= border;
            if (HasRoundedCorners(border.CornerRadius))
            {
                return (border, nearest);
            }
        }

        return (null, nearest);
    }

    private static IEnumerable<DependencyObject> EnumerateAncestors(DependencyObject start)
    {
        var seen = new HashSet<DependencyObject>();
        for (var current = ParentOf(start);
             current is not null && seen.Add(current);
             current = ParentOf(current))
        {
            yield return current;
        }
    }

    private static DependencyObject? ParentOf(DependencyObject node)
    {
        if (node is Visual)
        {
            var visualParent = VisualTreeHelper.GetParent(node);
            if (visualParent is not null)
            {
                return visualParent;
            }
        }

        return node is FrameworkElement element ? LogicalTreeHelper.GetParent(element) : null;
    }

    private static bool HasRoundedCorners(CornerRadius radius) =>
        radius.TopLeft > 0 || radius.TopRight > 0 || radius.BottomRight > 0 || radius.BottomLeft > 0;

    // ClipToBounds is a rectangle. CornerRadius does not mask children, so the geometry has to.
    public static void BindRoundedClip(Border host)
    {
        ApplyRoundedClip(host);
        host.Loaded += (_, _) => ApplyRoundedClip(host);
        host.SizeChanged += (_, args) => ApplyRoundedClip(host, args.NewSize);
    }

    public static void ApplyRoundedClip(Border host) => ApplyRoundedClip(host, host.RenderSize);

    private static void ApplyRoundedClip(Border host, Size reported)
    {
        var size = ResolveClipSize(host, reported);
        if (size.Width < 1 || size.Height < 1 || !HasRoundedCorners(host.CornerRadius))
        {
            return;
        }

        host.Clip = ShimmerGeometry.CreateClip(size, host.CornerRadius);
    }

    private static void UpdateRoundedClip(Border host, RoundedClipTracking tracking, Size size)
    {
        size = ResolveClipSize(host, size);
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width < 1 || size.Height < 1)
        {
            ScheduleClipRetry(host, tracking);
            return;
        }

        if (!HasRoundedCorners(tracking.EffectiveRadius))
        {
            return;
        }

        // Keep the rounded geometry itself. Intersecting with an older clip turns it back into a square.
        tracking.Geometry = ShimmerGeometry.CreateClip(size, tracking.EffectiveRadius);
        host.Clip = tracking.Geometry;
    }

    private static void ScheduleClipRetry(Border host, RoundedClipTracking tracking)
    {
        if (tracking.LayoutRetryHooked)
        {
            return;
        }

        tracking.LayoutRetryHooked = true;
        EventHandler? onLayout = null;
        onLayout = (_, _) =>
        {
            host.LayoutUpdated -= onLayout;
            var resolved = ResolveClipSize(host, host.RenderSize);
            if (resolved.Width < 1 || resolved.Height < 1)
            {
                return;
            }

            UpdateRoundedClip(host, tracking, resolved);
        };
        host.LayoutUpdated += onLayout;
    }

    private static Size ResolveClipSize(FrameworkElement element, Size reported)
    {
        var width = reported.Width;
        var height = reported.Height;
        if (width < 1)
        {
            width = element.ActualWidth;
        }

        if (height < 1)
        {
            height = element.ActualHeight;
        }

        if (width < 1 && element.Width > 1)
        {
            width = element.Width;
        }

        if (height < 1 && element.Height > 1)
        {
            height = element.Height;
        }

        if (width < 1)
        {
            width = element.RenderSize.Width;
        }

        if (height < 1)
        {
            height = element.RenderSize.Height;
        }

        return new Size(
            double.IsFinite(width) ? width : 0,
            double.IsFinite(height) ? height : 0);
    }


    private static double ResolveHostWidth(FrameworkElement shimmer)
    {
        if (ResolveSizeHost(shimmer) is FrameworkElement parent)
        {
            if (parent.ActualWidth > 1)
            {
                return parent.ActualWidth;
            }

            if (parent.RenderSize.Width > 1)
            {
                return parent.RenderSize.Width;
            }
        }

        return 0;
    }

    private static FrameworkElement? ResolveSizeHost(FrameworkElement shimmer)
        => shimmer.Parent as FrameworkElement;

    private static double ResolveBandWidth(double hostWidth)
    {


        return Math.Clamp(hostWidth * 0.38, Math.Min(16, hostWidth), 160);
    }


    public static void AttachSyncedSlide(UIElement target, double hostWidth, double bandWidth = 0)
    {
        hostWidth = double.IsFinite(hostWidth) && hostWidth > 0 ? hostWidth : 80;
        if (bandWidth < 1)
        {
            bandWidth = ResolveBandWidth(hostWidth);
        }

        var translate = target.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform();
            target.RenderTransform = translate;
        }

        var from = -bandWidth;
        var to = hostWidth + bandWidth * 0.15;

        var motionPaused = Nf10.Desktop.MainWindow.GlobalAnimationsPaused || UserPreferencesService.Instance.ReduceMotion;
        var canPresent = target is not FrameworkElement element || (element.IsLoaded && element.IsVisible);
        if (motionPaused || !canPresent)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = motionPaused ? to : from;
            return;
        }

        var elapsedMs = (Environment.TickCount64 - EpochMs) % TotalCycleDurationMs;


        var animation = new DoubleAnimationUsingKeyFrames
        {
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = -TimeSpan.FromMilliseconds(elapsedMs),
        };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(
            from,
            KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(
            to,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(SweepDurationMs)),
            SharedSweepEase));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(
            to,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(TotalCycleDurationMs))));

        translate.BeginAnimation(TranslateTransform.XProperty, animation);
    }


    public static void AttachSyncedSlide(UIElement target, double sweepWidth)
        => AttachSyncedSlide(target, hostWidth: sweepWidth, bandWidth: ResolveBandWidth(sweepWidth));

    private static void RefreshSharedBandBrushForTheme()
    {
        var brush = CreateFrozenBandBrush();
        List<Border> targets;
        lock (_shimmerGate)
        {
            _sharedBandBrush = brush;
            _activeShimmers.RemoveWhere(static shimmer => !shimmer.IsLoaded);
            targets = _activeShimmers.ToList();
        }

        foreach (var shimmer in targets)
        {
            shimmer.Background = brush;
        }

        foreach (var entry in _bandBrushConsumers.ToList())
        {
            try
            {
                entry.Key.Background = brush;
            }
            catch { }
        }
    }

    private static LinearGradientBrush CreateFrozenBandBrush()
    {
        var bandColor = (Application.Current?.TryFindResource("ThemeTextF2F2F2Brush") as SolidColorBrush)?.Color
            ?? Color.FromRgb(0xF2, 0xF2, 0xF2);
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(0, bandColor.R, bandColor.G, bandColor.B), 0.00),
                new GradientStop(Color.FromArgb(14, bandColor.R, bandColor.G, bandColor.B), 0.22),
                new GradientStop(Color.FromArgb(34, bandColor.R, bandColor.G, bandColor.B), 0.40),
                new GradientStop(Color.FromArgb(64, bandColor.R, bandColor.G, bandColor.B), 0.50),
                new GradientStop(Color.FromArgb(34, bandColor.R, bandColor.G, bandColor.B), 0.60),
                new GradientStop(Color.FromArgb(14, bandColor.R, bandColor.G, bandColor.B), 0.78),
                new GradientStop(Color.FromArgb(0, bandColor.R, bandColor.G, bandColor.B), 1.00),
            ],
        };
        gradient.Freeze();
        return gradient;
    }
}

internal sealed class RoundedClipBorder : Border
{
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        SkeletonShimmerAnimator.ApplyRoundedClip(this);
    }
}
