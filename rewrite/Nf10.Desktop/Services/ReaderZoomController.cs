using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Nf10.Desktop.Services;


public sealed class ReaderZoomController : IDisposable
{
    public const double StepSize = 0.1;

    public sealed class Host
    {
        public required Func<double> GetViewportWidth { get; init; }
        public required Func<double> GetFallbackViewportWidth { get; init; }
        public required ScrollViewer ScrollViewer { get; init; }
        public required Grid ScrollContent { get; init; }
        public required ColumnDefinition LeftGutterColumn { get; init; }
        public required ColumnDefinition CenterColumn { get; init; }
        public required ColumnDefinition RightGutterColumn { get; init; }
        public required ItemsControl PagesPanel { get; init; }
        public required ColumnDefinition AmbientLeftColumn { get; init; }
        public required ColumnDefinition AmbientCenterColumn { get; init; }
        public required ColumnDefinition AmbientRightColumn { get; init; }
        public required ColumnDefinition AmbientScrollbarColumn { get; init; }
        public required TextBox ZoomLevelEditor { get; init; }
        public Func<double>? GetDpiScale { get; init; }
        public Action? NotifyAmbientPagesChanged { get; init; }
        public Action? OnBeforeLayoutApply { get; init; }
        public Action? OnLayoutApplied { get; init; }
        public Action? OnZoomApplied { get; init; }
    }

    private readonly Host _host;
    private readonly Dispatcher _dispatcher;
    private double _zoom = 1.0;
    private ReaderLayoutMode _layoutMode = ReaderLayoutMode.Standard;
    private bool _isZoomEditorActive;
    private int _lastAppliedDecodeWidth;

    private DispatcherTimer? _layoutDebounceTimer;
    private DispatcherTimer? _persistDebounceTimer;
    private bool _pendingLayoutPersist;
    private bool _layoutAnchorPrimed;
    private bool _isApplyingLayout;
    private bool _reapplyRequested;
    private bool _disposed;

    private const int LayoutDebounceMs = 90;
    private const int PersistDebounceMs = 450;
    public ReaderZoomController(Host host)
    {
        _host = host;
        _dispatcher = host.ScrollViewer.Dispatcher;
    }

    public double Zoom => _zoom;
    public bool IsZoomEditorActive => _isZoomEditorActive;

    public bool HasValidViewport()
    {
        var viewportWidth = ResolveViewportWidth();
        return IsFinitePositive(viewportWidth) && viewportWidth > 50;
    }

    public double ResolveViewportWidth()
    {
        var viewportWidth = _host.GetViewportWidth();
        if (IsFinitePositive(viewportWidth))
            return viewportWidth;

        var fallback = _host.GetFallbackViewportWidth();
        return IsFinitePositive(fallback) ? fallback : 1280;
    }

    public ReaderLayoutMetrics.Layout GetCurrentLayout()
        => ReaderLayoutMetrics.Compute(ResolveViewportWidth(), _zoom, _layoutMode);

    public int GetDecodePixelWidth()
        => ReaderLayoutMetrics.ComputeDecodePixelWidth(ResolveViewportWidth(), _zoom, _layoutMode, ResolveDpiScale());

