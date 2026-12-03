using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class ReaderWindow : Window
{
    public bool ReturnToDashboardRequested { get; private set; }

    private readonly IScraperService _scraperService;


    private readonly Dictionary<string, Border> _pageContainerByUrl = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Border> _activePageContainers = new();

    private ReaderPageVirtualizer? _pageVirtualizer;
    private bool _usePageVirtualization = true;


    private readonly string _site;
    private readonly MangaDetails _details;
    private readonly List<ChapterItem> _readableChapters;
    private readonly Dictionary<string, HashSet<string>> _history;

    private bool _historyReady;
    private readonly object _historyPersistenceGate = new();
    private HistoryPersistenceRequest? _pendingHistoryPersistence;
    private bool _historyPersistenceWorkerRunning;
    private Task? _historyPersistenceWorkerTask;
    private int _historyPersistenceRetryScheduled;
    private int _historyMutationVersion;
    private int _persistedHistoryMutationVersion;
    private int _currentChapterIndex;
    private ReaderZoomController? _zoomController;
    private ReaderAmbientBackdropService? _ambientBackdrop;
    private DispatcherTimer? _readerViewportLayoutDebounceTimer;
    private int _readerPreferencesApplyQueued;
    private const int ReaderViewportLayoutDebounceMs = 96;


    private string? _zoomAnchorPageUrl;
    private double _zoomAnchorRelativeTop;

    private int _zoomAnchorStripIndex = -1;

    private double _zoomAnchorPageFraction;

    private double _zoomAnchorViewportY;

    private double _zoomPrePageWidth;

    private double _zoomAnchorContentFocusY;

    private DateTime _zoomScrollGuardUntilUtc = DateTime.MinValue;
    private double _pendingZoomRestoreScroll = double.NaN;
    private bool _pendingHeightAnchorCorrectionScheduled;
    private double _pendingHeightAnchorCorrection;
    private double _pendingHeightCorrectionOldMax = double.NaN;
    private bool _pendingHeightExtentGrowth;
    private long _pendingHeightCorrectionSessionId;
    private bool _isFullscreen;
    private WindowState _preFullscreenWindowState;
    private WindowStyle _preFullscreenWindowStyle;
    private ResizeMode _preFullscreenResizeMode;
    private bool _preFullscreenTopmost;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _prefetchCts;
    private CancellationTokenSource? _hydrationCts;
    private CancellationTokenSource? _zoomDecodeCts;
    private readonly SemaphoreSlim _chapterNavLock = new(1, 1);
    private Storyboard? _spinnerStoryboard;
    private bool _autoAdvanceInProgress;
    private DateTime _lastAutoAdvanceUtc = DateTime.MinValue;
    private DateTime _lastDownwardScrollIntentUtc = DateTime.MinValue;
    private DispatcherOperation? _readerWheelMaintenanceOperation;
    private DateTime _chapterEndZoneEnteredUtc = DateTime.MinValue;

    private int _pendingContinuousAppendChapterIndex = -1;
    private long _pendingContinuousAppendSessionId;

    private string? _nextChapterPrefetchCompletedId;

    private int _nextChapterPrefetchCompletedPageCount;

    private bool _nextChapterPrefetchCompletedFull;

    private string? _nextChapterPrefetchInFlightId;
    private bool _nextChapterPrefetchInFlightFull;
    private DateTime _lastNearEndPrefetchKickUtc = DateTime.MinValue;
    private int _zoomRestoreGeneration;
    private long _userScrolledAwayFromTopSessionId;

    private readonly Dictionary<string, (BitmapSource Bitmap, DateTime Utc, long EstimatedBytes, int DecodeWidth)> _viewportBitmapLru = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _viewportBitmapLruGate = new();
    private long _viewportBitmapLruBytes;
    private const int MaxViewportBitmapLru = 14;


    private const long MaxViewportBitmapLruBytes = 160L * 1024 * 1024;
    private bool _ambientFirstPaintHold;

    private DateTime _lastCullUtc = DateTime.MinValue;
    private bool _readerScrollWasAnimating;
    private bool _readerScrollbarWasDragging;
    private bool _readerScrollbarThumbDragActive;
    private Thumb? _hookedScrollbarThumb;
    private bool _pointerNearTopEdge;
    private const double TopEdgeRevealThresholdPx = 10.0;
    private double _readerDpiScaleX = 1.0;
    private DateTime _lastCoastProgressSaveUtc = DateTime.MinValue;
    private bool? _pagesPanelLowQualityScaling;
    private int _lastVirtualizerDecodeWidth = -1;
    private ReaderVisibleRange _cachedVisibleRange;
    private const double ResumeFocusViewportFraction = 0.35;
    private bool _readerCursorHidden;
    private Point _readerPointerSample = new(double.NaN, double.NaN);

    private const int CullThrottleMs = 48;

    private const int CullThrottleAnimatingMs = 200;
    private bool _topBarHidden;
    private int _chapterTransitionDirection;
    private DispatcherTimer? _focusPillHideTimer;
    private bool? _appliedFocusModePref;
    private bool? _appliedAmbientPref;
    private int _lastFocusPillPage = -1;
    private bool _focusPillVisible;
    private int _focusPillVersion;
    private int _loadingOverlayVersion;
    private int _topBarVersion;
    private int _ambientExitFadeVersion;
    private bool _topBarAnimationInFlight;
    private DateTime _lastWheelDirectionUtc = DateTime.MinValue;
    private bool _continueCtaBreatheActive;
    private volatile bool _isWindowClosed;
    private bool _isChapterLoading = true;

    private Task<ChapterContent>? _earlyChapterContentTask;
    private CancellationTokenSource? _earlyChapterContentCts;
    private string? _earlyChapterContentChapterId;
    private Guid _activeReadingSessionToken;
    private DateTime _lastUserActivityTime = DateTime.UtcNow;
    private int _currentChapterTotalPages;
    private DateTime _lastPageProgressUpdateUtc = DateTime.MinValue;
    private DateTime _lastReadingProgressPersistUtc = DateTime.MinValue;

    private readonly int? _resumePageIndex;
    private readonly double _resumePageFraction;
    private readonly double _resumeChapterScrollFraction;

    private readonly string? _resumeTargetChapterId;

    private bool _panelResumePending;
    private bool _resumeApplied;
    private long _resumeSessionId;

    private DateTime _resumeAnchorUntilUtc = DateTime.MinValue;
    private int _resumeRetryCount;

    private double _lastResumeTargetOffset = double.NaN;

    private DateTime _resumeProgrammaticScrollUntilUtc = DateTime.MinValue;

    private bool _resumeDismissedByUser;


    private bool WantsPanelResume =>
        _panelResumePending
        && !_resumeDismissedByUser
        && _resumePageIndex is int idx
        && (idx > 0
            || _resumePageFraction > 0.02
            || _resumeChapterScrollFraction > 0.02);
    private System.Windows.Threading.DispatcherTimer? _idleCheckTimer;

    private bool _isReadingSessionPaused;
    private long _chapterSessionId;

    private long _pinScrollTopSessionId;
    private DateTime _pinScrollTopUntilUtc = DateTime.MinValue;
    private double _preFullscreenWidth;
    private double _preFullscreenHeight;

    private readonly struct ReaderVisibleRange
    {
        public int StartIndex { get; init; }
        public int EndIndex { get; init; }
        public double ScrollOffset { get; init; }
        public double ViewportHeight { get; init; }
        public long LayoutRevision { get; init; }
        public bool IsValid { get; init; }
    }

    private const int MaxReaderPageHydrationConcurrency = 3;


    private readonly SemaphoreSlim _pageHydrationGate = new(MaxReaderPageHydrationConcurrency, MaxReaderPageHydrationConcurrency);

    private const int MaxAdjacentChapterPrefetchCount = 1;

    private const int MaxAdjacentChapterPrefetchPagesLight = 10;

    private const int MaxAdjacentChapterPrefetchPagesFull = 120;

    private const double NearEndPrefetchViewportMultiples = 2.75;
    private const double NearEndPrefetchMinThresholdPx = 480;
    private const int NearEndPrefetchKickThrottleMs = 1500;
    private const int MaxPageImageLoadAttempts = 4;
    private const int PageImageRetryDelayMs = 400;
    private bool _ambientLayoutsPublishQueued;


    private long _lastAmbientLayoutsRevision = -1;

    private const double AutoAppendNearEndViewportMultiples = 2.0;
    private const double AutoAppendNearEndMinPx = 520;
    private const int AutoAppendCooldownoldownMs = 700;
    private sealed class ReaderPageVisualInfo : ReaderWindowPageState
    {
        public string PageUrl { get; }
        public double LastHeight { get; set; } = -1;
        public bool IsHydrating { get; set; } = false;

        public bool HasDecodedContent { get; set; }

        public int LastDecodePixelWidth { get; set; }

        public bool DecodeWidthCapped { get; set; }

        public bool DecodeWidthPressureLimited { get; set; }

        public int ChapterPageNumber { get; set; }

        public int ChapterPageCount { get; set; }
        public string ChapterLabel { get; set; } = string.Empty;
        public string ChapterId { get; set; } = string.Empty;
        public double? AspectRatio { get; set; }

        public int StripIndex { get; set; } = -1;

        public ReaderPageVisualInfo(string pageUrl)
        {
            PageUrl = pageUrl;
        }
    }

    private bool CanTouchUi => !_isWindowClosed && IsLoaded;

    private bool _readerMetaFitQueued;

    public ReaderWindow(
        IScraperService scraperService,
        string site,
        MangaDetails details,
        IReadOnlyList<ChapterItem> chapters,
        ChapterItem selectedChapter,
        int? resumePageIndex = null,
        double resumePageFraction = 0,
        double resumeChapterScrollFraction = 0)
    {
        if (App.IsTestMode)
        {
            ShowActivated = false;
            Topmost = false;
            WindowState = WindowState.Minimized;
        }
        InitializeComponent();
        _scraperService = scraperService;
        _site = site;
        _details = details;
        _readableChapters = chapters.ToList();
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        _resumeChapterScrollFraction = ReadingResumeHelper.SanitizePageFraction(resumeChapterScrollFraction);

        if (resumePageIndex is int pi)
        {
            _resumePageIndex = ReadingResumeHelper.SanitizePageIndex(pi);
        }
        else if (_resumeChapterScrollFraction > 0.02)
        {
            _resumePageIndex = 0;
        }
        else
        {
            _resumePageIndex = null;
        }

        _resumePageFraction = ReadingResumeHelper.SanitizePageFraction(resumePageFraction);
        _resumeTargetChapterId = !string.IsNullOrWhiteSpace(selectedChapter?.Id)
            ? selectedChapter.Id.Trim()
            : null;

        _panelResumePending =
            _resumePageIndex is int rIdx
            && (rIdx > 0
                || _resumePageFraction > 0.02
                || _resumeChapterScrollFraction > 0.02)
            && !string.IsNullOrWhiteSpace(_resumeTargetChapterId);
        _resumeApplied = !_panelResumePending;
        _resumeDismissedByUser = false;


        _readableChapters = SortChaptersNewestFirst(_readableChapters);


        _history = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        _historyReady = false;
        var historyLoadEpoch = Volatile.Read(ref MainWindow.ReadHistoryEpoch);
        _ = Task.Run(() =>
        {
            try
            {
                var loaded = LoadHistory();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isWindowClosed)
                    {
                        return;
                    }

                    try
                    {

                        if (Volatile.Read(ref MainWindow.ReadHistoryEpoch) != historyLoadEpoch)
                        {
                            _historyReady = true;
                            QueueHistoryPersistenceIfNeeded();
                            return;
                        }

                        MergeHistoryFromDisk(loaded);
                        _historyReady = true;
                        QueueHistoryPersistenceIfNeeded();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("reader.history", $"Late history merge/flush failed: {ex.Message}");
                    }
                }), DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                AppLogger.Error("reader", "Background LoadHistory failed.", ex);

                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isWindowClosed)
                    {
                        return;
                    }

                    _historyReady = true;
                    QueueHistoryPersistenceIfNeeded();
                }), DispatcherPriority.Background);
            }
        });

        var selectedIndex = _readableChapters.FindIndex(c =>
            string.Equals(c.Id, selectedChapter?.Id, StringComparison.OrdinalIgnoreCase));
        _currentChapterIndex = selectedIndex >= 0 ? selectedIndex : 0;


        try
        {
            InitializeZoomAndAmbientControllers();
            ApplyReaderVirtualizationPreference(fromUserToggle: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "InitializeZoomAndAmbientControllers failed.", ex);
        }


        BeginEarlyChapterContentFetch();

        Loaded += OnLoaded;
        StateChanged += OnReaderWindowStateChanged;
        Activated += OnReaderPresentationChanged;
        Deactivated += OnReaderPresentationChanged;
        IsVisibleChanged += (_, _) => RefreshAmbientPresentation();
        DpiChanged += OnReaderDpiChanged;
        Closed += OnReaderClosed;
        MainWindow.ReadHistoryCleared += OnReadHistoryCleared;
        UserPreferencesService.Instance.PreferencesChanged += OnUserPreferencesChanged;
        ThemeService.ThemeChanged += OnReaderThemeChanged;
        ApplyReaderSideColor();
        InitializeTopBarHoverLogic();
        ApplyInitialReaderChromeState();
    }


    private void OnReadHistoryCleared()
    {
        void Apply()
        {
            try
            {
                _history.Clear();
                _historyReady = true;
                Interlocked.Exchange(
                    ref _persistedHistoryMutationVersion,
                    Volatile.Read(ref _historyMutationVersion));
                lock (_historyPersistenceGate)
                {
                    _pendingHistoryPersistence = null;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("reader.history", $"OnReadHistoryCleared failed: {ex.Message}");
            }
        }

        try
        {
            if (Dispatcher.CheckAccess())
            {
                Apply();
            }
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {


                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)Apply);
            }
        }
        catch
        {


        }
    }

    private void BeginEarlyChapterContentFetch()
    {
        if (_readableChapters.Count == 0 || _currentChapterIndex < 0 || _currentChapterIndex >= _readableChapters.Count)
        {
            return;
        }

        try
        {
            CancelAndClearCts(ref _earlyChapterContentCts);
            var cts = new CancellationTokenSource();
            _earlyChapterContentCts = cts;
            var chapter = _readableChapters[_currentChapterIndex];
            _earlyChapterContentChapterId = chapter.Id;
            AppLogger.Info("reader.open", $"Early chapter content fetch start id={chapter.Id}.");
            _earlyChapterContentTask = ResolveChapterContentAsync(chapter, cts.Token);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "BeginEarlyChapterContentFetch failed.", ex);
            _earlyChapterContentTask = null;
            _earlyChapterContentChapterId = null;
        }
    }

    private void InitializeZoomAndAmbientControllers()
    {

        var zoomHost = new ReaderZoomController.Host
        {
            GetViewportWidth = () => ReaderScrollViewer.ViewportWidth,
            GetFallbackViewportWidth = () => (ActualWidth > 0 ? ActualWidth : 1280) - 48,
            ScrollViewer = ReaderScrollViewer,
            ScrollContent = ReaderScrollContent,
            LeftGutterColumn = LeftGutterColumn,
            CenterColumn = CenterColumn,
            RightGutterColumn = RightGutterColumn,
            PagesPanel = PagesPanel,
            AmbientLeftColumn = AmbientLeftColumn,
            AmbientCenterColumn = AmbientCenterColumn,
            AmbientRightColumn = AmbientRightColumn,
            AmbientScrollbarColumn = AmbientScrollbarColumn,
            ZoomLevelEditor = ZoomLevelEditor,
            GetDpiScale = () => _readerDpiScaleX,
            NotifyAmbientPagesChanged = () => _ambientBackdrop?.NotifyPagesChanged(),
            OnBeforeLayoutApply = OnZoomBeforeLayoutApply,
            OnLayoutApplied = ApplyZoomScrollCompensation,
            OnZoomApplied = OnZoomAppliedByController,
        };
        _zoomController = new ReaderZoomController(zoomHost);


        var ambientHost = new ReaderAmbientBackdropService.Host
        {
            ScrollViewer = ReaderScrollViewer,
            PagesPanel = PagesPanel,
            IsActive = IsAmbientRenderable,
            IsPageTag = static tag => tag is ReaderPageVisualInfo,
            GetPageUrl = static tag => (tag as ReaderPageVisualInfo)?.PageUrl,
            StaticBackdrop = AmbientStaticBackdrop,

            LeftSideA = AmbientLeftSideA,
            RightSideA = AmbientRightSideA,
            LeftPrimaryStopA = AmbientLeftPrimaryStopA,
            LeftSecondaryStopA = AmbientLeftSecondaryStopA,
            LeftAccentStopA = AmbientLeftAccentStopA,
            LeftEdgeStopA = AmbientLeftEdgeStopA,
            RightPrimaryStopA = AmbientRightPrimaryStopA,
            RightSecondaryStopA = AmbientRightSecondaryStopA,
            RightAccentStopA = AmbientRightAccentStopA,
            RightEdgeStopA = AmbientRightEdgeStopA,

            LeftSideB = AmbientLeftSideB,
            RightSideB = AmbientRightSideB,
            LeftPrimaryStopB = AmbientLeftPrimaryStopB,
            LeftSecondaryStopB = AmbientLeftSecondaryStopB,
            LeftAccentStopB = AmbientLeftAccentStopB,
            LeftEdgeStopB = AmbientLeftEdgeStopB,
            RightPrimaryStopB = AmbientRightPrimaryStopB,
            RightSecondaryStopB = AmbientRightSecondaryStopB,
            RightAccentStopB = AmbientRightAccentStopB,
            RightEdgeStopB = AmbientRightEdgeStopB,
            VignetteLayer = BackdropVignetteLayer,
            DarkenLayer = BackdropDarkenLayer,

            LeftGutterFillA = LeftGutterAmbientFillA,
            RightGutterFillA = RightGutterAmbientFillA,
            LeftGutterFillB = LeftGutterAmbientFillB,
            RightGutterFillB = RightGutterAmbientFillB,
            LeftBlobCanvas = AmbientLeftBlobCanvas,
            RightBlobCanvas = AmbientRightBlobCanvas,
        };
        _ambientBackdrop = new ReaderAmbientBackdropService(ambientHost);

    }

    private void InitializePageVirtualizer()
    {
        if (PagesPanel is null)
        {
            return;
        }

        _pageVirtualizer ??= new ReaderPageVirtualizer(
            PagesPanel,
            createPageBorder: CreatePageContainerFromStripItem,
            onPageDematerialized: OnVirtualizedPageDematerialized,
            onWindowChanged: OnVirtualizerWindowChanged);
    }


    private void ApplyReaderVirtualizationPreference(bool fromUserToggle)
    {
        var want = true;
        try { want = UserPreferencesService.Instance.EnableReaderPageVirtualization; } catch { want = true; }

        var previous = _usePageVirtualization;
        _usePageVirtualization = want;

        if (want)
        {
            try { InitializePageVirtualizer(); } catch (Exception ex)
            {
                AppLogger.Error("reader", "InitializePageVirtualizer failed.", ex);
                _usePageVirtualization = false;
            }
        }

        if (fromUserToggle && previous != _usePageVirtualization && !_isWindowClosed && !_isChapterLoading
            && _readableChapters.Count > 0)
        {

            try
            {
                _ = LoadCurrentChapterAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("reader", $"Reload after virtualization toggle failed: {ex.Message}");
            }
        }
    }

    private Border CreatePageContainerFromStripItem(ReaderStripItem item)
    {
        var width = ResolveInitialPageWidth();
        var container = CreatePageContainer(item.PageUrl ?? string.Empty, width);
        if (container.Tag is ReaderPageVisualInfo info)
        {
            info.ChapterPageNumber = item.ChapterPageNumber;
            info.ChapterPageCount = item.ChapterPageCount;
            info.ChapterLabel = item.ChapterLabel;
            info.ChapterId = item.ChapterId ?? string.Empty;
            info.HasDecodedContent = item.HasDecodedContent;
            info.LastDecodePixelWidth = item.LastDecodePixelWidth;
            info.DecodeWidthCapped = item.DecodeWidthCapped;
            info.AspectRatio = item.AspectRatio;
            if (item.Height > 0)
            {
                info.LastHeight = item.Height;
                container.Height = item.Height;
            }
        }

        var url = item.PageUrl ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(url))
        {
            _pageContainerByUrl[url] = container;
        }

        _activePageContainers.Add(container);
        return container;
    }

    private double ResolveInitialPageWidth()
    {
        try
        {
            if (_zoomController != null && _zoomController.HasValidViewport())
            {
                return _zoomController.GetCurrentLayout().VisualReaderWidth;
            }
        }
        catch { }

        if (ReaderScrollViewer != null && ReaderScrollViewer.ViewportWidth > 0)
        {
            return Math.Max(420, ReaderScrollViewer.ViewportWidth - 20);
        }

        return 800;
    }

    private void OnVirtualizedPageDematerialized(Border border)
    {
        try
        {
            if (border.Tag is ReaderPageVisualInfo info)
            {

                info.IsHydrating = false;

                if (!string.IsNullOrWhiteSpace(info.PageUrl)
                    && _pageContainerByUrl.TryGetValue(info.PageUrl, out var mapped)
                    && ReferenceEquals(mapped, border))
                {
                    _pageContainerByUrl.Remove(info.PageUrl);
                }


                if (border.ActualHeight > 0)
                {
                    info.LastHeight = border.ActualHeight;
                }
            }

            _activePageContainers.Remove(border);
            if (border.Child is Image img)
            {
                img.BeginAnimation(OpacityProperty, null);
                img.Source = null;
            }

            border.Child = null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.virt", $"Dematerialize cleanup failed: {ex.Message}");
        }
    }

    private void OnVirtualizerWindowChanged()
    {
        try
        {

            if (_pageVirtualizer is null)
            {
                return;
            }

            var scrollOff = GetReaderScrollAimOffset();
            var viewport = ReaderScrollViewer?.ViewportHeight ?? 800;
            if (!double.IsFinite(viewport) || viewport <= 0)
            {
                viewport = 800;
            }

            var softTop = scrollOff - viewport * 2.25;
            var softBottom = scrollOff + viewport * 3.25;

            foreach (var (index, border, item) in _pageVirtualizer.EnumerateMaterializedPages())
            {
                if (border.Tag is ReaderPageVisualInfo info)
                {
                    info.StripIndex = index;
                }

                if (!string.IsNullOrWhiteSpace(item.PageUrl))
                {
                    _pageContainerByUrl[item.PageUrl] = border;
                    _activePageContainers.Add(border);
                }


                var top = _pageVirtualizer.Model.GetTop(index);
                var h = item.Height > 1 ? item.Height : 480;
                var bottom = top + h;
                var nearViewport = bottom >= softTop && top <= softBottom;

                if (nearViewport
                    && border.Child is not Image
                    && border.Tag is ReaderPageVisualInfo pageInfo
                    && !pageInfo.IsHydrating
                    && !string.IsNullOrWhiteSpace(pageInfo.PageUrl))
                {
                    if (border.Visibility != Visibility.Visible)
                    {
                        border.Visibility = Visibility.Visible;
                    }

                    TriggerPageHydration(border, pageInfo);
                }
            }

            PushAmbientLayoutsFromStrip();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.virt", "OnVirtualizerWindowChanged failed.", ex);
        }
    }

    private void PushAmbientLayoutsFromStrip()
    {
        var virtualizer = _pageVirtualizer;
        if (virtualizer is null)
        {
            return;
        }

        if (!_ambientLayoutsPublishQueued
            && _lastAmbientLayoutsRevision == virtualizer.LayoutRevision)
        {
            return;
        }

        if (_ambientLayoutsPublishQueued)
        {
            return;
        }

        _ambientLayoutsPublishQueued = true;
        try
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                _ambientLayoutsPublishQueued = false;
                if (_isWindowClosed || _pageVirtualizer is null || _ambientBackdrop is null)
                {
                    return;
                }

                var layouts = _pageVirtualizer.Model.BuildPageLayouts();
                _lastAmbientLayoutsRevision = _pageVirtualizer.LayoutRevision;
                _ambientBackdrop.ApplyExternalPageLayouts(layouts);
                _ambientBackdrop.NotifyPagesChanged();
            }));
        }
        catch (Exception ex)
        {
            _ambientLayoutsPublishQueued = false;
            AppLogger.Warn("reader.virt", $"PushAmbientLayoutsFromStrip failed: {ex.Message}");
        }
    }

    private void OnZoomBeforeLayoutApply()
    {

        CaptureZoomScrollAnchor();
    }

    private void CaptureZoomScrollAnchor()
    {


        var isZoomAnimating = false;
        try { isZoomAnimating = SmoothScroll.IsAnimating(ReaderScrollViewer); } catch { }
        if (!isZoomAnimating)
        {
            try { SmoothScroll.ResetTarget(ReaderScrollViewer); } catch { }
        }

        _zoomAnchorPageUrl = null;
        _zoomAnchorRelativeTop = 0;
        _zoomAnchorStripIndex = -1;
        _zoomAnchorPageFraction = 0;
        _zoomAnchorViewportY = 0;
        _zoomPrePageWidth = 0;
        _zoomAnchorContentFocusY = double.NaN;

        if (PagesPanel == null || ReaderScrollViewer == null) return;

        try
        {

            if (PagesPanel.Width > 10 && double.IsFinite(PagesPanel.Width))
            {
                _zoomPrePageWidth = PagesPanel.Width;
            }
            else
            {
                foreach (var b in PagesPanel.Items.OfType<Border>())
                {
                    if (b.Tag is not ReaderPageVisualInfo) continue;
                    var w = b.ActualWidth > 1 ? b.ActualWidth : b.Width;
                    if (w > 10 && double.IsFinite(w))
                    {
                        _zoomPrePageWidth = w;
                        break;
                    }
                }
            }

            var viewportHeight = ReaderScrollViewer.ViewportHeight;
            if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
            {
                viewportHeight = 800;
            }

            var scrollOffset = GetReaderScrollAimOffset();
            if (!double.IsFinite(scrollOffset) || scrollOffset < 0)
            {
                scrollOffset = 0;
            }


            _zoomAnchorViewportY = ResolveResumeFocusViewportY(viewportHeight);
            var focusContentY = scrollOffset + _zoomAnchorViewportY;
            _zoomAnchorContentFocusY = focusContentY;


            if (_usePageVirtualization
                && _pageVirtualizer is not null
                && _pageVirtualizer.Model.Count > 0)
            {
                var model = _pageVirtualizer.Model;
                var idx = model.HitTestY(focusContentY);
                if (idx < 0)
                {
                    idx = 0;
                }


                if (idx >= 0 && idx < model.Count && model[idx].Kind != ReaderStripKind.Page)
                {
                    for (var d = 0; d < model.Count; d++)
                    {
                        var up = idx - d;
                        var down = idx + d;
                        if (up >= 0 && model[up].Kind == ReaderStripKind.Page)
                        {
                            idx = up;
                            break;
                        }

                        if (down < model.Count && model[down].Kind == ReaderStripKind.Page)
                        {
                            idx = down;
                            break;
                        }
                    }
                }

                if (idx >= 0 && idx < model.Count && model[idx].Kind == ReaderStripKind.Page)
                {
                    var top = model.GetTop(idx);
                    var h = Math.Max(1.0, model[idx].Height);
                    _zoomAnchorStripIndex = idx;
                    _zoomAnchorPageFraction = Math.Clamp((focusContentY - top) / h, 0.0, 1.0);
                    _zoomAnchorPageUrl = model[idx].PageUrl;
                    _zoomAnchorRelativeTop = top - scrollOffset;
                    return;
                }
            }


            double bestVis = -1;
            foreach (var b in PagesPanel.Items.OfType<Border>())
            {
                if (b.Tag is not ReaderPageVisualInfo inf) continue;
                var t = b.TransformToAncestor(ReaderScrollViewer);
                var topY = t.Transform(new Point(0, 0)).Y;
                double h = b.ActualHeight > 0 ? b.ActualHeight : (inf.LastHeight > 0 ? inf.LastHeight : 600);
                var botY = t.Transform(new Point(0, h)).Y;
                var vis = Math.Min(viewportHeight, botY) - Math.Max(0, topY);
                if (vis > bestVis + 0.1)
                {
                    bestVis = vis;
                    _zoomAnchorPageUrl = inf.PageUrl;
                    _zoomAnchorRelativeTop = topY;
                    var pageContentTop = scrollOffset + topY;
                    _zoomAnchorPageFraction = h > 1
                        ? Math.Clamp((focusContentY - pageContentTop) / h, 0.0, 1.0)
                        : 0.0;
                    if (inf.StripIndex >= 0)
                    {
                        _zoomAnchorStripIndex = inf.StripIndex;
                    }
                }
            }
        }
        catch { }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isWindowClosed)
        {
            return;
        }

        Title = "Hidden";

        try
        {
            RefreshReaderDpiScale();
            ApplyDpiToCachedLayers();
        }
        catch { }


        if ((RenderCapability.Tier >> 16) == 0)
        {

            RenderOptions.SetBitmapScalingMode(PagesPanel, BitmapScalingMode.HighQuality);
            AmbientStaticBackdrop.Visibility = Visibility.Collapsed;
            BackdropVignetteLayer.Visibility = Visibility.Collapsed;
            BackdropDarkenLayer.Visibility = Visibility.Collapsed;
        }

        PreviewKeyDown += OnUserActivity;
        PreviewMouseMove += OnUserActivity;
        PreviewMouseWheel += OnUserActivity;
        PreviewMouseDown += OnUserActivity;

        if (ReaderScrollViewer is not null)
        {
            ReaderScrollViewer.PreviewMouseLeftButtonUp += OnReaderScrollViewerPreviewMouseLeftButtonUp;
        }
        HookReaderScrollbarThumbDragTracking();

        _idleCheckTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _idleCheckTimer.Tick += OnIdleCheckTimerTick;
        if (!App.IsTestMode)
        {
            _idleCheckTimer.Start();
        }


        try
        {
            _zoomController?.InitializeFromPreferences();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "InitializeFromPreferences failed.", ex);
        }

        ApplyReaderPreferencesUi();
        if (!UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            SetTopBarHidden(true);
        }


        _zoomController?.OnViewportChanged();


        if (_readableChapters.Count == 0)
        {
            if (!CanTouchUi)
            {
                return;
            }

            _isChapterLoading = false;
            ApplyAmbientPreferences();

            SetReaderChapterTitleText(null);
            ReaderMetaText.Text = string.Empty;
            ReaderStatusText.Text = "No chapters are currently available for this title.";
            PublishPresenceIfAllowed(() => DiscordRichPresenceService.Instance.PublishReadingPresence(_details.Title, "No chapter available", _site, _details.ImageUrl));
            UpdateNavigationState();
            return;
        }

        try
        {
            AppLogger.Info("reader.open", "Reader OnLoaded starting chapter load (overlap with fullscreen).");
            var fullscreenTask = EnsureInitialFullscreenAsync();
            var loadTask = LoadCurrentChapterAsync();
            await Task.WhenAll(fullscreenTask, loadTask);
            AppLogger.Info("reader.open", "Reader chapter load finished.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnLoaded chapter load failed.", ex);
            if (CanTouchUi)
            {
                ReaderStatusText.Text = "Failed to open chapter. Try another chapter or go back to series to refresh.";
                AppLogger.Warn("reader.ui", "User-facing: failed to open chapter (shown to user).");
                HideLoadingOverlay();
            }
        }
    }

    private static void PublishPresenceIfAllowed(Action publish)
    {
        if (App.IsTestMode)
        {
            return;
        }

        try
        {
            publish();
        }
        catch { }
    }

    private void ApplyReaderDiagnosticsVisibility()
    {


        var focus = UserPreferencesService.Instance.EnableReaderFocusMode;
        var showReaderInfo = UserPreferencesService.Instance.ShowSourceHealthPanel && !focus;

        ReaderMetaText.Visibility = showReaderInfo ? Visibility.Visible : Visibility.Collapsed;
        ScheduleReaderMetaFit();

        if (focus)
        {
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
            ReaderStatusFooter.Visibility = Visibility.Collapsed;
            ReaderStatusFooter.IsHitTestVisible = false;
        }
    }

    private void ApplyInitialReaderChromeState()
    {


        _topBarHidden = true;
        _topBarAnimationInFlight = false;

        TopBar.BeginAnimation(OpacityProperty, null);
        ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
        FocusModeProgressPill.BeginAnimation(OpacityProperty, null);
        if (FocusModeProgressPill.RenderTransform is TranslateTransform ttInit) { ttInit.BeginAnimation(TranslateTransform.YProperty, null); ttInit.Y = 0; }
        ResetChromeOffset(TopBar);
        ResetChromeOffset(ReaderStatusFooter);

        var focus = UserPreferencesService.Instance.EnableReaderFocusMode;

        if (focus)
        {
            _appliedFocusModePref = true;

            TopBar.Visibility = Visibility.Collapsed;
            TopBar.IsHitTestVisible = false;
            TopBar.Opacity = 0;

            TopBarHoverActivationZone.Visibility = Visibility.Collapsed;
            TopBarHoverActivationZone.IsHitTestVisible = false;

            ReaderMetaText.Visibility = Visibility.Collapsed;

            ReaderStatusFooter.Visibility = Visibility.Collapsed;
            ReaderStatusFooter.IsHitTestVisible = false;
            ReaderStatusFooter.Opacity = 0;

            FocusModeProgressPill.Visibility = Visibility.Collapsed;
            FocusModeProgressPill.Opacity = 0;
            _focusPillVisible = false;
            try { UpdateFocusPillShadowForIntensity(Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0)); } catch { }
        }
        else
        {
            _appliedFocusModePref = false;


            TopBar.Visibility = Visibility.Collapsed;
            TopBar.IsHitTestVisible = false;
            TopBar.Opacity = 0;

            TopBarHoverActivationZone.Visibility = Visibility.Collapsed;
            TopBarHoverActivationZone.IsHitTestVisible = false;


            var showInfo = UserPreferencesService.Instance.ShowSourceHealthPanel;
            ReaderMetaText.Visibility = showInfo ? Visibility.Visible : Visibility.Collapsed;

            ReaderStatusFooter.Visibility = Visibility.Collapsed;
            ReaderStatusFooter.IsHitTestVisible = false;
            ReaderStatusFooter.Opacity = 0;

            FocusModeProgressPill.Visibility = Visibility.Collapsed;
            FocusModeProgressPill.Opacity = 0;
            if (FocusModeProgressPill.RenderTransform is TranslateTransform ttNF) { ttNF.Y = 0; }
        }
    }

    private void ShowLoadingOverlay(string message = "Loading chapter...")
    {
        if (!CanTouchUi)
        {
            return;
        }

        LoadingOverlay.BeginAnimation(OpacityProperty, null);
        LoadingOverlayText.Text = message;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingOverlay.Opacity = 0;

        var pageWidth = _zoomController?.GetCurrentLayout().VisualReaderWidth
            ?? Math.Max(420, ReaderScrollViewer.ViewportWidth - 40);
        LoadingSkeletonHost.Content = DashboardCardFactory.CreateReaderPageSkeletonPanel(pageWidth);
        SpinnerDot.Visibility = Visibility.Collapsed;

        ++_loadingOverlayVersion;

        var fadeInStoryboard = (TryFindResource("OverlayFadeIn") as Storyboard)?.Clone();
        if (fadeInStoryboard != null)
        {
            Storyboard.SetTarget(fadeInStoryboard, LoadingOverlay);
            fadeInStoryboard.Begin();
        }
        else
        {
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            LoadingOverlay.BeginAnimation(OpacityProperty, fadeIn);
        }

    }

    private void PreparePagesPanelForChapterLoad()
    {
        PagesPanel.BeginAnimation(OpacityProperty, null);
        if (PagesPanel.RenderTransform is TranslateTransform translate)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = 0;

            translate.Y = GetChapterTransitionStartOffset();
        }

        PagesPanel.Opacity = 0;
    }

    private double GetChapterTransitionStartOffset()
        => _chapterTransitionDirection switch
        {
            > 0 => 52,
            < 0 => -52,
            _ => 0,
        };

    private void RestorePagesPanelAfterFailedChapterLoad()
    {
        PagesPanel.BeginAnimation(OpacityProperty, null);
        if (PagesPanel.RenderTransform is TranslateTransform translate)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = 0;
            translate.Y = 0;
        }

        PagesPanel.Opacity = 1;
    }

    private static string DescribeChapterFetchFailure(ChapterContent content) =>
        ReaderStatusCopy.DescribeFetchFailure(content.Outcome);

    private void ShowChapterLoadErrorPanel(string message, bool offerRetry)
    {
        ClearPageVisuals();

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 72, 24, 0),
            MaxWidth = 520,
        };

        var title = new TextBlock
        {
            Text = "Chapter unavailable",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
        stack.Children.Add(title);

        var detail = new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, offerRetry ? 16 : 0),
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        stack.Children.Add(detail);

        if (offerRetry)
        {
            var retryButton = new Button
            {
                Content = "Retry",
                Padding = new Thickness(18, 8, 18, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                Cursor = Cursors.Hand,
            };
            retryButton.SetResourceReference(Button.BackgroundProperty, "ThemeSurface141414Brush");
            retryButton.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder3A3A3ABrush");
            retryButton.SetResourceReference(Button.ForegroundProperty, "ThemeTextE8E8E8Brush");
            retryButton.Click += async (_, _) =>
            {
                try
                {
                    if (_isWindowClosed || _readableChapters.Count == 0)
                    {
                        return;
                    }

                    var chapter = _readableChapters[_currentChapterIndex];
                    if (_scraperService is PythonScraperService scraper)
                    {
                        PythonScraperService.InvalidateChapterContent(_site, _details.Id, chapter.Id);
                    }

                    await LoadCurrentChapterAsync();
                }
                catch (Exception ex)
                {
                    AppLogger.Error("reader", "Chapter load retry failed.", ex);
                }
            };
            stack.Children.Add(retryButton);
        }

        var wrapper = new Border
        {
            Tag = "ChapterLoadError",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = stack,
        };
        PagesPanel.Items.Add(wrapper);
        PagesPanel.Opacity = 1;
    }


    internal static string BuildReaderStatusWithOfflineGap(ChapterContent content, string chapterName, int pageCount)
        => ReaderStatusCopy.BuildInitialChapterStatus(
            content.Outcome,
            chapterName,
            pageCount,
            content.OfflineMissingPageCount);

    private void HideLoadingOverlay()
    {
        if (!CanTouchUi)
        {
            return;
        }

        StopSpinnerPulse();
        LoadingOverlay.BeginAnimation(OpacityProperty, null);

        var thisVersion = ++_loadingOverlayVersion;
        var fadeOut = new DoubleAnimation(LoadingOverlay.Opacity, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (_loadingOverlayVersion != thisVersion || !CanTouchUi)
            {
                return;
            }

            LoadingOverlay.Visibility = Visibility.Collapsed;
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, fadeOut);
    }


    private void StopSpinnerPulse()
    {
        if (_spinnerStoryboard != null)
        {
            try
            {
                _spinnerStoryboard.Stop();
                _spinnerStoryboard.Children.Clear();
            }
            catch { }
            finally
            {
                _spinnerStoryboard = null;
            }
        }

        if (SpinnerDot != null)
        {
            SpinnerDot.BeginAnimation(OpacityProperty, null);
            if (SpinnerDot.RenderTransform is TransformGroup group)
            {
                foreach (var child in group.Children)
                {
                    child.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    child.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    child.BeginAnimation(RotateTransform.AngleProperty, null);
                }
            }
            else if (SpinnerDot.RenderTransform is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
            SpinnerDot.Opacity = 1;
        }
    }


    private static void CancelAndClearCts(ref CancellationTokenSource? field)
    {
        var previous = field;
        field = null;
        if (previous == null)
        {
            return;
        }

        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    private static void CancelAndReplaceCts(ref CancellationTokenSource? field, CancellationTokenSource replacement)
    {
        var previous = field;
        field = replacement;
        if (previous == null)
        {
            return;
        }

        try { previous.Cancel(); } catch { }
        try { previous.Dispose(); } catch { }
    }

    private int GetReaderDecodePixelWidth()
    {


        if (_zoomController != null)
        {
            try
            {
                var w = _zoomController.GetDecodePixelWidth();
                if (w > 0) return w;
            }
            catch { }
        }


        var viewportWidth = ReaderScrollViewer.ViewportWidth;
        if (double.IsNaN(viewportWidth) || viewportWidth <= 0)
        {
            viewportWidth = Width > 0 ? Width - 48 : 1280;
        }

        var targetWidth = viewportWidth * Math.Max(0.85, _zoomController?.Zoom ?? 1.0) * 1.35 * _readerDpiScaleX;
        return (int)Math.Clamp(targetWidth, 900, 4096);
    }

    private void OnReaderDpiChanged(object? sender, DpiChangedEventArgs e)
    {
        try
        {
            RefreshReaderDpiScale();
            ApplyDpiToCachedLayers();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.dpi", $"OnReaderDpiChanged failed: {ex.Message}");
        }
    }

    private void RefreshReaderDpiScale()
    {
        try
        {
            if (ReaderScrollViewer is not null)
            {
                var dpi = VisualTreeHelper.GetDpi(ReaderScrollViewer);
                if (double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX > 0)
                {
                    _readerDpiScaleX = dpi.DpiScaleX;
                    return;
                }
            }
        }
        catch { }

        _readerDpiScaleX = 1.0;
    }


    private void ApplyDpiToCachedLayers()
    {
        var scale = double.IsFinite(_readerDpiScaleX) && _readerDpiScaleX > 0 ? _readerDpiScaleX : 1.0;
        try
        {
            var wantVignetteCache = !_isWindowClosed
                && IsAmbientPrefEnabled()
                && (RenderCapability.Tier >> 16) > 0
                && BackdropVignetteLayer is not null
                && BackdropVignetteLayer.Visibility == Visibility.Visible
                && BackdropVignetteLayer.Opacity > 0;
            if (wantVignetteCache)
            {
                if (BackdropVignetteLayer!.CacheMode is not BitmapCache vignetteCache)
                {
                    vignetteCache = new BitmapCache();
                    BackdropVignetteLayer.CacheMode = vignetteCache;
                }

                vignetteCache.RenderAtScale = scale;
            }
            else if (BackdropVignetteLayer is not null)
            {
                BackdropVignetteLayer.CacheMode = null;
            }
        }
        catch { }

        try
        {
            if (BackdropDarkenLayer is not null)
            {
                BackdropDarkenLayer.CacheMode = null;
            }
        }
        catch { }

        try
        {
            if (FocusModeProgressPill?.CacheMode is BitmapCache pillCache)
            {
                pillCache.RenderAtScale = scale;
            }
        }
        catch { }
    }

    private void ClearPageVisuals()
    {
        try
        {
            ClearPendingContinuousAppend();
            if (PagesPanel == null) return;

            try { _pageVirtualizer?.Clear(); } catch { }
            _lastAmbientLayoutsRevision = -1;

            foreach (var child in PagesPanel.Items.OfType<Border>())
            {
                try
                {
                    if (child.Child is Image image)
                    {
                        image.BeginAnimation(OpacityProperty, null);
                        image.Source = null;
                    }

                    child.Child = null;
                }
                catch { }
            }

            PagesPanel.Items.Clear();
            _pageContainerByUrl.Clear();
            _activePageContainers.Clear();
            _currentChapterTotalPages = 0;

            try { _ambientBackdrop?.ApplyExternalPageLayouts(Array.Empty<(string, double, double)>()); } catch { }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "ClearPageVisuals failed (ambient state may be active).", ex);

            try { _pageContainerByUrl.Clear(); } catch { }
            try { _activePageContainers.Clear(); } catch { }
            try { _pageVirtualizer?.Clear(); } catch { }
            _currentChapterTotalPages = 0;
        }
    }

    private void ResetChapterEndAdvanceState()
    {
        _chapterEndZoneEnteredUtc = DateTime.MinValue;
        _lastDownwardScrollIntentUtc = DateTime.MinValue;
        _lastAutoAdvanceUtc = DateTime.MinValue;
    }

    private void ClearPendingContinuousAppend()
    {
        _pendingContinuousAppendChapterIndex = -1;
        _pendingContinuousAppendSessionId = 0;
    }

    private void CommitPendingContinuousAppendIfVisible()
    {
        if (_pendingContinuousAppendChapterIndex < 0
            || _pendingContinuousAppendChapterIndex >= _readableChapters.Count
            || _pendingContinuousAppendSessionId != _chapterSessionId)
        {
            if (_pendingContinuousAppendChapterIndex >= 0)
            {
                ClearPendingContinuousAppend();
            }

            return;
        }

        if (!TryResolveVisibleResumeAnchor(out var visibleChapterId, out _, out _, out _))
        {
            return;
        }

        var pendingChapter = _readableChapters[_pendingContinuousAppendChapterIndex];
        if (!string.Equals(visibleChapterId, pendingChapter.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _currentChapterIndex = _pendingContinuousAppendChapterIndex;
        ClearPendingContinuousAppend();

        try
        {
            SetReaderChapterTitleText(pendingChapter.Name);
            SetReaderChapterMeta(pendingChapter);
            UpdateNavigationState();
        }
        catch { }

        PublishPresenceIfAllowed(() => DiscordRichPresenceService.Instance.PublishReadingPresence(
            _details.Title,
            pendingChapter.Name ?? string.Empty,
            _site,
            _details.ImageUrl));

        EndReadingAnalyticsSession();
        BeginReadingAnalyticsSession(pendingChapter);


        PersistReadingProgress(force: true);
        try { ReadingProgressService.Instance.Flush(); } catch { }
    }


    private void RecoverFromChapterOperationError(string context)
    {
        try
        {
            AppLogger.Warn("reader", $"Recovering chapter operation state after error in: {context} (ambient={IsAmbientPrefEnabled()}, focus={UserPreferencesService.Instance.EnableReaderFocusMode})");
            ResetChapterEndAdvanceState();
            _autoAdvanceInProgress = false;

            if (!CanTouchUi) return;


            try { _ambientBackdrop?.ResetSession(); } catch { }
            try { _ambientBackdrop?.ApplyPreferences(); } catch { }


            try { HardSnapReaderChromeForRecovery(); } catch { }
            try { ApplyAmbientPreferences(); } catch { }

            try { UpdateNavigationState(); } catch { }
            try { UpdatePageProgress(); } catch { }


            if (UserPreferencesService.Instance.EnableReaderFocusMode)
            {
                try { HideFocusModeProgressPill(); } catch { }
            }
        }
        catch
        {

        }
    }


    private async Task LoadCurrentChapterAsync()
    {
        if (_readableChapters.Count == 0 || _isWindowClosed) return;

        await _chapterNavLock.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_readableChapters.Count == 0 || _isWindowClosed) return;
            await LoadCurrentChapterCoreAsync();
        }
        finally
        {
            try { _chapterNavLock.Release(); } catch { }
        }
    }


    private async Task LoadCurrentChapterCoreAsync()
    {
        if (_readableChapters.Count == 0 || _isWindowClosed) return;

        _isChapterLoading = true;

        using var chapterLoadMetric = PerfTelemetry.Track("reader.chapter.load.ms");

        EndReadingAnalyticsSession();


        try
        {
            _usePageVirtualization = UserPreferencesService.Instance.EnableReaderPageVirtualization;
            if (_usePageVirtualization)
            {
                InitializePageVirtualizer();
            }
        }
        catch { }


        var requestedChapter = _readableChapters[_currentChapterIndex];
        var canUseEarlyChapterContent = _earlyChapterContentTask is not null
            && string.Equals(_earlyChapterContentChapterId, requestedChapter.Id, StringComparison.OrdinalIgnoreCase);

        CancelAndClearCts(ref _hydrationCts);
        CancelAndClearCts(ref _prefetchCts);
        CancelAndClearCts(ref _zoomDecodeCts);
        if (!canUseEarlyChapterContent)
        {
            CancelAndClearCts(ref _earlyChapterContentCts);
            _earlyChapterContentTask = null;
            _earlyChapterContentChapterId = null;
        }
        ResetNextChapterPrefetchState();
        _zoomAnchorPageUrl = null;
        _zoomAnchorRelativeTop = 0;
        _zoomAnchorStripIndex = -1;
        _zoomAnchorPageFraction = 0;
        _zoomAnchorViewportY = 0;
        _zoomPrePageWidth = 0;
        var loadCts = new CancellationTokenSource();
        CancelAndReplaceCts(ref _loadCts, loadCts);
        var ct = loadCts.Token;
        var sessionId = Interlocked.Increment(ref _chapterSessionId);

        try { SmoothScroll.ResetTarget(ReaderScrollViewer); } catch { }

        var chapter = requestedChapter;
        var chapterName = chapter.Name ?? string.Empty;
        var chapterId = chapter.Id ?? string.Empty;
        if (!CanTouchUi)
        {
            if (sessionId == _chapterSessionId)
            {
                _isChapterLoading = false;
                try { ApplyAmbientPreferences(); } catch { }
            }

            return;
        }


        try
        {
            SetReaderChapterTitleText(chapterName);
            SetReaderChapterMeta(chapter);
        }
        catch { }

        // The chapter index is already the one being opened. Update the
        // buttons before the fetch yields so Next/Prev cannot fire for a
        // chapter that does not exist.
        try { UpdateNavigationState(); } catch { }

        try { ReaderStatusText.Text = "Loading..."; } catch { }
        ClearPageVisuals();
        try { _ambientBackdrop?.ResetSession(); } catch { }
        _currentChapterTotalPages = 0;
        try { ShowLoadingOverlay($"Loading {chapter.Name}..."); } catch { }


        PreparePagesPanelForChapterLoad();

        try
        {
            AppLogger.Info("reader.open", $"Fetching chapter content id={chapter.Id} manga={_details.Id} site={_site}.");
            ChapterContent content;


            if (canUseEarlyChapterContent && _earlyChapterContentTask is not null)
            {
                var early = _earlyChapterContentTask;
                var earlyCts = _earlyChapterContentCts;
                _earlyChapterContentTask = null;
                _earlyChapterContentChapterId = null;
                _earlyChapterContentCts = null;
                try
                {
                    content = await early.WaitAsync(ct).ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _isWindowClosed)
                {
                    try { earlyCts?.Cancel(); } catch { }
                    throw;
                }
                catch (Exception earlyEx)
                {
                    AppLogger.Warn("reader.open", $"Early chapter fetch failed; retrying. {earlyEx.Message}");
                    content = await ResolveChapterContentAsync(chapter, ct).ConfigureAwait(true);
                }
                finally
                {
                    if (early.IsCompleted)
                    {
                        try { earlyCts?.Dispose(); } catch { }
                    }
                    else if (earlyCts is not null)
                    {
                        _ = early.ContinueWith(
                            _ => { try { earlyCts.Dispose(); } catch { } },
                            TaskScheduler.Default);
                    }
                }
            }
            else
            {
                content = await ResolveChapterContentAsync(chapter, ct).ConfigureAwait(true);
            }

            AppLogger.Info("reader.open", $"Chapter content ready pages={content.PageUrls.Count} id={chapter.Id} outcome={content.Outcome}.");

            if (_isWindowClosed || ct.IsCancellationRequested || sessionId != _chapterSessionId)
            {
                if (sessionId == _chapterSessionId)
                {
                    _isChapterLoading = false;
                    try { ApplyAmbientPreferences(); } catch { }
                    try { HideLoadingOverlay(); } catch { }
                    try { RestorePagesPanelAfterFailedChapterLoad(); } catch { }
                }
                return;
            }


            if (!CanTouchUi)
            {
                if (sessionId == _chapterSessionId)
                {
                    _isChapterLoading = false;
                    try { ApplyAmbientPreferences(); } catch { }
                }

                return;
            }

            if (!content.HasPages)
            {
                if (sessionId == _chapterSessionId)
                {
                    _isChapterLoading = false;
                    try { ApplyAmbientPreferences(); } catch { }
                    try { HideLoadingOverlay(); } catch { }
                    try { RestorePagesPanelAfterFailedChapterLoad(); } catch { }
                    var canRetry = content.Outcome is ChapterFetchOutcome.Timeout or ChapterFetchOutcome.Failed;
                    try { ShowChapterLoadErrorPanel(DescribeChapterFetchFailure(content), canRetry); } catch { }
                    try { ReaderStatusText.Text = DescribeChapterFetchFailure(content); } catch { }
                    PublishPresenceIfAllowed(() => DiscordRichPresenceService.Instance.PublishIdlePresence());
                }

                return;
            }


            _userScrolledAwayFromTopSessionId = 0;
            _resumeRetryCount = 0;
            _resumeAnchorUntilUtc = DateTime.MinValue;
            _lastResumeTargetOffset = double.NaN;
            _resumeDismissedByUser = false;

            var currentChapterId = chapter.Id ?? string.Empty;
            var isResumeTargetChapter = _panelResumePending
                && !string.IsNullOrWhiteSpace(_resumeTargetChapterId)
                && string.Equals(currentChapterId, _resumeTargetChapterId, StringComparison.OrdinalIgnoreCase);

            if (_panelResumePending && !isResumeTargetChapter)
            {

                _panelResumePending = false;
                _resumeSessionId = 0;
                _resumeApplied = true;
                AppLogger.Info(
                    "reader.resume",
                    $"Panel resume consumed (chapter changed to {currentChapterId}).");
            }

            if (WantsPanelResume && isResumeTargetChapter)
            {
                _resumeSessionId = sessionId;
                _resumeApplied = false;
                EndPinScrollTop(sessionId);
                AppLogger.Info(
                    "reader.resume",
                    $"Panel resume armed page={_resumePageIndex} fraction={_resumePageFraction:0.###} chapterFraction={_resumeChapterScrollFraction:0.###} session={sessionId}.");
            }
            else
            {
                _resumeSessionId = 0;
                BeginPinScrollTop(sessionId);
                EnsureReaderScrollAtChapterTop(force: true);
            }

            ResetChapterEndAdvanceState();


            var containers = new List<(Border Container, string Url)>();
            var pageUrlsNormalized = new List<string>();
            foreach (var pageUrl in content.PageUrls)
            {
                if (!TryNormalizePageUrl(pageUrl, out var normalizedUrl))
                {
                    continue;
                }

                pageUrlsNormalized.Add(normalizedUrl);
            }


            if (pageUrlsNormalized.Count == 0)
            {
                if (sessionId == _chapterSessionId)
                {
                    _isChapterLoading = false;
                    try { ApplyAmbientPreferences(); } catch { }
                    try { HideLoadingOverlay(); } catch { }
                    try { RestorePagesPanelAfterFailedChapterLoad(); } catch { }
                    const string emptyPagesMsg = "No readable page images for this chapter.";
                    try { ShowChapterLoadErrorPanel(emptyPagesMsg, offerRetry: true); } catch { }
                    try { ReaderStatusText.Text = emptyPagesMsg; } catch { }
                }

                return;
            }

            var chapterPageCount = pageUrlsNormalized.Count;
            var chapterLabel = chapter.Name ?? "Chapter";
            double initialWidth = (_zoomController != null && _zoomController.HasValidViewport())
                ? _zoomController.GetCurrentLayout().VisualReaderWidth
                : (ReaderScrollViewer.ViewportWidth > 0 ? Math.Max(420, ReaderScrollViewer.ViewportWidth - 20) : 800);
            var estimatedHeight = Math.Max(120, initialWidth * ReaderPageVirtualizer.DefaultAspect);

            if (_usePageVirtualization && _pageVirtualizer is not null)
            {

                var strip = new ReaderPageStripModel();
                for (var pageIndex = 0; pageIndex < pageUrlsNormalized.Count; pageIndex++)
                {
                    strip.Append(new ReaderStripItem
                    {
                        Kind = ReaderStripKind.Page,
                        PageUrl = pageUrlsNormalized[pageIndex],
                        Height = estimatedHeight,
                        MarginBottom = ReaderPageVirtualizer.DefaultPageMarginBottom,
                        ChapterPageNumber = pageIndex + 1,
                        ChapterPageCount = chapterPageCount,
                        ChapterLabel = chapterLabel,
                        ChapterId = chapter.Id ?? string.Empty,
                    });
                }


                _pageContainerByUrl.Clear();
                _activePageContainers.Clear();
                _pageVirtualizer.Reset(strip);
                PushAmbientLayoutsFromStrip();

                foreach (var (index, border, item) in _pageVirtualizer.EnumerateMaterializedPages())
                {
                    if (border.Tag is ReaderPageVisualInfo pageInfo)
                    {
                        pageInfo.StripIndex = index;
                    }

                    containers.Add((border, item.PageUrl ?? string.Empty));
                }
            }
            else
            {
                for (var pageIndex = 0; pageIndex < pageUrlsNormalized.Count; pageIndex++)
                {
                    var normalizedUrl = pageUrlsNormalized[pageIndex];
                    var container = CreatePageContainer(normalizedUrl, initialWidth);
                    if (container.Tag is ReaderPageVisualInfo pageInfo)
                    {
                        pageInfo.ChapterPageNumber = pageIndex + 1;
                        pageInfo.ChapterPageCount = chapterPageCount;
                        pageInfo.ChapterLabel = chapterLabel;
                        pageInfo.ChapterId = chapter.Id ?? string.Empty;
                    }

                    PagesPanel.Items.Add(container);
                    _pageContainerByUrl[normalizedUrl] = container;
                    _activePageContainers.Add(container);
                    containers.Add((container, normalizedUrl));
                }


            }

            ApplyZoomToPages();
            RefreshPullDownIndicator();


            _zoomController?.OnViewportChanged();


            if (_zoomController != null)
            {
                try
                {

                    var layout = _zoomController.GetCurrentLayout();
                    if (layout.VisualReaderWidth > 50)
                    {

                        CenterColumn.Width = new GridLength(layout.VisualReaderWidth);
                        LeftGutterColumn.Width = new GridLength(layout.SideGutter);
                        RightGutterColumn.Width = new GridLength(layout.SideGutter);


                        AmbientLeftColumn.Width = new GridLength(1, GridUnitType.Star);
                        AmbientCenterColumn.Width = new GridLength(layout.VisualReaderWidth, GridUnitType.Pixel);
                        AmbientRightColumn.Width = new GridLength(1, GridUnitType.Star);
                        var ambientActualW = ReaderScrollViewer.ActualWidth;
                        var ambientScrollbarReserve = double.IsFinite(ambientActualW)
                            ? Math.Max(0, ambientActualW - layout.ViewportWidth) : 0;
                        AmbientScrollbarColumn.Width = new GridLength(ambientScrollbarReserve, GridUnitType.Pixel);

                        PagesPanel.Width = layout.VisualReaderWidth;


                        foreach (var (container, _) in containers.Take(5))
                        {
                            container.Width = layout.VisualReaderWidth;
                            if (container.Visibility != Visibility.Visible)
                                container.Visibility = Visibility.Visible;
                        }


                        PagesPanel.Opacity = 1;
                        PagesPanel.BeginAnimation(OpacityProperty, null);
                        if (PagesPanel.RenderTransform is TranslateTransform tx)
                        {
                            tx.BeginAnimation(TranslateTransform.XProperty, null);
                            tx.BeginAnimation(TranslateTransform.YProperty, null);
                            tx.X = 0;
                            tx.Y = 0;
                        }


                        ReaderScrollContent.UpdateLayout();
                        ReaderScrollViewer.UpdateLayout();
                    }
                }
                catch (Exception layoutEx)
                {
                    AppLogger.Error("reader", "Initial layout force for pages failed.", layoutEx);
                }
            }


            if (!WantsPanelResume)
            {
                EnsureReaderScrollAtChapterTop(force: true);
            }
            else
            {

                try { TryScrollToChapterPage(_resumePageIndex!.Value, _resumePageFraction); } catch { }
            }

            if (sessionId == _chapterSessionId)
            {
                _isChapterLoading = false;

                _ambientFirstPaintHold = true;
                try { EnsureAmbientBackdropVisibility(); } catch { }
                try { AmbientStaticBackdrop.UpdateLayout(); } catch { }
                try { ApplyAmbientPreferences(); } catch { }
                try { UpdateAmbientCacheDiagnostics(); } catch { }
            }


            AnimateChapterSwitchTransitionIn();

            if (PagesPanel.RenderTransform is TranslateTransform enterTx)
            {
                enterTx.BeginAnimation(TranslateTransform.YProperty, null);
                enterTx.Y = 0;
            }

            HideLoadingOverlay();
            if (!WantsPanelResume)
            {
                EnsureReaderScrollAtChapterTop(force: true);
            }

            PublishPresenceIfAllowed(() => DiscordRichPresenceService.Instance.PublishReadingPresence(
                _details.Title, chapterName, _site, _details.ImageUrl));


            _currentChapterTotalPages = pageUrlsNormalized.Count;
            var totalPages = _currentChapterTotalPages;
            ReaderStatusText.Text = BuildReaderStatusWithOfflineGap(content, chapterName, totalPages);
            UpdatePageProgress();

            var hydrationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancelAndReplaceCts(ref _hydrationCts, hydrationCts);


            List<(Border Container, string Url)> firstPaint;
            List<(Border Container, string Url)> rest;
            if (WantsPanelResume && _usePageVirtualization && _pageVirtualizer is not null)
            {
                try
                {

                    TryScrollToChapterPage(_resumePageIndex!.Value, _resumePageFraction);
                    containers = _pageVirtualizer.EnumerateMaterializedPages()
                        .Select(t => (t.Border, t.Item.PageUrl ?? string.Empty))
                        .Where(t => !string.IsNullOrWhiteSpace(t.Item2))
                        .ToList();
                }
                catch { }

                firstPaint = containers.Take(6).ToList();
                rest = containers.Skip(6).ToList();
            }
            else
            {
                firstPaint = containers.Take(2).ToList();
                rest = containers.Skip(2).ToList();
            }

            if (firstPaint.Count > 0)
            {
                await HydrateChapterPagesAsync(firstPaint, chapterName, sessionId, hydrationCts.Token);
            }


            if (sessionId == _chapterSessionId && !_isWindowClosed)
            {
                if (WantsPanelResume && _resumeSessionId == sessionId)
                {
                    TryApplyPendingResume(sessionId, forceReapply: true);
                    ScheduleResumeRestoreRetries(sessionId);
                }
                else
                {
                    EnsureReaderScrollAtChapterTop(force: true);


                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_isWindowClosed || sessionId != _chapterSessionId)
                        {
                            return;
                        }

                        if (_userScrolledAwayFromTopSessionId == sessionId)
                        {
                            EndPinScrollTop(sessionId);
                            return;
                        }

                        if (WantsPanelResume)
                        {
                            return;
                        }

                        try
                        {
                            if (ReaderScrollViewer is not null
                                && ReaderScrollViewer.VerticalOffset > 8
                                && !ShouldPinScrollTop())
                            {
                                return;
                            }
                        }
                        catch { return; }

                        EnsureReaderScrollAtChapterTop(force: ShouldPinScrollTop());
                        if (ShouldPinScrollTop() || (ReaderScrollViewer?.VerticalOffset ?? 0) <= 8)
                        {
                            EnsureReaderScrollAtChapterTop(force: true);
                        }
                    }), DispatcherPriority.Loaded);
                }
            }


            try
            {
                if (_currentChapterIndex > 0)
                {
                    QueueAdjacentPrefetch();
                    if (ReaderScrollViewer is not null)
                    {
                        var max = ReaderScrollViewer.ScrollableHeight;
                        if (!double.IsFinite(max) || max <= 1)
                        {
                            MaybeQueueNearEndNextChapterPrefetch();
                        }
                    }
                }
            }
            catch { }


            if (sessionId == _chapterSessionId && !_isWindowClosed)
            {
                _ambientFirstPaintHold = false;
                try { _zoomController?.OnViewportChanged(); } catch { }
                try { PushAmbientLayoutsFromStrip(); } catch { }


                if (IsAmbientPrefEnabled())
                {
                    try
                    {
                        var ambientUrls = pageUrlsNormalized;
                        _ambientBackdrop?.PrimeChapterPalettes(ambientUrls, ct);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("reader", "PrimeChapterPalettes failed.", ex);
                    }
                }
                try { ScheduleAmbientResyncAfterLayout(); } catch { }
            }

            if (rest.Count > 0 &&
                sessionId == _chapterSessionId &&
                !hydrationCts.IsCancellationRequested &&
                !_isWindowClosed)
            {
                _ = HydrateChapterPagesAsync(rest, chapterName, sessionId, hydrationCts.Token);
            }


            var prefetchCt = ct;
            _ = Task.Run(async () =>
            {
                try
                {
                    var nextUrls = containers.Skip(3).Take(6).Select(x => x.Url).ToList();
                    if (nextUrls.Count > 0)
                    {
                        await Services.ImageCacheService.Instance.PrefetchAsync(
                            nextUrls,
                            _site,
                            prefetchCt,
                            maxConcurrencyOverride: 1);
                    }
                }
                catch (OperationCanceledException)
                {

                }
                catch (Exception ex)
                {
                    AppLogger.Error("reader", "Progressive page prefetch failed.", ex);
                }
            }, prefetchCt);


            foreach (var (container, _) in containers.Take(8))
            {
                if (container.Visibility != Visibility.Visible)
                {
                    container.Visibility = Visibility.Visible;
                }
            }

            RecordHistory(chapterId);
            BeginReadingAnalyticsSession(chapter);

            if (!WantsPanelResume)
            {
                PersistReadingProgress(
                    force: true,
                    chapterIdOverride: chapter.Id,
                    pageIndexOverride: 0,
                    pageFractionOverride: 0,
                    pageCountOverride: _currentChapterTotalPages);
            }
            else if (_resumeApplied)
            {
                PersistReadingProgress(
                    force: true,
                    chapterIdOverride: chapter.Id,
                    pageIndexOverride: _resumePageIndex,
                    pageFractionOverride: _resumePageFraction,
                    pageCountOverride: _currentChapterTotalPages);
            }


            QueueAdjacentPrefetch();
        }
        catch (OperationCanceledException)
        {

            if (sessionId == _chapterSessionId)
            {
                _isChapterLoading = false;
                try { ApplyAmbientPreferences(); } catch { }
                try { HideLoadingOverlay(); } catch { }
                try { RestorePagesPanelAfterFailedChapterLoad(); } catch { }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "LoadCurrentChapterAsync failed.", ex);
            if (sessionId == _chapterSessionId)
            {
                _isChapterLoading = false;
                try { ApplyAmbientPreferences(); } catch { }
                if (CanTouchUi)
                {
                    try { HideLoadingOverlay(); } catch { }
                    try { RestorePagesPanelAfterFailedChapterLoad(); } catch { }
                    try { ReaderStatusText.Text = "Failed to load chapter. Check connection, try next/prev, or return to series view."; } catch { }
                    AppLogger.Warn("reader.ui", "User-facing: failed to load chapter content (shown to user).");
                }

                PublishPresenceIfAllowed(() => DiscordRichPresenceService.Instance.PublishIdlePresence());
            }
            RecoverFromChapterOperationError("LoadCurrentChapterAsync");
        }

        if (CanTouchUi)
        {
            try { UpdateNavigationState(); } catch { }
        }
    }

    private void AnimateChapterSwitchTransitionIn()
    {
        var hasContent = PagesPanel.Items.Count > 0;
        var direction = _chapterTransitionDirection;
        _chapterTransitionDirection = 0;

        PagesPanel.BeginAnimation(OpacityProperty, null);
        if (PagesPanel.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            PagesPanel.RenderTransform = translate;
        }

        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);


        var fromY = direction switch
        {
            > 0 => 52.0,
            < 0 => -52.0,
            _ => 0.0,
        };
        var fromOpacity = hasContent && direction == 0 ? 1.0 : direction == 0 ? 0.0 : 0.58;

        translate.X = 0;
        translate.Y = fromY;
        if (fromOpacity < 0.99)
        {
            PagesPanel.Opacity = fromOpacity;
        }

        if (UserPreferencesService.Instance.ReduceMotion || (fromY == 0 && fromOpacity >= 0.99))
        {
            PagesPanel.Opacity = 1;
            translate.Y = 0;
            EnsureReaderScrollAtChapterTop(force: true);
            return;
        }

        var ease = (EasingFunctionBase?)FindResource("EaseOutCubic") ?? new CubicEase { EasingMode = EasingMode.EaseOut };
        var durationMs = direction == 0 ? 220 : 240;

        if (Math.Abs(fromY) > 0.01)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = ease,
            });
        }

        if (fromOpacity < 0.99)
        {
            PagesPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(fromOpacity, 1, TimeSpan.FromMilliseconds(durationMs - 40))
            {
                EasingFunction = ease,
            });
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!CanTouchUi)
            {
                return;
            }

            if (PagesPanel.Opacity < 0.1)
            {
                PagesPanel.Opacity = 1;
            }

            if (PagesPanel.RenderTransform is TranslateTransform t)
            {
                t.Y = 0;
                t.X = 0;
            }
        }, DispatcherPriority.Background);
    }


    private static double MeasureChromeFootprint(FrameworkElement element, double fallback, double widthHint)
    {
        try
        {
            var w = widthHint > 10 ? widthHint : 800;
            element.Measure(new Size(w, double.PositiveInfinity));
            var h = element.DesiredSize.Height;
            if (!double.IsFinite(h) || h < 1)
            {
                h = double.IsFinite(element.Height) && element.Height > 1 ? element.Height : fallback;
            }

            var m = element.Margin;
            var total = h + m.Top + m.Bottom;
            return total > 1 ? total : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private void ResetNextChapterPrefetchState()
    {
        _nextChapterPrefetchCompletedId = null;
        _nextChapterPrefetchCompletedPageCount = 0;
        _nextChapterPrefetchCompletedFull = false;
        _nextChapterPrefetchInFlightId = null;
        _nextChapterPrefetchInFlightFull = false;
        _lastNearEndPrefetchKickUtc = DateTime.MinValue;
    }


    private void QueueAdjacentPrefetch()
        => QueueNextChapterPrefetch(fullChapter: false, reason: "open");


    private void MaybeQueueNearEndNextChapterPrefetch()
    {
        if (_isWindowClosed || _isChapterLoading || _autoAdvanceInProgress || !CanTouchUi)
        {
            return;
        }

        if (_readableChapters.Count == 0 || _currentChapterIndex <= 0)
        {
            return;
        }

        if (!IsApproachingChapterEndForPrefetch())
        {
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _lastNearEndPrefetchKickUtc).TotalMilliseconds < NearEndPrefetchKickThrottleMs)
        {
            return;
        }

        var nextIndex = _currentChapterIndex - 1;
        if (nextIndex < 0 || nextIndex >= _readableChapters.Count)
        {
            return;
        }

        var nextId = _readableChapters[nextIndex].Id;

        if (_nextChapterPrefetchCompletedFull
            && string.Equals(_nextChapterPrefetchCompletedId, nextId, StringComparison.OrdinalIgnoreCase)
            && _nextChapterPrefetchCompletedPageCount > 0)
        {
            return;
        }


        if (_nextChapterPrefetchInFlightFull
            && string.Equals(_nextChapterPrefetchInFlightId, nextId, StringComparison.OrdinalIgnoreCase)
            && _prefetchCts is { IsCancellationRequested: false })
        {
            return;
        }

        _lastNearEndPrefetchKickUtc = now;
        QueueNextChapterPrefetch(fullChapter: true, reason: "near-end");
    }

    private bool IsApproachingChapterEndForPrefetch()
    {
        try
        {
            if (ReaderScrollViewer is null)
            {
                return false;
            }

            double raw = ReaderScrollViewer.ScrollableHeight;
            var maxOffset = double.IsFinite(raw) ? Math.Max(0.0, raw) : 0.0;

            if (maxOffset <= 1)
            {
                return _currentChapterTotalPages > 0 || (_pageVirtualizer?.Model.Count ?? 0) > 0
                    || (PagesPanel?.Items.Count ?? 0) > 0;
            }

            var viewport = ReaderScrollViewer.ViewportHeight;
            if (!double.IsFinite(viewport) || viewport <= 0)
            {
                viewport = 800;
            }


            var threshold = Math.Max(NearEndPrefetchMinThresholdPx, viewport * NearEndPrefetchViewportMultiples);

            threshold = Math.Max(threshold, 170);
            var offset = ReaderScrollViewer.VerticalOffset;
            if (!double.IsFinite(offset) || offset < 0)
            {
                offset = 0;
            }

            return offset >= maxOffset - threshold;
        }
        catch
        {
            return false;
        }
    }

    private double GetReaderScrollVisibleOffset()
    {
        if (ReaderScrollViewer is null)
        {
            return 0;
        }

        var offset = ReaderScrollViewer.VerticalOffset;
        return double.IsFinite(offset) && offset >= 0 ? offset : 0;
    }


    private double GetReaderScrollAimOffset()
    {
        if (ReaderScrollViewer is null)
        {
            return 0;
        }

        var offset = ReaderScrollViewer.VerticalOffset;
        if (!double.IsFinite(offset) || offset < 0)
        {
            offset = 0;
        }

        try
        {
            if (SmoothScroll.IsAnimating(ReaderScrollViewer)
                && SmoothScroll.TryGetVerticalTarget(ReaderScrollViewer, out var target)
                && double.IsFinite(target))
            {
                return Math.Max(0, target);
            }
        }
        catch { }

        return offset;
    }

    private void QueueNextChapterPrefetch(bool fullChapter, string reason)
    {
        try
        {
            var pressure = Services.ImageCacheService.GetMemoryPressureLevel();

            if (!fullChapter && pressure >= Services.MemoryPressureLevel.High)
            {
                return;
            }

            if (_readableChapters.Count == 0 || _currentChapterIndex <= 0)
            {
                return;
            }

            var nextIndex = _currentChapterIndex - 1;
            if (nextIndex < 0 || nextIndex >= _readableChapters.Count)
            {
                return;
            }

            var nextId = _readableChapters[nextIndex].Id;


            if (pressure >= Services.MemoryPressureLevel.Critical)
            {
                if (string.Equals(_nextChapterPrefetchInFlightId, nextId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_nextChapterPrefetchCompletedId, nextId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _nextChapterPrefetchInFlightId = nextId;
                _ = PrefetchNextChapterMetadataOnlyAsync(nextIndex, reason);
                return;
            }


            if (fullChapter
                && _nextChapterPrefetchCompletedFull
                && string.Equals(_nextChapterPrefetchCompletedId, nextId, StringComparison.OrdinalIgnoreCase)
                && _nextChapterPrefetchCompletedPageCount > 0)
            {
                return;
            }


            if (string.Equals(_nextChapterPrefetchInFlightId, nextId, StringComparison.OrdinalIgnoreCase)
                && _prefetchCts is { IsCancellationRequested: false })
            {
                if (_nextChapterPrefetchInFlightFull || !fullChapter)
                {
                    return;
                }

            }


            if (!fullChapter
                && !string.IsNullOrEmpty(_nextChapterPrefetchInFlightId)
                && _nextChapterPrefetchInFlightFull
                && _prefetchCts is { IsCancellationRequested: false })
            {
                return;
            }

            var timeout = fullChapter ? TimeSpan.FromSeconds(90) : TimeSpan.FromSeconds(45);
            var cts = new CancellationTokenSource(timeout);
            UiCts.CancelAndReplace(ref _prefetchCts, cts);
            _nextChapterPrefetchInFlightId = nextId;
            _nextChapterPrefetchInFlightFull = fullChapter;
            _ = PrefetchNextChapterAsync(nextIndex, fullChapter, reason, cts.Token);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.prefetch", $"QueueNextChapterPrefetch failed ({reason}): {ex.Message}");
        }
    }


    private async Task PrefetchNextChapterMetadataOnlyAsync(int chapterIndex, string reason)
    {
        string? chapterId = null;
        try
        {
            if (chapterIndex < 0 || chapterIndex >= _readableChapters.Count || _isWindowClosed)
            {
                return;
            }

            var chapter = _readableChapters[chapterIndex];
            chapterId = chapter.Id;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _ = await ResolveChapterContentAsync(chapter, cts.Token).ConfigureAwait(false);
            AppLogger.Info(
                "reader.prefetch",
                $"Next-chapter metadata-only warm reason={reason} chapter={chapter.Id}");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.prefetch", $"Metadata-only prefetch failed ({reason}): {ex.Message}");
        }
        finally
        {
            if (chapterId is not null && string.Equals(_nextChapterPrefetchInFlightId, chapterId, StringComparison.OrdinalIgnoreCase))
            {
                _nextChapterPrefetchInFlightId = null;
                _nextChapterPrefetchCompletedId = chapterId;
            }
        }
    }


    private void RetargetPrefetchAfterAppend(string appendedChapterId)
    {
        try
        {

            if (string.Equals(_nextChapterPrefetchCompletedId, appendedChapterId, StringComparison.OrdinalIgnoreCase))
            {
                _nextChapterPrefetchCompletedId = null;
                _nextChapterPrefetchCompletedPageCount = 0;
                _nextChapterPrefetchCompletedFull = false;
            }


            if (string.Equals(_nextChapterPrefetchInFlightId, appendedChapterId, StringComparison.OrdinalIgnoreCase)
                && _prefetchCts is { IsCancellationRequested: false })
            {


                return;
            }


            QueueAdjacentPrefetch();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.prefetch", $"RetargetPrefetchAfterAppend failed: {ex.Message}");
            try { QueueAdjacentPrefetch(); } catch { }
        }
    }

    private async Task PrefetchNextChapterAsync(
        int chapterIndex,
        bool fullChapter,
        string reason,
        CancellationToken cancellationToken)
    {
        if (chapterIndex < 0 || chapterIndex >= _readableChapters.Count)
        {
            return;
        }

        using var prefetchMetric = PerfTelemetry.Track(
            fullChapter ? "reader.prefetch.next.full.ms" : "reader.prefetch.next.light.ms");

        string? chapterId = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isWindowClosed)
            {
                return;
            }


            var chapter = _readableChapters[chapterIndex];
            chapterId = chapter.Id;
            AppLogger.Info(
                "reader.prefetch",
                $"Next-chapter prefetch start reason={reason} full={fullChapter} chapter={chapter.Id} idx={chapterIndex}");

            var content = await ResolveChapterContentAsync(chapter, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || _isWindowClosed || content.PageUrls.Count == 0)
            {
                return;
            }


            var pageLimit = fullChapter
                ? MaxAdjacentChapterPrefetchPagesFull
                : MaxAdjacentChapterPrefetchPagesLight;
            try
            {
                var pressure = Services.ImageCacheService.GetMemoryPressureLevel();
                if (fullChapter && pressure >= Services.MemoryPressureLevel.High)
                {
                    pageLimit = Math.Min(pageLimit, 18);
                }
                else if (fullChapter && pressure >= Services.MemoryPressureLevel.Moderate)
                {
                    pageLimit = Math.Min(pageLimit, 36);
                }
            }
            catch { }

            var normalizedUrls = new List<string>(Math.Min(pageLimit, content.PageUrls.Count));
            foreach (var pageUrl in content.PageUrls.Take(pageLimit))
            {
                if (TryNormalizePageUrl(pageUrl, out var normalizedUrl))
                {
                    normalizedUrls.Add(normalizedUrl);
                }
            }

            if (normalizedUrls.Count == 0)
            {
                return;
            }


            await Services.ImageCacheService.Instance
                .PrefetchAsync(normalizedUrls, _site, cancellationToken, maxConcurrencyOverride: 1)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();


            _nextChapterPrefetchCompletedId = chapter.Id;
            _nextChapterPrefetchCompletedPageCount = normalizedUrls.Count;
            _nextChapterPrefetchCompletedFull = fullChapter;

            AppLogger.Info(
                "reader.prefetch",
                $"Next-chapter prefetch done reason={reason} full={fullChapter} chapter={chapter.Id} pages={normalizedUrls.Count}/{content.PageUrls.Count}");
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.prefetch", $"PrefetchNextChapterAsync failed ({reason}): {ex.Message}");
        }
        finally
        {
            if (chapterId is not null
                && string.Equals(_nextChapterPrefetchInFlightId, chapterId, StringComparison.OrdinalIgnoreCase))
            {
                _nextChapterPrefetchInFlightId = null;
                _nextChapterPrefetchInFlightFull = false;
            }
        }
    }

    private async Task HydrateChapterPagesAsync(
        IReadOnlyList<(Border Container, string Url)> containers,
        string chapterName,
        long chapterSessionId,
        CancellationToken cancellationToken)
    {
        if (containers.Count == 0 || _isWindowClosed)
        {
            return;
        }

        using var hydrationMetric = PerfTelemetry.Track("reader.pages.hydrate.ms");

        var totalPages = containers.Count;
        var loaded = 0;
        var failed = 0;
        var completedCount = 0;
        long totalBytes = 0;
        var parallelism = Math.Clamp(MaxReaderPageHydrationConcurrency, 1, totalPages);
        
        int decodePixelWidth;
        try
        {
            decodePixelWidth = GetReaderDecodePixelWidth();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "GetReaderDecodePixelWidth failed before page hydration.", ex);
            decodePixelWidth = 1200;
        }


        var orderedContainers = containers
            .Select((c, i) => (c, i))
            .OrderByDescending(x => IsContainerLikelyVisible(x.c.Container))
            .ThenBy(x => x.i)
            .Select(x => x.c)
            .ToList();

        try
        {
            await Parallel.ForEachAsync(
                orderedContainers,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallelism,
                    CancellationToken = cancellationToken,
                },
                async (item, token) =>
                {
                    var completed = 0;
                    var updateProgress = false;

                    try
                    {
                        var (ok, bytes) = await HydratePageContainerWithSizeAsync(item.Container, item.Url, decodePixelWidth, token);
                        if (ok)
                        {
                            Interlocked.Increment(ref loaded);
                            if (bytes > 0)
                            {
                                Interlocked.Add(ref totalBytes, bytes);
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref failed);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        AppLogger.Error("reader", $"Page hydration worker failed url={item.Url}.", ex);
                    }
                    finally
                    {
                        completed = Interlocked.Increment(ref completedCount);
                        updateProgress = completed == totalPages || completed % 2 == 0;
                    }

                    if (!updateProgress || token.IsCancellationRequested)
                    {
                        return;
                    }

                    var loadedNow = Volatile.Read(ref loaded);
                    var failedNow = Volatile.Read(ref failed);
                    var bytesNow = Interlocked.Read(ref totalBytes);

                    try
                    {

                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (_isWindowClosed || token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                            {
                                return;
                            }

                            var bytesLabel = bytesNow > 0 ? $" · {FormatByteCount(bytesNow)}" : string.Empty;
                            ReaderStatusText.Text =
                                $"Loading pages {completed}/{totalPages}{bytesLabel} · {chapterName}" +
                                (failedNow > 0 ? $" ({failedNow} failed)" : string.Empty);
                        }, DispatcherPriority.Background, token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("reader", "Page hydration progress UI update failed.", ex);
                    }
                });
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "HydrateChapterPagesAsync failed.", ex);
            return;
        }

        if (cancellationToken.IsCancellationRequested || _isWindowClosed)
        {
            return;
        }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isWindowClosed || cancellationToken.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                {
                    return;
                }

                var loadedFinal = Volatile.Read(ref loaded);
                var failedFinal = Volatile.Read(ref failed);

                if (failedFinal == 0)
                {
                    ReaderStatusText.Text = $"{totalPages} pages · {chapterName} · {_details.Title}";
                }
                else
                {
                    ReaderStatusText.Text = $"{loadedFinal}/{totalPages} pages loaded · {failedFinal} failed · {chapterName}";
                }

                UpdatePageProgress();


                CullOffscreenPages();

                if (IsAmbientPrefEnabled() && !_ambientFirstPaintHold)
                {
                    try { PushAmbientLayoutsFromStrip(); } catch { }
                    try { _ambientBackdrop?.NotifyPagesChanged(); } catch { }
                }
            }, DispatcherPriority.Normal, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "Page hydration completion UI update failed.", ex);
        }
    }

    private async Task HydrateAppendChapterPagesAsync(
        IReadOnlyList<(Border Container, string Url)> containers,
        string chapterName,
        long chapterSessionId,
        CancellationTokenSource hydrationCts)
    {
        try
        {
            await HydrateChapterPagesAsync(containers, chapterName, chapterSessionId, hydrationCts.Token);
        }
        finally
        {
            hydrationCts.Dispose();
        }
    }


    private static FrameworkElement CreateLoadingPlaceholder(double pageWidth = 800, string? statusText = null)
    {

        var width = pageWidth > 10 && !double.IsNaN(pageWidth) ? pageWidth : 800;
        return DashboardCardFactory.CreateReaderPageSkeleton(
            width,
            statusText: string.IsNullOrWhiteSpace(statusText) ? "Loading page…" : statusText);
    }


    private async Task<(bool Ok, long Bytes)> HydratePageContainerWithSizeAsync(
        Border container,
        string pageUrl,
        int decodePixelWidth,
        CancellationToken ct)
    {
        var ok = await HydratePageContainerAsync(container, pageUrl, decodePixelWidth, ct).ConfigureAwait(false);
        if (!ok)
        {
            return (false, 0);
        }

        long bytes = 0;
        try
        {
            if (ImageCacheService.Instance.TryGetCachedFilePath(pageUrl, out var cachedPath)
                && !string.IsNullOrWhiteSpace(cachedPath)
                && File.Exists(cachedPath))
            {
                bytes = new FileInfo(cachedPath).Length;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {

        }

        if (bytes <= 0)
        {
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (container.Child is Image { Source: BitmapSource bs })
                    {

                        bytes = (long)bs.PixelWidth * bs.PixelHeight * 4;
                    }
                }, DispatcherPriority.Background, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {

            }
        }

        return (true, bytes);
    }

    private static void SetLoadingPlaceholderStatus(Border container, string status)
    {
        if (container.Child is not FrameworkElement root)
        {
            return;
        }

        foreach (var tb in FindVisualChildren<TextBlock>(root))
        {
            if (tb.Tag is string tag && string.Equals(tag, "reader-load-status", StringComparison.Ordinal))
            {
                tb.Text = status;
                return;
            }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is null)
        {
            yield break;
        }

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static string FormatByteCount(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:0.#} KB";
        }

        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }

    private static string BuildViewportBitmapCacheKey(string pageUrl, int decodePixelWidth)
        => (pageUrl ?? string.Empty) + "|" + decodePixelWidth;

    private bool TryGetViewportBitmap(string pageUrl, int decodePixelWidth, out BitmapSource? bitmap)
    {
        bitmap = null;
        try
        {
            var key = BuildViewportBitmapCacheKey(pageUrl, decodePixelWidth);
            lock (_viewportBitmapLruGate)
            {
                if (_viewportBitmapLru.TryGetValue(key, out var entry) && entry.Bitmap is not null)
                {

                    _viewportBitmapLru[key] = (entry.Bitmap, DateTime.UtcNow, entry.EstimatedBytes, entry.DecodeWidth);
                    bitmap = entry.Bitmap;
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private void PutViewportBitmap(string pageUrl, int decodePixelWidth, BitmapSource bitmap)
    {
        if (bitmap is null || string.IsNullOrWhiteSpace(pageUrl))
        {
            return;
        }

        try
        {
            if (!bitmap.IsFrozen)
            {
                try { bitmap.Freeze(); } catch { }
            }

            var key = BuildViewportBitmapCacheKey(pageUrl, decodePixelWidth);
            lock (_viewportBitmapLruGate)
            {
                if (_viewportBitmapLru.TryGetValue(key, out var prior))
                {
                    if (prior.Bitmap is not null && prior.DecodeWidth >= bitmap.PixelWidth)
                    {
                        _viewportBitmapLru[key] = (prior.Bitmap, DateTime.UtcNow, prior.EstimatedBytes, prior.DecodeWidth);
                        return;
                    }

                    _viewportBitmapLruBytes = Math.Max(0, _viewportBitmapLruBytes - prior.EstimatedBytes);
                }

                var estimatedBytes = EstimateBitmapMemoryBytes(bitmap.PixelWidth, bitmap.PixelHeight, bitmap.Format.BitsPerPixel);
                _viewportBitmapLru[key] = (bitmap, DateTime.UtcNow, estimatedBytes, bitmap.PixelWidth);
                _viewportBitmapLruBytes += estimatedBytes;
                TrimViewportBitmapLruLocked(GetViewportBitmapCacheBudgetBytes(
                    Services.ImageCacheService.GetMemoryPressureLevel()));
            }
        }
        catch { }
    }


    internal static long EstimateBitmapMemoryBytes(int pixelWidth, int pixelHeight, int bitsPerPixel)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return 0;
        }

        var safeBitsPerPixel = bitsPerPixel > 0 ? bitsPerPixel : 32;
        try
        {
            return checked(((long)pixelWidth * safeBitsPerPixel + 7) / 8 * pixelHeight);
        }
        catch (OverflowException)
        {
            return long.MaxValue;
        }
    }

    internal static long GetViewportBitmapCacheBudgetBytes(Services.MemoryPressureLevel pressure) => pressure switch
    {
        Services.MemoryPressureLevel.Critical => 24L * 1024 * 1024,
        Services.MemoryPressureLevel.High => 48L * 1024 * 1024,
        Services.MemoryPressureLevel.Moderate => 96L * 1024 * 1024,
        _ => MaxViewportBitmapLruBytes,
    };

    private void TrimViewportBitmapLruForMemoryPressure(Services.MemoryPressureLevel pressure)
    {
        lock (_viewportBitmapLruGate)
        {
            TrimViewportBitmapLruLocked(GetViewportBitmapCacheBudgetBytes(pressure));
        }
    }

    private void TrimViewportBitmapLruLocked(long byteBudget)
    {
        byteBudget = Math.Max(1, byteBudget);
        if (_viewportBitmapLru.Count <= MaxViewportBitmapLru
            && (_viewportBitmapLruBytes <= byteBudget || _viewportBitmapLru.Count <= 1))
        {
            return;
        }


        var orderedKeys = _viewportBitmapLru
            .OrderBy(kv => kv.Value.Utc)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in orderedKeys)
        {
            if (_viewportBitmapLru.Count <= MaxViewportBitmapLru
                && (_viewportBitmapLruBytes <= byteBudget || _viewportBitmapLru.Count <= 1))
            {
                break;
            }

            if (_viewportBitmapLru.Remove(key, out var oldest))
            {
                _viewportBitmapLruBytes = Math.Max(0, _viewportBitmapLruBytes - oldest.EstimatedBytes);
            }
        }
    }

    private void ClearViewportBitmapLru()
    {
        try
        {
            lock (_viewportBitmapLruGate)
            {
                _viewportBitmapLru.Clear();
                _viewportBitmapLruBytes = 0;
            }
        }
        catch { }
    }

    private static Border CreatePageContainer(string pageUrl, double initialWidth)
    {
        double width = (initialWidth > 10 && !double.IsNaN(initialWidth)) ? initialWidth : 800;


        double height = width * ReaderPageVirtualizer.DefaultAspect;
        var container = new Border
        {
            Tag = new ReaderPageVisualInfo(pageUrl),
            Width = width,
            Height = height,
            Margin = new Thickness(0, 0, 0, 4),
            BorderThickness = new Thickness(0),

            ClipToBounds = false,
        };
        container.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");

        container.Child = CreateLoadingPlaceholder(width, "Waiting…");
        return container;
    }


    private static List<ChapterItem> SortChaptersNewestFirst(IReadOnlyList<ChapterItem> chapters)
    {
        if (chapters.Count <= 1)
        {
            return chapters.ToList();
        }

        return chapters
            .OrderByDescending(ch => ReadingResumeHelper.ScoreChapter(ch.Id, ch.Name))
            .ThenByDescending(ch => ch.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void SetReaderChapterMeta(ChapterItem chapter)
    {
        var score = ReadingResumeHelper.ScoreChapter(chapter.Id, chapter.Name);
        var number = ReadingResumeHelper.FormatChapterNumber(score);
        if (!string.IsNullOrEmpty(number))
        {
            ReaderMetaText.Text = $"Ch {number}";
            ScheduleReaderMetaFit();
            return;
        }

        var position = Math.Max(1, _readableChapters.Count - _currentChapterIndex);
        ReaderMetaText.Text = $"Ch {position} / {_readableChapters.Count}";
        ScheduleReaderMetaFit();
    }

    private void OnTopBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ScheduleReaderMetaFit();
    }

    private void OnReaderChromeHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || ReaderStatusText is null || e.NewSize.Width <= 1)
            return;

        // Margin 24, padding 24, and the border sit outside the status text.
        var max = Math.Max(160, e.NewSize.Width - 50);
        if (double.IsNaN(ReaderStatusText.MaxWidth) || Math.Abs(ReaderStatusText.MaxWidth - max) > 0.5)
            ReaderStatusText.MaxWidth = max;
    }

    private void ScheduleReaderMetaFit()
    {
        if (_readerMetaFitQueued || _isWindowClosed)
            return;

        _readerMetaFitQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _readerMetaFitQueued = false;
            if (_isWindowClosed)
                return;

            FitReaderMetaToToolbar();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // Keep a readable chapter title. The meta line is the only other flexible
    // toolbar slot, and an unbounded diagnostics string otherwise collapses the title.
    private void FitReaderMetaToToolbar()
    {
        if (ReaderMetaText is null || ChapterTitleText is null || TopBar is null)
            return;

        if (ReaderMetaText.Visibility != Visibility.Visible || TopBar.ActualWidth <= 1)
            return;

        if (ReaderMetaText.ActualWidth <= 0 || ChapterTitleText.ActualWidth <= 0)
            return;

        const double titleFloor = 160;
        const double metaFloor = 72;
        var fixedChrome = TopBar.ActualWidth - ChapterTitleText.ActualWidth - ReaderMetaText.ActualWidth;
        if (fixedChrome < 0)
            return;

        var metaMax = Math.Max(metaFloor, TopBar.ActualWidth - fixedChrome - titleFloor);
        if (double.IsNaN(ReaderMetaText.MaxWidth) || Math.Abs(ReaderMetaText.MaxWidth - metaMax) > 0.5)
            ReaderMetaText.MaxWidth = metaMax;
    }

    private const long ReaderFallbackMaxDecodedPixels = 48_000_000;

    private static bool ReaderFallbackExceedsMaxDecodedPixels(int width, int height) =>
        width <= 0 || height <= 0 || (long)width * height > ReaderFallbackMaxDecodedPixels;

    private static int ClampFallbackDecodeWidthToPixelBudget(string normalizedPageUrl, int snappedWidth)
    {
        try
        {
            string? localPath = null;
            if (Uri.TryCreate(normalizedPageUrl, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                localPath = uri.LocalPath;
            }

            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            {
                return snappedWidth;
            }

            if (!Services.ImageCacheService.TryGetSourceDimensions(localPath, out var srcW, out var srcH)
                || srcW <= 0 || srcH <= 0)
            {
                return snappedWidth;
            }

            var width = Math.Min(snappedWidth, srcW);
            while (width > 256)
            {
                var height = (int)Math.Ceiling(width * (srcH / (double)srcW));
                if (!ReaderFallbackExceedsMaxDecodedPixels(width, height))
                {
                    break;
                }

                width /= 2;
            }

            return Math.Max(256, width);
        }
        catch
        {
            return snappedWidth;
        }
    }

    private async Task<bool> HydratePageContainerAsync(Border container, string pageUrl, int decodePixelWidth, CancellationToken ct)
    {
        var hydrationAcquired = false;
        var hydrationGateAcquired = false;
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isWindowClosed || ct.IsCancellationRequested || !_activePageContainers.Contains(container))
                {
                    return;
                }

                if (container.Tag is not ReaderPageVisualInfo info || info.IsHydrating)
                {
                    return;
                }

                info.IsHydrating = true;
                hydrationAcquired = true;
                SetLoadingPlaceholderStatus(container, "Downloading…");
            }, DispatcherPriority.Normal);

            if (!hydrationAcquired)
            {
                return false;
            }

            await _pageHydrationGate.WaitAsync(ct).ConfigureAwait(false);
            hydrationGateAcquired = true;

            using var decodeMetric = PerfTelemetry.Track("reader.image.decode.ms");
            BitmapSource? bitmap = null;


            var viewportCacheWidth = Services.ImageCacheService.SnapDecodePixelWidth(decodePixelWidth);
            if (TryGetViewportBitmap(pageUrl, viewportCacheWidth, out var cachedBmp) && cachedBmp is not null)
            {
                bitmap = cachedBmp;
            }


            for (var attempt = 0; bitmap is null && attempt < MaxPageImageLoadAttempts; attempt++)
            {
                if (ct.IsCancellationRequested)
                {
                    return false;
                }

                if (attempt > 0)
                {
                    var delayMs = PageImageRetryDelayMs * attempt;
                    try
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!_isWindowClosed && _activePageContainers.Contains(container))
                            {
                                SetLoadingPlaceholderStatus(container, $"Retry {attempt + 1}/{MaxPageImageLoadAttempts}…");
                            }
                        }, DispatcherPriority.Background);
                        await Task.Delay(delayMs, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                }

                bitmap = await Services.ImageCacheService.Instance.GetBitmapAsync(pageUrl, decodePixelWidth, _site, ct, callerOwnsRetry: true);
                if (bitmap is not null)
                {
                    PutViewportBitmap(pageUrl, viewportCacheWidth, bitmap);
                    break;
                }
            }

            if (ct.IsCancellationRequested) return false;

            if (bitmap == null && !IsRemoteHttpPageUrl(pageUrl))
            {
                for (var attempt = 0; attempt < 2 && bitmap is null; attempt++)
                {
                    if (attempt > 0)
                    {
                        try
                        {
                            await Task.Delay(PageImageRetryDelayMs, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            return false;
                        }
                    }

                    try
                    {
                        if (!TryNormalizePageUrl(pageUrl, out var normalizedPageUrl))
                        {
                            continue;
                        }

                        var fallbackWidth = Services.ImageCacheService.SnapDecodePixelWidth(decodePixelWidth);
                        fallbackWidth = ClampFallbackDecodeWidthToPixelBudget(normalizedPageUrl, fallbackWidth);
                        var fallback = new BitmapImage();
                        fallback.BeginInit();
                        fallback.UriSource = new Uri(normalizedPageUrl, UriKind.Absolute);
                        fallback.DecodePixelWidth = fallbackWidth;
                        fallback.CacheOption = BitmapCacheOption.OnLoad;
                        fallback.EndInit();
                        fallback.Freeze();
                        bitmap = fallback;
                    }
                    catch
                    {
                    }
                }

                if (bitmap is null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_isWindowClosed || ct.IsCancellationRequested || !_activePageContainers.Contains(container))
                        {
                            return;
                        }

                        MarkContainerFailed(container);
                    }, DispatcherPriority.Normal);
                    return false;
                }
            }

            var loaded = true;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_isWindowClosed || ct.IsCancellationRequested || !_activePageContainers.Contains(container))
                {
                    loaded = false;
                    return;
                }

                if (bitmap == null)
                {
                    MarkContainerFailed(container);
                    loaded = false;
                    return;
                }

                double visualWidth = 0;
                if (_zoomController != null && _zoomController.HasValidViewport())
                {
                    visualWidth = _zoomController.GetCurrentLayout().VisualReaderWidth;
                }
                else if (ReaderScrollViewer.ViewportWidth > 0)
                {
                    visualWidth = Math.Max(420, ReaderScrollViewer.ViewportWidth - 20);
                }

                if (visualWidth < 10)
                {
                    if (container.Width > 10 && double.IsFinite(container.Width))
                    {
                        visualWidth = container.Width;
                    }
                    else if (PagesPanel is not null && PagesPanel.Width > 10 && double.IsFinite(PagesPanel.Width))
                    {
                        visualWidth = PagesPanel.Width;
                    }
                    else
                    {
                        visualWidth = 800;
                    }
                }

                if (container.Visibility != Visibility.Visible)
                {
                    if (bitmap is System.Windows.Media.Imaging.BitmapSource bs
                        && container.Tag is ReaderPageVisualInfo hiddenInfo)
                    {
                        var measuredH = visualWidth * bs.PixelHeight / (double)Math.Max(1, bs.PixelWidth);
                        hiddenInfo.LastHeight = measuredH;
                        hiddenInfo.HasDecodedContent = true;
                        hiddenInfo.AspectRatio = bs.PixelHeight / (double)Math.Max(1, bs.PixelWidth);
                        NoteDecodePixelWidth(hiddenInfo, bs.PixelWidth, decodePixelWidth, hiddenInfo.PageUrl);
                        container.Height = measuredH;
                        container.ClipToBounds = true;
                        NotifyStripHeightFromContainer(container, measuredH, hiddenInfo.AspectRatio);
                    }

                    loaded = true;
                    return;
                }

                var skipFade = ShouldAttachHydratedImageWithoutFade(container);
                var image = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = skipFade ? 1 : 0,
                };

                container.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");
                container.BorderThickness = new Thickness(0);
                container.Cursor = null;
                container.Child = image;
                if (container.Tag is ReaderPageVisualInfo decodedInfo)
                {
                    decodedInfo.HasDecodedContent = true;
                    if (bitmap is System.Windows.Media.Imaging.BitmapSource bs2)
                    {
                        NoteDecodePixelWidth(decodedInfo, bs2.PixelWidth, decodePixelWidth, decodedInfo.PageUrl);
                        decodedInfo.AspectRatio = bs2.PixelHeight / (double)Math.Max(1, bs2.PixelWidth);
                    }
                }

                ApplyZoomedImageDimensions(container, image, visualWidth);
                SyncPageContainerHeightFromBitmap(container, image, visualWidth);

                if (!skipFade)
                {
                    var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    };

                    image.BeginAnimation(OpacityProperty, fadeIn);
                }

                try { _ambientBackdrop?.NotifyPagesChanged(); } catch { }
            }, DispatcherPriority.Normal);

            return loaded;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", $"HydratePageContainerAsync failed url={pageUrl}.", ex);
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isWindowClosed || ct.IsCancellationRequested || !_activePageContainers.Contains(container))
                    {
                        return;
                    }

                    MarkContainerFailed(container);
                }, DispatcherPriority.Normal);
            }
            catch (Exception uiEx)
            {
                AppLogger.Error("reader", "HydratePageContainerAsync failure UI update failed.", uiEx);
            }
            return false;
        }
        finally
        {
            if (hydrationGateAcquired)
            {
                _pageHydrationGate.Release();
            }

            if (hydrationAcquired)
            {
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (container.Tag is ReaderPageVisualInfo info)
                        {
                            info.IsHydrating = false;
                        }
                    }, DispatcherPriority.Normal);
                }
                catch
                {

                }
            }
        }
    }

    private bool ShouldAttachHydratedImageWithoutFade(Border container)
    {
        try
        {
            var fastScroll = false;
            try { fastScroll = ReaderScrollViewer is not null && SmoothScroll.IsAnimating(ReaderScrollViewer); } catch { }
            if (!fastScroll)
            {
                fastScroll = (DateTime.UtcNow - _lastWheelDirectionUtc).TotalMilliseconds is >= 0 and <= 350;
            }

            return fastScroll && IsContainerInViewportByModel(container);
        }
        catch
        {
            return false;
        }
    }

    private bool IsContainerInViewportByModel(Border container)
    {
        try
        {
            if (ReaderScrollViewer is null)
            {
                return false;
            }

            var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
            var scrollOff = GetReaderScrollVisibleOffset();
            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {
                var model = _pageVirtualizer.Model;
                var hint = ReaderPageVirtualizer.GetStripIndex(container);
                var index = hint;
                if (container.Tag is ReaderPageVisualInfo info)
                {
                    index = model.FindPageIndexByUrl(info.PageUrl, hint >= 0 ? hint : info.StripIndex);
                }

                if (index < 0 || index >= model.Count)
                {
                    return false;
                }

                var top = model.GetTop(index);
                var bottom = model.GetBottom(index);
                return bottom > scrollOff && top < scrollOff + viewport;
            }

            var topY = container.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
            var height = container.ActualHeight > 0 ? container.ActualHeight : 600;
            return topY + height > 0 && topY < viewport;
        }
        catch
        {
            return false;
        }
    }

    private async Task<ChapterContent> ResolveChapterContentAsync(ChapterItem chapter, CancellationToken ct)
    {
        if (OfflineChapterService.Instance.TryGetChapterContent(_site, _details.Id, chapter.Id, out var offlineContent))
        {
            var root = ProjectPaths.ResolveRepoRoot();
            var resolvedUrls = new List<string>(offlineContent.PageUrls.Count);
            foreach (var page in offlineContent.PageUrls)
            {
                if (ChapterPageUriResolver.TryResolve(root, page, out var resolvedUri))
                {
                    resolvedUrls.Add(resolvedUri);
                }
            }

            if (resolvedUrls.Count == 0)
            {

                if (OfflineSessionPolicy.CanScrapeOnline)
                {
                    AppLogger.Warn(
                        "reader.offline",
                        $"Offline chapter {_details.Id}/{chapter.Id} had 0 resolvable pages; falling back to network.");
                    return await _scraperService.GetChapterContentAsync(
                        _site, _details.Id, chapter.Id, forceRefresh: false, cancellationToken: ct);
                }

                AppLogger.Warn(
                    "reader.offline",
                    $"Offline chapter {_details.Id}/{chapter.Id} had 0 resolvable pages and network is unavailable.");
                return new ChapterContent
                {
                    MangaId = offlineContent.MangaId ?? _details.Id,
                    ChapterId = offlineContent.ChapterId ?? chapter.Id,
                    PageUrls = Array.Empty<string>(),
                    Outcome = ChapterFetchOutcome.Failed,
                    OfflineMissingPageCount = offlineContent.PageUrls?.Count ?? 0,
                };
            }

            var missingOfflinePages = Math.Max(0, offlineContent.PageUrls.Count - resolvedUrls.Count);
            if (missingOfflinePages > 0)
            {
                AppLogger.Warn(
                    "reader.offline",
                    $"Offline chapter {_details.Id}/{chapter.Id} resolved {resolvedUrls.Count}/{offlineContent.PageUrls.Count} pages; missing files will be skipped.");


                if (OfflineSessionPolicy.CanScrapeOnline &&
                    resolvedUrls.Count < Math.Max(1, offlineContent.PageUrls.Count / 2))
                {
                    AppLogger.Warn(
                        "reader.offline",
                        $"Offline chapter incomplete ({resolvedUrls.Count}/{offlineContent.PageUrls.Count}); falling back to network.");
                    return await _scraperService.GetChapterContentAsync(
                        _site, _details.Id, chapter.Id, forceRefresh: false, cancellationToken: ct);
                }
            }

            return new ChapterContent
            {
                MangaId = offlineContent.MangaId,
                ChapterId = offlineContent.ChapterId,
                PageUrls = resolvedUrls,
                OfflineMissingPageCount = missingOfflinePages,
            };
        }

        return await _scraperService.GetChapterContentAsync(_site, _details.Id, chapter.Id, forceRefresh: false, cancellationToken: ct);
    }

    private static bool TryNormalizePageUrl(string? rawUrl, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return false;
        }

        if (ChapterPageUriResolver.TryResolve(ProjectPaths.ResolveRepoRoot(), rawUrl, out normalizedUrl))
        {
            return true;
        }

        return false;
    }

    private static bool IsRemoteHttpPageUrl(string pageUrl)
    {
        return Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private void MarkContainerFailed(Border container)
    {
        container.Height = 80;
        container.BorderThickness = new Thickness(1);
        container.Cursor = Cursors.Hand;
        container.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
        container.SetResourceReference(Border.BorderBrushProperty, "ThemeStatusErrorBrush");
        if (container.Child is Image failedImage)
        {
            failedImage.BeginAnimation(OpacityProperty, null);
            failedImage.Source = null;
        }

        TextBlock? failedText = null;
        if (container.Child is TextBlock tb)
        {
            tb.Text = "Tap to retry";
            tb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            failedText = tb;
        }
        else
        {
            failedText = new TextBlock
            {
                Text = "Tap to retry",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11,
            };
            failedText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            container.Child = failedText;
        }


        container.PreviewMouseLeftButtonDown -= OnPageContainerRetryClicked;
        container.PreviewMouseLeftButtonDown += OnPageContainerRetryClicked;
    }

    private void OnPageContainerRetryClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border container) return;
        container.PreviewMouseLeftButtonDown -= OnPageContainerRetryClicked;
        if (_isWindowClosed || !_activePageContainers.Contains(container)) return;
        var info = container.Tag as ReaderPageVisualInfo;
        if (info != null)
        {
            info.IsHydrating = false;
            container.Height = double.NaN;
            container.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");
            container.BorderThickness = new Thickness(0);
            var placeholderWidth = container.Width > 10 && !double.IsNaN(container.Width) ? container.Width : 800;
            container.Child = CreateLoadingPlaceholder(placeholderWidth, "Retrying…");
            int dw = GetReaderDecodePixelWidth();
            _ = HydratePageContainerAsync(container, info.PageUrl, dw, _hydrationCts?.Token ?? CancellationToken.None);
        }
    }


    private void UpdateNavigationState()
    {
        if (!CanTouchUi)
        {
            return;
        }

        try
        {


            var hasPrev = _currentChapterIndex < _readableChapters.Count - 1;
            var hasNext = _currentChapterIndex > 0;

            if (TopPrevButton != null) TopPrevButton.IsEnabled = hasPrev;
            if (TopNextButton != null) TopNextButton.IsEnabled = hasNext;
            try { UpdateContinueCtaBreatheState(); } catch { }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "UpdateNavigationState failed.", ex);
        }
    }

    private async Task NavigateChapterAsync(int step)
    {
        if (_isWindowClosed || step == 0 || _readableChapters.Count == 0)
        {
            return;
        }

        // A chapter fetch holds _chapterNavLock and has already cleared the
        // page strip. Cancelling that fetch and then rejecting the step leaves
        // the window on a blank chapter. Abort an in-flight fetch only when
        // this step still lands on a chapter.
        var loadInProgress = _chapterNavLock.CurrentCount == 0;
        if (loadInProgress)
        {
            var projectedIndex = _currentChapterIndex + step;
            if (projectedIndex < 0 || projectedIndex >= _readableChapters.Count)
            {
                UpdateNavigationState();
                return;
            }

            try { _loadCts?.Cancel(); } catch { }
            try { _earlyChapterContentCts?.Cancel(); } catch { }
        }

        await _chapterNavLock.WaitAsync();
        try
        {
            if (_isWindowClosed)
            {
                return;
            }

            if (!_isChapterLoading)
            {
                PersistReadingProgress(force: true);
                try { ReadingProgressService.Instance.Flush(); } catch { }
            }

            var nextIndex = _currentChapterIndex + step;
            if (nextIndex < 0 || nextIndex >= _readableChapters.Count)
            {
                UpdateNavigationState();
                return;
            }

            if (!loadInProgress)
            {
                try { _loadCts?.Cancel(); } catch { }
                try { _earlyChapterContentCts?.Cancel(); } catch { }
            }

            try { ResetChapterEndAdvanceState(); } catch { }

            _chapterTransitionDirection = step > 0 ? 1 : step < 0 ? -1 : 0;
            _currentChapterIndex = nextIndex;
            UpdateNavigationState();

            await LoadCurrentChapterCoreAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "NavigateChapterAsync failed.", ex);
            RecoverFromChapterOperationError("NavigateChapterAsync");
            if (CanTouchUi)
            {
                try { ReaderStatusText.Text = "Chapter navigation failed."; } catch { }
            }
        }
        finally
        {
            try { _chapterNavLock.Release(); } catch { }
        }
    }

    private async void OnPrevChapterClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await NavigateChapterAsync(+1);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnPrevChapterClick failed.", ex);
            RecoverFromChapterOperationError("OnPrevChapterClick");
            if (CanTouchUi)
            {
                try { ReaderStatusText.Text = "Navigation failed."; } catch { }
            }
        }
    }

    private async void OnNextChapterClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await NavigateChapterAsync(-1);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnNextChapterClick failed.", ex);
            RecoverFromChapterOperationError("OnNextChapterClick");
            if (CanTouchUi)
            {
                try { ReaderStatusText.Text = "Navigation failed."; } catch { }
            }
        }
    }

    private void SetReaderChapterTitleText(string? chapterName)
    {
        if (ChapterTitleText is null) return;

        var seriesTitle = _details?.Title?.Trim();
        var chap = chapterName?.Trim();

        if (!string.IsNullOrWhiteSpace(seriesTitle) && !string.IsNullOrWhiteSpace(chap))
        {
            if (chap.StartsWith(seriesTitle, StringComparison.OrdinalIgnoreCase))
            {
                ChapterTitleText.Text = chap;
            }
            else
            {
                ChapterTitleText.Text = $"{seriesTitle} — {chap}";
            }
        }
        else if (!string.IsNullOrWhiteSpace(chap))
        {
            ChapterTitleText.Text = chap;
        }
        else
        {
            ChapterTitleText.Text = seriesTitle ?? string.Empty;
        }
    }

    private void OnGoHomeClick(object sender, RoutedEventArgs e)
    {
        ReturnToDashboardRequested = true;
        Close();
    }


    private void OnZoomLevelEditorPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox editor || editor.IsKeyboardFocusWithin)
        {
            return;
        }

        e.Handled = true;
        editor.Focus();
        editor.SelectAll();
    }

    private void OnZoomLevelEditorGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox editor)
        {
            return;
        }

        _zoomController?.BeginZoomEditor();
        editor.SelectAll();
    }

    private void OnZoomLevelEditorLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SafeZoomAction(() => _zoomController?.CommitZoomEditor());
    }

    private void OnZoomLevelEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            SafeZoomAction(() => _zoomController?.CancelZoomEditor());
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void ApplyZoomToPages()
    {


        if (_zoomController != null)
        {
            try
            {
                var layout = _zoomController.GetCurrentLayout();
                var w = layout.VisualReaderWidth;
                if (w > 10)
                {
                    if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
                    {
                        var preWidth = 0.0;
                        foreach (var kv in _pageContainerByUrl)
                        {
                            var child = kv.Value;
                            if (child.Tag is string tag && (tag == "PullDownIndicator" || tag == "ChapterSeparator")) continue;
                            preWidth = child.ActualWidth > 1
                                ? child.ActualWidth
                                : (double.IsFinite(child.Width) && child.Width > 1 ? child.Width : 0);
                            if (preWidth > 1)
                            {
                                break;
                            }
                        }

                        foreach (var kv in _pageContainerByUrl)
                        {
                            var child = kv.Value;
                            if (child.Tag is string tag2 && (tag2 == "PullDownIndicator" || tag2 == "ChapterSeparator")) continue;
                            child.Width = w;
                            if (child.Child is Image image)
                            {
                                ApplyZoomedImageDimensions(child, image, w);
                            }
                        }

                        var ratio = preWidth > 1 ? w / preWidth : 1.0;
                        SyncStripHeightsAfterZoom(preWidth, w, ratio);
                        return;
                    }

                    foreach (var kv in _pageContainerByUrl)
                    {
                        var child = kv.Value;
                        if (child.Tag is string t && (t == "PullDownIndicator" || t == "ChapterSeparator")) continue;
                        var priorWidth = child.ActualWidth > 1
                            ? child.ActualWidth
                            : (double.IsFinite(child.Width) && child.Width > 1 ? child.Width : 0);
                        child.Width = w;
                        if (child.Child is Image image)
                        {
                            ApplyZoomedImageDimensions(child, image, w);
                            if (child.Tag is ReaderPageVisualInfo imgInfo && child.Height > 0)
                            {
                                imgInfo.LastHeight = child.Height;
                            }
                        }
                        else if (child.Child is not Image)
                        {
                            if (child.Height == 80)
                            {
                                continue;
                            }

                            if (child.Tag is ReaderPageVisualInfo info && info.LastHeight > 0 && priorWidth > 1)
                            {
                                info.LastHeight = info.LastHeight * (w / priorWidth);
                                child.Height = info.LastHeight;
                            }
                            else if (priorWidth > 1 && child.Height > 0 && double.IsFinite(child.Height))
                            {
                                child.Height = child.Height * (w / priorWidth);
                                if (child.Tag is ReaderPageVisualInfo info2)
                                {
                                    info2.LastHeight = child.Height;
                                }
                            }
                            else if (child.Height != 80)
                            {
                                child.Height = w * ReaderPageVirtualizer.DefaultAspect;
                            }
                        }
                    }

                    return;
                }
            }
            catch { }
        }

        if (ReaderScrollViewer.ViewportWidth <= 0) return;
        var baseWidth = Math.Max(420, ReaderScrollViewer.ViewportWidth - 20);

        foreach (var kv in _pageContainerByUrl)
        {
            var child = kv.Value;
            if (child.Tag is string t && (t == "PullDownIndicator" || t == "ChapterSeparator")) continue;
            child.Width = baseWidth;
            if (child.Child is Image image)
            {
                ApplyZoomedImageDimensions(child, image, baseWidth);
            }
        }
    }

    private static void ApplyZoomedImageDimensions(Border container, Image image, double visualReaderWidth)
    {
        if (visualReaderWidth < 10 || !double.IsFinite(visualReaderWidth))
        {
            return;
        }

        image.Stretch = Stretch.Uniform;
        image.Width = visualReaderWidth;
        image.HorizontalAlignment = HorizontalAlignment.Stretch;
        image.VerticalAlignment = VerticalAlignment.Top;

        if (image.Source is BitmapSource bitmap && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
        {
            var height = visualReaderWidth * bitmap.PixelHeight / (double)bitmap.PixelWidth;
            if (!double.IsFinite(height) || height < 1)
            {
                return;
            }

            image.Height = height;
            container.Width = visualReaderWidth;
            container.Height = height;

            container.ClipToBounds = true;

            if (container.Tag is ReaderPageVisualInfo info)
            {
                info.LastHeight = height;
                info.AspectRatio = bitmap.PixelHeight / (double)bitmap.PixelWidth;
            }
        }
    }


    private void SyncPageContainerHeightFromBitmap(Border container, Image image, double visualReaderWidth)
    {
        if (container.Tag is not ReaderPageVisualInfo info)
        {
            return;
        }

        double height = double.NaN;
        if (image.Source is BitmapSource bitmap && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0
            && visualReaderWidth > 10)
        {
            height = visualReaderWidth * bitmap.PixelHeight / (double)bitmap.PixelWidth;
        }
        else if (container.ActualHeight > 1)
        {
            height = container.ActualHeight;
        }
        else if (double.IsFinite(container.Height) && container.Height > 1)
        {
            height = container.Height;
        }

        if (!double.IsFinite(height) || height < 1)
        {
            return;
        }

        info.LastHeight = height;
        info.HasDecodedContent = true;
        if (image.Source is BitmapSource bs && bs.PixelWidth > 0)
        {
            info.AspectRatio = bs.PixelHeight / (double)bs.PixelWidth;
        }

        NotifyStripHeightFromContainer(container, height, info.AspectRatio);
        try
        {
            var idx = ReaderPageVirtualizer.GetStripIndex(container);
            if (_pageVirtualizer is not null && !string.IsNullOrWhiteSpace(info.PageUrl))
            {
                idx = _pageVirtualizer.Model.FindPageIndexByUrl(info.PageUrl, idx >= 0 ? idx : info.StripIndex);
            }
            else if (idx < 0)
            {
                idx = info.StripIndex;
            }

            if (idx >= 0 && _pageVirtualizer is not null && idx < _pageVirtualizer.Model.Count)
            {
                var stripItem = _pageVirtualizer.Model[idx];
                stripItem.HasDecodedContent = true;
                if (info.AspectRatio is > 0)
                {
                    stripItem.AspectRatio = info.AspectRatio;
                }
            }
        }
        catch { }


        try
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isWindowClosed || !_activePageContainers.Contains(container))
                {
                    return;
                }

                if (container.Child is not Image liveImg || liveImg.Source is not BitmapSource liveBs
                    || liveBs.PixelWidth <= 0)
                {
                    return;
                }

                var w = container.ActualWidth > 10
                    ? container.ActualWidth
                    : (double.IsFinite(container.Width) && container.Width > 10 ? container.Width : visualReaderWidth);
                if (w < 10)
                {
                    return;
                }

                var expected = w * liveBs.PixelHeight / (double)liveBs.PixelWidth;
                var current = double.IsFinite(container.Height) && container.Height > 0
                    ? container.Height
                    : container.ActualHeight;
                if (!double.IsFinite(expected) || expected < 1)
                {
                    return;
                }


                if (!double.IsFinite(current) || current < expected * 0.98)
                {
                    ApplyZoomedImageDimensions(container, liveImg, w);
                    if (container.Tag is ReaderPageVisualInfo lateInfo)
                    {
                        lateInfo.LastHeight = expected;
                        NotifyStripHeightFromContainer(container, expected, lateInfo.AspectRatio);
                    }
                }
            });
        }
        catch { }
    }

    private static double ResolvePageItemHeight(UIElement child, ReaderPageVisualInfo? info = null)
    {
        if (child is FrameworkElement fe)
        {
            if (fe.ActualHeight > 0 && !double.IsNaN(fe.ActualHeight) && !double.IsInfinity(fe.ActualHeight))
                return fe.ActualHeight;

            if (fe.RenderSize.Height > 0 && !double.IsNaN(fe.RenderSize.Height) && !double.IsInfinity(fe.RenderSize.Height))
                return fe.RenderSize.Height;

            if (fe is Border { Height: > 0 and var explicitHeight }
                && !double.IsNaN(explicitHeight) && !double.IsInfinity(explicitHeight))
                return explicitHeight;

            if (fe.DesiredSize.Height > 0
                && !double.IsNaN(fe.DesiredSize.Height)
                && !double.IsInfinity(fe.DesiredSize.Height))
                return fe.DesiredSize.Height;
        }

        if (info?.LastHeight > 0)
            return info.LastHeight;

        return 480;
    }


    private void OnZoomInClick(object sender, RoutedEventArgs e)
        => SafeZoomAction(() => _zoomController?.StepZoom(ReaderZoomController.StepSize));

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
        => SafeZoomAction(() => _zoomController?.StepZoom(-ReaderZoomController.StepSize));

    private void OnZoomPresetFitWidthClick(object sender, RoutedEventArgs e)
        => SafeZoomAction(() => _zoomController?.ApplyPreset(ReaderZoomPreset.FitWidth));

    private void OnZoomPresetComfortableClick(object sender, RoutedEventArgs e)
        => SafeZoomAction(() => _zoomController?.ApplyPreset(ReaderZoomPreset.Comfortable));

    private void OnZoomPresetCompactClick(object sender, RoutedEventArgs e)
        => SafeZoomAction(() => _zoomController?.ApplyPreset(ReaderZoomPreset.Compact));

    private void OnZoomPresetFullFocusClick(object sender, RoutedEventArgs e)
        => SafeZoomAction(() => _zoomController?.ApplyPreset(ReaderZoomPreset.FullFocus));


    private void OnZoomPresetsButtonClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button presetsButton || presetsButton.ContextMenu is null)
            {
                return;
            }

            presetsButton.ContextMenu.PlacementTarget = presetsButton;
            presetsButton.ContextMenu.Placement = PlacementMode.Bottom;
            presetsButton.ContextMenu.IsOpen = true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.zoom", $"Opening zoom presets menu failed: {ex.Message}");
        }
    }

    private void SafeZoomAction(Action action)
    {
        if (_isWindowClosed)
        {
            return;
        }

        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "Zoom action failed.", ex);
        }
    }

    private void ApplyZoomScrollCompensation()
    {
        if (PagesPanel == null || ReaderScrollViewer == null)
            return;

        var anchorUrl = _zoomAnchorPageUrl;
        var anchorTopRelative = _zoomAnchorRelativeTop;
        var stripIndex = _zoomAnchorStripIndex;
        var pageFraction = _zoomAnchorPageFraction;
        var viewportY = _zoomAnchorViewportY;
        var preWidth = _zoomPrePageWidth;
        var preFocusContentY = _zoomAnchorContentFocusY;

        _zoomAnchorPageUrl = null;
        _zoomAnchorRelativeTop = 0;
        _zoomAnchorStripIndex = -1;
        _zoomAnchorPageFraction = 0;
        _zoomAnchorViewportY = 0;
        _zoomPrePageWidth = 0;
        _zoomAnchorContentFocusY = double.NaN;

        try
        {
            var newWidth = PagesPanel.Width > 10 && double.IsFinite(PagesPanel.Width)
                ? PagesPanel.Width
                : (_zoomController?.GetCurrentLayout().VisualReaderWidth ?? 0);
            var ratio = (preWidth > 10 && newWidth > 10) ? (newWidth / preWidth) : 1.0;
            if (!double.IsFinite(ratio) || ratio <= 0)
            {
                ratio = 1.0;
            }


            SyncStripHeightsAfterZoom(preWidth, newWidth, ratio);

            var focusViewportY = viewportY > 1 ? viewportY : ResolveResumeFocusViewportY(ReaderScrollViewer.ViewportHeight);
            if (!double.IsFinite(focusViewportY) || focusViewportY < 1)
            {
                focusViewportY = 200;
            }

            double desiredScroll = double.NaN;


            if (double.IsFinite(preFocusContentY) && preFocusContentY >= 0 && Math.Abs(ratio - 1.0) > 0.001)
            {
                desiredScroll = (preFocusContentY * ratio) - focusViewportY;
            }


            if (_usePageVirtualization
                && _pageVirtualizer is not null
                && stripIndex >= 0
                && stripIndex < _pageVirtualizer.Model.Count
                && _pageVirtualizer.Model[stripIndex].Kind == ReaderStripKind.Page)
            {
                var model = _pageVirtualizer.Model;
                var top = model.GetTop(stripIndex);
                var h = Math.Max(1.0, model[stripIndex].Height);
                var focusContentY = top + Math.Clamp(pageFraction, 0.0, 1.0) * h;
                var fractionScroll = focusContentY - focusViewportY;
                if (double.IsFinite(fractionScroll))
                {


                    if (!double.IsFinite(desiredScroll)
                        || Math.Abs(fractionScroll - desiredScroll) < Math.Max(120.0, ReaderScrollViewer.ViewportHeight * 0.35))
                    {
                        desiredScroll = fractionScroll;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(anchorUrl) && double.IsFinite(anchorTopRelative))
            {
                Border? anchorBorder = null;
                if (_pageContainerByUrl.TryGetValue(anchorUrl, out var mapped))
                {
                    anchorBorder = mapped;
                }
                else
                {
                    anchorBorder = PagesPanel.Items.OfType<Border>()
                        .FirstOrDefault(bb => (bb.Tag as ReaderPageVisualInfo)?.PageUrl == anchorUrl);
                }

                if (anchorBorder is not null)
                {

                    double pageH = double.IsFinite(anchorBorder.Height) && anchorBorder.Height > 1
                        ? anchorBorder.Height
                        : (anchorBorder.ActualHeight > 1
                            ? anchorBorder.ActualHeight
                            : (anchorBorder.Tag is ReaderPageVisualInfo inf && inf.LastHeight > 0 ? inf.LastHeight : 0));
                    if (pageH > 1 && double.IsFinite(pageFraction) && Math.Abs(ratio - 1.0) > 0.001)
                    {


                        var oldPageH = pageH / ratio;
                        if (!double.IsFinite(oldPageH) || oldPageH < 1)
                        {
                            oldPageH = pageH;
                        }

                        var oldContentTop = preFocusContentY - Math.Clamp(pageFraction, 0.0, 1.0) * oldPageH;
                        if (!double.IsFinite(oldContentTop))
                        {
                            desiredScroll = ResolveAnchorScrollByModel(
                                anchorUrl, anchorTopRelative, desiredScroll);
                        }
                        else
                        {
                            var newContentTop = oldContentTop * ratio;
                            var focusContentY = newContentTop + Math.Clamp(pageFraction, 0.0, 1.0) * pageH;
                            desiredScroll = focusContentY - focusViewportY;
                        }
                    }
                    else
                    {
                        desiredScroll = ResolveAnchorScrollByModel(
                            anchorUrl, anchorTopRelative, desiredScroll);
                    }
                }
            }

            if (!double.IsFinite(desiredScroll))
            {
                return;
            }

            RestoreScrollAfterZoom(desiredScroll);


            _zoomScrollGuardUntilUtc = DateTime.UtcNow.AddMilliseconds(500);
            _pendingZoomRestoreScroll = desiredScroll;
            var zoomGen = Interlocked.Increment(ref _zoomRestoreGeneration);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isWindowClosed || zoomGen != _zoomRestoreGeneration || !double.IsFinite(_pendingZoomRestoreScroll))
                {
                    return;
                }

                RestoreScrollAfterZoom(_pendingZoomRestoreScroll);
            }), DispatcherPriority.Loaded);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isWindowClosed || zoomGen != _zoomRestoreGeneration)
                {
                    return;
                }

                if (double.IsFinite(_pendingZoomRestoreScroll))
                {
                    RestoreScrollAfterZoom(_pendingZoomRestoreScroll);
                }

                if (zoomGen == _zoomRestoreGeneration)
                {
                    _pendingZoomRestoreScroll = double.NaN;
                }
            }), DispatcherPriority.ContextIdle);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.zoom", "ApplyZoomScrollCompensation failed.", ex);
        }
    }

    private double ResolveAnchorScrollByModel(string? anchorUrl, double anchorTopRelative, double fallback)
    {
        try
        {
            if (_usePageVirtualization
                && _pageVirtualizer is not null
                && _pageVirtualizer.Model.Count > 0
                && !string.IsNullOrWhiteSpace(anchorUrl))
            {
                var model = _pageVirtualizer.Model;
                var index = -1;
                if (_pageContainerByUrl.TryGetValue(anchorUrl, out var mapped)
                    && mapped.Tag is ReaderPageVisualInfo mappedInfo)
                {
                    var attached = ReaderPageVirtualizer.GetStripIndex(mapped);
                    index = model.FindPageIndexByUrl(
                        anchorUrl,
                        attached >= 0 ? attached : mappedInfo.StripIndex);
                }
                else
                {
                    index = model.FindPageIndexByUrl(anchorUrl);
                }

                if (index >= 0)
                {
                    return model.GetTop(index) - anchorTopRelative;
                }
            }

            if (!string.IsNullOrWhiteSpace(anchorUrl)
                && _pageContainerByUrl.TryGetValue(anchorUrl, out var border))
            {
                var postTopY = border.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
                return ReaderScrollViewer.VerticalOffset + postTopY - anchorTopRelative;
            }
        }
        catch { }

        return fallback;
    }

    private void RestoreScrollAfterZoom(double desiredScroll)
    {
        if (ReaderScrollViewer is null || !double.IsFinite(desiredScroll))
        {
            return;
        }

        double rawMax = ReaderScrollViewer.ScrollableHeight;
        var maxScroll = double.IsFinite(rawMax) ? Math.Max(0.0, rawMax) : 0.0;

        if (_usePageVirtualization && _pageVirtualizer is not null)
        {
            var modelMax = Math.Max(0.0, _pageVirtualizer.Model.TotalHeight - ReaderScrollViewer.ViewportHeight);
            if (double.IsFinite(modelMax) && modelMax > 0)
            {

                maxScroll = Math.Min(maxScroll > 1 ? maxScroll : modelMax, modelMax);
                if (maxScroll < 1 && modelMax > 1)
                {
                    maxScroll = modelMax;
                }
            }
        }

        desiredScroll = Math.Clamp(desiredScroll, 0, Math.Max(0, maxScroll));

        if (Math.Abs(desiredScroll - ReaderScrollViewer.VerticalOffset) <= 0.75)
        {
            return;
        }

        try
        {
            SmoothScroll.ForceOffset(ReaderScrollViewer, desiredScroll);
        }
        catch
        {
            try { ReaderScrollViewer.ScrollToVerticalOffset(desiredScroll); } catch { }
        }
    }


    private void SyncStripHeightsAfterZoom(double preWidth, double newWidth, double ratio)
    {
        if (!_usePageVirtualization || _pageVirtualizer is null || _pageVirtualizer.Model.Count == 0)
        {
            return;
        }

        try
        {
            if (newWidth < 10)
            {
                newWidth = PagesPanel.Width > 10 && double.IsFinite(PagesPanel.Width)
                    ? PagesPanel.Width
                    : (_zoomController?.GetCurrentLayout().VisualReaderWidth ?? 0);
            }

            if (newWidth < 10)
            {
                return;
            }

            if (!double.IsFinite(ratio) || ratio <= 0)
            {
                ratio = preWidth > 10 ? newWidth / preWidth : 1.0;
            }

            if (!double.IsFinite(ratio) || ratio <= 0)
            {
                ratio = 1.0;
            }

            var model = _pageVirtualizer.Model;

            var preHeights = new double[model.Count];
            for (var i = 0; i < model.Count; i++)
            {
                preHeights[i] = model[i].Height;
            }

            for (var i = 0; i < model.Count; i++)
            {
                var item = model[i];
                if (item.Kind != ReaderStripKind.Page)
                {
                    continue;
                }

                var preH = preHeights[i] > 1 ? preHeights[i] : item.Height;

                var scaledH = Math.Max(1.0, preH * ratio);
                double nextH = scaledH;

                if (item.AspectRatio is > 0 and var ar)
                {
                    nextH = Math.Max(1.0, newWidth * ar);
                }

                if (_pageVirtualizer.TryGetMaterializedPage(i, out var border) && border is not null)
                {


                    double explicitH = double.IsFinite(border.Height) && border.Height > 1 && !double.IsNaN(border.Height)
                        ? border.Height
                        : 0;
                    if (border.Child is Image { Source: BitmapSource bs } && bs.PixelWidth > 0 && bs.PixelHeight > 0)
                    {
                        nextH = Math.Max(1.0, newWidth * bs.PixelHeight / (double)bs.PixelWidth);
                        item.AspectRatio = bs.PixelHeight / (double)bs.PixelWidth;
                    }
                    else if (explicitH > 1)
                    {

                        var refH = item.AspectRatio is > 0 and var ar2 ? newWidth * ar2 : scaledH;
                        if (Math.Abs(explicitH - refH) <= Math.Max(40.0, refH * 0.25))
                        {
                            nextH = explicitH;
                        }
                    }

                    if (border.Tag is ReaderPageVisualInfo info)
                    {
                        info.LastHeight = nextH;
                        if (item.AspectRatio is > 0)
                        {
                            info.AspectRatio = item.AspectRatio;
                        }
                        else if (nextH > 1 && newWidth > 1)
                        {
                            info.AspectRatio = nextH / newWidth;
                            item.AspectRatio = info.AspectRatio;
                        }
                    }
                }

                preHeights[i] = nextH;
            }

            model.SetHeightsBatch(preHeights);

            _pageVirtualizer.RefreshSpacersFromModel();
            PushAmbientLayoutsFromStrip();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.zoom", $"SyncStripHeightsAfterZoom failed: {ex.Message}");
        }
    }

    private void OnZoomAppliedByController()
        => RefreshVisiblePageDecodesIfNeeded();


    private static bool ZoomRedecodeNeeded(BitmapSource existing, ReaderPageVisualInfo info, int targetDecodeWidth)
    {
        if (Math.Abs(existing.PixelWidth - targetDecodeWidth) < 48)
        {
            return false;
        }

        if (targetDecodeWidth > existing.PixelWidth
            && info.DecodeWidthCapped
            && !info.DecodeWidthPressureLimited
            && info.LastDecodePixelWidth > 0
            && existing.PixelWidth >= info.LastDecodePixelWidth - 2)
        {
            return false;
        }

        if (info.DecodeWidthPressureLimited
            && Services.ImageCacheService.GetMemoryPressureLevel() < Services.MemoryPressureLevel.Moderate)
        {
            info.DecodeWidthPressureLimited = false;
        }

        if (existing.PixelWidth > targetDecodeWidth
            && existing.PixelWidth - targetDecodeWidth < 48)
        {
            return false;
        }

        return true;
    }

    private void CollectVisibleZoomRedecodes(
        List<(Image Img, string Url)> pending,
        int targetDecodeWidth,
        CancellationToken token,
        long chapterSessionId)
    {
        var virtualizer = _pageVirtualizer;
        if (virtualizer is null || virtualizer.Model.Count == 0)
        {
            return;
        }

        var model = virtualizer.Model;
        var viewportH = ReaderScrollViewer.ViewportHeight;
        if (!double.IsFinite(viewportH) || viewportH <= 0)
        {
            viewportH = 800;
        }

        var scrollOff = GetReaderScrollVisibleOffset();
        var start = Math.Max(0, model.HitTestY(scrollOff));
        var end = Math.Max(start, model.HitTestY(scrollOff + viewportH));
        var ranked = new List<(Image Img, string Url, double Overlap)>(end - start + 1);
        for (var i = start; i <= end; i++)
        {
            if (token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
            {
                return;
            }

            var item = model[i];
            if (item.Kind != ReaderStripKind.Page || string.IsNullOrWhiteSpace(item.PageUrl))
            {
                continue;
            }

            if (!virtualizer.TryGetMaterializedPage(i, out var border) || border is null)
            {
                continue;
            }

            if (border.Tag is not ReaderPageVisualInfo info)
            {
                continue;
            }

            if (border.Child is not Image img)
            {
                continue;
            }

            if (img.Source is BitmapSource existing && !ZoomRedecodeNeeded(existing, info, targetDecodeWidth))
            {
                continue;
            }

            var top = model.GetTop(i);
            var bottom = model.GetBottom(i);
            var overlap = Math.Min(scrollOff + viewportH, bottom) - Math.Max(scrollOff, top);
            if (overlap <= 8)
            {
                continue;
            }

            ranked.Add((img, item.PageUrl, overlap));
        }

        ranked.Sort(static (a, b) => b.Overlap.CompareTo(a.Overlap));
        foreach (var (img, url, _) in ranked.Take(12))
        {
            pending.Add((img, url));
        }
    }

    private void RefreshVisiblePageDecodesIfNeeded()
    {
        if (_zoomController == null || PagesPanel == null || ReaderScrollViewer == null)
            return;

        int targetDecodeWidth;
        try { targetDecodeWidth = _zoomController.GetDecodePixelWidth(); }
        catch { return; }

        if (targetDecodeWidth <= 0)
            return;

        var zoomDecodeCts = new CancellationTokenSource();
        CancelAndReplaceCts(ref _zoomDecodeCts, zoomDecodeCts);
        var token = zoomDecodeCts.Token;
        var chapterSessionId = _chapterSessionId;

        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
            if (_isWindowClosed || token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                return;

            var viewportH = ReaderScrollViewer.ViewportHeight;
            if (double.IsNaN(viewportH) || viewportH <= 0)
                viewportH = 800;

            var pending = new List<(Image Img, string Url)>(8);

            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {
                CollectVisibleZoomRedecodes(pending, targetDecodeWidth, token, chapterSessionId);
            }
            else
            {
                foreach (var border in PagesPanel.Items.OfType<Border>())
                {
                    if (token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                        return;
                    if (border.Tag is not ReaderPageVisualInfo info)
                        continue;
                    if (border.Child is not Image img)
                        continue;
                    if (string.IsNullOrWhiteSpace(info.PageUrl))
                        continue;

                    if (img.Source is BitmapSource existing && !ZoomRedecodeNeeded(existing, info, targetDecodeWidth))
                        continue;

                    var height = border.ActualHeight > 0 ? border.ActualHeight : 600;
                    var top = border.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
                    var bottom = top + height;
                    if (Math.Min(viewportH, bottom) - Math.Max(0, top) <= 8)
                        continue;

                    pending.Add((img, info.PageUrl));
                    if (pending.Count >= 12)
                        break;
                }
            }

            foreach (var (img, url) in pending)
            {
                if (token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                    return;

                try
                {
                    var newBitmap = await Services.ImageCacheService.Instance
                        .GetBitmapAsync(url, targetDecodeWidth, _site, token, callerOwnsRetry: true)
                        .ConfigureAwait(false);

                    if (newBitmap is null || token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                        continue;

                    PutViewportBitmap(url, Services.ImageCacheService.SnapDecodePixelWidth(targetDecodeWidth), newBitmap);

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_isWindowClosed || token.IsCancellationRequested || chapterSessionId != _chapterSessionId)
                            return;

                        if (img.Parent is not Border border
                            || border.Child != img
                            || !_activePageContainers.Contains(border))
                        {
                            return;
                        }

                        img.Source = newBitmap;
                        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                        if (border.Tag is ReaderPageVisualInfo zoomInfo)
                        {
                            zoomInfo.HasDecodedContent = true;
                            NoteDecodePixelWidth(zoomInfo, newBitmap.PixelWidth, targetDecodeWidth, zoomInfo.PageUrl);
                        }
                        if (_zoomController != null)
                        {
                            try
                            {
                                var w = _zoomController.GetCurrentLayout().VisualReaderWidth;
                                if (w > 10)
                                    ApplyZoomedImageDimensions(border, img, w);
                            }
                            catch { }
                        }
                    }, DispatcherPriority.Background, token);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    AppLogger.Error("reader", $"Zoom re-decode failed url={url}.", ex);
                }
            }
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {
                AppLogger.Error("reader", "RefreshVisiblePageDecodesIfNeeded failed.", ex);
            }
        }, DispatcherPriority.Background);
    }

    private void RefreshPullDownIndicator()
    {


        var existing = PagesPanel.Items.OfType<Border>().FirstOrDefault(b => b.Tag as string == "PullDownIndicator");
        if (existing != null)
        {
            try { PagesPanel.Items.Remove(existing); } catch { }
        }
    }

    private void OnReaderViewportChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isWindowClosed || !e.WidthChanged)
        {
            return;
        }

        try
        {


            ScheduleReaderViewportLayout();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnReaderViewportChanged failed.", ex);
        }
    }

    private void ScheduleReaderViewportLayout()
    {
        if (!CanTouchUi)
        {
            return;
        }

        _readerViewportLayoutDebounceTimer ??= new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ReaderViewportLayoutDebounceMs),
        };
        _readerViewportLayoutDebounceTimer.Tick -= OnReaderViewportLayoutDebounceTick;
        _readerViewportLayoutDebounceTimer.Tick += OnReaderViewportLayoutDebounceTick;
        _readerViewportLayoutDebounceTimer.Stop();
        _readerViewportLayoutDebounceTimer.Start();
    }

    private void OnReaderViewportLayoutDebounceTick(object? sender, EventArgs e)
    {
        _readerViewportLayoutDebounceTimer?.Stop();
        if (!CanTouchUi)
        {
            return;
        }

        try
        {


            _zoomController?.OnViewportChanged();
            _ambientBackdrop?.NotifyPagesChanged();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "Deferred viewport layout refresh failed.", ex);
        }
    }


    private void OnReaderWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isWindowClosed || !CanTouchUi || e.Delta == 0)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source && IsDescendantOf(ZoomLevelEditor, source))
        {
            return;
        }

        if (ReaderScrollViewer is not null)
        {
            OnReaderMouseWheel(ReaderScrollViewer, e);
        }
    }

    private void OnReaderMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isWindowClosed || !CanTouchUi || e.Delta == 0 || ReaderScrollViewer is null)
        {
            return;
        }

        try
        {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            var step = e.Delta > 0 ? ReaderZoomController.StepSize : -ReaderZoomController.StepSize;
            SafeZoomAction(() => _zoomController?.StepZoom(step));
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.None)
        {
            e.Handled = true;
            return;
        }

        var now = DateTime.UtcNow;
        _lastWheelDirectionUtc = now;
        if (e.Delta < 0)
        {
            _lastDownwardScrollIntentUtc = now;
        }


        var scrollDelta = ComputeReaderWheelScrollDelta(e.Delta);
        if (Math.Abs(scrollDelta) >= 0.01)
        {
            ReleaseScrollAnchorsForUserInput();
            SmoothScroll.ScrollByWheel(ReaderScrollViewer, scrollDelta);
        }

        e.Handled = true;
        HideReaderCursor();
        if (e.Delta < 0)
        {
            ScheduleReaderWheelMaintenance();
        }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnReaderMouseWheel failed.", ex);
            e.Handled = true;
        }
    }

    private void ReleaseScrollAnchorsForUserInput()
    {


        _userScrolledAwayFromTopSessionId = _chapterSessionId;
        EndPinScrollTop(_chapterSessionId);
        if (_resumeSessionId == _chapterSessionId)
        {
            _resumeDismissedByUser = true;
            _panelResumePending = false;
            _resumeAnchorUntilUtc = DateTime.MinValue;
        }

        _pendingZoomRestoreScroll = double.NaN;
        _zoomScrollGuardUntilUtc = DateTime.MinValue;
        Interlocked.Increment(ref _zoomRestoreGeneration);
    }

    private void ScheduleReaderWheelMaintenance()
    {
        if (_readerWheelMaintenanceOperation is { Status: DispatcherOperationStatus.Pending })
            return;

        var sessionId = _chapterSessionId;

        _readerWheelMaintenanceOperation = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _readerWheelMaintenanceOperation = null;
            if (!CanTouchUi || sessionId != _chapterSessionId
                || _lastDownwardScrollIntentUtc < _lastWheelDirectionUtc)
                return;

            try { MaybeQueueNearEndNextChapterPrefetch(); } catch { }
            try { MaybeAutoAppendNextChapter(); } catch { }
            try
            {
                if (ReaderScrollViewer.VerticalOffset > 120 && !IsNearChapterEnd(140))
                {
                    SetTopBarHidden(true);
                }
            }
            catch (Exception ex) { AppLogger.Warn("reader", $"Deferred wheel chrome update failed: {ex.Message}"); }
        }));
    }

    private double ComputeReaderWheelScrollDelta(int wheelDelta)
    {
        var wheelNotches = -wheelDelta / (double)Mouse.MouseWheelDeltaForOneLine;
        if (Math.Abs(wheelNotches) < 0.001)
        {
            return 0;
        }


        wheelNotches = Math.Clamp(wheelNotches, -4.0, 4.0);

        var viewportHeight = ReaderScrollViewer.ViewportHeight;
        if (double.IsNaN(viewportHeight) || viewportHeight <= 0)
        {
            viewportHeight = Math.Max(480, ActualHeight * 0.7);
        }

        var multiplier = Math.Clamp(UserPreferencesService.Instance.ReaderScrollMultiplier, 1.0, 12.0);


        var baseStep = Math.Clamp(viewportHeight * 0.028, 20.0, 64.0);
        var perNotch = Math.Clamp(baseStep * multiplier, 20.0, 192.0);
        return wheelNotches * perNotch;
    }

    private bool IsChapterEndLayoutStable()
    {
        try
        {


            if (_isChapterLoading) return false;

            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {
                var model = _pageVirtualizer.Model;
                for (var i = model.Count - 1; i >= 0; i--)
                {
                    var item = model[i];
                    if (item.Kind != ReaderStripKind.Page)
                    {
                        continue;
                    }


                    if (_pageVirtualizer.TryGetMaterializedPage(i, out var border) && border is not null)
                    {
                        if (border.Child is Image)
                        {
                            return true;
                        }

                        if (border.Tag is ReaderPageVisualInfo liveInfo
                            && liveInfo.HasDecodedContent
                            && liveInfo.LastHeight > 0)
                        {
                            return true;
                        }
                    }


                    if (item.HasDecodedContent && item.Height > 1)
                    {
                        return true;
                    }


                    return false;
                }

                return false;
            }

            if (PagesPanel == null) return false;
            Border? lastPage = null;
            for (int i = PagesPanel.Items.Count - 1; i >= 0; i--)
            {
                if (PagesPanel.Items[i] is Border b && b.Tag is ReaderPageVisualInfo)
                {
                    lastPage = b;
                    break;
                }
            }

            if (lastPage is null || lastPage.Tag is not ReaderPageVisualInfo info)
            {
                return false;
            }

            if (lastPage.Child is Image)
            {
                return true;
            }

            return info.HasDecodedContent && info.LastHeight > 0;
        }
        catch
        {
            return false;
        }
    }


    private Border CreateChapterStartMarker(string chapterName)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var line = new Border
        {
            Height = 1,
            Width = 120,
            Opacity = 0.28,
            Margin = new Thickness(0, 0, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        line.SetResourceReference(Border.BackgroundProperty, "ThemeText7A7A7ABrush");

        var label = new TextBlock
        {
            Text = "Next chapter starts here",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Opacity = 0.72,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");

        stack.Children.Add(line);
        stack.Children.Add(label);

        if (!string.IsNullOrWhiteSpace(chapterName))
        {
            var title = new TextBlock
            {
                Text = chapterName.Trim(),
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(16, 6, 16, 0),
                Opacity = 0.88,
                MaxWidth = 420,
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
            stack.Children.Add(title);
        }

        return new Border
        {
            Tag = "ChapterSeparator",
            Margin = new Thickness(16, 36, 16, 28),
            Padding = new Thickness(8, 10, 8, 10),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = stack,
            IsHitTestVisible = false,
        };
    }


    private void MaybeAutoAppendNextChapter()
    {
        if (_isWindowClosed || !CanTouchUi || _autoAdvanceInProgress || _isChapterLoading
            || _pendingContinuousAppendChapterIndex >= 0)
        {
            return;
        }


        if (ShouldPinScrollTop())
        {
            return;
        }

        if (_readableChapters.Count == 0 || _currentChapterIndex <= 0)
        {
            return;
        }

        if (!IsNearChapterEndForAutoAppend())
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastAutoAdvanceUtc < TimeSpan.FromMilliseconds(AutoAppendCooldownoldownMs))
        {
            return;
        }


        if (!IsChapterEndLayoutStable())
        {
            return;
        }


        try
        {
            var rawMax = ReaderScrollViewer?.ScrollableHeight ?? 0;
            if (!double.IsFinite(rawMax) || rawMax <= 1)
            {
                if (_lastDownwardScrollIntentUtc == DateTime.MinValue
                    || (now - _lastDownwardScrollIntentUtc).TotalMilliseconds > 5000)
                {
                    return;
                }
            }
        }
        catch
        {
            return;
        }

        try { MaybeQueueNearEndNextChapterPrefetch(); } catch { }

        _lastAutoAdvanceUtc = now;
        _ = AutoAdvanceToNextChapterAsync();
    }

    private bool IsNearChapterEndForAutoAppend()
    {
        try
        {
            if (ReaderScrollViewer is null)
            {
                return false;
            }

            double raw = ReaderScrollViewer.ScrollableHeight;
            var maxOffset = double.IsFinite(raw) ? Math.Max(0.0, raw) : 0.0;
            if (maxOffset <= 1)
            {
                return HasAnyChapterPagesMounted();
            }

            var viewport = ReaderScrollViewer.ViewportHeight;
            if (!double.IsFinite(viewport) || viewport <= 0)
            {
                viewport = 800;
            }

            var threshold = Math.Max(AutoAppendNearEndMinPx, viewport * AutoAppendNearEndViewportMultiples);
            return GetReaderScrollAimOffset() >= maxOffset - threshold;
        }
        catch
        {
            return false;
        }
    }

    private async Task AutoAdvanceToNextChapterAsync()
    {
        if (_autoAdvanceInProgress)
        {
            return;
        }

        var nextIndex = _currentChapterIndex - 1;
        if (nextIndex < 0) return;

        _autoAdvanceInProgress = true;
        var indexBefore = _currentChapterIndex;
        var statusSet = false;
        try
        {
            if (!CanTouchUi) return;


            try { ReaderStatusText.Text = "Loading next chapter…"; statusSet = true; } catch { }


            await _chapterNavLock.WaitAsync().ConfigureAwait(true);
            try
            {
                if (!CanTouchUi || _isChapterLoading)
                {
                    return;
                }

                await AppendChapterAsync(nextIndex);
            }
            finally
            {
                try { _chapterNavLock.Release(); } catch { }
            }
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "AutoAdvanceToNextChapterAsync failed.", ex);
            RecoverFromChapterOperationError("AutoAdvanceToNextChapterAsync");
            if (CanTouchUi)
            {
                try { ReaderStatusText.Text = "Failed to append chapter."; statusSet = false; } catch { }
            }
        }
        finally
        {
            _autoAdvanceInProgress = false;


            if (statusSet
                && CanTouchUi
                && _currentChapterIndex == indexBefore
                && ReaderStatusText is not null
                && (ReaderStatusText.Text?.StartsWith("Loading next chapter", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                try
                {
                    UpdatePageProgress();
                    if (ReaderStatusText.Text?.StartsWith("Loading next chapter", StringComparison.OrdinalIgnoreCase) ?? false)
                    {
                        var name = (_currentChapterIndex >= 0 && _currentChapterIndex < _readableChapters.Count)
                            ? (_readableChapters[_currentChapterIndex].Name ?? "Chapter")
                            : "Chapter";
                        var pages = Math.Max(0, _currentChapterTotalPages);
                        ReaderStatusText.Text = pages > 0
                            ? $"{pages} pages · {name}"
                            : name;
                    }
                }
                catch { }
            }
        }
    }

    private bool IsAppendChapterOperationStillValid(long sessionId, int expectedChapterIndex, CancellationToken appendToken)
    {
        try
        {
            return !appendToken.IsCancellationRequested
                && sessionId == _chapterSessionId
                && _currentChapterIndex == expectedChapterIndex
                && !_isWindowClosed;
        }
        catch
        {
            return false;
        }
    }

    private async Task AppendChapterAsync(int index)
    {
        using var appendMetric = PerfTelemetry.Track("reader.chapter.append.ms");

        if (index < 0 || index >= _readableChapters.Count)
        {
            return;
        }


        if (_isChapterLoading)
        {
            return;
        }


        var sourceChapterIndex = index + 1;
        if (_currentChapterIndex != sourceChapterIndex)
        {
            return;
        }

        var chapter = _readableChapters[index];
        var sessionId = _chapterSessionId;

        CancellationTokenSource? appendOwnedCts = null;
        CancellationToken appendToken;
        if (_loadCts is { IsCancellationRequested: false } loadCts)
        {
            appendToken = loadCts.Token;
        }
        else
        {
            appendOwnedCts = new CancellationTokenSource();
            appendToken = appendOwnedCts.Token;
        }

        try
        {
            var content = await ResolveChapterContentAsync(chapter, appendToken);

            if (_isWindowClosed || !IsAppendChapterOperationStillValid(sessionId, sourceChapterIndex, appendToken))
            {
                return;
            }

            if (!CanTouchUi)
            {
                return;
            }

            var separator = CreateChapterStartMarker(chapter.Name ?? string.Empty);

            if (!IsAppendChapterOperationStillValid(sessionId, sourceChapterIndex, appendToken))
            {
                return;
            }

            var appendPageUrlsProbe = new List<string>();
            foreach (var pageUrl in content.PageUrls)
            {
                if (TryNormalizePageUrl(pageUrl, out var normalizedUrl))
                {
                    appendPageUrlsProbe.Add(normalizedUrl);
                }
            }

            if (appendPageUrlsProbe.Count == 0)
            {
                try { ReaderStatusText.Text = DescribeChapterFetchFailure(content); } catch { }
                try { ResetChapterEndAdvanceState(); } catch { }
                return;
            }

            if (!IsAppendChapterOperationStillValid(sessionId, sourceChapterIndex, appendToken))
            {
                return;
            }


            CancelAndClearCts(ref _zoomDecodeCts);

            ResetChapterEndAdvanceState();


            var existingCta = PagesPanel.Items.OfType<FrameworkElement>().FirstOrDefault(x => x.Tag as string == "NextChapterCtaCard");
            if (existingCta != null)
            {
                PagesPanel.Items.Remove(existingCta);
            }


            var scrollAnchor = CaptureReaderScrollAnchor();
            double rawBefore = ReaderScrollViewer.ScrollableHeight;
            double scrollableBeforeAppend = double.IsFinite(rawBefore) ? Math.Max(0.0, rawBefore) : 0.0;
            if (double.IsFinite(scrollAnchor.OldMax) && scrollAnchor.OldMax > scrollableBeforeAppend)
            {
                scrollableBeforeAppend = scrollAnchor.OldMax;
            }

            var newElements = new List<UIElement> { separator };
            var containers = new List<(Border Container, string Url)>();
            var appendPageUrls = appendPageUrlsProbe;
            var appendChapterCount = appendPageUrls.Count;
            var appendChapterLabel = chapter.Name ?? "Chapter";
            double initialWidth = (_zoomController != null && _zoomController.HasValidViewport())
                ? _zoomController.GetCurrentLayout().VisualReaderWidth
                : (ReaderScrollViewer.ViewportWidth > 0 ? Math.Max(420, ReaderScrollViewer.ViewportWidth - 20) : 800);
            var estimatedHeight = Math.Max(120, initialWidth * ReaderPageVirtualizer.DefaultAspect);

            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {

                while (_pageVirtualizer.Model.TryRemoveTrailing(ReaderStripKind.NextChapterCta))
                {

                }

                var sepFootprint = MeasureChromeFootprint(separator, fallback: 96, widthHint: initialWidth);
                var appendItems = new List<ReaderStripItem>
                {
                    new()
                    {
                        Kind = ReaderStripKind.ChapterSeparator,
                        Height = sepFootprint,
                        MarginBottom = 0,
                        ChromeElement = separator,
                    },
                };

                for (var pageIndex = 0; pageIndex < appendPageUrls.Count; pageIndex++)
                {
                    appendItems.Add(new ReaderStripItem
                    {
                        Kind = ReaderStripKind.Page,
                        PageUrl = appendPageUrls[pageIndex],
                        Height = estimatedHeight,
                        MarginBottom = ReaderPageVirtualizer.DefaultPageMarginBottom,
                        ChapterPageNumber = pageIndex + 1,
                        ChapterPageCount = appendChapterCount,
                        ChapterLabel = appendChapterLabel,
                        ChapterId = chapter.Id ?? string.Empty,
                    });
                }


                _pageVirtualizer.Append(appendItems);

                try
                {
                    var animating = SmoothScroll.IsAnimating(ReaderScrollViewer);
                    _pageVirtualizer.SyncWindow(
                        GetReaderScrollAimOffset(),
                        ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800,
                        isAnimating: animating,
                        force: false);
                }
                catch { }

                PushAmbientLayoutsFromStrip();
            }
            else
            {
                PagesPanel.Items.Add(separator);
                for (var pageIndex = 0; pageIndex < appendPageUrls.Count; pageIndex++)
                {
                    var normalizedUrl = appendPageUrls[pageIndex];
                    var container = CreatePageContainer(normalizedUrl, initialWidth);
                    if (container.Tag is ReaderPageVisualInfo pageInfo)
                    {
                        pageInfo.ChapterPageNumber = pageIndex + 1;
                        pageInfo.ChapterPageCount = appendChapterCount;
                        pageInfo.ChapterLabel = appendChapterLabel;
                        pageInfo.ChapterId = chapter.Id ?? string.Empty;
                    }

                    PagesPanel.Items.Add(container);
                    _pageContainerByUrl[normalizedUrl] = container;
                    _activePageContainers.Add(container);
                    newElements.Add(container);
                    containers.Add((container, normalizedUrl));
                }
            }

            if (containers.Count == 0 && !(_usePageVirtualization && _pageVirtualizer is not null))
            {
                try
                {
                    foreach (var el in newElements)
                    {
                        PagesPanel.Items.Remove(el);
                    }
                }
                catch { }


                try { ReaderStatusText.Text = DescribeChapterFetchFailure(content); } catch { }
                try { ResetChapterEndAdvanceState(); } catch { }
                return;
            }


            if (containers.Count == 0 && appendPageUrls.Count > 0)
            {
                _ = ImageCacheService.Instance.PrefetchAsync(
                    appendPageUrls.Take(6),
                    _site,
                    appendToken,
                    maxConcurrencyOverride: 1);
            }


            var deferPrune = false;
            try { deferPrune = SmoothScroll.IsAnimating(ReaderScrollViewer); } catch { }
            if (!deferPrune)
            {
                PruneOlderChapterPagesIfNeeded();
            }
            else
            {

                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
                {
                    if (_isWindowClosed || !CanTouchUi) return;
                    try
                    {
                        if (SmoothScroll.IsAnimating(ReaderScrollViewer))
                        {

                            return;
                        }
                    }
                    catch { }

                    try { PruneOlderChapterPagesIfNeeded(); } catch { }
                    try { ForceVirtualizerWindowToCurrentScroll(); } catch { }
                }));
            }


            RestoreReaderScrollAnchor(scrollAnchor, scrollableBeforeAppend);


            ForceVirtualizerWindowToCurrentScroll();


            if (_usePageVirtualization && _pageVirtualizer is not null && appendPageUrls.Count > 0)
            {
                containers.Clear();
                var appendUrlSet = new HashSet<string>(appendPageUrls, StringComparer.OrdinalIgnoreCase);
                foreach (var (_, border, item) in _pageVirtualizer.EnumerateMaterializedPages())
                {
                    if (item.Kind != ReaderStripKind.Page || string.IsNullOrWhiteSpace(item.PageUrl))
                    {
                        continue;
                    }

                    if (appendUrlSet.Contains(item.PageUrl))
                    {
                        containers.Add((border, item.PageUrl));
                    }
                }
            }

            ApplyZoomToPages();
            RefreshPullDownIndicator();


            try { _ambientBackdrop?.NotifyPagesChanged(); } catch (Exception ex) { AppLogger.Error("reader", "Ambient NotifyPagesChanged after append failed (may be active during append).", ex); }


            var fadeAnim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
            };

            foreach (var el in newElements)
            {
                try
                {
                    el.Opacity = 0;
                    el.BeginAnimation(UIElement.OpacityProperty, fadeAnim.Clone());
                }
                catch { }
            }


            foreach (var (border, _) in containers)
            {
                if (newElements.Contains(border))
                {
                    continue;
                }

                try
                {
                    border.Opacity = 0;
                    border.BeginAnimation(UIElement.OpacityProperty, fadeAnim.Clone());
                }
                catch { }
            }

            // Keep this as the opened chapter's page count. Appended chapters
            // carry their own count on each page. Adding them here made the
            // status and the progress fallback report one giant chapter.
            var appendChapterName = chapter.Name ?? string.Empty;
            _pendingContinuousAppendChapterIndex = index;
            _pendingContinuousAppendSessionId = sessionId;
            ReaderStatusText.Text = $"{appendChapterName} ready below";
            UpdatePageProgress();

            var appendHydrationCts = CancellationTokenSource.CreateLinkedTokenSource(appendToken);
            _ = HydrateAppendChapterPagesAsync(containers, appendChapterName, sessionId, appendHydrationCts);
            RetargetPrefetchAfterAppend(chapter.Id ?? string.Empty);

            FinalizeContinuousAppendScroll(scrollableBeforeAppend, scrollAnchor);
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "AppendChapterAsync failed.", ex);
            RecoverFromChapterOperationError("AppendChapterAsync");
            if (CanTouchUi)
            {
                try { ReaderStatusText.Text = "Failed to append chapter."; } catch { }
            }
        }
        finally
        {
            try { appendOwnedCts?.Dispose(); } catch { }
        }

        if (CanTouchUi)
        {
            try { UpdateNavigationState(); } catch { }
        }
    }

    private void CullOffscreenPages(bool unloadOffscreen = true)
    {
        SyncPagePanelVisibility(unloadOffscreen);
    }


    private void SyncPagePanelVisibility(bool unloadOffscreen)
    {
        if (PagesPanel == null || ReaderScrollViewer == null || _isWindowClosed) return;

        var now = DateTime.UtcNow;
        var isAnimating = SmoothScroll.IsAnimating(ReaderScrollViewer);

        double viewportHeight = ReaderScrollViewer.ViewportHeight;
        if (viewportHeight <= 0) return;


        if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
        {
            try
            {
                var visibleOff = GetReaderScrollVisibleOffset();
                var aimOff = GetReaderScrollAimOffset();
                try
                {
                    var decodeWidth = GetReaderDecodePixelWidth();
                    if (decodeWidth > 0 && decodeWidth != _lastVirtualizerDecodeWidth)
                    {
                        _lastVirtualizerDecodeWidth = decodeWidth;
                        _pageVirtualizer.EstimatedDecodePixelWidth = decodeWidth;
                    }
                }
                catch { }

                _pageVirtualizer.SyncWindowUnion(visibleOff, aimOff, viewportHeight, isAnimating, force: false);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("reader.virt", $"SyncWindow failed: {ex.Message}");
            }
        }


        int throttle = isAnimating ? CullThrottleAnimatingMs : CullThrottleMs;
        if ((now - _lastCullUtc).TotalMilliseconds < throttle)
            return;
        _lastCullUtc = now;


        var pressure = Services.ImageCacheService.GetMemoryPressureLevel();


        TrimViewportBitmapLruForMemoryPressure(pressure);
        var pressureHardCullSoft = pressure >= Services.MemoryPressureLevel.Moderate;

        double softBufferMultiplier = isAnimating ? 5.0 : 3.5;
        double hardBufferMultiplier = isAnimating ? 7.5 : 5.5;
        if (pressure >= Services.MemoryPressureLevel.High)
        {
            softBufferMultiplier = isAnimating ? 2.5 : 1.8;
            hardBufferMultiplier = isAnimating ? 4.0 : 3.0;
        }
        else if (pressureHardCullSoft)
        {
            softBufferMultiplier = isAnimating ? 3.5 : 2.5;
            hardBufferMultiplier = isAnimating ? 5.0 : 4.0;
        }

        double softBuffer = viewportHeight * softBufferMultiplier;
        double hardBuffer = viewportHeight * hardBufferMultiplier;

        var scrollOffset = GetReaderScrollVisibleOffset();
        double softTop = scrollOffset - softBuffer;
        double softBottom = scrollOffset + viewportHeight + softBuffer;
        double hardTop = scrollOffset - hardBuffer;
        double hardBottom = scrollOffset + viewportHeight + hardBuffer;


        if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
        {
            foreach (var (index, border, item) in _pageVirtualizer.EnumerateMaterializedPages())
            {
                if (border.Tag is not ReaderPageVisualInfo info)
                {
                    continue;
                }

                try
                {
                    ApplyPageVisibilityForBand(
                        border,
                        info,
                        contentTop: _pageVirtualizer.Model.GetTop(index),
                        modelHeight: item.Height,
                        softTop,
                        softBottom,
                        hardTop,
                        hardBottom,
                        unloadOffscreen,
                        pressureHardCullSoft);
                }
                catch
                {

                }
            }

            return;
        }


        double contentY = 0;
        var pastHardBottom = false;
        foreach (UIElement child in PagesPanel.Items)
        {
            if (child is not Border b || b.Tag is not ReaderPageVisualInfo info)
            {

                try
                {
                    var h = child is FrameworkElement fe
                        ? (fe.ActualHeight > 0 ? fe.ActualHeight : (double.IsFinite(fe.Height) && fe.Height > 0 ? fe.Height : 0))
                        : 0;
                    if (child is FrameworkElement fe2 && fe2.Margin is Thickness m)
                        contentY += h + m.Top + m.Bottom;
                    else
                        contentY += h;
                }
                catch
                {
                    contentY += 48;
                }
                continue;
            }

            double height = ResolvePageItemHeight(b, info);
            double marginY = b.Margin.Top + b.Margin.Bottom;
            double top = contentY;
            double bottom = contentY + height;
            contentY = bottom + marginY;


            if (pastHardBottom || top > hardBottom)
            {
                pastHardBottom = true;
                if (!unloadOffscreen)
                {
                    continue;
                }

                HardCullPageIfNeeded(b, info, height, unloadOffscreen);
                continue;
            }

            try
            {
                ApplyPageVisibilityForBand(
                    b,
                    info,
                    contentTop: top,
                    modelHeight: height,
                    softTop,
                    softBottom,
                    hardTop,
                    hardBottom,
                    unloadOffscreen,
                    pressureHardCullSoft);
            }
            catch
            {

            }
        }
    }

    private void ApplyPageVisibilityForBand(
        Border b,
        ReaderPageVisualInfo info,
        double contentTop,
        double modelHeight,
        double softTop,
        double softBottom,
        double hardTop,
        double hardBottom,
        bool unloadOffscreen,
        bool pressureHardCullSoft)
    {


        var liveHeight = ResolvePageItemHeight(b, info);
        var height = Math.Max(
            liveHeight,
            modelHeight > 1 ? modelHeight : 0);
        if (height < 1)
        {
            height = 480;
        }

        var top = contentTop;
        var bottom = contentTop + height;

        var fullyOutsideHard = bottom < hardTop || top > hardBottom;
        var outsideSoft = bottom < softTop || top > softBottom;

        if (fullyOutsideHard)
        {
            HardCullPageIfNeeded(b, info, height, unloadOffscreen);
            return;
        }

        if (outsideSoft)
        {


            if (pressureHardCullSoft && unloadOffscreen && b.Child is Image softImg)
            {
                info.LastHeight = b.ActualHeight > 0 ? b.ActualHeight : height;
                b.Height = info.LastHeight;
                softImg.BeginAnimation(OpacityProperty, null);
                softImg.Source = null;
                var placeholderWidth = b.Width > 10 && !double.IsNaN(b.Width) ? b.Width : 800;
                b.Child = CreateLoadingPlaceholder(placeholderWidth, "Waiting…");
            }

            if (b.Visibility != Visibility.Hidden)
            {
                b.Visibility = Visibility.Hidden;
            }

            return;
        }


        if (b.Visibility != Visibility.Visible)
        {
            b.Visibility = Visibility.Visible;
        }

        if (b.Child is Image liveImg)
        {
            TryRepairShortPageContainer(b, info, liveImg);
        }
        else if (!info.IsHydrating)
        {
            TriggerPageHydration(b, info);
        }
    }

    private void HardCullPageIfNeeded(Border b, ReaderPageVisualInfo info, double height, bool unloadOffscreen)
    {
        if (!unloadOffscreen)
        {
            return;
        }


        if (b.Visibility == Visibility.Hidden && b.Child is not Image)
        {
            return;
        }

        try
        {
            if (b.Child is Image img)
            {
                info.LastHeight = b.ActualHeight > 0 ? b.ActualHeight : height;
                b.Height = info.LastHeight;
                img.BeginAnimation(OpacityProperty, null);
                img.Source = null;
                var placeholderWidth = b.Width > 10 && !double.IsNaN(b.Width) ? b.Width : 800;
                b.Child = CreateLoadingPlaceholder(placeholderWidth, "Waiting…");
            }

            if (b.Visibility != Visibility.Hidden)
            {
                b.Visibility = Visibility.Hidden;
            }
        }
        catch
        {

        }
    }


    private void TryRepairShortPageContainer(Border b, ReaderPageVisualInfo info, Image liveImg)
    {
        if (liveImg.Source is not BitmapSource bs || bs.PixelWidth <= 0 || bs.PixelHeight <= 0)
        {
            return;
        }

        var w = b.ActualWidth > 10
            ? b.ActualWidth
            : (double.IsFinite(b.Width) && b.Width > 10 ? b.Width : 0);
        if (w < 10)
        {
            return;
        }

        var expected = w * bs.PixelHeight / (double)bs.PixelWidth;
        if (!double.IsFinite(expected) || expected < 1)
        {
            return;
        }

        var current = double.IsFinite(b.Height) && b.Height > 0 ? b.Height : b.ActualHeight;
        if (double.IsFinite(current) && current >= expected * 0.98)
        {
            return;
        }

        ApplyZoomedImageDimensions(b, liveImg, w);
        info.LastHeight = expected;
        info.AspectRatio = bs.PixelHeight / (double)bs.PixelWidth;
        NotifyStripHeightFromContainer(b, expected, info.AspectRatio);
    }

    private void TriggerPageHydration(Border border, ReaderPageVisualInfo info)
    {
        if (info.IsHydrating || border.Visibility != Visibility.Visible || _isWindowClosed)
        {
            return;
        }

        if (_hydrationCts is null || _hydrationCts.IsCancellationRequested)
        {
            if (_loadCts is { IsCancellationRequested: false })
            {
                _hydrationCts = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
            }
            else
            {
                _hydrationCts = new CancellationTokenSource();
            }
        }

        int decodeWidth = GetReaderDecodePixelWidth();
        var token = _hydrationCts.Token;
        _ = HydratePageContainerAsync(border, info.PageUrl, decodeWidth, token);
    }


    private void PruneOlderChapterPagesIfNeeded()
    {
        if (PagesPanel is null || ReaderScrollViewer is null || _isWindowClosed)
        {
            return;
        }

        try
        {
            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {
                PruneOlderChapterPagesViaVirtualizer();
                return;
            }

            PruneOlderChapterPagesFromItemsPanel();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "PruneOlderChapterPagesIfNeeded failed.", ex);
        }
    }

    private const int SingleChapterPrunePageBudget = 250;
    private const long SingleChapterPruneByteBudget = 512L * 1024 * 1024;

    private void PruneOlderChapterPagesViaVirtualizer()
    {
        var model = _pageVirtualizer!.Model;
        var sepIndices = new List<int>();
        for (var i = 0; i < model.Count; i++)
        {
            if (model[i].Kind == Services.ReaderStripKind.ChapterSeparator)
            {
                sepIndices.Add(i);
            }
        }

        int keepFrom;
        if (sepIndices.Count >= 2)
        {
            keepFrom = sepIndices[^2];
        }
        else if (!TryComputeBudgetPruneKeepFrom(model, sepIndices, out keepFrom))
        {
            return;
        }

        if (keepFrom <= 0)
        {
            return;
        }


        var removedHeight = model.SumFootprint(0, keepFrom);

        var scrollBefore = GetReaderScrollVisibleOffset();
        var scrollAfter = Math.Max(0, scrollBefore - (double.IsFinite(removedHeight) ? removedHeight : 0));
        var viewport = ReaderScrollViewer?.ViewportHeight ?? 800;
        if (!double.IsFinite(viewport) || viewport <= 0)
        {
            viewport = 800;
        }


        for (var i = 0; i < keepFrom; i++)
        {
            var item = model[i];
            if (item.Kind == Services.ReaderStripKind.Page
                && !string.IsNullOrWhiteSpace(item.PageUrl))
            {
                _pageContainerByUrl.Remove(item.PageUrl);
            }

            item.ChromeElement = null;
        }

        try
        {
            if (ReaderScrollViewer is not null && double.IsFinite(removedHeight) && removedHeight > 1)
            {
                var current = ReaderScrollViewer.VerticalOffset;
                if (!double.IsFinite(current) || current < 0)
                {
                    current = 0;
                }

                var delta = ContinuousReadScrollHelper.ComputePruneScrollDelta(
                    scrollBefore,
                    scrollAfter,
                    current,
                    removedHeight);
                if (Math.Abs(delta) > 0.5)
                {
                    SmoothScroll.AdjustOffsetsForHeaderChange(ReaderScrollViewer, delta);
                }
            }
        }
        catch
        {
            ApplyPruneScrollAdjustment(removedHeight);
        }

        _ = _pageVirtualizer.PrunePrefix(keepFrom, scrollAfter, viewport);


        PushAmbientLayoutsFromStrip();
        try { _ambientBackdrop?.NotifyPagesChanged(); } catch { }
    }

    private bool TryComputeBudgetPruneKeepFrom(
        ReaderPageStripModel model,
        List<int> sepIndices,
        out int keepFrom)
    {
        keepFrom = 0;
        try
        {
            var pageCount = model.CountPages();
            var decodeWidth = _lastVirtualizerDecodeWidth > 0 ? _lastVirtualizerDecodeWidth : GetReaderDecodePixelWidth();
            var estimatedBytes = model.EstimateDecodedBytes(0, model.Count - 1, decodeWidth);
            if (pageCount <= SingleChapterPrunePageBudget && estimatedBytes <= SingleChapterPruneByteBudget)
            {
                return false;
            }

            var viewport = ReaderScrollViewer?.ViewportHeight ?? 800;
            if (!double.IsFinite(viewport) || viewport <= 0)
            {
                viewport = 800;
            }

            var visibleScroll = GetReaderScrollVisibleOffset();
            var keepTop = Math.Max(0, visibleScroll - (2 * viewport));
            keepFrom = Math.Max(0, model.HitTestY(keepTop));

            var visibleStart = Math.Max(0, model.HitTestY(visibleScroll));
            if (keepFrom >= visibleStart)
            {
                keepFrom = Math.Max(0, visibleStart - 1);
            }

            if (keepFrom <= 0)
            {
                return false;
            }

            for (var i = sepIndices.Count - 1; i >= 0; i--)
            {
                if (sepIndices[i] <= keepFrom)
                {
                    keepFrom = sepIndices[i];
                    break;
                }
            }

            return keepFrom > 0;
        }
        catch
        {
            keepFrom = 0;
            return false;
        }
    }

    private void PruneOlderChapterPagesFromItemsPanel()
    {
        var sepIndices = new List<int>();
        for (var i = 0; i < PagesPanel.Items.Count; i++)
        {
            if (PagesPanel.Items[i] is FrameworkElement fe
                && fe.Tag is string tag
                && string.Equals(tag, "ChapterSeparator", StringComparison.Ordinal))
            {
                sepIndices.Add(i);
            }
        }

        int keepFrom;
        if (sepIndices.Count >= 2)
        {
            keepFrom = sepIndices[^2];
        }
        else if (!TryComputeItemsPanelBudgetPruneKeepFrom(sepIndices, out keepFrom))
        {
            return;
        }

        if (keepFrom <= 0)
        {
            return;
        }

        double removedHeight = 0;
        for (var i = 0; i < keepFrom; i++)
        {
            if (PagesPanel.Items[i] is not FrameworkElement fe)
            {
                continue;
            }

            var h = fe.ActualHeight > 0
                ? fe.ActualHeight
                : (double.IsFinite(fe.Height) && fe.Height > 0 ? fe.Height : 0);
            removedHeight += h + fe.Margin.Top + fe.Margin.Bottom;
        }

        for (var i = 0; i < keepFrom; i++)
        {
            if (PagesPanel.Items.Count == 0)
            {
                break;
            }

            var item = PagesPanel.Items[0];
            if (item is Border border)
            {
                if (border.Tag is ReaderPageVisualInfo info
                    && !string.IsNullOrWhiteSpace(info.PageUrl)
                    && _pageContainerByUrl.TryGetValue(info.PageUrl, out var mapped)
                    && ReferenceEquals(mapped, border))
                {
                    _pageContainerByUrl.Remove(info.PageUrl);
                }

                _activePageContainers.Remove(border);
                if (border.Child is Image img)
                {
                    try
                    {
                        img.BeginAnimation(OpacityProperty, null);
                        img.Source = null;
                    }
                    catch { }
                }

                border.Child = null;
            }

            PagesPanel.Items.RemoveAt(0);
        }


        try
        {
            if (ReaderScrollViewer is not null && double.IsFinite(removedHeight) && removedHeight > 1)
            {
                var current = ReaderScrollViewer.VerticalOffset;
                if (!double.IsFinite(current) || current < 0) current = 0;
                var target = Math.Max(0, current - removedHeight);
                var delta = target - current;


                if (Math.Abs(delta) > 0.5)
                {
                    SmoothScroll.AdjustOffsetsForHeaderChange(ReaderScrollViewer, delta);
                }
                else if (Math.Abs(current - Math.Max(0, current - removedHeight)) > 0.5)
                {

                    SmoothScroll.AdjustOffsetsForHeaderChange(ReaderScrollViewer, -removedHeight);
                }
            }
        }
        catch
        {
            ApplyPruneScrollAdjustment(removedHeight);
        }

        try { _ambientBackdrop?.NotifyPagesChanged(); } catch { }
    }

    private bool TryComputeItemsPanelBudgetPruneKeepFrom(List<int> sepIndices, out int keepFrom)
    {
        keepFrom = 0;
        try
        {
            var pageCount = 0;
            double totalPageHeight = 0;
            foreach (var item in PagesPanel.Items)
            {
                if (item is Border { Tag: ReaderPageVisualInfo })
                {
                    pageCount++;
                }

                if (item is FrameworkElement fe)
                {
                    var h = fe.ActualHeight > 0
                        ? fe.ActualHeight
                        : (double.IsFinite(fe.Height) && fe.Height > 0 ? fe.Height : 0);
                    totalPageHeight += h;
                }
            }

            var decodeWidth = _lastVirtualizerDecodeWidth > 0 ? _lastVirtualizerDecodeWidth : GetReaderDecodePixelWidth();
            var estimatedBytes = (long)(totalPageHeight * Math.Max(1, decodeWidth) * 4.0);
            if (pageCount <= SingleChapterPrunePageBudget && estimatedBytes <= SingleChapterPruneByteBudget)
            {
                return false;
            }

            var viewport = ReaderScrollViewer?.ViewportHeight ?? 800;
            if (!double.IsFinite(viewport) || viewport <= 0)
            {
                viewport = 800;
            }

            var keepTop = Math.Max(0, GetReaderScrollVisibleOffset() - (2 * viewport));
            double contentY = 0;
            keepFrom = 0;
            for (var i = 0; i < PagesPanel.Items.Count; i++)
            {
                if (contentY >= keepTop)
                {
                    keepFrom = i;
                    break;
                }

                if (PagesPanel.Items[i] is FrameworkElement fe)
                {
                    var h = fe.ActualHeight > 0
                        ? fe.ActualHeight
                        : (double.IsFinite(fe.Height) && fe.Height > 0 ? fe.Height : 0);
                    contentY += h + fe.Margin.Top + fe.Margin.Bottom;
                }
            }

            if (keepFrom <= 0)
            {
                return false;
            }

            for (var i = sepIndices.Count - 1; i >= 0; i--)
            {
                if (sepIndices[i] <= keepFrom)
                {
                    keepFrom = sepIndices[i];
                    break;
                }
            }

            return keepFrom > 0;
        }
        catch
        {
            keepFrom = 0;
            return false;
        }
    }

    private void ApplyPruneScrollAdjustment(double removedHeight)
    {
        if (removedHeight <= 1 || !double.IsFinite(removedHeight) || ReaderScrollViewer is null)
        {
            return;
        }


        try
        {
            var current = ReaderScrollViewer.VerticalOffset;
            if (!double.IsFinite(current) || current < 0) current = 0;
            var desired = Math.Max(0, current - removedHeight);
            var delta = desired - current;
            if (Math.Abs(delta) < 0.5)
            {

                delta = -removedHeight;
            }

            SmoothScroll.AdjustOffsetsForHeaderChange(ReaderScrollViewer, delta);
        }
        catch
        {
            try
            {
                var next = Math.Max(0, ReaderScrollViewer.VerticalOffset - removedHeight);
                ReaderScrollViewer.ScrollToVerticalOffset(next);
            }
            catch { }
        }
    }


    private void ForceVirtualizerWindowToCurrentScroll()
    {
        if (!_usePageVirtualization || _pageVirtualizer is null || ReaderScrollViewer is null || _isWindowClosed)
        {
            return;
        }

        if (_pageVirtualizer.Model.Count == 0)
        {
            return;
        }

        try
        {
            var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;

            var animating = false;
            try { animating = SmoothScroll.IsAnimating(ReaderScrollViewer); } catch { }
            _pageVirtualizer.SyncWindowUnion(
                GetReaderScrollVisibleOffset(),
                GetReaderScrollAimOffset(),
                viewport,
                isAnimating: animating,
                force: !animating);

            _lastCullUtc = DateTime.MinValue;
            try { SyncPagePanelVisibility(unloadOffscreen: false); } catch { }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.virt", $"ForceVirtualizerWindowToCurrentScroll failed: {ex.Message}");
        }
    }

    private readonly struct ReaderScrollAnchor
    {
        public double ViewerOffset { get; init; }
        public double SpringTarget { get; init; }
        public double OldMax { get; init; }
        public bool WasAnimating { get; init; }
    }

    private ReaderScrollAnchor CaptureReaderScrollAnchor()
    {
        double offset = 0;
        double oldMax = 0;
        var animating = false;
        try
        {
            if (ReaderScrollViewer is not null)
            {
                offset = ReaderScrollViewer.VerticalOffset;
                if (!double.IsFinite(offset) || offset < 0) offset = 0;
                var raw = ReaderScrollViewer.ScrollableHeight;
                oldMax = double.IsFinite(raw) ? Math.Max(0, raw) : 0;
            }
        }
        catch { }

        double target = offset;
        try
        {
            if (ReaderScrollViewer is not null
                && SmoothScroll.TryGetVerticalTarget(ReaderScrollViewer, out var t)
                && double.IsFinite(t))
            {
                target = Math.Max(offset, t);
            }
        }
        catch { }

        try { animating = ReaderScrollViewer is not null && SmoothScroll.IsAnimating(ReaderScrollViewer); } catch { }

        if (_usePageVirtualization && _pageVirtualizer is not null && ReaderScrollViewer is not null)
        {
            var modelMax = Math.Max(0.0, _pageVirtualizer.Model.TotalHeight - Math.Max(1, ReaderScrollViewer.ViewportHeight));
            if (double.IsFinite(modelMax) && modelMax > oldMax)
            {
                oldMax = modelMax;
            }
        }

        return new ReaderScrollAnchor
        {
            ViewerOffset = offset,
            SpringTarget = target,
            OldMax = oldMax,
            WasAnimating = animating,
        };
    }


    private void RestoreReaderScrollAnchor(ReaderScrollAnchor anchor, double scrollableBeforeAppend)
    {
        if (ReaderScrollViewer is null || _isWindowClosed)
        {
            return;
        }

        try
        {
            double newMax = 0;
            try
            {
                var raw = ReaderScrollViewer.ScrollableHeight;
                newMax = double.IsFinite(raw) ? Math.Max(0, raw) : 0;
            }
            catch { }

            if (_usePageVirtualization && _pageVirtualizer is not null)
            {
                var modelMax = Math.Max(0.0, _pageVirtualizer.Model.TotalHeight - Math.Max(1, ReaderScrollViewer.ViewportHeight));
                if (double.IsFinite(modelMax))
                {
                    newMax = Math.Max(newMax, modelMax);
                }
            }

            var oldMax = Math.Max(anchor.OldMax, scrollableBeforeAppend);
            if (double.IsFinite(oldMax) && double.IsFinite(newMax) && newMax > oldMax + 0.5)
            {
                SmoothScroll.AdjustTargetForExtentGrowth(ReaderScrollViewer, oldMax, newMax);
            }

            var current = ReaderScrollViewer.VerticalOffset;
            if (!double.IsFinite(current) || current < 0) current = 0;

            var viewportH = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;

            if (ContinuousReadScrollHelper.ShouldRestoreViewportAfterExtentGrowth(
                    preOffset: anchor.ViewerOffset,
                    postOffset: current,
                    oldMax: oldMax,
                    newMax: newMax,
                    viewportHeight: viewportH))
            {


                var restore = Math.Clamp(anchor.ViewerOffset, 0, Math.Max(0, newMax));
                try
                {
                    if (SmoothScroll.IsAnimating(ReaderScrollViewer) || anchor.WasAnimating)
                    {

                        ReaderScrollViewer.ScrollToVerticalOffset(restore);
                    }
                    else
                    {

                        SmoothScroll.ForceOffset(ReaderScrollViewer, restore, null, newMax);
                    }
                }
                catch
                {
                    try { ReaderScrollViewer.ScrollToVerticalOffset(restore); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader", $"RestoreReaderScrollAnchor failed: {ex.Message}");
        }
    }


    private void FinalizeContinuousAppendScroll(double scrollableBeforeAppend, ReaderScrollAnchor anchor)
    {
        if (ReaderScrollViewer is null || _isWindowClosed || !CanTouchUi)
        {
            return;
        }

        void ApplyExtentGrowthAndVirt()
        {
            if (!CanTouchUi || ReaderScrollViewer is null)
            {
                return;
            }

            try
            {
                if (IsScrollbarThumbDragging())
                {
                    return;
                }

                RestoreReaderScrollAnchor(anchor, scrollableBeforeAppend);
                ForceVirtualizerWindowToCurrentScroll();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("reader", $"FinalizeContinuousAppendScroll failed: {ex.Message}");
                try { ForceVirtualizerWindowToCurrentScroll(); } catch { }
            }
        }

        try { ApplyExtentGrowthAndVirt(); } catch { }


        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)(() =>
        {
            try { ApplyExtentGrowthAndVirt(); } catch { }
        }));
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, (Action)(() =>
        {
            try
            {
                RestoreReaderScrollAnchor(anchor, scrollableBeforeAppend);
                ForceVirtualizerWindowToCurrentScroll();
            }
            catch { }
        }));
    }

    private void BeginPinScrollTop(long sessionId)
    {
        _pinScrollTopSessionId = sessionId;

        _pinScrollTopUntilUtc = DateTime.UtcNow.AddMilliseconds(1600);
    }

    private void EndPinScrollTop(long sessionId)
    {
        if (_pinScrollTopSessionId == sessionId)
        {
            _pinScrollTopSessionId = 0;
            _pinScrollTopUntilUtc = DateTime.MinValue;
        }
    }

    private bool ShouldPinScrollTop()
        => !_isWindowClosed
           && _pinScrollTopSessionId != 0
           && _pinScrollTopSessionId == _chapterSessionId
           && DateTime.UtcNow <= _pinScrollTopUntilUtc

           && _userScrolledAwayFromTopSessionId != _chapterSessionId;


    private void EnsureReaderScrollAtChapterTop(bool force = false)
    {
        if (_isWindowClosed || ReaderScrollViewer is null)
        {
            return;
        }


        if (WantsPanelResume && _resumeSessionId == _chapterSessionId)
        {
            return;
        }


        if (_userScrolledAwayFromTopSessionId == _chapterSessionId)
        {
            EndPinScrollTop(_chapterSessionId);
            return;
        }

        if (!force && !ShouldPinScrollTop())
        {
            return;
        }

        try
        {
            if (PagesPanel?.RenderTransform is TranslateTransform tx)
            {
                tx.BeginAnimation(TranslateTransform.XProperty, null);
                tx.BeginAnimation(TranslateTransform.YProperty, null);
                tx.X = 0;
                tx.Y = 0;
            }
        }
        catch { }

        try
        {
            SmoothScroll.ForceOffset(ReaderScrollViewer, 0, 0);
        }
        catch
        {
            try { ReaderScrollViewer.ScrollToVerticalOffset(0); } catch { }
            try { ReaderScrollViewer.ScrollToHorizontalOffset(0); } catch { }
        }


        if (force || ShouldPinScrollTop())
        {
            try
            {
                if (ReaderScrollViewer.VerticalOffset > 0.5)
                {
                    ReaderScrollViewer.ScrollToVerticalOffset(0);
                    SmoothScroll.ForceOffset(ReaderScrollViewer, 0, 0);
                }
            }
            catch { }
        }
    }


    private void QueueHeightAnchorCorrection(double correction, double oldMax, bool extentGrowth)
    {
        if (_isWindowClosed || ReaderScrollViewer is null)
            return;

        if (_pendingHeightCorrectionSessionId != _chapterSessionId)
        {
            _pendingHeightCorrectionSessionId = _chapterSessionId;
            _pendingHeightAnchorCorrection = 0;
            _pendingHeightCorrectionOldMax = double.NaN;
            _pendingHeightExtentGrowth = false;
        }

        _pendingHeightAnchorCorrection += correction;
        if (double.IsFinite(oldMax)
            && (!double.IsFinite(_pendingHeightCorrectionOldMax) || oldMax < _pendingHeightCorrectionOldMax))
        {
            _pendingHeightCorrectionOldMax = oldMax;
        }

        _pendingHeightExtentGrowth |= extentGrowth;
        if (_pendingHeightAnchorCorrectionScheduled)
            return;

        _pendingHeightAnchorCorrectionScheduled = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _pendingHeightAnchorCorrectionScheduled = false;
            if (_isWindowClosed
                || ReaderScrollViewer is null
                || _pendingHeightCorrectionSessionId != _chapterSessionId)
            {
                return;
            }

            var pendingCorrection = _pendingHeightAnchorCorrection;
            var pendingOldMax = _pendingHeightCorrectionOldMax;
            var pendingExtentGrowth = _pendingHeightExtentGrowth;
            _pendingHeightAnchorCorrection = 0;
            _pendingHeightCorrectionOldMax = double.NaN;
            _pendingHeightExtentGrowth = false;

            try
            {
                if (Math.Abs(pendingCorrection) > 0.5)
                {
                    SmoothScroll.AdjustOffsetsForHeaderChange(ReaderScrollViewer, pendingCorrection);
                }
                else if (pendingExtentGrowth && double.IsFinite(pendingOldMax))
                {
                    var newMax = SmoothScroll.GetMaxVerticalOffset(ReaderScrollViewer);
                    SmoothScroll.AdjustTargetForExtentGrowth(ReaderScrollViewer, pendingOldMax, newMax);
                }
            }
            catch { }
        }));
    }

    private void NotifyStripHeightFromContainer(Border container, double newHeight, double? aspectRatio)
    {
        if (_pageVirtualizer is null || !_usePageVirtualization || !double.IsFinite(newHeight) || newHeight < 1)
        {
            return;
        }

        var index = ReaderPageVirtualizer.GetStripIndex(container);
        if (container.Tag is ReaderPageVisualInfo urlInfo && !string.IsNullOrWhiteSpace(urlInfo.PageUrl))
        {
            index = _pageVirtualizer.Model.FindPageIndexByUrl(
                urlInfo.PageUrl,
                index >= 0 ? index : urlInfo.StripIndex);
        }
        else if (index < 0 && container.Tag is ReaderPageVisualInfo info)
        {
            index = info.StripIndex;
        }

        if (index < 0 || index >= _pageVirtualizer.Model.Count)
        {
            return;
        }

        var stripItem = _pageVirtualizer.Model[index];
        if (newHeight < stripItem.Height - 0.5
            && !stripItem.HasDecodedContent
            && (container.Tag as ReaderPageVisualInfo)?.HasDecodedContent != true)
        {
            return;
        }


        if (ShouldPinScrollTop())
        {
            _ = _pageVirtualizer.NotifyPageHeight(index, newHeight, aspectRatio);
            EnsureReaderScrollAtChapterTop(force: true);
            PushAmbientLayoutsFromStrip();
            return;
        }


        if (WantsPanelResume
            && _resumeSessionId == _chapterSessionId
            && !_resumeDismissedByUser
            && DateTime.UtcNow <= _resumeAnchorUntilUtc)
        {
            _ = _pageVirtualizer.NotifyPageHeight(index, newHeight, aspectRatio);
            try { TryApplyPendingResume(_resumeSessionId, forceReapply: true); } catch { }
            PushAmbientLayoutsFromStrip();
            return;
        }


        if (DateTime.UtcNow <= _zoomScrollGuardUntilUtc)
        {
            var guardTop = _pageVirtualizer.Model.GetTop(index);
            var oldH = index < _pageVirtualizer.Model.Count
                ? _pageVirtualizer.Model[index].Height
                : newHeight;
            var guardDelta = _pageVirtualizer.NotifyPageHeight(index, newHeight, aspectRatio);

            if (Math.Abs(guardDelta) >= 0.5)
            {
                var guardOldBottom = guardTop + oldH;

                if (double.IsFinite(_pendingZoomRestoreScroll) && guardOldBottom <= _pendingZoomRestoreScroll + 1)
                {
                    _pendingZoomRestoreScroll = Math.Max(0, _pendingZoomRestoreScroll + guardDelta);
                }
                else if (double.IsFinite(_zoomAnchorContentFocusY) && guardOldBottom <= _zoomAnchorContentFocusY + 1)
                {
                    _zoomAnchorContentFocusY += guardDelta;
                    if (double.IsFinite(_zoomAnchorViewportY) && _zoomAnchorViewportY >= 0)
                    {
                        _pendingZoomRestoreScroll = Math.Max(0, _zoomAnchorContentFocusY - _zoomAnchorViewportY);
                    }
                }
            }

            if (double.IsFinite(_pendingZoomRestoreScroll))
            {
                RestoreScrollAfterZoom(_pendingZoomRestoreScroll);
            }

            PushAmbientLayoutsFromStrip();
            return;
        }

        var oldMax = 0.0;
        try { oldMax = SmoothScroll.GetMaxVerticalOffset(ReaderScrollViewer); } catch { }
        var top = _pageVirtualizer.Model.GetTop(index);


        var anchorScroll = ReaderScrollViewer.VerticalOffset;
        if (_pendingHeightAnchorCorrectionScheduled && _pendingHeightCorrectionSessionId == _chapterSessionId)
        {
            anchorScroll += _pendingHeightAnchorCorrection;
        }

        var delta = _pageVirtualizer.NotifyPageHeight(index, newHeight, aspectRatio);
        if (Math.Abs(delta) < 0.5)
        {
            return;
        }


        var oldHeight = newHeight - delta;
        var oldBottom = top + oldHeight;
        var correction = 0.0;
        if (oldBottom <= anchorScroll + 1)
        {
            correction = delta;
        }
        else if (top < anchorScroll && oldHeight > 1)
        {
            correction = delta * Math.Clamp((anchorScroll - top) / oldHeight, 0.0, 1.0);
        }


        QueueHeightAnchorCorrection(correction, oldMax, delta > 0);

        PushAmbientLayoutsFromStrip();
    }

    private static void NoteDecodePixelWidth(ReaderPageVisualInfo info, int resultPixelWidth, int requestedDecodeWidth, string? pageUrl = null)
    {
        if (resultPixelWidth <= 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(pageUrl))
        {
            try
            {
                if (Services.ImageCacheService.Instance.TryGetCachedFilePath(pageUrl, out var cachedPath)
                    && !string.IsNullOrWhiteSpace(cachedPath)
                    && Services.ImageCacheService.TryGetSourceDimensions(cachedPath, out var sourceWidth, out _)
                    && sourceWidth > 0)
                {
                    info.DecodeWidthCapped = sourceWidth <= resultPixelWidth + 2;
                    if (info.DecodeWidthCapped)
                    {
                        info.DecodeWidthPressureLimited = false;
                    }

                    info.LastDecodePixelWidth = Math.Max(info.LastDecodePixelWidth, resultPixelWidth);
                    return;
                }
            }
            catch { }
        }

        var pressure = Services.ImageCacheService.GetMemoryPressureLevel();
        var pressureFloor = pressure switch
        {
            Services.MemoryPressureLevel.Critical => 512,
            Services.MemoryPressureLevel.High => 640,
            Services.MemoryPressureLevel.Moderate => 768,
            _ => int.MaxValue,
        };


        var looksLikePressureClamp = pressure >= Services.MemoryPressureLevel.Moderate
            && resultPixelWidth <= pressureFloor + 16
            && requestedDecodeWidth > resultPixelWidth + 8;

        if (looksLikePressureClamp)
        {
            info.DecodeWidthPressureLimited = true;

            info.DecodeWidthCapped = false;
        }
        else
        {

            if (pressure < Services.MemoryPressureLevel.Moderate)
            {
                info.DecodeWidthPressureLimited = false;
            }

            if (requestedDecodeWidth > resultPixelWidth + 8
                && info.LastDecodePixelWidth > 0
                && resultPixelWidth <= info.LastDecodePixelWidth + 2
                && pressure < Services.MemoryPressureLevel.Moderate)
            {

                info.DecodeWidthCapped = true;
            }
            else if (resultPixelWidth > info.LastDecodePixelWidth + 8)
            {
                info.DecodeWidthCapped = false;
                info.DecodeWidthPressureLimited = false;
            }
        }

        info.LastDecodePixelWidth = Math.Max(info.LastDecodePixelWidth, resultPixelWidth);
    }

    private static double ResolveResumeFocusViewportY(double viewportHeight)
        => viewportHeight * ResumeFocusViewportFraction;

    private static double ResolveResumeFocusContentY(double scrollOffset, double viewportHeight)
        => scrollOffset + ResolveResumeFocusViewportY(viewportHeight);

    private void UpdatePagesPanelScalingMode(bool isAnimating)
    {
        if (PagesPanel is null || _pagesPanelLowQualityScaling == isAnimating)
        {
            return;
        }

        _pagesPanelLowQualityScaling = isAnimating;
        try
        {
            RenderOptions.SetBitmapScalingMode(
                PagesPanel,
                isAnimating ? BitmapScalingMode.LowQuality : BitmapScalingMode.HighQuality);
        }
        catch { }
    }

    private void RefreshCachedVisibleRange()
    {
        try
        {
            if (!_usePageVirtualization || _pageVirtualizer is null || _pageVirtualizer.Model.Count == 0 || ReaderScrollViewer is null)
            {
                _cachedVisibleRange = new ReaderVisibleRange { IsValid = false };
                return;
            }

            var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
            var scrollOff = GetReaderScrollVisibleOffset();
            var model = _pageVirtualizer.Model;
            var start = Math.Max(0, model.HitTestY(scrollOff));
            var end = Math.Max(start, model.HitTestY(scrollOff + viewport));
            _cachedVisibleRange = new ReaderVisibleRange
            {
                StartIndex = start,
                EndIndex = end,
                ScrollOffset = scrollOff,
                ViewportHeight = viewport,
                LayoutRevision = model.LayoutRevision,
                IsValid = true,
            };
        }
        catch
        {
            _cachedVisibleRange = new ReaderVisibleRange { IsValid = false };
        }
    }

    private bool TryGetCachedVisibleRange(out ReaderVisibleRange range)
    {
        range = _cachedVisibleRange;
        if (!range.IsValid || _pageVirtualizer is null || _pageVirtualizer.Model.Count == 0)
        {
            return false;
        }

        if (range.LayoutRevision != _pageVirtualizer.Model.LayoutRevision)
        {
            return false;
        }

        return true;
    }

    private void PersistReadingProgressCoast()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastCoastProgressSaveUtc).TotalMilliseconds < 750)
        {
            return;
        }

        try
        {
            if (!TryResolveVisibleResumeAnchor(out var chapterId, out var pageIndex, out var pageFraction, out var pageCount))
            {
                return;
            }

            _lastCoastProgressSaveUtc = now;
            ReadingProgressService.Instance.Save(_site, _details.Id, chapterId, pageIndex, pageFraction, pageCount);
            QueueCloudReadProgress(chapterId, pageIndex, pageFraction, pageCount);
        }
        catch { }
    }

    private void OnReaderScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isWindowClosed || !CanTouchUi)
        {
            return;
        }

        try
        {
            bool isDraggingScrollbar = IsScrollbarThumbDragging();

            if (isDraggingScrollbar)
                ReleaseScrollAnchorsForUserInput();

            var now = DateTime.UtcNow;
            var isSmoothAnimating = SmoothScroll.IsAnimating(ReaderScrollViewer);
            var isRecentWheelInput = (now - _lastWheelDirectionUtc).TotalMilliseconds is >= 0 and <= 200;
            var programmaticScroll = now <= _resumeProgrammaticScrollUntilUtc
                || now <= _zoomScrollGuardUntilUtc
                || ShouldPinScrollTop();
            var scrollViewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
            var isLargeJump = !programmaticScroll
                && double.IsFinite(scrollViewport) && scrollViewport > 0
                && Math.Abs(e.VerticalChange) >= scrollViewport * 0.9;
            bool isUserInitiatedScroll = isDraggingScrollbar || isSmoothAnimating || isRecentWheelInput || isLargeJump;

            UpdatePagesPanelScalingMode(isSmoothAnimating);
            RefreshCachedVisibleRange();


            if (Math.Abs(e.VerticalChange) >= 1.0 && ReaderScrollViewer.VerticalOffset > 8)
            {
                var pinActive = _pinScrollTopSessionId != 0
                    && _pinScrollTopSessionId == _chapterSessionId
                    && DateTime.UtcNow <= _pinScrollTopUntilUtc
                    && _userScrolledAwayFromTopSessionId != _chapterSessionId;

                if (pinActive)
                {
                    if (isUserInitiatedScroll)
                    {
                        _userScrolledAwayFromTopSessionId = _chapterSessionId;
                        EndPinScrollTop(_chapterSessionId);
                    }
                    else
                    {

                        EnsureReaderScrollAtChapterTop(force: true);
                    }
                }
                else
                {
                    _userScrolledAwayFromTopSessionId = _chapterSessionId;
                    if (_pinScrollTopSessionId == _chapterSessionId)
                    {
                        EndPinScrollTop(_chapterSessionId);
                    }
                }
            }


            if (Math.Abs(e.VerticalChange) >= 1.0 || isDraggingScrollbar)
            {
                _pendingZoomRestoreScroll = double.NaN;
                _zoomScrollGuardUntilUtc = DateTime.MinValue;
            }


            if (WantsPanelResume
                && _resumeApplied
                && _resumeSessionId == _chapterSessionId
                && isUserInitiatedScroll
                && Math.Abs(e.VerticalChange) >= 2.0
                && double.IsFinite(_lastResumeTargetOffset)
                && Math.Abs(ReaderScrollViewer.VerticalOffset - _lastResumeTargetOffset) > 120)
            {
                ReleaseScrollAnchorsForUserInput();
            }

            CommitPendingContinuousAppendIfVisible();


            if (_readerScrollbarWasDragging && !isDraggingScrollbar)
            {
                _lastCullUtc = DateTime.MinValue;
                ForceVirtualizerWindowToCurrentScroll();
                SyncPagePanelVisibility(unloadOffscreen: true);
                PersistReadingProgress(force: true);
                UpdatePageProgress();
            }


            var justSettledSmooth = _readerScrollWasAnimating && !isSmoothAnimating && !isDraggingScrollbar;
            if (justSettledSmooth)
            {
                try
                {
                    if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
                    {
                        _pageVirtualizer.ShrinkToSettledWindow(GetReaderScrollVisibleOffset(), scrollViewport);
                    }
                }
                catch { }

                try { MaybeQueueNearEndNextChapterPrefetch(); } catch { }
                try { MaybeAutoAppendNextChapter(); } catch { }
                UpdateContinueCtaBreatheState();
                UpdatePageProgress();
                PersistReadingProgress(force: true);
            }

            _readerScrollWasAnimating = isSmoothAnimating;
            _readerScrollbarWasDragging = isDraggingScrollbar;

            if (justSettledSmooth)
            {
                TrackChapterEndZone(now);

                return;
            }

            if (Math.Abs(e.VerticalChange) >= 0.5)
            {
                HideReaderCursor();
            }

            if (Math.Abs(e.VerticalChange) < 0.01 && !isSmoothAnimating && !isDraggingScrollbar)
            {
                UpdateContinueCtaBreatheState();
                return;
            }


            if (isLargeJump && !isDraggingScrollbar)
            {
                ReleaseScrollAnchorsForUserInput();
                try { ForceVirtualizerWindowToCurrentScroll(); } catch { }
                UpdatePageProgress();
                PersistReadingProgress(force: true);
            }


            if (isSmoothAnimating && !isDraggingScrollbar)
            {
                if (Math.Abs(e.VerticalChange) >= 0.5)
                {
                    SyncPagePanelVisibility(unloadOffscreen: false);
                }

                PersistReadingProgressCoast();
                TrackChapterEndZone(now);
                return;
            }

            if (isDraggingScrollbar)
            {
                try
                {

                    if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0
                        && Math.Abs(e.VerticalChange) >= 1)
                    {
                        var scrollOff = ReaderScrollViewer.VerticalOffset;
                        var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
                        _pageVirtualizer.SyncWindow(scrollOff, viewport, isAnimating: false, force: true);
                    }
                }
                catch { }
            }
            else
            {
                SyncPagePanelVisibility(unloadOffscreen: true);
            }

            TrackChapterEndZone(now);

            if (!isDraggingScrollbar)
            {
                try { MaybeQueueNearEndNextChapterPrefetch(); } catch { }
                try { MaybeAutoAppendNextChapter(); } catch { }
            }

            UpdateContinueCtaBreatheState();

            UpdatePageProgress();
            PersistReadingProgress(force: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnReaderScrollChanged failed.", ex);
        }
    }

    private void TrackChapterEndZone(DateTime now)
    {
        if (IsNearChapterEnd(170))
        {
            if (_chapterEndZoneEnteredUtc == DateTime.MinValue)
            {
                _chapterEndZoneEnteredUtc = now;
            }
        }
        else
        {
            _chapterEndZoneEnteredUtc = DateTime.MinValue;
        }
    }

    private bool IsNearChapterEnd(double threshold)
    {
        try
        {
            if (ReaderScrollViewer == null) return false;
            double raw = ReaderScrollViewer.ScrollableHeight;
            var maxOffset = double.IsFinite(raw) ? Math.Max(0.0, raw) : 0.0;

            if (maxOffset <= 1)
            {
                return HasAnyChapterPagesMounted();
            }

            return GetReaderScrollAimOffset() >= maxOffset - threshold;
        }
        catch { return false; }
    }

    private bool IsAtChapterEnd(double threshold)
    {
        try
        {
            if (ReaderScrollViewer == null) return false;
            double raw = ReaderScrollViewer.ScrollableHeight;
            var maxOffset = double.IsFinite(raw) ? Math.Max(0.0, raw) : 0.0;
            if (maxOffset <= 1)
            {
                return HasAnyChapterPagesMounted();
            }

            return GetReaderScrollAimOffset() >= maxOffset - threshold;
        }
        catch { return false; }
    }

    private bool HasAnyChapterPagesMounted()
    {
        try
        {
            if (_usePageVirtualization && _pageVirtualizer is not null)
            {
                for (var i = 0; i < _pageVirtualizer.Model.Count; i++)
                {
                    if (_pageVirtualizer.Model[i].Kind == ReaderStripKind.Page)
                    {
                        return true;
                    }
                }
            }

            if (PagesPanel is null)
            {
                return false;
            }

            foreach (var item in PagesPanel.Items)
            {
                if (item is Border { Tag: ReaderPageVisualInfo })
                {
                    return true;
                }
            }
        }
        catch { }

        return _currentChapterTotalPages > 0;
    }


    private bool IsScrollbarThumbDragging()
    {
        if (Mouse.Captured is Thumb thumb && thumb.IsDragging)
            return true;
        if (Stylus.Captured is Thumb stylusThumb && stylusThumb.IsDragging)
            return true;
        return _readerScrollbarThumbDragActive;
    }


    private void HookReaderScrollbarThumbDragTracking()
    {
        try
        {
            if (ReaderScrollViewer is null || _hookedScrollbarThumb is not null)
            {
                return;
            }

            var thumb = FindDescendantThumb(ReaderScrollViewer);
            if (thumb is null)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(HookReaderScrollbarThumbDragTracking));
                return;
            }

            _hookedScrollbarThumb = thumb;
            thumb.DragStarted += OnReaderScrollbarThumbDragStarted;
            thumb.DragCompleted += OnReaderScrollbarThumbDragCompleted;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.virt", $"Scrollbar thumb drag tracking hook failed: {ex.Message}");
        }
    }

    private void UnhookReaderScrollbarThumbDragTracking()
    {
        try
        {
            if (_hookedScrollbarThumb is not null)
            {
                _hookedScrollbarThumb.DragStarted -= OnReaderScrollbarThumbDragStarted;
                _hookedScrollbarThumb.DragCompleted -= OnReaderScrollbarThumbDragCompleted;
                _hookedScrollbarThumb = null;
            }

            _readerScrollbarThumbDragActive = false;
        }
        catch { }
    }

    private void OnReaderScrollbarThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        _readerScrollbarThumbDragActive = true;
    }

    private void OnReaderScrollbarThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _readerScrollbarThumbDragActive = false;
    }

    private static Thumb? FindDescendantThumb(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Thumb thumb)
            {
                return thumb;
            }

            var nested = FindDescendantThumb(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnReaderScrollViewerPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isWindowClosed || !CanTouchUi)
        {
            return;
        }


        if (!_readerScrollbarWasDragging && !IsScrollbarThumbDragging())
        {
            return;
        }

        try
        {
            _readerScrollbarWasDragging = false;
            _lastCullUtc = DateTime.MinValue;
            ForceVirtualizerWindowToCurrentScroll();
            SyncPagePanelVisibility(unloadOffscreen: true);
            PersistReadingProgress(force: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.virt", $"Scrollbar release rematerialize failed: {ex.Message}");
        }
    }

    private void UpdatePageProgress()
    {
        if (!CanTouchUi || _currentChapterTotalPages <= 0) return;

        try
        {
            var now = DateTime.UtcNow;
            if ((now - _lastPageProgressUpdateUtc).TotalMilliseconds < 120)
                return;
            _lastPageProgressUpdateUtc = now;

            var (current, total, chapterLabel) = ResolveVisibleChapterProgress();
            UpdateFocusModeProgressPill(current, total, chapterLabel);


            if (!UserPreferencesService.Instance.EnableReaderFocusMode)
            {
                try
                {
                    if (ReaderStatusText is null)
                    {
                        return;
                    }

                    var statusText = ReaderStatusText.Text ?? string.Empty;
                    if (!ReaderStatusCopy.IsReaderErrorStatus(statusText)
                        && !statusText.Contains("Reached end", StringComparison.Ordinal))
                    {
                        ReaderStatusText.Text = ReaderStatusCopy.FormatPageProgress(chapterLabel, current, total);
                    }
                }
                catch { }
            }
        }
        catch { }
    }


    private (int Current, int Total, string ChapterLabel) ResolveVisibleChapterProgress()
    {
        var info = FindMostVisiblePageInfo();
        if (info is not null && info.ChapterPageCount > 0 && info.ChapterPageNumber > 0)
        {
            return (info.ChapterPageNumber, info.ChapterPageCount, info.ChapterLabel);
        }

        int current = FindMostVisiblePageIndex() + 1;
        if (current < 1) current = 1;
        if (current > _currentChapterTotalPages) current = _currentChapterTotalPages;
        return (current, Math.Max(1, _currentChapterTotalPages), ChapterTitleText?.Text?.Trim() ?? "Chapter");
    }

    private void ApplyReaderFocusMode()
    {
        using var focusScope = PerfTelemetry.Track("reader.focus.apply.ms");
        if (!CanTouchUi)
        {
            return;
        }

        try
        {
            var enabled = UserPreferencesService.Instance.EnableReaderFocusMode;
            if (_appliedFocusModePref == enabled)
            {
                return;
            }

            _appliedFocusModePref = enabled;

            if (enabled)
            {
                try { _topBarHideTimer?.Stop(); } catch { }
                var version = ++_topBarVersion;
                
                TopBar.IsHitTestVisible = false;
                ReaderStatusFooter.IsHitTestVisible = false;

                if (!UserPreferencesService.Instance.ReduceMotion)
                {
                    SlideChromeOffset(TopBar, -6, TimeSpan.FromMilliseconds(200));
                    SlideChromeOffset(ReaderStatusFooter, 4, TimeSpan.FromMilliseconds(200));
                    var fadeTop = new DoubleAnimation(TopBar.Opacity, 0, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    fadeTop.Completed += (s, e) =>
                    {
                        if (_topBarVersion == version && UserPreferencesService.Instance.EnableReaderFocusMode)
                        {
                            TopBar.Visibility = Visibility.Collapsed;
                        }
                    };
                    TopBar.BeginAnimation(OpacityProperty, fadeTop);

                    var fadeFooter = new DoubleAnimation(ReaderStatusFooter.Opacity, 0, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    fadeFooter.Completed += (s, e) =>
                    {
                        if (_topBarVersion == version && UserPreferencesService.Instance.EnableReaderFocusMode)
                        {
                            ReaderStatusFooter.Visibility = Visibility.Collapsed;
                        }
                    };
                    ReaderStatusFooter.BeginAnimation(OpacityProperty, fadeFooter);
                }
                else
                {
                    TopBar.BeginAnimation(OpacityProperty, null);
                    ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
                    ResetChromeOffset(TopBar);
                    ResetChromeOffset(ReaderStatusFooter);
                    TopBar.Visibility = Visibility.Collapsed;
                    TopBar.Opacity = 0;
                    ReaderStatusFooter.Visibility = Visibility.Collapsed;
                    ReaderStatusFooter.Opacity = 0;
                }

                TopBarHoverActivationZone.Visibility = Visibility.Collapsed;
                TopBarHoverActivationZone.IsHitTestVisible = false;
                _topBarHidden = true;
                _topBarAnimationInFlight = false;

                try { ReaderMetaText.Visibility = Visibility.Collapsed; } catch { }

                try { FocusModeProgressPill.Visibility = Visibility.Collapsed; } catch { }
                try { FocusModeProgressPill.Opacity = 0; } catch { }
                _focusPillVisible = false;

                try { UpdateFocusPillShadowForIntensity(Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0)); } catch { }
            }
            else
            {
                try { HideFocusModeProgressPill(); } catch { }
                try { RestoreReaderChromeAfterFocusMode(); } catch { }
                try { ApplyReaderDiagnosticsVisibility(); } catch { }
                if (!UserPreferencesService.Instance.AutoHideReaderCursor)
                {
                    try { ShowReaderCursor(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "ApplyReaderFocusMode failed.", ex);

            try { _appliedFocusModePref = null; } catch { }
        }
    }

    private void RestoreReaderChromeAfterFocusMode()
    {
        using var restoreScope = PerfTelemetry.Track("reader.focus.restore.ms");
        _topBarHideTimer?.Stop();
        var version = ++_topBarVersion;
        TopBar.BeginAnimation(OpacityProperty, null);
        ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
        ResetChromeOffset(TopBar);
        ResetChromeOffset(ReaderStatusFooter);

        TopBar.Visibility = Visibility.Visible;
        TopBar.Opacity = 0;
        TopBar.IsHitTestVisible = false;
        TopBarHoverActivationZone.Visibility = Visibility.Collapsed;
        TopBarHoverActivationZone.IsHitTestVisible = false;
        _topBarHidden = true;
        _topBarAnimationInFlight = false;

        var showFooter = UserPreferencesService.Instance.ShowSourceHealthPanel;
        ReaderStatusFooter.Visibility = showFooter ? Visibility.Visible : Visibility.Collapsed;
        ReaderStatusFooter.IsHitTestVisible = false;
        ReaderStatusFooter.Opacity = 0;

        ApplyReaderStatusFooterVisibility();


        try { SetTopBarHidden(false); } catch { }
    }

    private DispatcherTimer? _ambientResyncTimer;

    private void ScheduleAmbientResyncAfterLayout()
    {
        if (!CanTouchUi || !IsAmbientRenderable())
        {
            return;
        }

        _ambientResyncTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _ambientResyncTimer.Tick -= OnAmbientResyncTimerTick;
        _ambientResyncTimer.Tick += OnAmbientResyncTimerTick;
        _ambientResyncTimer.Stop();
        _ambientResyncTimer.Start();
    }

    private void OnAmbientResyncTimerTick(object? sender, EventArgs e)
    {
        _ambientResyncTimer?.Stop();
        if (!CanTouchUi || !IsAmbientRenderable())
        {
            return;
        }

        try
        {


            _zoomController?.OnViewportChanged();
        }
        catch { }

        try
        {
            PushAmbientLayoutsFromStrip();
            _ambientBackdrop?.NotifyChapterReady();
            _ambientBackdrop?.NotifyPagesChanged();
        }
        catch { }
    }

    private void UpdateFocusModeProgressPill(int currentPage, int totalPages, string? chapterLabel)
    {
        using var pillScope = PerfTelemetry.Track("reader.focus.pill.ms");
        if (!UserPreferencesService.Instance.EnableReaderFocusMode || !CanTouchUi || totalPages <= 0)
        {
            return;
        }

        if (currentPage < 1) currentPage = 1;
        if (currentPage > totalPages) currentPage = totalPages;
        _lastFocusPillPage = currentPage;

        if (string.IsNullOrWhiteSpace(chapterLabel))
        {
            chapterLabel = ChapterTitleText?.Text?.Trim();
        }
        if (string.IsNullOrWhiteSpace(chapterLabel))
        {
            chapterLabel = "Chapter";
        }

        var pct = (int)Math.Round(100.0 * currentPage / totalPages);
        var pillText = $"{chapterLabel} · {currentPage}/{totalPages} · {pct}%";
        if (FocusModeProgressText != null && !string.Equals(FocusModeProgressText.Text, pillText, StringComparison.Ordinal))
        {
            FocusModeProgressText.Text = pillText;
        }


    }

    private void ShowFocusModeProgressPill(int currentPage, int totalPages, string? chapterLabel, bool autoHide = false)
    {
        using var showPillScope = PerfTelemetry.Track("reader.focus.pill.show.ms");
        if (!UserPreferencesService.Instance.EnableReaderFocusMode || !CanTouchUi || totalPages <= 0)
        {
            return;
        }

        if (currentPage < 1) currentPage = 1;
        if (currentPage > totalPages) currentPage = totalPages;
        _lastFocusPillPage = currentPage;

        if (string.IsNullOrWhiteSpace(chapterLabel))
        {
            chapterLabel = ChapterTitleText?.Text?.Trim();
        }
        if (string.IsNullOrWhiteSpace(chapterLabel))
        {
            chapterLabel = "Chapter";
        }

        var pct = (int)Math.Round(100.0 * currentPage / totalPages);
        var pillText = $"{chapterLabel} · {currentPage}/{totalPages} · {pct}%";
        if (FocusModeProgressText != null && !string.Equals(FocusModeProgressText.Text, pillText, StringComparison.Ordinal))
        {
            FocusModeProgressText.Text = pillText;
        }

        double intensity = Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0);
        double targetOpacity = 0.68 + (intensity * 0.27);
        bool allowMotion = !UserPreferencesService.Instance.ReduceMotion;

        var version = ++_focusPillVersion;
        var wasPillVisible = FocusModeProgressPill.Visibility == Visibility.Visible
            && FocusModeProgressPill.Opacity > 0.05;
        FocusModeProgressPill.Visibility = Visibility.Visible;

        if (allowMotion)
        {
            var currentOpacity = FocusModeProgressPill.Opacity;
            var fadeIn = new DoubleAnimation(currentOpacity, targetOpacity, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            FocusModeProgressPill.BeginAnimation(OpacityProperty, fadeIn);

            if (FocusModeProgressPill.RenderTransform is TranslateTransform tt)
            {
                if (!wasPillVisible)
                {
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                    tt.Y = -8;
                }

                var slide = new DoubleAnimation(tt.Y, 0, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                tt.BeginAnimation(TranslateTransform.YProperty, slide);
            }
        }
        else
        {
            FocusModeProgressPill.BeginAnimation(OpacityProperty, null);
            FocusModeProgressPill.Opacity = targetOpacity;
            if (FocusModeProgressPill.RenderTransform is TranslateTransform tt)
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = 0;
            }
        }

        _focusPillVisible = true;
        UpdateFocusPillShadowForIntensity(intensity);

        if (autoHide)
        {
            StartFocusPillHideTimer(delayMs: 2000);
        }
        else
        {
            _focusPillHideTimer?.Stop();
        }
    }

    private void StartFocusPillHideTimer(int delayMs = 1000)
    {
        if (_focusPillHideTimer == null)
        {
            _focusPillHideTimer = new DispatcherTimer();
            _focusPillHideTimer.Tick += OnFocusPillHideTimerTick;
        }
        _focusPillHideTimer.Stop();
        _focusPillHideTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _focusPillHideTimer.Start();
    }

    private void OnFocusPillMouseEnter(object sender, MouseEventArgs e)
    {
        if (!UserPreferencesService.Instance.EnableReaderFocusMode) return;
        _focusPillHideTimer?.Stop();
        ShowReaderCursor();
    }

    private void OnFocusPillMouseLeave(object sender, MouseEventArgs e)
    {
        if (!UserPreferencesService.Instance.EnableReaderFocusMode) return;
        if (_pointerNearTopEdge)
        {
            return;
        }
        StartFocusPillHideTimer(delayMs: 800);
    }

    private void OnFocusPillHideTimerTick(object? sender, EventArgs e)
    {
        _focusPillHideTimer?.Stop();
        var pill = FocusModeProgressPill;
        if (pill == null || !UserPreferencesService.Instance.EnableReaderFocusMode || !CanTouchUi)
        {
            if (pill != null)
            {
                pill.Visibility = Visibility.Collapsed;
                _focusPillVisible = false;
                if (pill.RenderTransform is TranslateTransform ttR) ttR.Y = 0;
            }
            return;
        }

        if (_pointerNearTopEdge || pill.IsMouseOver)
        {
            return;
        }

        bool allowMotion = !UserPreferencesService.Instance.ReduceMotion;
        var version = ++_focusPillVersion;

        if (allowMotion)
        {
            var fadeOut = new DoubleAnimation(pill.Opacity, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (_focusPillVersion == version)
                {
                    pill.Visibility = Visibility.Collapsed;
                    _focusPillVisible = false;
                    if (pill.RenderTransform is TranslateTransform tt2) tt2.Y = 0;
                }
            };
            if (pill.RenderTransform is TranslateTransform tt)
            {
                var slide = new DoubleAnimation(tt.Y, 4.0, TimeSpan.FromMilliseconds(200))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                tt.BeginAnimation(TranslateTransform.YProperty, slide);
            }
            pill.BeginAnimation(OpacityProperty, fadeOut);
        }
        else
        {
            pill.BeginAnimation(OpacityProperty, null);
            pill.Opacity = 0;
            if (pill.RenderTransform is TranslateTransform tt2)
            {
                tt2.BeginAnimation(TranslateTransform.YProperty, null);
                tt2.Y = 0;
            }
            pill.Visibility = Visibility.Collapsed;
            _focusPillVisible = false;
        }
    }

    private void HideFocusModeProgressPill()
    {
        _focusPillHideTimer?.Stop();
        _lastFocusPillPage = -1;
        _focusPillVisible = false;

        bool allowMotion = !UserPreferencesService.Instance.ReduceMotion;
        var version = ++_focusPillVersion;

        if (allowMotion)
        {
            var fade = new DoubleAnimation(FocusModeProgressPill.Opacity, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                if (_focusPillVersion == version)
                {
                    FocusModeProgressPill.Visibility = Visibility.Collapsed;
                }
            };
            FocusModeProgressPill.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            FocusModeProgressPill.BeginAnimation(OpacityProperty, null);
            FocusModeProgressPill.Opacity = 0;
            FocusModeProgressPill.Visibility = Visibility.Collapsed;
        }
    }

    private double ComputeFocusPillTargetOpacity()
    {
        double intensity = Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0);
        return 0.68 + (intensity * 0.27);
    }

    private void UpdateFocusPillShadowForIntensity(double intensity)
    {
        try
        {
            if (FocusModeProgressPill.Effect is not DropShadowEffect shadow)
            {
                shadow = new DropShadowEffect
                {
                    Color = ReaderChromeShadowColor(),
                    Direction = 270,
                    ShadowDepth = 0,
                    RenderingBias = RenderingBias.Performance
                };
                FocusModeProgressPill.Effect = shadow;
            }

            shadow.Color = ReaderChromeShadowColor();
            shadow.Opacity = 0.32 + (intensity * 0.18);
            shadow.BlurRadius = 9 + (intensity * 4);
        }
        catch { }
    }

    private static Color ReaderChromeShadowColor()
    {
        return ThemeService.ResourceColor("ThemePrimaryBlackColor");
    }

    private void OnReaderThemeChanged()
    {
        if (_isWindowClosed || !CanTouchUi) return;


        if (UserPreferencesService.Instance.EnableReaderFocusMode && _focusPillVisible)
        {
            double intensity = Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0);
            UpdateFocusPillShadowForIntensity(intensity);

            FocusModeProgressPill.BeginAnimation(OpacityProperty, null);
            FocusModeProgressPill.Opacity = ComputeFocusPillTargetOpacity();
        }
    }

    private bool IsContainerLikelyVisible(Border b)
    {
        if (b == null || ReaderScrollViewer == null) return false;
        try
        {
            if (b.Visibility != Visibility.Visible && b.ActualHeight < 1) return false;
            var vh = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 900;
            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {
                var model = _pageVirtualizer.Model;
                var hint = ReaderPageVirtualizer.GetStripIndex(b);
                var index = hint;
                if (b.Tag is ReaderPageVisualInfo info)
                {
                    index = model.FindPageIndexByUrl(info.PageUrl, hint >= 0 ? hint : info.StripIndex);
                }

                if (index < 0 || index >= model.Count)
                {
                    return false;
                }

                var scrollOff = GetReaderScrollVisibleOffset();
                var top = model.GetTop(index) - scrollOff;
                var bot = model.GetBottom(index) - scrollOff;
                return bot > -50 && top < vh + 50;
            }

            var topY = b.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
            var botY = topY + (b.ActualHeight > 0 ? b.ActualHeight : 600);
            return botY > -50 && topY < vh + 50;
        }
        catch { return false; }
    }

    private int FindMostVisiblePageIndex()
    {
        var (_, index) = FindMostVisiblePage();
        return index;
    }

    private ReaderPageVisualInfo? FindMostVisiblePageInfo()
        => FindMostVisiblePage().Info;

    private (ReaderPageVisualInfo? Info, int Index) FindMostVisiblePage()
    {
        if (PagesPanel == null || ReaderScrollViewer == null) return (null, 0);
        if (TryFindMostVisiblePageByModel(out var modelInfo, out var modelIndex))
        {
            return (modelInfo, modelIndex);
        }

        double bestVis = -1;
        int bestIdx = 0;
        ReaderPageVisualInfo? bestInfo = null;
        int pageIdx = 0;
        double viewportH = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;

        foreach (var b in PagesPanel.Items.OfType<Border>())
        {
            if (b.Tag is not ReaderPageVisualInfo info)
            {
                continue;
            }


            try
            {
                var topY = b.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y;
                double h = b.ActualHeight > 0
                    ? b.ActualHeight
                    : (info.LastHeight > 0 ? info.LastHeight : (b.Height > 0 && double.IsFinite(b.Height) ? b.Height : 600));
                var vis = Math.Min(viewportH, topY + h) - Math.Max(0, topY);
                if (vis > bestVis)
                {
                    bestVis = vis;
                    bestIdx = pageIdx;
                    bestInfo = info;
                }
            }
            catch { }

            pageIdx++;
        }
        return (bestInfo, bestIdx);
    }

    private bool TryFindMostVisiblePageByModel(out ReaderPageVisualInfo? info, out int pageIndex)
    {
        info = null;
        pageIndex = 0;
        try
        {
            if (!_usePageVirtualization || _pageVirtualizer is null || _pageVirtualizer.Model.Count == 0)
            {
                return false;
            }

            var model = _pageVirtualizer.Model;
            int start;
            int end;
            double scrollOff;
            double viewportH;
            if (TryGetCachedVisibleRange(out var cached))
            {
                start = cached.StartIndex;
                end = cached.EndIndex;
                scrollOff = cached.ScrollOffset;
                viewportH = cached.ViewportHeight;
            }
            else
            {
                viewportH = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
                scrollOff = GetReaderScrollVisibleOffset();
                start = Math.Max(0, model.HitTestY(scrollOff));
                end = Math.Max(start, model.HitTestY(scrollOff + viewportH));
            }

            double bestVis = -1;
            var bestStrip = -1;
            for (var i = start; i <= end; i++)
            {
                if (model[i].Kind != ReaderStripKind.Page)
                {
                    continue;
                }

                var top = model.GetTop(i) - scrollOff;
                var bottom = model.GetBottom(i) - scrollOff;
                var vis = Math.Min(viewportH, bottom) - Math.Max(0, top);
                if (vis > bestVis)
                {
                    bestVis = vis;
                    bestStrip = i;
                }
            }

            if (bestStrip < 0)
            {
                return false;
            }

            var ordinal = 0;
            for (var i = 0; i < bestStrip; i++)
            {
                if (model[i].Kind == ReaderStripKind.Page)
                {
                    ordinal++;
                }
            }

            pageIndex = ordinal;
            if (_pageVirtualizer.TryGetMaterializedPage(bestStrip, out var border)
                && border?.Tag is ReaderPageVisualInfo liveInfo)
            {
                info = liveInfo;
                return true;
            }

            var item = model[bestStrip];
            info = new ReaderPageVisualInfo(item.PageUrl ?? string.Empty)
            {
                ChapterPageNumber = item.ChapterPageNumber,
                ChapterPageCount = item.ChapterPageCount,
                ChapterLabel = item.ChapterLabel,
                ChapterId = item.ChapterId,
                AspectRatio = item.AspectRatio,
                HasDecodedContent = item.HasDecodedContent,
                LastDecodePixelWidth = item.LastDecodePixelWidth,
                DecodeWidthCapped = item.DecodeWidthCapped,
                LastHeight = item.Height,
                StripIndex = bestStrip,
            };
            return true;
        }
        catch
        {
            info = null;
            pageIndex = 0;
            return false;
        }
    }

    private static TranslateTransform? ChromeOffset(UIElement element) =>
        element.RenderTransform as TranslateTransform;

    private static void ResetChromeOffset(UIElement element)
    {
        if (ChromeOffset(element) is not TranslateTransform offset)
        {
            return;
        }

        offset.BeginAnimation(TranslateTransform.YProperty, null);
        offset.Y = 0;
    }

    private static void PlaceChromeOffset(UIElement element, double y)
    {
        if (ChromeOffset(element) is not TranslateTransform offset)
        {
            return;
        }

        offset.BeginAnimation(TranslateTransform.YProperty, null);
        offset.Y = y;
    }

    private void SlideChromeOffset(UIElement element, double to, TimeSpan duration)
    {
        if (ChromeOffset(element) is not TranslateTransform offset)
        {
            return;
        }

        if (UserPreferencesService.Instance.ReduceMotion)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
            return;
        }

        var slide = new DoubleAnimation(offset.Y, to, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        offset.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void SetTopBarHidden(bool hidden)
    {
        if (!CanTouchUi)
        {
            return;
        }

        if (UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            return;
        }

        if (!hidden && _topBarAnimationInFlight)
        {
            ++_topBarVersion;
            TopBar.BeginAnimation(OpacityProperty, null);
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
            ResetChromeOffset(TopBar);
            ResetChromeOffset(ReaderStatusFooter);
            TopBar.Visibility = Visibility.Visible;
            TopBar.IsHitTestVisible = true;
            TopBar.Opacity = 1;
            if (UserPreferencesService.Instance.ShowSourceHealthPanel)
            {
                ReaderStatusFooter.Visibility = Visibility.Visible;
                ReaderStatusFooter.IsHitTestVisible = true;
                ReaderStatusFooter.Opacity = 1;
            }

            _topBarHidden = false;
            _topBarAnimationInFlight = false;
            return;
        }

        if (hidden == _topBarHidden && !_topBarAnimationInFlight)
        {
            return;
        }

        if (_topBarAnimationInFlight && hidden)
        {
            ++_topBarVersion;
            TopBar.BeginAnimation(OpacityProperty, null);
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
            ResetChromeOffset(TopBar);
            ResetChromeOffset(ReaderStatusFooter);
            TopBar.IsHitTestVisible = false;
            TopBar.Opacity = 0;
            TopBar.Visibility = Visibility.Collapsed;
            if (ReaderStatusFooter.Visibility == Visibility.Visible)
            {
                ReaderStatusFooter.IsHitTestVisible = false;
                ReaderStatusFooter.Opacity = 0;
                ReaderStatusFooter.Visibility = Visibility.Collapsed;
            }

            _topBarHidden = true;
            _topBarAnimationInFlight = false;
            return;
        }

        if (_topBarAnimationInFlight)
        {
            return;
        }

        _topBarAnimationInFlight = true;
        TopBar.Visibility = Visibility.Visible;
        TopBar.BeginAnimation(OpacityProperty, null);

        var showFooter = UserPreferencesService.Instance.ShowSourceHealthPanel;
        if (showFooter)
        {
            ReaderStatusFooter.Visibility = Visibility.Visible;
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
        }

        var version = ++_topBarVersion;
        var duration = TimeSpan.FromMilliseconds(hidden ? 200 : 220);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var wasHidden = _topBarHidden || TopBar.Opacity <= 0.05;

        if (hidden)
        {
            TopBar.IsHitTestVisible = false;
            SlideChromeOffset(TopBar, -6, duration);
            if (showFooter)
            {
                SlideChromeOffset(ReaderStatusFooter, 4, duration);
            }
            var hide = new DoubleAnimation(TopBar.Opacity, 0, duration) { EasingFunction = easing };
            hide.Completed += (_, _) =>
            {
                if (_topBarVersion != version) return;
                _topBarHidden = true;
                _topBarAnimationInFlight = false;
                TopBar.Visibility = Visibility.Collapsed;
                ReaderStatusFooter.Visibility = Visibility.Collapsed;
            };
            TopBar.BeginAnimation(OpacityProperty, hide);

            if (showFooter)
            {
                ReaderStatusFooter.IsHitTestVisible = false;
                var footerHide = new DoubleAnimation(ReaderStatusFooter.Opacity, 0, duration) { EasingFunction = easing };
                ReaderStatusFooter.BeginAnimation(OpacityProperty, footerHide);
            }

            return;
        }

        TopBar.IsHitTestVisible = true;
        if (TopBar.Opacity <= 0.01) TopBar.Opacity = 0;
        if (wasHidden)
        {
            PlaceChromeOffset(TopBar, -8);
        }
        if (showFooter)
        {
            ReaderStatusFooter.IsHitTestVisible = true;
            if (ReaderStatusFooter.Opacity <= 0.01) ReaderStatusFooter.Opacity = 0;
            if (wasHidden)
            {
                PlaceChromeOffset(ReaderStatusFooter, 6);
            }
        }

        SlideChromeOffset(TopBar, 0, duration);
        if (showFooter)
        {
            SlideChromeOffset(ReaderStatusFooter, 0, duration);
        }

        var show = new DoubleAnimation(TopBar.Opacity, 1, duration) { EasingFunction = easing };
        show.Completed += (_, _) =>
        {
            if (_topBarVersion != version) return;
            _topBarHidden = false;
            _topBarAnimationInFlight = false;
        };
        TopBar.BeginAnimation(OpacityProperty, show);

        if (showFooter)
        {
            var footerShow = new DoubleAnimation(ReaderStatusFooter.Opacity, 1, duration) { EasingFunction = easing };
            ReaderStatusFooter.BeginAnimation(OpacityProperty, footerShow);
        }
    }

    private void UpdateContinueCtaBreatheState()
    {
        if (!CanTouchUi || UserPreferencesService.Instance.ReduceMotion)
        {
            return;
        }

        var hasNext = TopNextButton.IsEnabled;
        var shouldBreathe = hasNext && IsNearChapterEnd(170);
        if (shouldBreathe == _continueCtaBreatheActive)
        {
            return;
        }

        _continueCtaBreatheActive = shouldBreathe;

        TopNextButton.BeginAnimation(OpacityProperty, null);
        if (TopNextButton.RenderTransform is ScaleTransform existingScale)
        {
            existingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            existingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }

        if (!shouldBreathe)
        {
            TopNextButton.Opacity = 1;
            return;
        }

        if (TopNextButton.RenderTransform is not ScaleTransform breatheScale)
        {
            breatheScale = new ScaleTransform(1, 1);
            TopNextButton.RenderTransform = breatheScale;
            TopNextButton.RenderTransformOrigin = new Point(0.5, 0.5);
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var opacityPulse = new DoubleAnimation(0.90, 1.0, TimeSpan.FromMilliseconds(220))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2),
            EasingFunction = ease
        };
        var scalePulse = new DoubleAnimation(1.0, 1.025, TimeSpan.FromMilliseconds(220))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2),
            EasingFunction = ease
        };

        TopNextButton.BeginAnimation(OpacityProperty, opacityPulse);
        breatheScale.BeginAnimation(ScaleTransform.ScaleXProperty, scalePulse);
        breatheScale.BeginAnimation(ScaleTransform.ScaleYProperty, scalePulse);
    }


    private void ApplyReaderSideColor()
    {


        var colorHex = UserPreferencesService.Instance.ReaderSideColor;


        try
        {
            SetResourceReference(BackgroundProperty, "ThemePrimaryBlackBrush");
            RootGrid?.SetResourceReference(Panel.BackgroundProperty, "ThemePrimaryBlackBrush");
            BackdropDarkBase?.SetResourceReference(Border.BackgroundProperty, "ThemePrimaryBlackBrush");
        }
        catch { }


        if (IsAmbientPrefEnabled())
        {
            try
            {
                if (ReaderScrollContent is not null)
                {
                    ReaderScrollContent.Background = Brushes.Transparent;
                }
            }
            catch { }

            return;
        }

        try
        {
            // theme-audit-begin: Reader side gutters use the saved side colour. Pure black is the default so the page edge stays black.
            var color = (Color)ColorConverter.ConvertFromString(
                string.IsNullOrWhiteSpace(colorHex) ? ThemeService.DefaultReaderSideHex : colorHex);

            color = Color.FromRgb(color.R, color.G, color.B);
            var brush = new SolidColorBrush(color);
            if (brush.CanFreeze)
            {
                brush.Freeze();
            }


            ApplySolidSideGutter(LeftGutterAmbientFillA, brush);
            ApplySolidSideGutter(RightGutterAmbientFillA, brush);
            ApplySolidSideGutter(LeftGutterAmbientFillB, brush);
            ApplySolidSideGutter(RightGutterAmbientFillB, brush);


            if (ReaderScrollContent is not null)
            {
                ReaderScrollContent.Background = brush;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "Failed to apply reader side color.", ex);
            try
            {
                ApplyLiveSideGutter(LeftGutterAmbientFillA);
                ApplyLiveSideGutter(RightGutterAmbientFillA);
                ApplyLiveSideGutter(LeftGutterAmbientFillB);
                ApplyLiveSideGutter(RightGutterAmbientFillB);
                ReaderScrollContent?.SetResourceReference(Panel.BackgroundProperty, "ThemePrimaryBlackBrush");
            }
            catch { }
        }
        // theme-audit-end
    }

    private static void ApplySolidSideGutter(Border? gutter, Brush brush)
    {
        if (gutter is null)
        {
            return;
        }

        try
        {
            gutter.BeginAnimation(UIElement.OpacityProperty, null);
            gutter.Opacity = 1;
            gutter.Visibility = Visibility.Visible;
            gutter.Background = brush;
        }
        catch { }
    }

    private static void ApplyLiveSideGutter(Border? gutter)
    {
        if (gutter is null)
        {
            return;
        }

        try
        {
            gutter.BeginAnimation(UIElement.OpacityProperty, null);
            gutter.Opacity = 1;
            gutter.Visibility = Visibility.Visible;
            gutter.SetResourceReference(Border.BackgroundProperty, "ThemePrimaryBlackBrush");
        }
        catch { }
    }

    private void OnUserPreferencesChanged()
    {
        if (_isWindowClosed)
        {
            return;
        }

        QueueReaderPreferencesApply();
    }

    private void QueueReaderPreferencesApply()
    {
        if (_isWindowClosed || Interlocked.Exchange(ref _readerPreferencesApplyQueued, 1) != 0)
        {
            return;
        }

        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            Interlocked.Exchange(ref _readerPreferencesApplyQueued, 0);
            return;
        }

        try
        {


            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
            {
                Interlocked.Exchange(ref _readerPreferencesApplyQueued, 0);
                if (!CanTouchUi)
                {
                    return;
                }

                ApplyReaderPreferencesUi();
            }));
        }
        catch
        {
            Interlocked.Exchange(ref _readerPreferencesApplyQueued, 0);
        }
    }

    private void ApplyReaderPreferencesUi()
    {
        try
        {

            try
            {
                var wantVirt = UserPreferencesService.Instance.EnableReaderPageVirtualization;
                if (wantVirt != _usePageVirtualization)
                {
                    ApplyReaderVirtualizationPreference(fromUserToggle: true);
                }
            }
            catch { }

            var ambientEnabled = IsAmbientPrefEnabled();


            try { ApplyReaderFocusMode(); } catch { }

            try { ApplyReaderDiagnosticsVisibility(); } catch { }
            try { ApplyReaderStatusFooterVisibility(); } catch { }


            if (_appliedAmbientPref != ambientEnabled)
            {
                try { ApplyAmbientPreferences(); } catch { }
                _appliedAmbientPref = ambientEnabled;
            }
            else if (ambientEnabled)
            {


                try { _ambientBackdrop?.ApplyPreferences(); } catch { }
            }
            else
            {

                try { CollapseAmbientLayers(); } catch { }
            }

            try { ApplyReaderSideColor(); } catch { }


            if (UserPreferencesService.Instance.EnableReaderFocusMode && _focusPillVisible && CanTouchUi)
            {
                try
                {
                    double t = ComputeFocusPillTargetOpacity();
                    FocusModeProgressPill.BeginAnimation(OpacityProperty, null);
                    FocusModeProgressPill.Opacity = t;
                    UpdateFocusPillShadowForIntensity(Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "ApplyReaderPreferencesUi failed during mode change + chapter op.", ex);
        }
    }

    private void ApplyReaderStatusFooterVisibility()
    {
        if (!CanTouchUi || UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            return;
        }

        if (!_topBarHidden && UserPreferencesService.Instance.ShowSourceHealthPanel)
        {
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
            ReaderStatusFooter.Visibility = Visibility.Visible;
            ReaderStatusFooter.IsHitTestVisible = true;
            ReaderStatusFooter.Opacity = TopBar.Opacity;
        }
        else if (!UserPreferencesService.Instance.ShowSourceHealthPanel)
        {
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
            ReaderStatusFooter.Visibility = Visibility.Collapsed;
            ReaderStatusFooter.IsHitTestVisible = false;
        }
    }

    private void ApplyAmbientPreferences()
    {
        if (App.IsTestMode)
        {
            try { _ambientResyncTimer?.Stop(); } catch { }
            try { CollapseAmbientLayers(); } catch { }
            return;
        }

        using var ambientPrefScope = PerfTelemetry.Track("reader.ambient.prefs.ms");
        try
        {
            if (!IsAmbientPrefEnabled())
            {
                try { _ambientResyncTimer?.Stop(); } catch { }
                var exitDeferred = false;
                try { exitDeferred = CollapseAmbientLayers(); } catch { }
                if (!exitDeferred)
                {
                    try { _ambientBackdrop?.ApplyPreferences(); } catch { }
                }

                try { ApplyReaderSideColor(); } catch { }

                try { ApplyAmbientGutterColumnsOnly(); } catch { }
                _appliedAmbientPref = false;
                return;
            }


            if (!ApplyAmbientGutterColumnsOnly())
            {
                try { _zoomController?.OnViewportChanged(); } catch { }
            }

            try { EnsureAmbientBackdropVisibility(); } catch { }
            try { _ambientBackdrop?.ApplyPreferences(); } catch { }

            if (IsAmbientRenderable() && !_ambientFirstPaintHold)
            {
                try { ScheduleAmbientResyncAfterLayout(); } catch { }
            }

            try { UpdateAmbientCacheDiagnostics(); } catch { }
            _appliedAmbientPref = IsAmbientPrefEnabled();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "ApplyAmbientPreferences failed (chapter nav/append may be concurrent).", ex);
            try { CollapseAmbientLayers(); } catch { }
        }
    }


    private bool ApplyAmbientGutterColumnsOnly()
    {
        if (_zoomController is null || !CanTouchUi)
        {
            return false;
        }

        try
        {
            if (!_zoomController.HasValidViewport())
            {
                return false;
            }

            var layout = _zoomController.GetCurrentLayout();
            if (layout.VisualReaderWidth < 50)
            {
                return false;
            }

            var layoutChanged = false;
            layoutChanged |= SetColumnWidthIfChanged(CenterColumn, new GridLength(layout.VisualReaderWidth));
            layoutChanged |= SetColumnWidthIfChanged(LeftGutterColumn, new GridLength(layout.SideGutter));
            layoutChanged |= SetColumnWidthIfChanged(RightGutterColumn, new GridLength(layout.SideGutter));
            if (PagesPanel is not null && layout.VisualReaderWidth > 10)
            {
                if (!double.IsFinite(PagesPanel.Width)
                    || Math.Abs(PagesPanel.Width - layout.VisualReaderWidth) > 0.1)
                {
                    PagesPanel.Width = layout.VisualReaderWidth;
                    layoutChanged = true;
                }
            }

            var actualWidth = ReaderScrollViewer?.ActualWidth ?? 0;
            var scrollbarReserve = double.IsFinite(actualWidth)
                ? Math.Max(0, actualWidth - layout.ViewportWidth)
                : 0;
            layoutChanged |= SetColumnWidthIfChanged(AmbientLeftColumn, new GridLength(1, GridUnitType.Star));
            layoutChanged |= SetColumnWidthIfChanged(AmbientCenterColumn, new GridLength(layout.VisualReaderWidth, GridUnitType.Pixel));
            layoutChanged |= SetColumnWidthIfChanged(AmbientRightColumn, new GridLength(1, GridUnitType.Star));
            layoutChanged |= SetColumnWidthIfChanged(AmbientScrollbarColumn, new GridLength(scrollbarReserve, GridUnitType.Pixel));

            if (layoutChanged)
            {


                try
                {
                    AmbientStaticBackdrop?.InvalidateMeasure();
                    AmbientStaticBackdrop?.InvalidateArrange();
                }
                catch { }

                _ambientBackdrop?.NotifyPagesChanged();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool SetColumnWidthIfChanged(ColumnDefinition column, GridLength width)
    {
        var current = column.Width;
        if (current.GridUnitType == width.GridUnitType
            && Math.Abs(current.Value - width.Value) <= 0.1)
        {
            return false;
        }

        column.Width = width;
        return true;
    }


    private void HardSnapReaderChromeForRecovery()
    {
        if (!CanTouchUi)
        {
            return;
        }

        try
        {
            _topBarVersion++;
            _topBarAnimationInFlight = false;
            _appliedFocusModePref = null;

            TopBar.BeginAnimation(OpacityProperty, null);
            ReaderStatusFooter.BeginAnimation(OpacityProperty, null);
            ResetChromeOffset(TopBar);
            ResetChromeOffset(ReaderStatusFooter);

            var focus = UserPreferencesService.Instance.EnableReaderFocusMode;
            if (focus)
            {
                TopBar.Visibility = Visibility.Collapsed;
                TopBar.Opacity = 0;
                TopBar.IsHitTestVisible = false;
                ReaderStatusFooter.Visibility = Visibility.Collapsed;
                ReaderStatusFooter.Opacity = 0;
                ReaderStatusFooter.IsHitTestVisible = false;
                try { TopBarHoverActivationZone.Visibility = Visibility.Collapsed; } catch { }
                try { TopBarHoverActivationZone.IsHitTestVisible = false; } catch { }
                _topBarHidden = true;
            }
            else
            {
                try { HideFocusModeProgressPill(); } catch { }
                try { RestoreReaderChromeAfterFocusMode(); } catch { }
                try { ApplyReaderDiagnosticsVisibility(); } catch { }
                _topBarHidden = false;
            }

            _appliedFocusModePref = focus;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader", $"HardSnapReaderChromeForRecovery failed: {ex.Message}");
        }
    }

    private bool CollapseAmbientLayers()
    {
        if (App.IsTestMode || IsAmbientReduceMotionEnabled())
        {
            CollapseAmbientLayersImmediate();
            return false;
        }

        var version = ++_ambientExitFadeVersion;
        try
        {
            var rootOpacity = AmbientStaticBackdrop?.Opacity ?? 0.0;
            if (!double.IsFinite(rootOpacity) || rootOpacity <= 0.001)
            {
                CollapseAmbientLayersImmediate();
                return false;
            }

            AnimateAmbientExitOpacity(AmbientStaticBackdrop, () =>
            {
                if (version != _ambientExitFadeVersion || _isWindowClosed)
                    return;
                try { _ambientBackdrop?.CompleteExitFade(); } catch { }
                CollapseAmbientLayerVisuals();
            });
            AnimateAmbientExitOpacity(BackdropVignetteLayer, null);
            AnimateAmbientExitOpacity(BackdropDarkenLayer, null);
            return true;
        }
        catch
        {
            CollapseAmbientLayersImmediate();
            return false;
        }
    }

    private void CollapseAmbientLayersImmediate()
    {
        _ambientExitFadeVersion++;
        try { _ambientBackdrop?.ResetSession(); } catch { }
        CollapseAmbientLayerVisuals();
    }

    private void CollapseAmbientLayerVisuals()
    {
        try
        {
            AmbientStaticBackdrop.BeginAnimation(UIElement.OpacityProperty, null);
            AmbientStaticBackdrop.Opacity = 0;
            AmbientStaticBackdrop.Visibility = Visibility.Collapsed;
        }
        catch { }

        try
        {
            BackdropVignetteLayer.BeginAnimation(UIElement.OpacityProperty, null);
            BackdropDarkenLayer.BeginAnimation(UIElement.OpacityProperty, null);
            BackdropVignetteLayer.Visibility = Visibility.Collapsed;
            BackdropDarkenLayer.Visibility = Visibility.Collapsed;
            try { ApplyDpiToCachedLayers(); } catch { }
        }
        catch { }
    }

    private static void AnimateAmbientExitOpacity(UIElement? layer, Action? onCompleted)
    {
        if (layer is null)
        {
            onCompleted?.Invoke();
            return;
        }

        var current = layer.Opacity;
        if (!double.IsFinite(current))
            current = 0.0;
        current = Math.Clamp(current, 0.0, 1.0);
        if (current <= 0.001)
        {
            onCompleted?.Invoke();
            return;
        }

        var anim = new DoubleAnimation(current, 0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = Nf10.Desktop.Services.Ambient.SpringEase.Shared,
            FillBehavior = FillBehavior.HoldEnd,
        };
        if (onCompleted is not null)
        {
            anim.Completed += (_, _) =>
            {
                try { onCompleted(); } catch { }
            };
        }
        layer.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    private static bool IsAmbientReduceMotionEnabled()
    {
        try
        {
            if (UserPreferencesService.Instance.ReduceMotion)
                return true;
            return !SystemParameters.ClientAreaAnimation;
        }
        catch
        {
            return false;
        }
    }

    private bool IsAmbientPrefEnabled()
    {
        try
        {
            var prefs = UserPreferencesService.Instance;
            return !_isWindowClosed && (prefs.EnableReaderAmbientMode || prefs.EnableDynamicAmbientMotion);
        }
        catch { return false; }
    }

    private bool IsAmbientRenderable()
    {
        try
        {
            return IsAmbientPrefEnabled()
                && !_isChapterLoading
                && IsVisible
                && WindowState != WindowState.Minimized
                && IsActive
                && (PagesPanel?.Items.Count ?? 0) > 0;
        }
        catch { return false; }
    }

    private bool IsAmbientEngineEnabled()
        => IsAmbientRenderable();

    private void EnsureAmbientBackdropVisibility()
    {
        try
        {
            if (!IsAmbientPrefEnabled())
                return;

            if ((RenderCapability.Tier >> 16) == 0)
                return;

            _ambientExitFadeVersion++;
            try
            {
                AmbientStaticBackdrop?.BeginAnimation(UIElement.OpacityProperty, null);
                BackdropVignetteLayer?.BeginAnimation(UIElement.OpacityProperty, null);
                BackdropDarkenLayer?.BeginAnimation(UIElement.OpacityProperty, null);
            }
            catch { }

            if (AmbientStaticBackdrop != null)
            {
                AmbientStaticBackdrop.Visibility = Visibility.Visible;
                AmbientStaticBackdrop.Opacity = Math.Clamp(UserPreferencesService.Instance.AmbientIntensity, 0.0, 1.0);
            }
            if (BackdropVignetteLayer != null) BackdropVignetteLayer.Visibility = Visibility.Visible;
            if (BackdropDarkenLayer != null) BackdropDarkenLayer.Visibility = Visibility.Visible;
            try { ApplyDpiToCachedLayers(); } catch { }
        }
        catch { }
    }

    private void UpdateAmbientCacheDiagnostics()
    {
        if (!IsAmbientPrefEnabled() || !UserPreferencesService.Instance.ShowSourceHealthPanel)
            return;

        try
        {
            var cacheLine = _ambientBackdrop?.GetCacheDiagnostics();
            if (string.IsNullOrWhiteSpace(cacheLine))
                return;

            var baseMeta = ReaderMetaText.Text;
            var splitIndex = baseMeta.IndexOf(" | ambient ", StringComparison.Ordinal);
            if (splitIndex >= 0)
                baseMeta = baseMeta[..splitIndex];

            ReaderMetaText.Text = string.IsNullOrWhiteSpace(baseMeta)
                ? cacheLine
                : $"{baseMeta} | {cacheLine}";
            ScheduleReaderMetaFit();
        }
        catch { }
    }


    private static bool IsFocusWithinEditableControl(KeyEventArgs e)
    {
        var node = e.OriginalSource as DependencyObject ?? Keyboard.FocusedElement as DependencyObject;
        return HasAncestorOfType<TextBoxBase>(node)
            || HasAncestorOfType<PasswordBox>(node)
            || IsWithinEditableComboBox(node);
    }

    private static bool IsFocusWithinButtonControl(KeyEventArgs e)
    {
        var node = e.OriginalSource as DependencyObject ?? Keyboard.FocusedElement as DependencyObject;
        return HasAncestorOfType<ButtonBase>(node);
    }

    private static bool IsWithinEditableComboBox(DependencyObject? node)
    {
        var current = node;
        while (current is not null)
        {
            if (current is ComboBox combo && combo.IsEditable)
            {
                return true;
            }

            current = GetVisualOrLogicalParent(current);
        }

        return false;
    }

    private static bool HasAncestorOfType<T>(DependencyObject? node) where T : DependencyObject
    {
        var current = node;
        while (current is not null)
        {
            if (current is T)
            {
                return true;
            }

            current = GetVisualOrLogicalParent(current);
        }

        return false;
    }

    private static DependencyObject? GetVisualOrLogicalParent(DependencyObject node)
    {
        DependencyObject? parent = null;
        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            parent = VisualTreeHelper.GetParent(node);
        }

        return parent ?? LogicalTreeHelper.GetParent(node);
    }

    private async void OnReaderWindowKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (_isWindowClosed)
            {
                return;
            }

            if (IsFocusWithinEditableControl(e))
            {
                return;
            }

            switch (e.Key)
            {
                case Key.F11:
                        if (_isFullscreen)
                        {
                            ExitFullscreen();
                        }
                        else
                    {
                        EnterFullscreen();
                    }

                    SyncReaderViewportAfterWindowChromeChange();
                    e.Handled = true;
                    break;

                case Key.Escape:
                    if (_isFullscreen)
                    {
                        ExitFullscreen();
                        SyncReaderViewportAfterWindowChromeChange();
                        e.Handled = true;
                    }
                    break;

                case Key.Down:
                    ScrollReaderByViewport(+1, e, 0.18);
                    break;

                case Key.Up:
                    ScrollReaderByViewport(-1, e, 0.18);
                    break;

                case Key.Right:
                    if (TopNextButton.IsEnabled)
                    {
                        await NavigateChapterAsync(-1);
                        e.Handled = true;
                    }
                    break;

                case Key.PageDown:
                    if ((e.KeyboardDevice.Modifiers & ModifierKeys.Control) != 0)
                    {
                        if (TopNextButton.IsEnabled)
                        {
                            await NavigateChapterAsync(-1);
                            e.Handled = true;
                        }
                        break;
                    }

                    ScrollReaderByViewport(+1, e);
                    break;

                case Key.Left:
                    if (TopPrevButton.IsEnabled)
                    {
                        await NavigateChapterAsync(+1);
                        e.Handled = true;
                    }
                    break;

                case Key.PageUp:
                    if ((e.KeyboardDevice.Modifiers & ModifierKeys.Control) != 0)
                    {
                        if (TopPrevButton.IsEnabled)
                        {
                            await NavigateChapterAsync(+1);
                            e.Handled = true;
                        }
                        break;
                    }

                    ScrollReaderByViewport(-1, e);
                    break;

                case Key.Add:
                case Key.OemPlus:
                    SafeZoomAction(() => _zoomController?.StepZoom(ReaderZoomController.StepSize));
                    e.Handled = true;
                    break;

                case Key.Subtract:
                case Key.OemMinus:
                    SafeZoomAction(() => _zoomController?.StepZoom(-ReaderZoomController.StepSize));
                    e.Handled = true;
                    break;

                case Key.D0:
                case Key.NumPad0:
                    SafeZoomAction(() => _zoomController?.ResetZoom());
                    e.Handled = true;
                    break;

                case Key.Space:
                    if (IsFocusWithinButtonControl(e))
                    {
                        return;
                    }

                    ScrollReaderByViewport(
                        (e.KeyboardDevice.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1,
                        e);
                    break;

                case Key.Home:
                    ReleaseScrollAnchorsForUserInput();
                    HideReaderCursor();
                    SmoothScroll.ForceOffset(ReaderScrollViewer, 0);
                    e.Handled = true;
                    break;

                case Key.End:
                    ReleaseScrollAnchorsForUserInput();
                    HideReaderCursor();
                    if (ReaderScrollViewer != null)
                    {
                        double max = double.IsFinite(ReaderScrollViewer.ScrollableHeight) ? ReaderScrollViewer.ScrollableHeight : 0;
                        SmoothScroll.ForceOffset(ReaderScrollViewer, Math.Max(0, max));
                    }
                    e.Handled = true;
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "OnReaderWindowKeyDown failed.", ex);
        }
    }

    private void ScrollReaderByViewport(int direction, KeyEventArgs e, double viewportFraction = 0.85)
    {
        if (ReaderScrollViewer is null)
        {
            return;
        }

        ReleaseScrollAnchorsForUserInput();
        var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
        var fraction = Math.Clamp(viewportFraction, 0.05, 1.0);
        var delta = direction >= 0 ? viewport * fraction : -viewport * fraction;
        if (delta > 0)
        {
            _lastDownwardScrollIntentUtc = DateTime.UtcNow;
            _lastWheelDirectionUtc = _lastDownwardScrollIntentUtc;
            try { MaybeQueueNearEndNextChapterPrefetch(); } catch { }
            try { MaybeAutoAppendNextChapter(); } catch { }
        }

        HideReaderCursor();
        SmoothScroll.ScrollBy(ReaderScrollViewer, delta);
        e.Handled = true;
    }


    private void TryApplyPendingResume(long sessionId, bool forceReapply = false)
    {
        if (_resumePageIndex is null || _isWindowClosed || !CanTouchUi)
        {
            return;
        }

        if (sessionId != _chapterSessionId || _resumeSessionId != sessionId)
        {
            return;
        }

        if (!WantsPanelResume)
        {
            return;
        }

        var inAnchorWindow = DateTime.UtcNow <= _resumeAnchorUntilUtc;
        if (_resumeApplied && !forceReapply && !inAnchorWindow)
        {
            return;
        }


        if (_resumeApplied && forceReapply && !inAnchorWindow)
        {
            return;
        }

        var pageIndex = _resumePageIndex.Value;
        var fraction = _resumePageFraction;
        try
        {
            EndPinScrollTop(sessionId);

            _userScrolledAwayFromTopSessionId = sessionId;

            _resumeProgrammaticScrollUntilUtc = DateTime.UtcNow.AddMilliseconds(250);

            if (!TryScrollToChapterPage(pageIndex, fraction, out var appliedOffset))
            {
                AppLogger.Warn(
                    "reader.resume",
                    $"TryScrollToChapterPage failed page={pageIndex} fraction={fraction:0.###} retry={_resumeRetryCount}.");
                return;
            }

            var firstApply = !_resumeApplied;
            _resumeApplied = true;
            _lastResumeTargetOffset = appliedOffset;
            _resumeProgrammaticScrollUntilUtc = DateTime.UtcNow.AddMilliseconds(250);


            if (firstApply || inAnchorWindow)
            {
                var remainingMs = firstApply
                    ? 1800
                    : Math.Max(0, (_resumeAnchorUntilUtc - DateTime.UtcNow).TotalMilliseconds);
                if (firstApply)
                {
                    _resumeAnchorUntilUtc = DateTime.UtcNow.AddMilliseconds(1800);
                }
                else if (remainingMs < 400)
                {

                    _resumeAnchorUntilUtc = DateTime.UtcNow.AddMilliseconds(400);
                }
            }

            ForceVirtualizerWindowToCurrentScroll();

            try { SyncPagePanelVisibility(unloadOffscreen: false); } catch { }

            if (firstApply)
            {
                try
                {
                    var dest = ReadingResumeHelper.FormatContinueDestination(
                        _resumeTargetChapterId,
                        pageIndex,
                        fraction,
                        _currentChapterTotalPages);
                    if (ReaderStatusText is not null
                        && !UserPreferencesService.Instance.EnableReaderFocusMode)
                    {
                        var baseStatus = ReaderStatusText.Text ?? string.Empty;
                        if (!baseStatus.Contains("Resumed", StringComparison.OrdinalIgnoreCase))
                        {
                            ReaderStatusText.Text = string.IsNullOrWhiteSpace(baseStatus)
                                ? $"Resumed · {dest}"
                                : $"{baseStatus} · Resumed · {dest}";
                        }
                    }
                }
                catch { }
            }

            AppLogger.Info(
                "reader.resume",
                $"Restored panel page={pageIndex} fraction={fraction:0.###} offset={appliedOffset:0.#}.");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.resume", $"TryApplyPendingResume failed: {ex.Message}");
        }
    }

    private void ScheduleResumeRestoreRetries(long sessionId)
    {
        if (!WantsPanelResume || sessionId != _chapterSessionId)
        {
            return;
        }

        void Retry(string reason)
        {
            if (_isWindowClosed || sessionId != _chapterSessionId || !WantsPanelResume)
            {
                return;
            }


            if (_resumeDismissedByUser)
            {
                return;
            }


            if (_resumeApplied && DateTime.UtcNow > _resumeAnchorUntilUtc)
            {

                _panelResumePending = false;
                return;
            }

            _resumeRetryCount++;
            try
            {

                var force = !_resumeApplied || DateTime.UtcNow <= _resumeAnchorUntilUtc;
                TryApplyPendingResume(sessionId, forceReapply: force);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("reader.resume", $"Resume retry ({reason}) failed: {ex.Message}");
            }
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)(() => Retry("Loaded")));
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, (Action)(() => Retry("ContextIdle")));
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(() => Retry("ApplicationIdle")));


        _ = Task.Run(async () =>
        {
            foreach (var delayMs in new[] { 250, 600, 1200 })
            {
                try
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                }
                catch
                {
                    return;
                }

                if (_isWindowClosed)
                {
                    return;
                }

                try
                {
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() => Retry($"delay{delayMs}")));
                }
                catch
                {
                    return;
                }
            }


            try
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
                {
                    if (sessionId != _chapterSessionId)
                    {
                        return;
                    }

                    _panelResumePending = false;
                    if (!_resumeApplied && !_resumeDismissedByUser)
                    {

                        _resumeSessionId = 0;
                        AppLogger.Warn(
                            "reader.resume",
                            $"Panel resume abandoned after retries page={_resumePageIndex} fraction={_resumePageFraction:0.###}.");
                    }
                }));
            }
            catch
            {

            }
        });
    }

    private bool TryScrollToChapterPage(int pageIndex0Based, double pageFraction)
        => TryScrollToChapterPage(pageIndex0Based, pageFraction, out _);

    private bool TryScrollToChapterPage(int pageIndex0Based, double pageFraction, out double appliedOffset)
    {
        appliedOffset = 0;
        if (ReaderScrollViewer is null || _isWindowClosed)
        {
            return false;
        }

        pageIndex0Based = ReadingResumeHelper.SanitizePageIndex(pageIndex0Based);
        pageFraction = ReadingResumeHelper.SanitizePageFraction(pageFraction);

        double targetOffset = double.NaN;
        var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;

        var focusViewportY = ResolveResumeFocusViewportY(viewport);
        double? modelMaxOverride = null;


        if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
        {
            var model = _pageVirtualizer.Model;


            var preferChapterFraction = pageIndex0Based == 0
                && pageFraction <= 0.02
                && _resumeChapterScrollFraction > 0.02
                && model.TotalHeight > 1;

            var stripIndex = -1;
            if (!preferChapterFraction)
            {
                for (var i = 0; i < model.Count; i++)
                {
                    var item = model[i];
                    if (item.Kind != ReaderStripKind.Page)
                    {
                        continue;
                    }


                    if (!string.IsNullOrWhiteSpace(_resumeTargetChapterId)
                        && !string.IsNullOrWhiteSpace(item.ChapterId)
                        && !string.Equals(item.ChapterId, _resumeTargetChapterId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (item.ChapterPageNumber == pageIndex0Based + 1)
                    {
                        stripIndex = i;
                        break;
                    }
                }

                if (stripIndex < 0)
                {

                    var pageOrdinal = 0;
                    for (var i = 0; i < model.Count; i++)
                    {
                        if (model[i].Kind != ReaderStripKind.Page)
                        {
                            continue;
                        }

                        if (pageOrdinal == pageIndex0Based)
                        {
                            stripIndex = i;
                            break;
                        }

                        pageOrdinal++;
                    }
                }
            }

            if (stripIndex >= 0)
            {
                var top = model.GetTop(stripIndex);
                var height = Math.Max(1, model[stripIndex].Height);

                targetOffset = top + (height * pageFraction) - focusViewportY;

                _pageVirtualizer.SyncWindow(Math.Max(0, targetOffset), viewport, isAnimating: false, force: true);
            }
            else if (_resumeChapterScrollFraction > 0.02 && model.TotalHeight > 1)
            {

                if (TryGetChapterSpanHeight(model, _resumeTargetChapterId, out var chapterTop, out var chapterHeight)
                    && chapterHeight > 1)
                {
                    targetOffset = chapterTop + (chapterHeight * _resumeChapterScrollFraction) - focusViewportY;
                }
                else
                {
                    targetOffset = (model.TotalHeight * _resumeChapterScrollFraction) - focusViewportY;
                }

                _pageVirtualizer.SyncWindow(Math.Max(0, targetOffset), viewport, isAnimating: false, force: true);
            }
            else
            {
                return false;
            }


            var vh = Math.Max(1, viewport);
            var modelMax = Math.Max(0.0, model.TotalHeight - vh);
            if (double.IsFinite(modelMax))
            {
                modelMaxOverride = modelMax;
            }
        }
        else
        {

            var pages = PagesPanel?.Items.OfType<Border>().Where(b => b.Tag is ReaderPageVisualInfo).ToList();
            if (pages is null || pages.Count == 0)
            {
                return false;
            }


            if (pageIndex0Based == 0
                && pageFraction <= 0.02
                && _resumeChapterScrollFraction > 0.02)
            {
                double totalH = 0;
                foreach (var b in pages)
                {
                    var h = b.ActualHeight > 1 ? b.ActualHeight
                        : (b.Height > 1 ? b.Height : 600);
                    totalH += h + b.Margin.Top + b.Margin.Bottom;
                }

                if (totalH > 1)
                {
                    targetOffset = (totalH * _resumeChapterScrollFraction) - focusViewportY;
                }
            }

            if (!double.IsFinite(targetOffset))
            {
                var idx = Math.Min(pageIndex0Based, pages.Count - 1);
                var border = pages[idx];
                try
                {
                    var top = border.TransformToAncestor(ReaderScrollViewer).Transform(new Point(0, 0)).Y
                              + ReaderScrollViewer.VerticalOffset;
                    var h = border.ActualHeight > 1 ? border.ActualHeight
                        : (border.Height > 1 ? border.Height : 600);
                    targetOffset = top + (h * pageFraction) - focusViewportY;
                }
                catch
                {
                    return false;
                }
            }
        }

        if (!double.IsFinite(targetOffset) || targetOffset < 0)
        {
            targetOffset = 0;
        }

        try
        {

            var max = ReaderScrollViewer.ScrollableHeight;
            if (!double.IsFinite(max) || max < 0)
            {
                max = 0;
            }

            if (modelMaxOverride is double mo && mo > max)
            {
                max = mo;
            }

            if (max > 0)
            {
                targetOffset = Math.Min(targetOffset, max);
            }

            SmoothScroll.ResetTarget(ReaderScrollViewer);
            SmoothScroll.ForceOffset(ReaderScrollViewer, targetOffset, null, modelMaxOverride);
            ReaderScrollViewer.ScrollToVerticalOffset(targetOffset);
            appliedOffset = targetOffset;
            return true;
        }
        catch
        {
            return false;
        }
    }


    private static bool TryGetChapterSpanHeight(
        ReaderPageStripModel model,
        string? chapterId,
        out double chapterTop,
        out double chapterHeight)
    {
        chapterTop = 0;
        chapterHeight = 0;
        if (model is null || model.Count == 0)
        {
            return false;
        }

        var first = -1;
        var last = -1;
        for (var i = 0; i < model.Count; i++)
        {
            var item = model[i];
            if (item.Kind != ReaderStripKind.Page)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(chapterId)
                && !string.IsNullOrWhiteSpace(item.ChapterId)
                && !string.Equals(item.ChapterId, chapterId, StringComparison.OrdinalIgnoreCase))
            {
                if (first >= 0)
                {
                    break;
                }

                continue;
            }


            if (first < 0)
            {
                first = i;
            }

            last = i;


            if (string.IsNullOrWhiteSpace(chapterId) && i + 1 < model.Count)
            {
                var next = model[i + 1];
                if (next.Kind == ReaderStripKind.Page
                    && !string.IsNullOrWhiteSpace(item.ChapterId)
                    && !string.IsNullOrWhiteSpace(next.ChapterId)
                    && !string.Equals(item.ChapterId, next.ChapterId, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
        }

        if (first < 0 || last < 0)
        {
            return false;
        }

        chapterTop = model.GetTop(first);
        chapterHeight = model.GetBottom(last) - chapterTop;
        return chapterHeight > 1;
    }


    private void PersistReadingProgress(
        bool force,
        string? chapterIdOverride = null,
        int? pageIndexOverride = null,
        double? pageFractionOverride = null,
        int? pageCountOverride = null)
    {
        if (_isWindowClosed && !force)
        {
            return;
        }

        if (chapterIdOverride is null)
        {
            CommitPendingContinuousAppendIfVisible();
        }


        if (chapterIdOverride is null
            && WantsPanelResume
            && _resumeSessionId == _chapterSessionId
            && !_resumeApplied)
        {
            if (!force)
            {
                return;
            }

            if (_resumePageIndex is int resumePage
                && !string.IsNullOrWhiteSpace(_resumeTargetChapterId))
            {
                chapterIdOverride = _resumeTargetChapterId;
                pageIndexOverride = resumePage;
                pageFractionOverride = _resumePageFraction;
                if (pageCountOverride is null && _currentChapterTotalPages > 0)
                {
                    pageCountOverride = _currentChapterTotalPages;
                }
            }
        }

        var now = DateTime.UtcNow;
        if (!force && (now - _lastReadingProgressPersistUtc).TotalMilliseconds < 450)
        {
            return;
        }

        try
        {
            string chapterId;
            int pageIndex;
            double pageFraction;
            int pageCount;

            if (chapterIdOverride is not null && pageIndexOverride is not null)
            {
                chapterId = chapterIdOverride;
                pageIndex = ReadingResumeHelper.SanitizePageIndex(pageIndexOverride.Value);
                pageFraction = ReadingResumeHelper.SanitizePageFraction(pageFractionOverride ?? 0);
                pageCount = pageCountOverride is int pc && pc > 0
                    ? pc
                    : Math.Max(0, _currentChapterTotalPages);
            }
            else if (!TryResolveVisibleResumeAnchor(out chapterId, out pageIndex, out pageFraction, out pageCount))
            {
                // No visible page belongs to an open chapter. Writing page 0
                // here replaces a saved resume for a chapter the reader cleared
                // while its fetch was still running, or after that fetch failed.
                if (_isChapterLoading || !HasAnyChapterPagesMounted())
                {
                    return;
                }

                if (_readableChapters.Count == 0
                    || _currentChapterIndex < 0
                    || _currentChapterIndex >= _readableChapters.Count)
                {
                    return;
                }

                chapterId = _readableChapters[_currentChapterIndex].Id;
                pageIndex = 0;
                pageFraction = 0;
                pageCount = Math.Max(0, _currentChapterTotalPages);
            }

            if (string.IsNullOrWhiteSpace(chapterId))
            {
                return;
            }

            var chapterScrollFraction = 0d;
            try
            {
                if (ReaderScrollViewer is not null)
                {
                    var off = ReaderScrollViewer.VerticalOffset;
                    if (!double.IsFinite(off))
                    {
                        off = 0;
                    }


                    if (_usePageVirtualization
                        && _pageVirtualizer is not null
                        && _pageVirtualizer.Model.Count > 0
                        && TryGetChapterSpanHeight(
                            _pageVirtualizer.Model,
                            chapterId,
                            out var chapterTop,
                            out var chapterHeight)
                        && chapterHeight > 1)
                    {
                        chapterScrollFraction = Math.Clamp((off - chapterTop) / chapterHeight, 0, 1);
                    }
                    else
                    {
                        double totalH = 0;
                        if (_usePageVirtualization
                            && _pageVirtualizer is not null
                            && _pageVirtualizer.Model.TotalHeight > 1)
                        {

                            totalH = _pageVirtualizer.Model.TotalHeight;
                        }
                        else
                        {
                            var max = ReaderScrollViewer.ScrollableHeight;
                            var vh = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 0;
                            if (double.IsFinite(max) && max > 0)
                            {
                                totalH = max + vh;
                            }
                        }

                        if (totalH > 1)
                        {
                            chapterScrollFraction = Math.Clamp(off / totalH, 0, 1);
                        }
                    }
                }


                if (chapterScrollFraction <= 0 && pageCount > 0)
                {
                    chapterScrollFraction = Math.Clamp(
                        (pageIndex + pageFraction) / pageCount,
                        0,
                        1);
                }
            }
            catch { }

            _lastReadingProgressPersistUtc = now;
            ReadingProgressService.Instance.Save(
                _site,
                _details.Id,
                chapterId,
                pageIndex,
                pageFraction,
                pageCount,
                chapterScrollFraction);


            RecordHistory(chapterId);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.resume", $"PersistReadingProgress failed: {ex.Message}");
        }
    }

    private bool TryResolveVisibleResumeAnchor(
        out string chapterId,
        out int pageIndex0Based,
        out double pageFraction,
        out int pageCount)
    {
        chapterId = string.Empty;
        pageIndex0Based = 0;
        pageFraction = 0;
        pageCount = 0;

        if (ReaderScrollViewer is null)
        {
            return false;
        }

        try
        {
            var scrollOff = ReaderScrollViewer.VerticalOffset;
            var viewport = ReaderScrollViewer.ViewportHeight > 0 ? ReaderScrollViewer.ViewportHeight : 800;
            var focusY = ResolveResumeFocusContentY(scrollOff, viewport);

            if (_usePageVirtualization && _pageVirtualizer is not null && _pageVirtualizer.Model.Count > 0)
            {
                var model = _pageVirtualizer.Model;
                var index = model.HitTestY(focusY);
                if (index < 0)
                {
                    index = 0;
                }


                var pageIndex = index;
                if (pageIndex >= model.Count || model[pageIndex].Kind != ReaderStripKind.Page)
                {
                    pageIndex = -1;
                    for (var i = index; i < model.Count; i++)
                    {
                        if (model[i].Kind == ReaderStripKind.Page)
                        {
                            pageIndex = i;
                            break;
                        }
                    }

                    if (pageIndex < 0)
                    {
                        for (var i = index; i >= 0; i--)
                        {
                            if (model[i].Kind == ReaderStripKind.Page)
                            {
                                pageIndex = i;
                                break;
                            }
                        }
                    }
                }

                if (pageIndex < 0 || pageIndex >= model.Count)
                {
                    return false;
                }

                var item = model[pageIndex];
                chapterId = !string.IsNullOrWhiteSpace(item.ChapterId)
                    ? item.ChapterId
                    : (_readableChapters.ElementAtOrDefault(_currentChapterIndex)?.Id ?? string.Empty);
                pageIndex0Based = Math.Max(0, item.ChapterPageNumber - 1);
                pageCount = item.ChapterPageCount > 0 ? item.ChapterPageCount : Math.Max(0, _currentChapterTotalPages);
                var top = model.GetTop(pageIndex);
                var height = Math.Max(1, item.Height);
                pageFraction = ReadingResumeHelper.SanitizePageFraction((focusY - top) / height);
                return !string.IsNullOrWhiteSpace(chapterId);
            }

            var info = FindMostVisiblePageInfo();
            if (info is null)
            {
                return false;
            }

            chapterId = !string.IsNullOrWhiteSpace(info.ChapterId)
                ? info.ChapterId
                : (_readableChapters.ElementAtOrDefault(_currentChapterIndex)?.Id ?? string.Empty);
            pageIndex0Based = Math.Max(0, info.ChapterPageNumber - 1);
            pageCount = info.ChapterPageCount > 0 ? info.ChapterPageCount : Math.Max(0, _currentChapterTotalPages);
            pageFraction = 0;
            return !string.IsNullOrWhiteSpace(chapterId);
        }
        catch
        {
            return false;
        }
    }


    private static Dictionary<string, HashSet<string>> LoadHistory()
    {
        var empty = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var path = ProjectPaths.ReadHistoryPath(root);
            lock (MainWindow.ReadHistoryFileGate)
            {
                if (ReadHistoryStorage.TryRead(path, out var history))
                {
                    return history;
                }
            }
            return empty;
        }
        catch
        {
            return empty;
        }
    }


    private void MergeHistoryFromDisk(Dictionary<string, HashSet<string>> loaded)
    {
        foreach (var kv in loaded)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null)
            {
                continue;
            }

            if (!_history.TryGetValue(kv.Key, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _history[kv.Key] = set;
            }

            foreach (var chapterId in kv.Value)
            {
                if (!string.IsNullOrWhiteSpace(chapterId))
                {
                    set.Add(chapterId);
                }
            }
        }
    }

    private sealed record HistoryPersistenceRequest(
        Dictionary<string, List<string>> Snapshot,
        int MutationVersion,
        int Epoch);

    private bool HasUnpersistedHistory() =>
        Volatile.Read(ref _historyMutationVersion) > Volatile.Read(ref _persistedHistoryMutationVersion);

    private Dictionary<string, List<string>> CreateHistorySnapshot()
    {
        return _history.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            StringComparer.OrdinalIgnoreCase);
    }

    private void QueueHistoryPersistenceIfNeeded()
    {
        if (!_historyReady || !HasUnpersistedHistory())
        {
            return;
        }

        var request = new HistoryPersistenceRequest(
            CreateHistorySnapshot(),
            Volatile.Read(ref _historyMutationVersion),
            Volatile.Read(ref MainWindow.ReadHistoryEpoch));
        var startWorker = false;

        lock (_historyPersistenceGate)
        {
            _pendingHistoryPersistence = request;
            if (!_historyPersistenceWorkerRunning)
            {
                _historyPersistenceWorkerRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
        {
            _historyPersistenceWorkerTask = Task.Run(ProcessHistoryPersistenceQueue);
        }
    }

    private void ProcessHistoryPersistenceQueue()
    {
        while (true)
        {
            HistoryPersistenceRequest? request;
            lock (_historyPersistenceGate)
            {
                request = _pendingHistoryPersistence;
                _pendingHistoryPersistence = null;
                if (request is null)
                {
                    _historyPersistenceWorkerRunning = false;
                    return;
                }
            }

            try
            {
                if (!PersistHistorySnapshotToDisk(request))
                {
                    RequeueHistoryPersistenceAfterEpochMismatch(request);
                    continue;
                }

                AdvancePersistedHistoryMutationVersion(request.MutationVersion);
                MainWindow.NotifyReadHistoryPersisted();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("reader.history", $"Background history persistence failed: {ex.Message}");

                lock (_historyPersistenceGate)
                {
                    if (_pendingHistoryPersistence is null
                        || _pendingHistoryPersistence.MutationVersion <= request.MutationVersion)
                    {
                        _pendingHistoryPersistence = request;
                    }

                    _historyPersistenceWorkerRunning = false;
                }

                ScheduleHistoryPersistenceRetry();
                return;
            }
        }
    }

    private void RequeueHistoryPersistenceAfterEpochMismatch(HistoryPersistenceRequest request)
    {
        try
        {
            if (!HasUnpersistedHistory())
            {
                return;
            }

            if (request.MutationVersion < Volatile.Read(ref _historyMutationVersion))
            {
                return;
            }


            var fresh = new HistoryPersistenceRequest(
                request.Snapshot,
                request.MutationVersion,
                Volatile.Read(ref MainWindow.ReadHistoryEpoch));
            lock (_historyPersistenceGate)
            {
                if (_pendingHistoryPersistence is null
                    || _pendingHistoryPersistence.MutationVersion <= fresh.MutationVersion)
                {
                    _pendingHistoryPersistence = fresh;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.history", $"History requeue after epoch mismatch failed: {ex.Message}");
        }
    }

    private void ScheduleHistoryPersistenceRetry()
    {
        if (Interlocked.Exchange(ref _historyPersistenceRetryScheduled, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(750).ConfigureAwait(false);
                var startWorker = false;
                lock (_historyPersistenceGate)
                {
                    if (_pendingHistoryPersistence is not null && !_historyPersistenceWorkerRunning)
                    {
                        _historyPersistenceWorkerRunning = true;
                        startWorker = true;
                    }
                }

                if (startWorker)
                {
                    _historyPersistenceWorkerTask = Task.Run(ProcessHistoryPersistenceQueue);
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _historyPersistenceRetryScheduled, 0);
            }
        });
    }

    private static bool PersistHistorySnapshotToDisk(HistoryPersistenceRequest request)
    {
        if (request.Epoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
        {
            return false;
        }

        var root = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        var path = ProjectPaths.ReadHistoryPath(root);

        lock (MainWindow.ReadHistoryFileGate)
        {
            if (request.Epoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
            {
                return false;
            }

            var merged = ReadHistoryStorage.Normalize(request.Snapshot.Select(static pair =>
                new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value)));
            if (ReadHistoryStorage.TryRead(path, out var existing))
            {
                foreach (var (key, chapterIds) in existing)
                {
                    if (!merged.TryGetValue(key, out var destination))
                    {
                        destination = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        merged[key] = destination;
                    }

                    foreach (var chapterId in chapterIds)
                    {
                        destination.Add(chapterId);
                    }
                }

                merged = ReadHistoryStorage.Normalize(merged.Select(static pair =>
                    new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value)));
            }

            if (request.Epoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
            {
                return false;
            }

            AtomicFileWriter.WriteJsonAtomic(
                path,
                ReadHistoryStorage.ToSerializable(merged.Select(static pair =>
                    new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value))),
                new JsonSerializerOptions { WriteIndented = true },
                createBackup: true);
        }

        return true;
    }

    private void AdvancePersistedHistoryMutationVersion(int version)
    {
        while (true)
        {
            var observed = Volatile.Read(ref _persistedHistoryMutationVersion);
            if (observed >= version
                || Interlocked.CompareExchange(ref _persistedHistoryMutationVersion, version, observed) == observed)
            {
                return;
            }
        }
    }

    private string? _lastCloudProgressChapterId;
    private int? _lastCloudProgressPercent;
    private bool _analyticsChapterOpen;
    private string _analyticsSite = string.Empty;
    private string _analyticsSeriesId = string.Empty;
    private string _analyticsItemId = string.Empty;
    private string _analyticsItemName = string.Empty;
    private int? _analyticsProgressPercent;

    private void QueueCloudReadProgress(string chapterId, int pageIndex, double pageFraction, int pageCount)
    {
        var percent = ReadingResumeHelper.ComputeChapterReadPercent(false, true, pageIndex, pageFraction, pageCount);
        if (percent is not null
            && string.Equals(_analyticsItemId, chapterId, StringComparison.OrdinalIgnoreCase))
        {
            _analyticsProgressPercent = percent;
        }
        if (percent is null
            || (string.Equals(_lastCloudProgressChapterId, chapterId, StringComparison.OrdinalIgnoreCase)
                && _lastCloudProgressPercent == percent))
        {
            return;
        }

        var cloudHistoryOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
        if (cloudHistoryOwner is null)
        {
            return;
        }

        _lastCloudProgressChapterId = chapterId;
        _lastCloudProgressPercent = percent;
        var chapterName = _readableChapters
            .FirstOrDefault(c => string.Equals(c.Id, chapterId, StringComparison.OrdinalIgnoreCase))?.Name ?? chapterId;
        var site = _site;
        var seriesId = _details.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await OfflineSyncQueue.Instance.EnqueueReadHistoryAsync(
                    site,
                    seriesId,
                    chapterId,
                    chapterName,
                    cloudHistoryOwner.Value,
                    readPercent: percent,
                    progressPageIndex: pageIndex,
                    progressPageCount: pageCount,
                    progressPageFraction: pageFraction).ConfigureAwait(false);
                OfflineSyncQueue.Instance.RequestSyncIfReady();
            }
            catch (Exception ex)
            {
                AppLogger.Error("reader.history", "Failed to queue chapter progress for sync.", ex);
            }
        });
    }

    private void RecordHistory(string chapterId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(chapterId))
            {
                return;
            }

            chapterId = chapterId.Trim();
            var key = $"{_site}|{_details.Id}";
            if (!_history.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _history[key] = set;
            }

            if (set.Add(chapterId))
            {
                Interlocked.Increment(ref _historyMutationVersion);
                QueueHistoryPersistenceIfNeeded();


                var cloudHistoryOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
                if (cloudHistoryOwner is not null)
                {
                    var chapterName = _readableChapters
                        .FirstOrDefault(c => string.Equals(c.Id, chapterId, StringComparison.OrdinalIgnoreCase))?.Name ?? chapterId;
                    _ = Task.Run(async () =>
                    {
                        try
                        {


                            var progress = ReadingProgressService.Instance.TryGet(_site, _details.Id);
                            var sameChapter = progress is not null
                                && string.Equals(progress.ChapterId, chapterId, StringComparison.OrdinalIgnoreCase);
                            await OfflineSyncQueue.Instance.EnqueueReadHistoryAsync(
                                _site,
                                _details.Id,
                                chapterId,
                                chapterName,
                                cloudHistoryOwner.Value,
                                readPercent: sameChapter
                                    ? ReadingResumeHelper.ComputeChapterReadPercent(
                                        false,
                                        true,
                                        progress!.PageIndex,
                                        progress.PageFraction,
                                        progress.PageCount)
                                    : null,
                                progressPageIndex: sameChapter ? progress!.PageIndex : null,
                                progressPageCount: sameChapter ? progress!.PageCount : null,
                                progressPageFraction: sameChapter ? progress!.PageFraction : null).ConfigureAwait(false);
                            OfflineSyncQueue.Instance.RequestSyncIfReady();
                        }
                        catch
                        {

                        }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader.history", "RecordHistory failed.", ex);
        }
    }

    private void OnUserActivity(object? sender, InputEventArgs e)
    {
        _lastUserActivityTime = DateTime.UtcNow;
        if (e is MouseEventArgs mouseEvent && e.RoutedEvent == UIElement.PreviewMouseMoveEvent)
        {
            TryShowReaderCursorOnMouseMove(mouseEvent);
        }

        if (_isReadingSessionPaused)
        {
            _isReadingSessionPaused = false;
            if (_readableChapters.Count > 0 && _currentChapterIndex >= 0 && _currentChapterIndex < _readableChapters.Count)
            {
                var chapter = _readableChapters[_currentChapterIndex];
                BeginReadingAnalyticsSession(chapter);
                AppLogger.Info("reader.analytics", "Reading session resumed due to user activity.");
            }
        }
    }

    private void HideReaderCursor()
    {
        if (!UserPreferencesService.Instance.AutoHideReaderCursor || _readerCursorHidden || !CanTouchUi)
        {
            return;
        }

        if ((TopBar != null && TopBar.IsMouseOver)
            || _pointerNearTopEdge
            || (FocusModeProgressPill != null && FocusModeProgressPill.IsMouseOver))
        {
            return;
        }

        _readerCursorHidden = true;
        Cursor = Cursors.None;
        try
        {
            _readerPointerSample = Mouse.GetPosition(this);
        }
        catch
        {
            _readerPointerSample = new Point(double.NaN, double.NaN);
        }
    }

    private void ShowReaderCursor()
    {
        if (!_readerCursorHidden || !CanTouchUi)
        {
            return;
        }

        _readerCursorHidden = false;
        Cursor = null;
    }

    private void TryShowReaderCursorOnMouseMove(MouseEventArgs e)
    {
        if (!CanTouchUi)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (_readerCursorHidden)
        {
            if (double.IsNaN(_readerPointerSample.X) || double.IsNaN(_readerPointerSample.Y))
            {
                _readerPointerSample = pos;
                return;
            }

            var dx = pos.X - _readerPointerSample.X;
            var dy = pos.Y - _readerPointerSample.Y;
            var threshold = UserPreferencesService.Instance.ReaderCursorRevealDistance;
            if ((dx * dx) + (dy * dy) < threshold * threshold)
            {
                return;
            }

            ShowReaderCursor();
        }

        _readerPointerSample = pos;
    }

    private void OnIdleCheckTimerTick(object? sender, EventArgs e)
    {
        if (_isWindowClosed || _activeReadingSessionToken == Guid.Empty)
        {
            return;
        }

        if (DateTime.UtcNow - _lastUserActivityTime > TimeSpan.FromMinutes(3))
        {
            if (!_isReadingSessionPaused)
            {
                _isReadingSessionPaused = true;
                EndReadingAnalyticsSession();
                AppLogger.Info("reader.analytics", "Reading session paused due to inactivity.");
            }
        }
    }

    private void BeginReadingAnalyticsSession(ChapterItem chapter)
    {

        EndReadingAnalyticsSession();
        _analyticsSite = _site ?? string.Empty;
        _analyticsSeriesId = _details.Id ?? string.Empty;
        _analyticsItemId = chapter.Id ?? string.Empty;
        _analyticsItemName = chapter.Name ?? string.Empty;
        _analyticsProgressPercent = null;
        _analyticsChapterOpen = !string.IsNullOrWhiteSpace(_analyticsSeriesId)
            && !string.IsNullOrWhiteSpace(_analyticsItemId);

        if (!UserPreferencesService.Instance.EnableReadingInsights)
        {
            _activeReadingSessionToken = Guid.Empty;
            return;
        }

        _activeReadingSessionToken = ReadingAnalyticsService.Instance.BeginChapterSession(
            _analyticsSite,
            _analyticsSeriesId,
            _analyticsItemId,
            _analyticsItemName,
            _details.Title ?? string.Empty,
            _details.ImageUrl ?? string.Empty);
    }

    private void FinishReadingActivity()
    {
        if (!_analyticsChapterOpen)
        {
            return;
        }

        _analyticsChapterOpen = false;
        var percent = _analyticsProgressPercent;
        ActivityTrackingService.Instance.Record(
            ActivityTrackingService.BucketReading,
            percent >= 95 ? ActivityTrackingService.EventCompletion : ActivityTrackingService.EventDropoff,
            site: _analyticsSite,
            seriesId: _analyticsSeriesId,
            itemId: _analyticsItemId,
            itemName: _analyticsItemName,
            progressPercent: percent);
    }

    private void EndReadingAnalyticsSession()
    {
        FinishReadingActivity();
        if (_activeReadingSessionToken == Guid.Empty)
        {
            return;
        }

        ReadingAnalyticsService.Instance.EndChapterSession(_activeReadingSessionToken);
        _activeReadingSessionToken = Guid.Empty;
    }

    private void OnReaderClosed(object? sender, EventArgs e)
    {
        _isWindowClosed = true;
        _readerCursorHidden = false;
        Cursor = null;
        Mouse.OverrideCursor = null;
        try { CancelAndClearCts(ref _earlyChapterContentCts); } catch { }
        _earlyChapterContentTask = null;
        _earlyChapterContentChapterId = null;

        Loaded -= OnLoaded;
        MainWindow.ReadHistoryCleared -= OnReadHistoryCleared;
        PreviewKeyDown -= OnUserActivity;
        PreviewMouseMove -= OnUserActivity;
        PreviewMouseWheel -= OnUserActivity;
        PreviewMouseDown -= OnUserActivity;
        if (_idleCheckTimer is not null)
        {
            _idleCheckTimer.Stop();
            _idleCheckTimer.Tick -= OnIdleCheckTimerTick;
            _idleCheckTimer = null;
        }

        if (_topBarHideTimer is not null)
        {
            _topBarHideTimer.Stop();
            _topBarHideTimer.Tick -= OnTopBarHideTimerTick;
            _topBarHideTimer = null;
        }

        if (_ambientResyncTimer is not null)
        {
            _ambientResyncTimer.Stop();
            _ambientResyncTimer.Tick -= OnAmbientResyncTimerTick;
            _ambientResyncTimer = null;
        }

        if (_readerViewportLayoutDebounceTimer is not null)
        {
            _readerViewportLayoutDebounceTimer.Stop();
            _readerViewportLayoutDebounceTimer.Tick -= OnReaderViewportLayoutDebounceTick;
            _readerViewportLayoutDebounceTimer = null;
        }
        Interlocked.Exchange(ref _readerPreferencesApplyQueued, 0);

        if (_focusPillHideTimer is not null)
        {
            _focusPillHideTimer.Stop();
            _focusPillHideTimer.Tick -= OnFocusPillHideTimerTick;
            _focusPillHideTimer = null;
        }

        StateChanged -= OnReaderWindowStateChanged;
        DpiChanged -= OnReaderDpiChanged;
        Closed -= OnReaderClosed;
        UserPreferencesService.Instance.PreferencesChanged -= OnUserPreferencesChanged;
        ThemeService.ThemeChanged -= OnReaderThemeChanged;
        try
        {
            if (ReaderScrollViewer is not null)
            {
                ReaderScrollViewer.PreviewMouseLeftButtonUp -= OnReaderScrollViewerPreviewMouseLeftButtonUp;
            }
            UnhookReaderScrollbarThumbDragTracking();
        }
        catch { }

        try
        {
            if (ReaderScrollViewer is not null)
            {
                SmoothScroll.ResetTarget(ReaderScrollViewer);
            }
        }
        catch
        {

        }

        try { PersistReadingProgress(force: true); } catch { }
        try { ReadingProgressService.Instance.Flush(); } catch { }


        try
        {
            if (!_historyReady && HasUnpersistedHistory())
            {
                var loaded = LoadHistory();
                MergeHistoryFromDisk(loaded);
                _historyReady = true;
            }
            QueueHistoryPersistenceIfNeeded();
        }
        catch { }

        try
        {
            var historyTask = _historyPersistenceWorkerTask;
            if (historyTask is not null && !historyTask.IsCompleted)
            {
                _ = Task.Run(() =>
                {
                    try { historyTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
                });
            }
        }
        catch { }

        EndReadingAnalyticsSession();
        ClearViewportBitmapLru();
        _ambientFirstPaintHold = false;

        try
        {
            _loadCts?.Cancel();
            _prefetchCts?.Cancel();
            _hydrationCts?.Cancel();
            _zoomDecodeCts?.Cancel();
        }
        catch
        {

        }

        StopSpinnerPulse();
        try { ClearPageVisuals(); } catch { }


        CancelAndClearCts(ref _loadCts);
        CancelAndClearCts(ref _prefetchCts);
        CancelAndClearCts(ref _hydrationCts);
        CancelAndClearCts(ref _zoomDecodeCts);

        try
        {
            _zoomController?.FlushPendingLayout();
            _zoomController?.Dispose();
        }
        catch { }
        _zoomController = null;

        try
        {
            _ambientBackdrop?.Dispose();
        }
        catch { }
        _ambientBackdrop = null;

        try { ResetChapterEndAdvanceState(); } catch { }
        _autoAdvanceInProgress = false;


        PublishPresenceIfAllowed(() => DiscordRichPresenceService.Instance.PublishIdlePresence());
    }


    private void EnterFullscreen()
    {
        if (_isFullscreen || _isWindowClosed)
        {
            return;
        }

        try
        {
        _preFullscreenWindowState = WindowState;
        _preFullscreenWindowStyle = WindowStyle;
        _preFullscreenResizeMode = ResizeMode;
        _preFullscreenTopmost = Topmost;
        _preFullscreenWidth = Width > 0 ? Width : 1360;
        _preFullscreenHeight = Height > 0 ? Height : 920;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;

        Topmost = _preFullscreenTopmost;
        WindowState = WindowState.Normal;
        WindowState = WindowState.Maximized;
        _isFullscreen = true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "EnterFullscreen failed.", ex);
            _isFullscreen = false;
        }
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen || _isWindowClosed)
        {
            return;
        }

        try
        {
        WindowStyle = _preFullscreenWindowStyle;
        ResizeMode = _preFullscreenResizeMode;
        Topmost = _preFullscreenTopmost;
        WindowState = _preFullscreenWindowState;
        if (WindowState == WindowState.Normal)
        {
            Width = _preFullscreenWidth;
            Height = _preFullscreenHeight;
        }

        _isFullscreen = false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "ExitFullscreen failed.", ex);
            _isFullscreen = false;
        }
    }

    private void OnReaderWindowStateChanged(object? sender, EventArgs e)
    {
        if (_isWindowClosed)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            if (_activeReadingSessionToken != Guid.Empty && !_isReadingSessionPaused)
            {
                _isReadingSessionPaused = true;
                EndReadingAnalyticsSession();
                AppLogger.Info("reader.analytics", "Reading session paused because reader was minimized.");
            }
        }
        else if (_isReadingSessionPaused && WindowState != WindowState.Minimized)
        {


            var idleFor = DateTime.UtcNow - _lastUserActivityTime;
            if (idleFor < TimeSpan.FromMinutes(2)
                && _readableChapters.Count > 0
                && _currentChapterIndex >= 0
                && _currentChapterIndex < _readableChapters.Count)
            {
                _isReadingSessionPaused = false;
                var chapter = _readableChapters[_currentChapterIndex];
                BeginReadingAnalyticsSession(chapter);
                AppLogger.Info("reader.analytics", "Reading session resumed because reader was restored.");
            }
        }

        if (_isFullscreen
            && (WindowState == WindowState.Normal || WindowState == WindowState.Minimized))
        {
            _isFullscreen = false;
            WindowStyle = _preFullscreenWindowStyle;
            ResizeMode = _preFullscreenResizeMode;
            Topmost = _preFullscreenTopmost;
            if (WindowState == WindowState.Normal)
            {
                Width = _preFullscreenWidth;
                Height = _preFullscreenHeight;
            }

            SyncReaderViewportAfterWindowChromeChange();
        }

        RefreshAmbientPresentation();
    }

    private void OnReaderPresentationChanged(object? sender, EventArgs e)
        => RefreshAmbientPresentation();

    private void RefreshAmbientPresentation()
    {
        if (_isWindowClosed)
        {
            return;
        }

        try
        {


            _ambientBackdrop?.RefreshPresentationState();

            if (!IsAmbientRenderable())
            {
                return;
            }

            _ambientBackdrop?.ApplyPreferences();
            _ambientBackdrop?.NotifyPagesChanged();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("reader.ambient", $"RefreshAmbientPresentation failed: {ex.Message}");
        }
    }

    private Task EnsureInitialFullscreenAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (!CanTouchUi)
            {
                tcs.TrySetResult(false);
                return;
            }

            try
            {
                Activate();
                Topmost = true;
                EnterFullscreen();
                Topmost = false;
                SyncReaderViewportAfterWindowChromeChange();
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                AppLogger.Error("reader", "Deferred EnterFullscreen failed.", ex);
                tcs.TrySetResult(false);
            }
        });

        return tcs.Task;
    }

    private void SyncReaderViewportAfterWindowChromeChange()
    {
        if (_isWindowClosed || !CanTouchUi)
        {
            return;
        }

        try
        {
            _zoomController?.OnViewportChanged();
            _ambientBackdrop?.NotifyPagesChanged();
            RefreshVisiblePageDecodesIfNeeded();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reader", "SyncReaderViewportAfterWindowChromeChange failed.", ex);
        }
    }

    private static bool IsDescendantOf(DependencyObject ancestor, DependencyObject node)
    {
        var current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            DependencyObject? parent = null;
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            {
                parent = VisualTreeHelper.GetParent(current);
            }

            current = parent ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private DispatcherTimer? _topBarHideTimer;

    private void InitializeTopBarHoverLogic()
    {
        _topBarHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(800)
        };
        _topBarHideTimer.Tick += OnTopBarHideTimerTick;
    }

    private void OnTopBarHideTimerTick(object? sender, EventArgs e)
    {
        _topBarHideTimer?.Stop();
        if (UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            return;
        }

        if (TopBar != null && !TopBar.IsMouseOver && !_pointerNearTopEdge)
        {
            SetTopBarHidden(true);
        }
    }


    private void OnReaderWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (_isWindowClosed || !CanTouchUi)
        {
            return;
        }

        try
        {
            var relativeTo = RootGrid is not null ? (IInputElement)RootGrid : this;
            var near = e.GetPosition(relativeTo).Y <= TopEdgeRevealThresholdPx;
            if (near == _pointerNearTopEdge)
            {
                return;
            }

            _pointerNearTopEdge = near;
            if (near)
            {
                OnTopBarHoverActivationZoneMouseEnter(sender, e);
            }
            else
            {
                OnTopBarHoverActivationZoneMouseLeave(sender, e);
            }
        }
        catch { }
    }

    private void OnTopBarHoverActivationZoneMouseEnter(object sender, MouseEventArgs e)
    {
        ShowReaderCursor();

        if (UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            if (!CanTouchUi || _isWindowClosed) return;
            var (cur, tot, label) = ResolveVisibleChapterProgress();
            ShowFocusModeProgressPill(cur, tot, label, autoHide: false);
            return;
        }

        if (_topBarHideTimer != null)
        {
            _topBarHideTimer.Stop();
        }
        SetTopBarHidden(false);
    }

    private void OnTopBarHoverActivationZoneMouseLeave(object sender, MouseEventArgs e)
    {
        if (UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            if (FocusModeProgressPill != null && FocusModeProgressPill.IsMouseOver)
            {
                return;
            }
            StartFocusPillHideTimer(delayMs: 800);
            return;
        }

        if (_topBarHideTimer != null)
        {
            _topBarHideTimer.Start();
        }
    }

    private void OnTopBarMouseEnter(object sender, MouseEventArgs e)
    {
        if (_topBarHideTimer != null)
        {
            _topBarHideTimer.Stop();
        }
    }

    private void OnTopBarMouseLeave(object sender, MouseEventArgs e)
    {
        if (UserPreferencesService.Instance.EnableReaderFocusMode)
        {
            return;
        }

        if (_topBarHideTimer != null)
        {
            _topBarHideTimer.Start();
        }
    }

}