    private double ResolveDpiScale()
    {
        try
        {
            var dpi = _host.GetDpiScale?.Invoke() ?? 1.0;
            return double.IsFinite(dpi) && dpi > 0 ? dpi : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    public void InitializeFromPreferences()
    {
        try
        {
            var savedZoom = UserPreferencesService.Instance.ReaderZoom;
            if (IsFinitePositive(savedZoom))
            {
                SetZoom(savedZoom, ReaderLayoutMode.Standard, persist: false);
            }
            else
            {
                UpdateZoomEditorText();
            }
        }
        catch
        {
            UpdateZoomEditorText();
        }
    }

    public void OnViewportChanged()
    {
        if (_disposed) return;
        ApplyLayoutImmediate();
    }

    public void StepZoom(double delta) => SetZoom(_zoom + delta, debounceLayout: true);

    public void ResetZoom() => SetZoom(1.0);

    public void ApplyPreset(ReaderZoomPreset preset)
    {
        var layoutMode = preset == ReaderZoomPreset.FullFocus
            ? ReaderLayoutMode.FullFocus
            : ReaderLayoutMode.Standard;
        SetZoom(ReaderLayoutMetrics.ResolvePresetZoom(preset, ResolveViewportWidth()), layoutMode);
    }

    private void ScheduleAmbientPagesChanged()
    {
        var notify = _host.NotifyAmbientPagesChanged;
        if (notify is null || _disposed || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = _dispatcher.BeginInvoke(DispatcherPriority.Loaded, notify);
    }

    public void SetZoom(
        double zoom,
        ReaderLayoutMode? layoutMode = null,
        bool persist = true,
        bool debounceLayout = false)
    {
        if (_disposed) return;

        if (layoutMode is { } mode)
        {
            _layoutMode = mode;
        }

        _zoom = ReaderLayoutMetrics.SanitizeZoom(zoom);
        UpdateZoomEditorText();

        if (debounceLayout)
        {


            if (!_layoutAnchorPrimed)
            {
                _host.OnBeforeLayoutApply?.Invoke();
                _layoutAnchorPrimed = true;
            }

            ScheduleLayoutApply(persist);
            return;
        }

        CancelLayoutDebounce();


        _pendingLayoutPersist = false;
        _layoutAnchorPrimed = false;
        ApplyLayoutInternal(persist);
    }

    public void BeginZoomEditor() => _isZoomEditorActive = true;

    public void CancelZoomEditor()
    {
        _isZoomEditorActive = false;
        UpdateZoomEditorText();
    }

    public void CommitZoomEditor()
    {
        if (TryParseZoomInput(_host.ZoomLevelEditor.Text, out var parsedZoom))
        {
            SetZoom(parsedZoom);
        }

        _isZoomEditorActive = false;
        UpdateZoomEditorText();
    }

    public static bool TryParseZoomInput(string? rawText, out double zoom)
    {
        zoom = 1.0;
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        var text = rawText.Trim();
        var hasPercentSuffix = text.EndsWith("%", StringComparison.Ordinal);
        if (hasPercentSuffix)
        {
            text = text[..^1].Trim();
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
        {
            return false;
        }

        if (!IsFinitePositive(parsed))
        {
            return false;
        }

        zoom = ReaderLayoutMetrics.SanitizeZoom(
            hasPercentSuffix || parsed > 10 ? parsed / 100.0 : parsed);
        return true;
    }

    public void FlushPendingLayout()
    {
        if (_disposed) return;

        if (_layoutDebounceTimer?.IsEnabled == true)
        {
            CancelLayoutDebounce();
            var persist = _pendingLayoutPersist;
            _pendingLayoutPersist = false;
            ApplyLayoutInternal(persist);
        }
    }

    public void FlushPendingPersist()
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;

        if (_persistDebounceTimer?.IsEnabled == true)
        {
            _persistDebounceTimer.Stop();
            PersistZoomNow();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        FlushPendingLayout();
        FlushPendingPersist();
        StopAndDetachTimers();
        _disposed = true;
    }

    private void ApplyLayoutImmediate() => ApplyLayoutInternal(persist: false);

    private void ScheduleLayoutApply(bool persist)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;

        _pendingLayoutPersist |= persist;

        if (_layoutDebounceTimer is null)
        {
            _layoutDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(LayoutDebounceMs),
            };
            _layoutDebounceTimer.Tick += OnLayoutDebounceTick;
        }

        _layoutDebounceTimer.Stop();
        _layoutDebounceTimer.Start();
    }

    private void OnLayoutDebounceTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        try
        {
            _layoutDebounceTimer?.Stop();
            var persist = _pendingLayoutPersist;
            _pendingLayoutPersist = false;
            ApplyLayoutInternal(persist);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.zoom", "OnLayoutDebounceTick failed.", ex);
        }
    }

    private void OnPersistDebounceTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        _persistDebounceTimer?.Stop();
        PersistZoomNow();
    }

    private void PersistZoomNow()
    {
        try
        {
            UserPreferencesService.Instance.ReaderZoom = _zoom;
        }
        catch
        {

        }
    }

    private void CancelLayoutDebounce()
    {
        _layoutDebounceTimer?.Stop();
    }

    private void StopAndDetachTimers()
    {
        if (_layoutDebounceTimer is not null)
        {
            _layoutDebounceTimer.Stop();
            _layoutDebounceTimer.Tick -= OnLayoutDebounceTick;
            _layoutDebounceTimer = null;
        }

        if (_persistDebounceTimer is not null)
        {
            _persistDebounceTimer.Stop();
            _persistDebounceTimer.Tick -= OnPersistDebounceTick;
            _persistDebounceTimer = null;
        }
    }

    private void ApplyLayoutInternal(bool persist)
    {
        if (_disposed || !HasValidViewport())
        {
            return;
        }

        if (_isApplyingLayout)
        {
            _reapplyRequested = true;
            _pendingLayoutPersist |= persist;
            return;
        }

        _isApplyingLayout = true;
        try
        {
            var firstPass = true;
            do
            {
                _reapplyRequested = false;
                if (!firstPass)
                {


                    persist |= _pendingLayoutPersist;
                    _pendingLayoutPersist = false;
                }

                firstPass = false;
                if (!_layoutAnchorPrimed)
                {
                    _host.OnBeforeLayoutApply?.Invoke();
                }

                _layoutAnchorPrimed = false;

                var layout = GetCurrentLayout();
                if (!TrySanitizeLayout(layout, out layout))
                    return;


                _host.LeftGutterColumn.Width = new GridLength(layout.SideGutter);
                _host.CenterColumn.Width = new GridLength(layout.VisualReaderWidth);
                _host.RightGutterColumn.Width = new GridLength(layout.SideGutter);
                _host.PagesPanel.Width = layout.VisualReaderWidth;
                ApplyPageWidths(layout.VisualReaderWidth);

                var allowHorizontal = layout.VisualReaderWidth > layout.ViewportWidth + 8;
                _host.ScrollViewer.HorizontalScrollBarVisibility = allowHorizontal
                    ? ScrollBarVisibility.Auto
                    : ScrollBarVisibility.Disabled;
                _host.ScrollViewer.PanningMode = allowHorizontal ? PanningMode.Both : PanningMode.VerticalOnly;

                _host.PagesPanel.InvalidateMeasure();
                _host.ScrollContent.InvalidateArrange();
                _host.ScrollViewer.InvalidateMeasure();


                ApplyAmbientColumns(layout);
                TryUpdateLayoutTree();

                ScheduleAmbientPagesChanged();
                InvokeScrollCompensationHook();

                var decodeWidth = GetDecodePixelWidth();
                if (decodeWidth > 0 && Math.Abs(decodeWidth - _lastAppliedDecodeWidth) >= 24)
                {
                    _lastAppliedDecodeWidth = decodeWidth;
                    _host.OnZoomApplied?.Invoke();
                }

                if (persist)
                {
                    SchedulePersist();
                }
            } while (_reapplyRequested && !_disposed && HasValidViewport());
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.zoom", "ApplyLayoutInternal failed.", ex);
        }
        finally
        {
            _isApplyingLayout = false;
            _reapplyRequested = false;
        }
    }

    private void ApplyAmbientColumns(ReaderLayoutMetrics.Layout layout)
    {
        var actualWidth = _host.ScrollViewer.ActualWidth;
        var scrollbarReserve = IsFinite(actualWidth)
            ? Math.Max(0, actualWidth - layout.ViewportWidth)
            : 0;

        _host.AmbientLeftColumn.Width = new GridLength(1, GridUnitType.Star);
        _host.AmbientCenterColumn.Width = new GridLength(layout.VisualReaderWidth, GridUnitType.Pixel);
        _host.AmbientRightColumn.Width = new GridLength(1, GridUnitType.Star);
        _host.AmbientScrollbarColumn.Width = new GridLength(scrollbarReserve, GridUnitType.Pixel);
    }

    private void TryUpdateLayoutTree()
    {
        if (_disposed)
            return;

        try
        {
            _host.ScrollContent.UpdateLayout();
            _host.ScrollViewer.UpdateLayout();
        }
        catch (Exception ex)
        {

            AppLogger.Error("reader.zoom", "TryUpdateLayoutTree failed.", ex);
        }
    }

    private void InvokeScrollCompensationHook()
    {
        var onLayoutApplied = _host.OnLayoutApplied;
        if (onLayoutApplied is null || _disposed || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        try
        {
            onLayoutApplied();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.zoom", "OnLayoutApplied callback failed.", ex);
        }
    }

    private void SchedulePersist()
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;

        if (_persistDebounceTimer is null)
        {
            _persistDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(PersistDebounceMs),
            };
            _persistDebounceTimer.Tick += OnPersistDebounceTick;
        }

        _persistDebounceTimer.Stop();
        _persistDebounceTimer.Start();
    }

    private void ApplyPageWidths(double visualReaderWidth)
    {
        if (!IsFinitePositive(visualReaderWidth))
            return;

        try
        {
            var pageBackground = Application.Current?.TryFindResource("ThemeSurface111111Brush") as System.Windows.Media.Brush
                ?? System.Windows.Media.Brushes.Transparent;
            foreach (var child in _host.PagesPanel.Items.OfType<Border>())
            {
                if (child.Tag is string tag && (tag == "PullDownIndicator" || tag == "ChapterSeparator" || tag == "NextChapterCtaCard" || tag == ReaderPageVirtualizer.TopSpacerTag || tag == ReaderPageVirtualizer.BottomSpacerTag))
                {
                    continue;
                }


                var priorWidth = child.ActualWidth > 1
                    ? child.ActualWidth
                    : (double.IsFinite(child.Width) && child.Width > 1 ? child.Width : 0);

                child.Width = visualReaderWidth;
                if (child.Child is Image image)
                {
                    if (image.Source is System.Windows.Media.Imaging.BitmapSource bitmap
                        && bitmap.PixelWidth > 0
                        && bitmap.PixelHeight > 0)
                    {
                        image.Stretch = System.Windows.Media.Stretch.Uniform;
                        image.Width = visualReaderWidth;
                        image.Height = visualReaderWidth * bitmap.PixelHeight / (double)bitmap.PixelWidth;
                        image.HorizontalAlignment = HorizontalAlignment.Stretch;
                        image.VerticalAlignment = VerticalAlignment.Top;
                        child.Height = image.Height;
                        child.ClipToBounds = true;
                        child.Background = pageBackground;
                        child.BorderThickness = new Thickness(0);
                    }
                    else
                    {
                        image.Width = visualReaderWidth;
                    }
                }
                else if (child.Height != 80)
                {

                    if (priorWidth > 1
                        && child.Height > 0
                        && double.IsFinite(child.Height)
                        && !double.IsNaN(child.Height))
                    {
                        child.Height = child.Height * (visualReaderWidth / priorWidth);
                    }
                    else
                    {
                        child.Height = visualReaderWidth * ReaderPageVirtualizer.DefaultAspect;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.zoom", "ApplyPageWidths failed.", ex);
        }
    }

    private static bool IsFinite(double value)
        => !double.IsNaN(value) && !double.IsInfinity(value);

    private static bool IsFinitePositive(double value)
        => IsFinite(value) && value > 0;

    private static bool TrySanitizeLayout(ReaderLayoutMetrics.Layout layout, out ReaderLayoutMetrics.Layout sanitized)
    {
        if (!IsFinitePositive(layout.ViewportWidth)
            || !IsFinitePositive(layout.VisualReaderWidth)
            || !IsFinite(layout.SideGutter)
            || !IsFinitePositive(layout.CenterColumnWeight)
            || !IsFinitePositive(layout.SideColumnWeight))
        {
            sanitized = default;
            return false;
        }

        sanitized = layout with
        {
            SideGutter = Math.Max(0, layout.SideGutter),
        };
        return true;
    }

    private void UpdateZoomEditorText()
    {
        if (_isZoomEditorActive)
        {
            return;
        }

        _host.ZoomLevelEditor.Text = $"{Math.Round(_zoom * 100)}%";
    }
}
