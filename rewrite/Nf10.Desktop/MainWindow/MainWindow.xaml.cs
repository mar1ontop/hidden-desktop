using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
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
using Nf10.Desktop.Controls;
using Nf10.Desktop.Utilities;
using System.Threading;

namespace Nf10.Desktop;

public partial class MainWindow : Window
{
    public static bool GlobalAnimationsPaused { get; set; } = false;


    public static bool ShouldRunDecorativeAnimations =>
        !GlobalAnimationsPaused && !UserPreferencesService.Instance.ReduceMotion;

    private bool _gpuRenderingSuspendedByWindow;
    private bool _latestShimmersPausedForScroll;
    private bool _popularShimmersPausedForScroll;
    private long _dashboardOfflineTransitionGeneration;


    private bool? _lastAppliedOfflineChromeState;


    private bool ShouldPauseGpuRendering() =>
        _isWindowClosed ||
        _gpuRenderingSuspendedByWindow ||
        _isTrayMinimized ||
        !IsVisible ||
        WindowState == WindowState.Minimized;

    private void UpdateGpuRenderingSuspended()
    {
        var suspended = _isTrayMinimized || !IsVisible || WindowState == WindowState.Minimized;
        if (_gpuRenderingSuspendedByWindow == suspended)
        {
            return;
        }

        _gpuRenderingSuspendedByWindow = suspended;
        if (suspended)
        {
            StopHeroAutoScroll();
            GlobalAnimationsPaused = true;
            SetMainWindowEntranceFinalState();
            StopRefreshIconSpin();
            SkeletonShimmerAnimator.PauseAllActiveShimmers();
            return;
        }

        GlobalAnimationsPaused = UserPreferencesService.Instance.ReduceMotion;
        OnHeroAutoScrollWindowPresentationChanged();
        OnSeriesBackdropWindowPresentationChanged();
        SkeletonShimmerAnimator.ResumeAllActiveShimmers();
    }


    public static void SafeBeginAnimation(UIElement target, DependencyProperty property, AnimationTimeline animation)
    {
        if (!ShouldRunDecorativeAnimations) return;
        target.BeginAnimation(property, animation);
    }


    public static void SafeBeginAnimation(Animatable target, DependencyProperty property, AnimationTimeline animation)
    {
        if (!ShouldRunDecorativeAnimations) return;
        target.BeginAnimation(property, animation);
    }


    private void BeginMainWindowEntrance()
    {
        if (MainWindowRootGrid is null)
        {
            return;
        }

        MainWindowRootGrid.BeginAnimation(UIElement.OpacityProperty, null);
        MainWindowRootGrid.Opacity = 1;
        if (!ShouldRunDecorativeAnimations)
        {
            return;
        }

        var entrance = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        MainWindowRootGrid.BeginAnimation(UIElement.OpacityProperty, entrance, HandoffBehavior.SnapshotAndReplace);
    }

    private void SetMainWindowEntranceFinalState()
    {
        if (MainWindowRootGrid is null)
        {
            return;
        }

        MainWindowRootGrid.BeginAnimation(UIElement.OpacityProperty, null);
        MainWindowRootGrid.Opacity = 1;
    }
    private enum DashboardPopulateMode
    {
        Content,
        LoadingSkeleton,
        EmptyState,
    }

    private enum TopCommandBarDensity
    {
        Full,
        Compact,
        IconOnly,
    }

    private readonly IScraperService _scraperService;
    private readonly DashboardRenderer _dashboardRenderer;
    private readonly SourceHealthService _sourceHealthService = new();
    private readonly Dictionary<string, string> _cloudflareVerifiedAtUtc = new();
    private readonly string _cloudflareStateFilePath = Path.Combine(
        AppDataPaths.LocalApplicationData,
        "NF10",
        "cloudflare_state.json");

    private string _currentSite = SiteNameHelper.GetDefaultSite();
    private readonly List<string> _adapterSources = [];
    private readonly List<string> _catalogSources = [];
    private bool _isInitialized;


    private readonly LatestItemsCollection _latestItems = new();
    private readonly ObservableCollection<UIElement> _popularItems = new();
    private HomePayload? _currentPayload;
    private HomePayload? _homePayload;
    private int _loadVersion;
    private int _seriesLoadVersion;
    private int _seriesLoadingOverlayTransitionVersion;
    private int _searchPopularSectionTransitionVersion;
    private int _bookmarkUpdatePopupTransitionVersion;
    private int _seriesChapterRenderVersion;
    private CancellationTokenSource? _seriesLoadCts;
    private bool _seriesLoadCancelledByUser;
    private MangaDetails? _activeSeriesDetails;
    private IReadOnlyList<ChapterItem> _activeSeriesChapters = [];
    private string _activeSeriesSite = SiteNameHelper.GetDefaultSite();
    private AnimeAudioFilter _currentAnimeAudioFilter = AnimeAudioFilter.All;


    private PendingSeriesMigration? _pendingSeriesMigration;

    private bool _seriesSortNewest;
    private string _seriesFullDescription = string.Empty;
    private bool _seriesDescriptionExpanded;
    private readonly System.Collections.ObjectModel.ObservableCollection<Models.SeriesChapterRowVm> _seriesChapterRows = new();
    private readonly Dictionary<string, Models.SeriesChapterRowVm> _seriesChapterRowById = new(StringComparer.OrdinalIgnoreCase);
    private bool _seriesChapterListBound;
    private readonly ConcurrentDictionary<string, string> _latestChapterByCardKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _latestChapterTextBlocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LatestFeedState> _latestFeedStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SourceHomeCacheState> _sourceHomePayloadCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _dashboardDeferredRenderCts;
    private CancellationTokenSource? _dashboardDeferredLatestCts;
    private CancellationTokenSource? _dashboardDeferredPopularCts;
    private CancellationTokenSource? _sourceRefreshCts;
    private CancellationTokenSource? _sourcePreloadCts;
    private CancellationTokenSource? _latestLoadMoreCts;
    private bool _latestLoadMoreInProgress;
    private int _latestRenderedRowCount;
    private readonly HashSet<string> _latestPaginationInitInFlight = new(StringComparer.OrdinalIgnoreCase);
    private Button? _latestLoadMoreButton;
    private bool _latestLoadMoreBottomHintShown;
    private bool _wasInSeriesModeBeforeProfile;
    private MangaCard? _profileResumeSeriesCard;
    private bool _profileSeriesLoadWasIncomplete;
    private ScrollViewer? _latestPanelScrollViewer;
    private ScrollViewer? _popularPanelScrollViewer;
    private ScrollViewer? _seriesChapterScrollViewer;
    private bool _latestScrollUiRefreshQueued;
    private bool _popularScrollUiRefreshQueued;
    private int _latestBackToTopAnimationVersion;
    private bool _latestBackToTopTargetVisible;
    private readonly DispatcherTimer _searchActivePulseTimer;
    private Storyboard? _searchActivePulseStoryboard;
    private readonly DispatcherTimer _searchUiRefreshDebounce;
    private CancellationTokenSource? _searchSnapshotBuildCts;
    private DateTime _lastSearchGridRenderUtc = DateTime.MinValue;
    private string? _lastRenderedSearchSourceStatusSignature;
    private string? _searchSourceChipStructure;

    private bool _searchUiRefreshPending;
    private bool _searchUiKeepSkeletonWhenEmpty;
    private int _searchUiExpectedVersion;
    private bool _sourceHealthUiRefreshQueued;
    private List<BookmarkRow> _bookmarkRows = [];
    private List<BookmarkRow>? _bookmarkRowsCache;
    private DateTime _bookmarkRowsCachedAtUtc = DateTime.MinValue;
    private readonly HashSet<string> _selectedBookmarkKeys = new(StringComparer.OrdinalIgnoreCase);
    private string _bookmarkSectionFilter = "All";
    private string _bookmarkStatusFilter = "All";
    private string _bookmarkSiteFilter = "All";
    private string _bookmarkSearchQuery = string.Empty;
    private string _bookmarkPendingSearchQuery = string.Empty;
    private string _bookmarkSortMode = "Title";
    private int _bookmarkVisibleCount;
    private const int BookmarkCardPageSize = 120;
    private int _bookmarkCardRenderLimit = BookmarkCardPageSize;
    private int _bookmarkRenderVersion;
    private int _bookmarkCardsPopulateVersion;
    private CancellationTokenSource? _bookmarkCardsPopulateCts;
    private Dictionary<string, HashSet<string>>? _bookmarkReadHistoryCache;
    private DateTime _bookmarkReadHistoryCachedAtUtc = DateTime.MinValue;
    private List<HistoryRow>? _historyRowsCache;
    private DateTime _historyRowsCachedAtUtc = DateTime.MinValue;
    private List<HistoryRow> _historyDashboardRows = [];
    private bool _isHistoryDashboardActive;
    private string _historyCategoryFilter = "all";
    private string _historyTimeFilter = "all";
    private string _historySiteFilter = "all";
    private string _historySearchQuery = string.Empty;
    private string _historySortMode = "recent";
    private int _historyRenderVersion;
    private DispatcherTimer? _historySearchDebounceTimer;
    private ScrollViewer? _bookmarkSectionPillsScrollViewer;
    private StackPanel? _bookmarkSectionPillsContainer;
    private Button? _bookmarkStatusPillAll;
    private Button? _bookmarkStatusPillUnread;
    private Button? _bookmarkStatusPillUpdates;
    private ComboBox? _bookmarkMoveCombo;
    private TextBox? _bookmarkSearchText;
    private TextBlock? _bookmarkFetchInfoText;
    private ProgressBar? _bookmarkFetchProgress;
    private Grid? _bookmarkFetchRow;
    private Border? _bookmarkSelectionBar;
    private Button? _bookmarkUpdateButton;
    private Button? _bookmarkSelectAllButton;
    private Button? _bookmarkClearSelectionButton;
    private Button? _bookmarkMoveButton;
    private Button? _bookmarkNewSectionButton;
    private Button? _bookmarkReloadButton;
    private Button? _bookmarkDeleteButton;
    private ToggleButton? _bookmarkSelectionModeButton;
    private TextBlock? _bookmarkSelectionCountText;
    private FrameworkElement? _bookmarkToolbarFilterGroup;
    private Button? _bookmarkClearFiltersButton;
    private StackPanel? _bookmarkToolbarSelectionGroup;
    private StackPanel? _bookmarkToolbarOrganizeGroup;
    private Border? _bookmarkUpdatePopup;
    private TranslateTransform? _bookmarkUpdatePopupTranslate;
    private TextBlock? _bookmarkUpdatePopupTitle;
    private TextBlock? _bookmarkUpdatePopupDetail;
    private ProgressBar? _bookmarkUpdatePopupProgress;
    private StackPanel? _bookmarkUpdatePopupFeed;
    private TextBlock? _bookmarkUpdatePopupEmptyText;
    private readonly List<BookmarkUpdateEntry> _bookmarkUpdateRecentItems = [];
    private DispatcherTimer? _bookmarkUpdatePopupHideTimer;
    private bool _bookmarkUpdateRunning;
    private bool _bookmarkBackgroundRefreshRunning;
    private bool _bookmarkLabelRefreshInFlight;
    private bool _bookmarkSelectionStickyMode;
    private CancellationTokenSource? _bookmarkUpdateCts;
    private CancellationTokenSource? _searchCts;
    private bool _searchInProgress;
    private bool _pendingSearchRestart;
    private bool _isSearchModeActive;
    private DateTime _bookmarkLastRefreshUtc = DateTime.MinValue;

    private bool _suppressBookmarkSelectionModeSync;
    private bool _isCurrentSeriesBookmarked;
    private readonly Dictionary<string, TextBlock> _bookmarkLatestChapterTextBlocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<TextBlock>> _bookmarkLatestButtonTexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _bookmarkUnreadCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _bookmarkChapterCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _bookmarkUnreadBadges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _bookmarkUnreadTexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CheckBox> _bookmarkSelectionBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _bookmarkCustomSections = new(StringComparer.OrdinalIgnoreCase);
    private Point? _bookmarkDragStartPoint;
    private string? _bookmarkDragSourceKey;
    private bool _bookmarkDragStarted;
    private bool _isBookmarksDashboardActive;
    private bool _bookmarkSelectionOverlaysVisible;
    private readonly DispatcherTimer _bookmarkAutoRefreshTimer;
    private bool _heroAutoScrollRenderingActive;
    private bool _heroAutoScrollPausedByHover;
    private int _heroAutoScrollDirection = 1;
    private double _heroAutoScrollVelocity;
    private double _heroAutoScrollEdgePauseMs;
    private TimeSpan _heroAutoScrollLastRenderingTime = TimeSpan.MinValue;
    private DateTime _heroAutoScrollLastPhysicsUtc = DateTime.MinValue;
    private bool _heroRailDragScrolling;
    private bool _heroRailDragPending;
    private Point _heroRailDragStart;
    private double _heroRailDragStartOffset;
    private const double HeroRailDragThreshold = 8.0;
    private static readonly TimeSpan HeroManualScrollCooldown = TimeSpan.FromSeconds(8);
    private DateTime _heroManualInteractionUntilUtc = DateTime.MinValue;
    private int _heroRailPopulateDepth;
    private string? _lastDashboardRenderSignature;
    private string? _lastDashboardLayoutFingerprint;
    private int _historyLoadVersion;
    private WinForms.NotifyIcon? _trayIcon;
    private bool _allowExit;
    private bool _isTrayMinimized;
    private bool _isFullscreen;
    private WindowState _preFullscreenWindowState;
    private WindowStyle _preFullscreenWindowStyle;
    private ResizeMode _preFullscreenResizeMode;
    private bool _preFullscreenTopmost;
    private double _preFullscreenWidth;
    private double _preFullscreenHeight;
    private readonly DispatcherTimer _bookmarkSearchDebounce;
    private DashboardSectionMode _dashboardSection = DashboardSectionMode.Home;
    private int _viewTransitionDirection;
    private int _viewTransitionVersion;
    private int _sourceTransitionVersion;
    private int _sourcePillLifetimeVersion;
    private TaskCompletionSource<bool>? _activeSourceElementTransitionCompletion;
    private TopCommandBarDensity? _topCommandBarDensity;
    private bool _manualSearchCancelRequested;
    private readonly object _searchDataGate = new();
    private readonly Dictionary<string, List<MangaCard>> _searchResultsBySource = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SearchSourceResultState> _searchSourceStates = new(StringComparer.OrdinalIgnoreCase);
    private string _searchSourceFilter = "all";
    private int _searchCompletedSources;
    private int _searchTotalSources;
    private int _searchTotalResults;
    private bool _searchHasRenderedResults;

    private static readonly TimeSpan LatestFeedReuseTtl = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan SourceHomeReuseTtl = PythonScraperService.HomeUiReuseTtl;
    private const int MaxSourceHomePayloadCacheEntries = 32;
    private const int MaxLatestFeedStateEntries = 32;
    private static readonly TimeSpan SourceBackgroundRefreshMinAge = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan BackgroundSourceWarmupBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DeferredSourceWarmupKickoffDelay = TimeSpan.FromMilliseconds(1800);
    private static readonly TimeSpan BookmarkRowsCacheTtl = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan BookmarkReadHistoryCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HistoryRowsCacheTtl = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan HistoryMetadataCacheTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan SeriesCoverSharedTransitionDuration = TimeSpan.FromMilliseconds(200);


    private const int LatestBatchSize = 24;
    private const int MaxLatestFeedCards = 200;
    private const int MaxLatestRenderedRows = 56;
    private const int LatestPanelTrimBatchRows = 8;
    private const int MaxCoverBitmapInFlightEntries = 96;
    private const int InitialStartupHeroImmediateCount = 12;
    private const int InitialStartupLatestImmediateCount = 10;
    private const int InitialStartupPopularImmediateCount = 6;
    private const int DeferredHeroChunkSize = 8;
    private const int DeferredLatestChunkSize = 8;
    private const int DeferredPopularChunkSize = 6;
    private const int DeferredRenderChunkDelayMs = 72;
    private const int DeferredRenderInitialDelayMs = 180;
    private const int DashboardHeroSkeletonCount = 12;
    private const double LatestSkeletonRowHeight = 112;
    private const double LatestSectionChromeHeight = 72;
    private bool _latestSkeletonLayoutRetryScheduled;
    private const int DashboardPopularSkeletonCount = 7;
    private const int DeferredHeroSkeletonTailCount = 6;
    private const int DeferredLatestSkeletonTailRowCount = 2;
    private const int SearchProgressTailSkeletonRowCount = 2;
    private const int DeferredPopularSkeletonTailCount = 4;
    private const string LatestSkeletonRowTag = "nf10-latest-skeleton-row";
    private const string PopularSkeletonTag = "nf10-popular-skeleton";
    private const int MaxCoverBitmapCacheEntries = 128;
    private const int MaxStrongCoverBitmapCacheEntries = 72;
    private const long MaxStrongCoverBitmapCacheBytes = 128L * 1024 * 1024;
    private const int BackgroundSourceWarmupConcurrency = 2;
    private const int AggregateSearchConcurrency = 10;
    private const int SearchUiRefreshDebounceMs = 400;
    private const int SearchGridRefreshMinIntervalMs = 500;
    private const int BookmarkSearchDebounceMs = 450;
    private const int BookmarkMetadataRefreshConcurrency = 8;

    private const int SeriesChapterSkeletonCount = 7;

    private const double SearchInputIdleWidth = 230.0;
    private const double SearchInputFocusedWidth = 360.0;
    private const int SeriesDescriptionPreviewLimit = 420;
    private const int MaxParallelCoverDecodeLoads = 8;
    private const int ScrollCoverPrefetchBatchSize = 12;
    private const int ScrollCoverPrefetchModerateBatchSize = 6;
    private const int ScrollCoverPrefetchDebounceMs = 180;
    private const int DashboardRenderYieldInterval = 4;
    private const int HeroRenderYieldIntervalInitial = 5;
    private const int HeroRenderYieldIntervalAnimated = 3;
    private const int UiMotionFastMs = 120;
    private const int UiMotionNormalMs = 220;
    private const int UiMotionViewMs = 240;
    private const int UiMotionSlowMs = 320;
    private const double UiMotionEntryOffset = 8;
    private const double UiMotionDirectionalOffset = 28;
    private const string BookmarkDragDataFormat = "nf10/bookmark-keys";


    private static readonly Dictionary<string, WeakReference<BitmapSource>> _coverBitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, BitmapSource> _coverBitmapStrongCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> _coverBitmapStrongCacheBytes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, LinkedListNode<string>> _coverBitmapCacheNodes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, LinkedListNode<string>> _coverBitmapStrongNodes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> _coverBitmapLru = new();
    private static readonly LinkedList<string> _coverBitmapStrongLru = new();
    private static readonly object _coverBitmapCacheLock = new();
    private static long _coverBitmapStrongBytes;
    private static readonly ConcurrentDictionary<string, Task<BitmapSource?>> _coverBitmapInFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, object> _coverBitmapCreationLocks = new(StringComparer.OrdinalIgnoreCase);
    private static int _activeCoverDecodeLoads;
    private static long _coverCacheEpoch;
    private DispatcherTimer? _scrollCoverPrefetchDebounce;
    private static readonly Dictionary<string, HistoryMetadataCacheEntry> _historyMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _historyMetadataCacheLock = new();
    private const int MaxHistoryMetadataCacheEntries = 256;
    private const int MaxCloudflareStateFileBytes = 64 * 1024;
    private bool _isWindowClosed;


    static MainWindow()
    {
        ThemeService.ThemeChanged += InvalidateCachedThemeBrushes;
    }

    private static readonly Dictionary<string, SolidColorBrush> _themeBrushCache = new(StringComparer.Ordinal);
    private static readonly object _themeBrushCacheLock = new();

    private static void InvalidateCachedThemeBrushes()
    {
        lock (_themeBrushCacheLock)
        {
            _themeBrushCache.Clear();
        }

        InvalidateSourceHealthBrushCache();
    }

    private static SolidColorBrush GetCachedThemeBrush(string themeKey)
    {
        lock (_themeBrushCacheLock)
        {
            if (_themeBrushCache.TryGetValue(themeKey, out var cached))
            {
                return cached;
            }
        }

        var resolved = GetThemeBrushOrFrozen(themeKey);
        lock (_themeBrushCacheLock)
        {
            _themeBrushCache[themeKey] = resolved;
        }

        return resolved;
    }

    private static SolidColorBrush LoadMoreButtonBackgroundBrush => GetCachedThemeBrush("ThemeSurface141414Brush");
    private static SolidColorBrush LoadMoreButtonBorderBrush => GetCachedThemeBrush("ThemeBorder333333Brush");
    private static SolidColorBrush PosterPlaceholderBackgroundBrush => GetCachedThemeBrush("ThemeSurface141414Brush");
    private static SolidColorBrush PosterPlaceholderTextBrush => GetCachedThemeBrush("ThemeText7A7A7ABrush");
    private static SolidColorBrush SeriesChapterEmptyTextBrush => GetCachedThemeBrush("ThemeTextA9A9A9Brush");
    private static SolidColorBrush SeriesChapterReleaseTextBrush => GetCachedThemeBrush("ThemeText7A7A7ABrush");

    private CancellationTokenSource? _bulkDownloadCts;
    private CancellationTokenSource? _chapterDownloadCts;


    public Dictionary<string, Nf10.Core.Models.HomePayload>? PreloadedHomeData { get; set; }
    private bool _startupHomeWarmCompleted;

    internal static event Action? ReadHistoryPersisted;


    internal static event Action? ReadHistoryCleared;


    internal static readonly object ReadHistoryFileGate = new();


    internal static int ReadHistoryEpoch;

    internal static void NotifyReadHistoryPersisted(bool advanceEpoch = true)
    {
        if (advanceEpoch)
        {
            Interlocked.Increment(ref ReadHistoryEpoch);
        }
        var listeners = ReadHistoryPersisted;
        if (listeners is null)
        {
            return;
        }

        foreach (Action listener in listeners.GetInvocationList())
        {
            try
            {
                listener();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("history", $"ReadHistoryPersisted listener failed: {ex.Message}");
            }
        }
    }

    internal static void NotifyReadHistoryCleared()
    {
        Interlocked.Increment(ref ReadHistoryEpoch);
        var listeners = ReadHistoryCleared;
        if (listeners is null)
        {
            return;
        }

        foreach (Action listener in listeners.GetInvocationList())
        {
            try
            {
                listener();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("history", $"ReadHistoryCleared listener failed: {ex.Message}");
            }
        }
    }


    public MainWindow()
    {
        if (App.IsTestMode)
        {
            ShowActivated = false;
            Topmost = false;
            WindowState = WindowState.Minimized;
        }
        InitializeComponent();
        BuildNumberTextBlock.Text = $"Build {GetBuildDisplayVersion()}";
        _scraperService = PythonScraperService.SharedInstance;
        _dashboardRenderer = new DashboardRenderer();
        _bookmarkAutoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(12) };
        _bookmarkAutoRefreshTimer.Tick += OnBookmarkAutoRefreshTick;
        _bookmarkSearchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BookmarkSearchDebounceMs) };
        _bookmarkSearchDebounce.Tick += OnBookmarkSearchDebounceTick;
        _searchActivePulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(560) };
        _searchActivePulseTimer.Tick += OnSearchActivePulseTick;
        _searchUiRefreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchUiRefreshDebounceMs) };
        _searchUiRefreshDebounce.Tick += OnSearchUiRefreshDebounceTick;
        Loaded += OnLoaded;
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        GlobalAnimationsPaused = UserPreferencesService.Instance.ReduceMotion;
        UserPreferencesService.Instance.PreferencesChanged += OnUserPreferencesChangedFromService;
        Closed += OnWindowClosed;
        Closing += OnMainWindowClosing;
        Closing += OnMainWindowPrepareShutdown;
        StateChanged += OnMainWindowStateChanged;
        IsVisibleChanged += (_, _) =>
        {
            UpdateGpuRenderingSuspended();
            OnHeroAutoScrollWindowPresentationChanged();
            OnSeriesBackdropWindowPresentationChanged();
        };
        Activated += (_, _) =>
        {
            EnsureHeroAutoScrollRunning();
            OnSeriesBackdropWindowPresentationChanged();
            SkeletonShimmerAnimator.ResumeAllActiveShimmers();
        };
        Deactivated += (_, _) =>
        {
            PauseHeroAutoScrollForPresentation();
            PauseSeriesBackdropForPresentation();
        };
        PreviewKeyDown += OnMainWindowPreviewKeyChanged;
        PreviewKeyUp += OnMainWindowPreviewKeyChanged;
        ConfigureOfflineDownloadQueue();
        _seriesSortNewest = UserPreferencesService.Instance.SeriesChapterSortNewest;
        EnsureSeriesChapterListBound();
        ReadHistoryPersisted += OnReadHistoryPersisted;
        ConnectivityService.Instance.ConnectionStatusChanged += OnConnectionStatusChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        SupabaseApiService.Instance.AuthStateChanged += OnAuthStateChanged;
        OfflineSessionPolicy.LocalOnlyModeChanged += OnLocalOnlyModeChanged;


        _bookmarkSearchText = BookmarkSidebarSearchText;
        _bookmarkClearFiltersButton = BookmarkSidebarSearchClearBtn;
        _bookmarkSelectionModeButton = BookmarkSidebarSelectionModeBtn;
        _bookmarkSelectionModeButton.Checked += OnBookmarkSelectionModeToggled;
        _bookmarkSelectionModeButton.Unchecked += OnBookmarkSelectionModeToggled;
        _bookmarkUpdateButton = BookmarkSidebarUpdateBtn;
        _bookmarkReloadButton = BookmarkSidebarReloadBtn;
        _bookmarkSelectionBar = BookmarkSelectionBar;
        _bookmarkSelectionCountText = BookmarkSelectionCountText;
        _bookmarkMoveCombo = BookmarkMoveCombo;
        _bookmarkSelectAllButton = BookmarkSidebarSelectAllBtn;
        _bookmarkClearSelectionButton = BookmarkSidebarClearSelectionBtn;
        _bookmarkMoveButton = BookmarkSidebarMoveBtn;
        _bookmarkDeleteButton = BookmarkSidebarDeleteBtn;
        _bookmarkNewSectionButton = BookmarkSidebarNewFolderBtn;
        SmoothScroll.SetAnimateWheelFromFirstStep(this, true);
    }

    private bool CanTouchUi() =>
        !_isWindowClosed && IsLoaded && !Dispatcher.HasShutdownStarted;

    private void ApplyDashboardContentLayoutGuards(bool animate = false)
    {
        if (_isWindowClosed || LatestContentGrid is null)
        {
            return;
        }


        LatestContentGrid.ClipToBounds = false;
        LatestPanel.ClipToBounds = false;
        BookmarksDashboardGrid.ClipToBounds = false;
        HistoryDashboardGrid.ClipToBounds = false;

        LatestPanel.ItemsSource = _latestItems;
        PopularPanel.ItemsSource = _popularItems;

        if (LatestPanel.RenderTransform is not TranslateTransform) LatestPanel.RenderTransform = new TranslateTransform();
        if (BookmarksDashboardGrid.RenderTransform is not TranslateTransform) BookmarksDashboardGrid.RenderTransform = new TranslateTransform();
        if (HistoryDashboardGrid.RenderTransform is not TranslateTransform) HistoryDashboardGrid.RenderTransform = new TranslateTransform();
        if (LatestHeaderPanel is not null && LatestHeaderPanel.RenderTransform is not TranslateTransform) LatestHeaderPanel.RenderTransform = new TranslateTransform();

        var runAnimations = animate && ShouldRunDecorativeAnimations;
        var slideDistance = 15.0;
        var animDuration = TimeSpan.FromMilliseconds(220);
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };

        var fadeIn = new DoubleAnimation(0, 1, animDuration) { EasingFunction = ease };
        var slideUp = new DoubleAnimation(slideDistance, 0, animDuration) { EasingFunction = ease };

        if (_isHistoryDashboardActive)
        {
            LatestPanel.Visibility = Visibility.Collapsed;
            BookmarksDashboardGrid.Visibility = Visibility.Collapsed;
            HistoryDashboardGrid.Visibility = Visibility.Visible;
            if (runAnimations)
            {
                HistoryDashboardGrid.BeginAnimation(UIElement.OpacityProperty, null);
                MainWindow.SafeBeginAnimation(HistoryDashboardGrid, UIElement.OpacityProperty, fadeIn);
                if (HistoryDashboardGrid.RenderTransform is TranslateTransform tt)
                    MainWindow.SafeBeginAnimation(tt, TranslateTransform.YProperty, slideUp);
            }
            else
            {
                ShowElementInstant(HistoryDashboardGrid);
                if (HistoryDashboardGrid.RenderTransform is TranslateTransform tt)
                    tt.Y = 0;
            }

            if (LatestHeaderPanel is not null)
                LatestHeaderPanel.Visibility = Visibility.Collapsed;
        }
        else if (_isBookmarksDashboardActive)
        {
            LatestPanel.Visibility = Visibility.Collapsed;
            BookmarksDashboardGrid.Visibility = Visibility.Visible;
            HistoryDashboardGrid.Visibility = Visibility.Collapsed;
            if (runAnimations)
            {
                BookmarksDashboardGrid.BeginAnimation(UIElement.OpacityProperty, null);
                MainWindow.SafeBeginAnimation(BookmarksDashboardGrid, UIElement.OpacityProperty, fadeIn);
                if (BookmarksDashboardGrid.RenderTransform is TranslateTransform tt)
                    MainWindow.SafeBeginAnimation(tt, TranslateTransform.YProperty, slideUp);
            }
            else
            {
                ShowElementInstant(BookmarksDashboardGrid);
                if (BookmarksDashboardGrid.RenderTransform is TranslateTransform tt)
                    tt.Y = 0;
            }

            if (LatestHeaderPanel is not null)
            {
                LatestHeaderPanel.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            LatestPanel.Visibility = Visibility.Visible;
            BookmarksDashboardGrid.Visibility = Visibility.Collapsed;
            HistoryDashboardGrid.Visibility = Visibility.Collapsed;
            if (runAnimations)
            {
                LatestPanel.BeginAnimation(UIElement.OpacityProperty, null);
                MainWindow.SafeBeginAnimation(LatestPanel, UIElement.OpacityProperty, fadeIn);
                if (LatestPanel.RenderTransform is TranslateTransform tt1)
                    MainWindow.SafeBeginAnimation(tt1, TranslateTransform.YProperty, slideUp);

                if (LatestHeaderPanel is not null && !_isSearchModeActive)
                {
                    LatestHeaderPanel.Visibility = Visibility.Visible;
                    LatestHeaderPanel.BeginAnimation(UIElement.OpacityProperty, null);
                    MainWindow.SafeBeginAnimation(LatestHeaderPanel, UIElement.OpacityProperty, fadeIn);
                    if (LatestHeaderPanel.RenderTransform is TranslateTransform tt2)
                        MainWindow.SafeBeginAnimation(tt2, TranslateTransform.YProperty, slideUp);
                }
            }
            else
            {
                ShowElementInstant(LatestPanel);
                if (LatestPanel.RenderTransform is TranslateTransform tt1)
                    tt1.Y = 0;

                if (LatestHeaderPanel is not null && !_isSearchModeActive)
                {
                    LatestHeaderPanel.Visibility = Visibility.Visible;
                    ShowElementInstant(LatestHeaderPanel);
                    if (LatestHeaderPanel.RenderTransform is TranslateTransform tt2)
                        tt2.Y = 0;
                }
            }
        }
    }

    private async Task LoadCloudflareStateAsync()
    {
        try
        {
            if (!File.Exists(_cloudflareStateFilePath))
            {
                return;
            }

            var json = await Task.Run(() =>
                BoundedFileReader.TryReadUtf8Text(
                    _cloudflareStateFilePath,
                    MaxCloudflareStateFileBytes,
                    out var content)
                    ? content
                    : string.Empty);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            var data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (data is null || data.Count == 0)
            {
                return;
            }

            _cloudflareVerifiedAtUtc.Clear();
            foreach (var item in data)
            {
                if (string.IsNullOrWhiteSpace(item.Key) || string.IsNullOrWhiteSpace(item.Value))
                {
                    continue;
                }

                if (!DateTime.TryParse(item.Value, out _))
                {
                    continue;
                }

                _cloudflareVerifiedAtUtc[item.Key] = item.Value;
            }
        }
        catch
        {

        }
    }

    private void OnConnectionStatusChanged(object? sender, bool isOnline)
    {

        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = UiDispatcher.TryInvokeAsync(Dispatcher, () =>
        {
            if (!CanTouchUi())
            {
                return;
            }

            ApplyOfflineState(!isOnline);
        });
    }

    private void ApplyOfflineState(bool isOffline)
    {
        if (!CanTouchUi())
        {
            return;
        }


        var offline = isOffline;


        if (_lastAppliedOfflineChromeState == offline)
        {
            return;
        }

        _lastAppliedOfflineChromeState = offline;

        OfflineBanner.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;

        if (offline)
        {
            HidePopularSectionChrome();


            HideHeroRailInstant();
            StopHeroAutoScroll();
            try
            {
                DashboardPopularColumn.Width = new GridLength(0);
                DashboardGapColumn.Width = new GridLength(0);
                DashboardMainColumn.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumnSpan(LatestSectionContainer, 3);
            }
            catch
            {

            }


            if (_searchInProgress)
            {
                CancelActiveSearch("Search canceled (offline).");
            }
        }
        else
        {


            SyncDashboardChromeForCurrentSection();
        }

        if (offline && _isInitialized
            && (_dashboardSection == DashboardSectionMode.Home
                || _dashboardSection == DashboardSectionMode.Downloaded))
        {


            var transitionGeneration = Interlocked.Increment(ref _dashboardOfflineTransitionGeneration);
            _ = SwitchToDownloadedModeSafelyAsync(transitionGeneration);
        }
        else if (!offline)
        {
            Interlocked.Increment(ref _dashboardOfflineTransitionGeneration);
        }
    }

    private void EnsureSeriesChapterListBound()
    {
        if (_seriesChapterListBound || SeriesChapterListBox is null)
        {
            return;
        }

        SeriesChapterListBox.ItemsSource = _seriesChapterRows;
        _seriesChapterListBound = true;
    }

    private void ClearSeriesChapterListUi()
    {
        EnsureSeriesChapterListBound();
        _seriesChapterRows.Clear();
        _seriesChapterRowById.Clear();
    }

    private void ShowSeriesChapterSkeletons()
    {
        EnsureSeriesChapterListBound();
        _seriesChapterRows.Clear();
        _seriesChapterRowById.Clear();
        for (var i = 0; i < SeriesChapterSkeletonCount; i++)
        {
            _seriesChapterRows.Add(Models.SeriesChapterRowVm.CreateSkeleton());
        }
    }

    private void UpdateSeriesChapterRowDownloadState(
        string chapterId,
        bool isDownloaded,
        bool isDownloading,
        string? progressText = null)
    {
        if (!_seriesChapterRowById.TryGetValue(chapterId, out var row))
        {
            return;
        }

        row.IsDownloaded = isDownloaded;
        row.IsDownloading = isDownloading && !isDownloaded;
        if (isDownloading && !isDownloaded)
        {
            row.ProgressText = string.IsNullOrWhiteSpace(progressText) ? "…" : progressText;
        }
        else
        {
            row.ProgressText = string.Empty;
        }
    }

    private async Task SwitchToDownloadedModeSafelyAsync(long transitionGeneration)
    {
        try
        {
            if (!CanTouchUi()
                || transitionGeneration != Volatile.Read(ref _dashboardOfflineTransitionGeneration)
                || ConnectivityService.Instance.LastKnownIsOnline)
            {
                return;
            }

            await PopulateDownloadedMode();
            if (transitionGeneration != Volatile.Read(ref _dashboardOfflineTransitionGeneration)
                || ConnectivityService.Instance.LastKnownIsOnline)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "SwitchToDownloadedMode failed.", ex);
        }
    }

    private void OnReadHistoryPersisted()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            UiDispatcher.TryBeginInvoke(Dispatcher, OnReadHistoryPersisted, DispatcherPriority.Background);
            return;
        }

        if (!CanTouchUi())
        {
            return;
        }

        InvalidateBookmarkReadHistoryCache();


        if (IsSeriesViewActive() && _activeSeriesDetails is not null)
        {
            _ = UiDispatcher.TryInvokeAsync(Dispatcher, () =>
            {
                if (!CanTouchUi() || !IsSeriesViewActive())
                {
                    return;
                }

                try
                {
                    RefreshSeriesChapterReadProgressUi(forceReloadHistory: true);
                }
                catch
                {

                }
            }, DispatcherPriority.Background);
        }


        _ = UiDispatcher.TryInvokeAsync(Dispatcher, async () =>
        {
            if (!CanTouchUi())
            {
                return;
            }

            try
            {
                RefreshBookmarkUnreadCountsFromHistory(forceReloadHistory: true);
                PersistBookmarkMetadataFromCaches();
                UpdateBookmarkNavBadge();

                if (_isBookmarksDashboardActive)
                {
                    foreach (var pair in _bookmarkUnreadBadges.Keys.ToList())
                    {
                        if (_bookmarkUnreadCounts.TryGetValue(pair, out var unread))
                        {
                            UpdateBookmarkUnreadBadgeVisual(pair, unread);
                        }
                    }

                    if (IsBookmarksSectionActive())
                    {
                        await PopulateBookmarksDashboardSafeAsync(_bookmarkRows, "history update");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("bookmarks", "Failed to sync bookmark unread counts on history persist.", ex);
            }
        }, DispatcherPriority.Background);
    }

    private void OnThemeChanged()
    {
        if (_isWindowClosed || !IsLoaded)
            return;

        try
        {
            WindowTitleBarTheme.Apply(this);


            if (ThemeEditorPanel?.Visibility != Visibility.Visible)
            {
                LatestPanel?.InvalidateVisual();
                PopularSectionBorder?.InvalidateVisual();
                BookmarksDashboardGrid?.InvalidateVisual();
                HeroRailPanel?.InvalidateVisual();
            }


        }
        catch { }
    }

    private void OnMainWindowPrepareShutdown(object? sender, CancelEventArgs e)
    {
        if (e.Cancel)
        {
            return;
        }

        MarkWindowShuttingDown();
    }

    private void MarkWindowShuttingDown()
    {
        if (_isWindowClosed)
        {
            return;
        }

        _isWindowClosed = true;


        CompleteLiveThemeEditorSession(persist: true);
        CancelBackgroundWorkOnShutdown();
        StopLifecycleTimers();
    }

    private void CancelBackgroundWorkOnShutdown()
    {
        ConnectivityService.Instance.ConnectionStatusChanged -= OnConnectionStatusChanged;
        try
        {
            OfflineDownloadQueue.Instance.QueueChanged -= OnDownloadQueueChanged;
            OfflineDownloadQueue.Instance.JobUpdated -= OnDownloadQueueJobUpdated;
        }
        catch
        {

        }
        ReadHistoryPersisted -= OnReadHistoryPersisted;
        ThemeService.ThemeChanged -= OnThemeChanged;


        Interlocked.Increment(ref _coverCacheEpoch);


        try
        {
            _searchCts?.Cancel();
            _searchSnapshotBuildCts?.Cancel();
            _bookmarkCardsPopulateCts?.Cancel();
            _seriesLoadCts?.Cancel();
            _bulkDownloadCts?.Cancel();
            _chapterDownloadCts?.Cancel();
            _bookmarkUpdateCts?.Cancel();
            _dashboardDeferredRenderCts?.Cancel();
            _dashboardDeferredLatestCts?.Cancel();
            _dashboardDeferredPopularCts?.Cancel();
            _sourceRefreshCts?.Cancel();
            _sourcePreloadCts?.Cancel();
            _populateLatestChapterLabelsCts?.Cancel();
            _animeSeasonLabelEnrichmentCts?.Cancel();
        }
        catch
        {

        }


    }

    private void StopLifecycleTimers()
    {
        StopHeroAutoScroll();
        StopHeroManualScrollAnimation();
        StopSeriesBackdrop();
        _bookmarkAutoRefreshTimer.Stop();
        _bookmarkSearchDebounce.Stop();
        _searchActivePulseTimer.Stop();
        _searchActivePulseStoryboard?.Stop();
        _searchActivePulseStoryboard = null;
        _searchUiRefreshDebounce.Stop();
        if (_scrollCoverPrefetchDebounce is not null)
        {
            _scrollCoverPrefetchDebounce.Stop();
            _scrollCoverPrefetchDebounce.Tick -= OnScrollCoverPrefetchDebounceTick;
            _scrollCoverPrefetchDebounce = null;
        }
        _bookmarkUpdatePopupHideTimer?.Stop();
        _themeApplyDebounce?.Stop();
    }

    private static string GetBuildDisplayVersion()
    {
        var assembly = typeof(MainWindow).Assembly;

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


    private void OnUserPreferencesChangedFromService()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                _ = Dispatcher.BeginInvoke(OnUserPreferencesChangedFromService, DispatcherPriority.Background);
            }
            catch { }

            return;
        }

        try
        {
            GlobalAnimationsPaused = UserPreferencesService.Instance.ReduceMotion;
            if (GlobalAnimationsPaused)
            {
                SetMainWindowEntranceFinalState();
                StopRefreshIconSpin();
                SkeletonShimmerAnimator.PauseAllActiveShimmers();
            }
            else if (!ShouldPauseGpuRendering())
            {
                SkeletonShimmerAnimator.ResumeAllActiveShimmers();
            }
            OnSeriesBackdropWindowPresentationChanged();
            OnHeroBackdropPresentationChanged();
            UpdateSourceHealthPanel();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("mainwindow", $"Preference chrome refresh failed: {ex.Message}");
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        MarkWindowShuttingDown();
        Loaded -= OnLoaded;
        Closed -= OnWindowClosed;
        Closing -= OnMainWindowClosing;
        Closing -= OnMainWindowPrepareShutdown;
        StateChanged -= OnMainWindowStateChanged;
        PreviewKeyDown -= OnMainWindowPreviewKeyChanged;
        PreviewKeyUp -= OnMainWindowPreviewKeyChanged;
        try { UserPreferencesService.Instance.PreferencesChanged -= OnUserPreferencesChangedFromService; } catch { }
        try { ReadHistoryPersisted -= OnReadHistoryPersisted; } catch { }
        try { ConnectivityService.Instance.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
        try { ThemeService.ThemeChanged -= OnThemeChanged; } catch { }
        try { SupabaseApiService.Instance.AuthStateChanged -= OnAuthStateChanged; } catch { }
        try { OfflineSessionPolicy.LocalOnlyModeChanged -= OnLocalOnlyModeChanged; } catch { }
        if (UserPreferencesService.Instance.EnableSessionResume)
        {
            SaveCurrentSessionSnapshot();
        }

        UiCts.CancelAndClear(ref _searchCts);
        UiCts.CancelAndClear(ref _searchSnapshotBuildCts);
        UiCts.CancelAndClear(ref _bookmarkCardsPopulateCts);
        UiCts.CancelAndClear(ref _seriesLoadCts);
        UiCts.CancelAndClear(ref _bulkDownloadCts);
        UiCts.CancelAndClear(ref _chapterDownloadCts);
        UiCts.CancelAndClear(ref _bookmarkUpdateCts);
        UiCts.CancelAndClear(ref _dashboardDeferredRenderCts);
        UiCts.CancelAndClear(ref _dashboardDeferredLatestCts);
        UiCts.CancelAndClear(ref _dashboardDeferredPopularCts);
        UiCts.CancelAndClear(ref _sourceRefreshCts);
        UiCts.CancelAndClear(ref _sourcePreloadCts);
        UiCts.CancelAndClear(ref _latestLoadMoreCts);
        UiCts.CancelAndClear(ref _populateLatestChapterLabelsCts);
        UiCts.CancelAndClear(ref _animeSeasonLabelEnrichmentCts);

        LatestPanel.ItemContainerGenerator.StatusChanged -= OnLatestPanelContainerStatusChanged;
        PopularPanel.ItemContainerGenerator.StatusChanged -= OnPopularPanelContainerStatusChanged;

        HeroRailPanel.SizeChanged -= OnHeroRailPanelSizeChanged;
        HeroRailScrollViewer.SizeChanged -= OnHeroRailScrollViewerSizeChanged;
        if (HeroRailContainer is not null)
        {
            HeroRailContainer.MouseEnter -= OnHeroRailMouseEnter;
            HeroRailContainer.MouseLeave -= OnHeroRailMouseLeave;
        }
        if (HeroRailScrollViewer is not null)
        {
            HeroRailScrollViewer.PreviewMouseWheel -= OnHeroRailPreviewMouseWheel;
            HeroRailScrollViewer.PreviewMouseLeftButtonDown -= OnHeroRailPreviewMouseLeftButtonDown;
            HeroRailScrollViewer.PreviewMouseMove -= OnHeroRailPreviewMouseMove;
            HeroRailScrollViewer.PreviewMouseLeftButtonUp -= OnHeroRailPreviewMouseLeftButtonUp;
            HeroRailScrollViewer.LostMouseCapture -= OnHeroRailLostMouseCapture;
        }
        _heroManualScrollTimer = null;
        _bookmarkAutoRefreshTimer.Tick -= OnBookmarkAutoRefreshTick;
        _bookmarkSearchDebounce.Tick -= OnBookmarkSearchDebounceTick;
        _searchActivePulseTimer.Tick -= OnSearchActivePulseTick;
        _searchUiRefreshDebounce.Tick -= OnSearchUiRefreshDebounceTick;
        if (_themeApplyDebounce is not null)
        {
            _themeApplyDebounce.Tick -= OnThemeApplyDebounce;
            _themeApplyDebounce.Stop();
            _themeApplyDebounce = null;
        }

        if (_bookmarkUpdatePopupHideTimer is not null)
        {
            _bookmarkUpdatePopupHideTimer.Tick -= OnBookmarkUpdatePopupHideTimerTick;
            _bookmarkUpdatePopupHideTimer.Stop();
            _bookmarkUpdatePopupHideTimer = null;
        }


        try { ClearSharedCaches(); } catch { }

        DetachBookmarkToolbarHandlers();
        PreloadedHomeData = null;

        _heroBackdropLoadVersion++;
        UiCts.CancelAndClear(ref _heroBackdropLoadCts);
        HeroBackdropImage.BeginAnimation(OpacityProperty, null);
        HeroBackdropImage.Source = null;
        if (HeroBackdropImage.Effect is BlurEffect heroBlur)
        {
            heroBlur.BeginAnimation(BlurEffect.RadiusProperty, null);
            heroBlur.Radius = GetHeroBackdropBlurProfile().ResetRadius;
        }

        if (_latestPanelScrollViewer is not null)
        {
            _latestPanelScrollViewer.ScrollChanged -= OnLatestScrollChanged;
            _latestPanelScrollViewer = null;
        }

        if (_popularPanelScrollViewer is not null)
        {
            _popularPanelScrollViewer.ScrollChanged -= OnPopularScrollChanged;
            _popularPanelScrollViewer = null;
        }

        DisposeTrayIcon();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
        _ = ReadingProgressService.Instance.WarmCacheAsync();
        BeginMainWindowEntrance();
        ResetMainWindowUiScale();
        await LoadCloudflareStateAsync();
        if (!CanTouchUi())
        {
            return;
        }


        var mediaMode = UserPreferencesService.Instance.AppMediaMode;
        if (!SiteNameHelper.SiteBelongsToMode(_currentSite, mediaMode))
        {
            var modeDefault = SiteNameHelper.GetDefaultSiteForMode(mediaMode);
            _currentSite = modeDefault;
            _activeSeriesSite = modeDefault;
        }

        PopulateSourceAdapterOptionsFromLocal();
        SyncSourceSelectionUi(_currentSite);
        try { SyncMediaModeToggleUi(); } catch { }
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                await LightNovelNarratorPrompts.OfferOnFirstLightNovelOpenAsync(this);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ln.narrator", ex.Message);
            }
        }, DispatcherPriority.Background);


        var initialKnownOnline = ConnectivityService.Instance.LastKnownIsOnline;
        var isOnline = initialKnownOnline;
        _dashboardSection = initialKnownOnline ? DashboardSectionMode.Home : DashboardSectionMode.Downloaded;


        _isInitialized = false;
        ShowDashboardMode(animate: false);
        ApplyDashboardContentLayoutGuards(animate: false);
        ApplyOfflineState(isOffline: !isOnline);
        UpdateSourceHeader(announce: false);
        UpdateCloudflareStateUi();
        UpdateSourceHealthPanel();
        UpdateTopNavActivePill(immediate: true);
        ApplyTopCommandBarResponsiveLayout(TopCommandBarGrid.ActualWidth);
        UpdateSearchFocusVisual(active: false);
        AttachLatestPanelScrollViewer();
        AttachPopularPanelScrollViewer();
        HeroRailPanel.SizeChanged += OnHeroRailPanelSizeChanged;
        HeroRailScrollViewer.SizeChanged += OnHeroRailScrollViewerSizeChanged;
        HeroRailScrollViewer.PreviewMouseWheel += OnHeroRailPreviewMouseWheel;

        if (_dashboardSection == DashboardSectionMode.Home && !IsDashboardShowingLoadingSkeletons())
        {
            var hasPreloaded = PreloadedHomeData != null
                && PreloadedHomeData.TryGetValue(_currentSite, out var pre)
                && (pre.Updated.Count + pre.Popular.Count) > 0;
            if (!hasPreloaded)
            {
                PopulateDashboardLoadingSkeletons();
            }
        }

        try
        {
            isOnline = await ReconcileStartupConnectivityAsync(initialKnownOnline);
        }
        catch (OperationCanceledException)
        {
            isOnline = false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("mainwindow.startup", $"Initial connectivity reconciliation failed: {ex.Message}");
            isOnline = false;
        }

        if (!CanTouchUi())
        {
            return;
        }

        if (isOnline != initialKnownOnline)
        {
            _dashboardSection = isOnline ? DashboardSectionMode.Home : DashboardSectionMode.Downloaded;
            ShowDashboardMode(animate: false);
            ApplyDashboardContentLayoutGuards(animate: false);
            ApplyOfflineState(isOffline: !isOnline);
        }

        _isInitialized = true;


        var sessionState = UserPreferencesService.Instance.EnableSessionResume
            ? await SessionResumeService.Instance.LoadStateAsync()
            : null;
        var deferHomeLoadForSessionRestore = sessionState is not null
            && !string.Equals(sessionState.ViewMode, "home", StringComparison.OrdinalIgnoreCase);

        if (deferHomeLoadForSessionRestore)
        {
            await TryRestoreSessionAsync();
            if (!CanTouchUi())
            {
                return;
            }
        }
        else
        {

            if (isOnline && PreloadedHomeData != null &&
                PreloadedHomeData.TryGetValue(_currentSite, out var preloaded) &&
                (preloaded.Updated.Count + preloaded.Popular.Count) > 0)
            {
                SeedLatestFeedStatesFromPreloaded(PreloadedHomeData);
                SeedPreloadedHomePayloadCache(PreloadedHomeData);
                _startupHomeWarmCompleted = true;
                PreloadedHomeData = null;
                var dashboardPayload = FilterHomePayloadForEnabledSources(
                    await ApplyLatestFeedStateAsync(preloaded, forceRefresh: false, CancellationToken.None),
                    _currentSite);
                if (!CanTouchUi())
                {
                    return;
                }

                _currentPayload = dashboardPayload;
                _homePayload = dashboardPayload;
                RememberCurrentSourcePayload(dashboardPayload);
                var startupVersion = ++_loadVersion;
                await PopulateDashboardAsync(
                    dashboardPayload,
                    startupVersion,
                    (dashboardPayload.Updated.Count + dashboardPayload.Popular.Count) > 0
                        ? DashboardPopulateMode.Content
                        : DashboardPopulateMode.EmptyState,
                    showLoadingSkeletons: false);
                if (!CanTouchUi())
                {
                    return;
                }

                StartHeroAutoScroll();
                EnsureDashboardChromeVisible();
                StatusTextBlock.Text = $"Loaded {dashboardPayload.Updated.Count + dashboardPayload.Popular.Count} titles from {SiteNameHelper.FormatDisplayName(_currentSite)} (cached).";
            }
            else if (isOnline)
            {
                await LoadHomeAsync(knownOnlineState: isOnline);
                if (!CanTouchUi())
                {
                    return;
                }

                EnsureDashboardChromeVisible();
            }
            else
            {
                await PopulateDownloadedMode();
                if (!CanTouchUi())
                {
                    return;
                }

                EnsureDashboardChromeVisible();
            }

            if (sessionState is not null)
            {
                await TryRestoreSessionAsync();
                if (!CanTouchUi())
                {
                    return;
                }
            }
        }

        _ = PopulateSourceAdapterOptionsInBackgroundAsync();
        _ = StartDeferredSourceWarmupAsync();
        UpdateGpuRenderingSuspended();

        try { ReadingAnalyticsService.Instance.QueueCloudStreakSync(); } catch { }
        _ = MaybeShowReadingStreakPopupAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnLoaded failed.", ex);
            try { StatusTextBlock.Text = UiCopy.StartupError(ex.Message); } catch { }
        }
    }


    private async Task MaybeShowReadingStreakPopupAsync()
    {
        try
        {


            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(true);
            if (!CanTouchUi() || _isWindowClosed)
            {
                return;
            }

            for (var streakIdleWait = 0; streakIdleWait < 4 && !IsDashboardIdleForWarmup(); streakIdleWait++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
                if (!CanTouchUi() || _isWindowClosed)
                {
                    return;
                }
            }

            if (!CanTouchUi() || _isWindowClosed)
            {
                return;
            }

            if (!UserPreferencesService.Instance.EnableReadingInsights
                || UserPreferencesService.Instance.SuppressReadingStreakPopup)
            {
                return;
            }

            try
            {
                if (SupabaseApiService.Instance.HasRefreshableSession())
                {
                    await SupabaseApiService.Instance.RefreshCloudReadingStreakAsync().ConfigureAwait(true);
                }
            }
            catch { }

            if (!CanTouchUi() || _isWindowClosed)
            {
                return;
            }

            var summary = ReadingAnalyticsService.Instance.BuildSummary(
                (site, mangaId) => LookupMangaMetadata(site, mangaId));
            if (summary.CurrentStreakDays < 2)
            {
                return;
            }

            var goProfile = ReadingStreakWindow.TryShow(
                this,
                summary.CurrentStreakDays,
                summary.LongestStreakDays);
            if (goProfile && CanTouchUi())
            {
                try { ToggleProfileView(); }
                catch (Exception navEx)
                {
                    AppLogger.Warn("streak.ui", $"Could not open profile from streak popup: {navEx.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("streak.ui", $"MaybeShowReadingStreakPopupAsync failed: {ex.Message}");
        }
    }

    private async Task PopulateSourceAdapterOptionsInBackgroundAsync()
    {
        try
        {

            if (_isWindowClosed || _startupHomeWarmCompleted || PreloadedHomeData is { Count: > 0 })
            {
                return;
            }

            var siteBeforeRefresh = _currentSite;
            await PopulateSourceAdapterOptionsAsync();
            if (!CanTouchUi())
            {
                return;
            }

            if (_isInitialized &&
                !string.Equals(siteBeforeRefresh, _currentSite, StringComparison.OrdinalIgnoreCase))
            {
                await ApplySourceSelectionAsync(_currentSite, forceReload: true);
                return;
            }

            SyncSourceSelectionUi(_currentSite);
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "PopulateSourceAdapterOptionsInBackground failed.", ex);
        }


        ShowAdministratorWarningsIfAny();
    }

    private void ShowAdministratorWarningsIfAny()
    {
        try
        {
            var db = SupabaseApiService.Instance;
            if ((!db.IsLoggedIn && !SupabaseApiService.Instance.HasRefreshableSession()) || db.WarningCount <= 0)
                return;

            string title = "Administrator Warning";
            string message;

            if (db.CommentsDisabled)
            {
                message = "Your ability to post comments has been disabled because you have received multiple warnings from administrators.\n\nPlease refrain from using profanity or inappropriate language in comments. Warnings expire after 7 days. Contact an administrator if you believe this was issued in error.";
            }
            else
            {
                var expNote = "Each warning expires automatically after 7 days.";
                message = $"An administrator has issued a warning regarding the content of your comments.\n\nPlease avoid profanity and inappropriate language. At 3 active warnings, your commenting access will be automatically disabled.\n\nActive warnings: {db.WarningCount}/3. {expNote}";
            }

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, title, message, "I Understand");
        }
        catch
        {

        }
    }


    private async Task<bool> ReconcileStartupConnectivityAsync(bool initialKnownOnline)
    {
        var probeTask = ConnectivityService.Instance.IsInternetAvailableAsync(bypassCache: true);
        var completed = await Task.WhenAny(probeTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(true);
        if (completed == probeTask)
        {
            return await probeTask.ConfigureAwait(true);
        }

        _ = probeTask.ContinueWith(
            static t => AppLogger.Warn("mainwindow.startup", $"Late connectivity probe failed: {t.Exception?.GetBaseException().Message}"),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

        if (PreloadedHomeData is not null
            && PreloadedHomeData.TryGetValue(_currentSite, out var preloaded)
            && (preloaded.Updated.Count + preloaded.Popular.Count) > 0)
        {
            AppLogger.Info("mainwindow.startup", "Connectivity probe timed out; proceeding with preloaded data.");
            return true;
        }

        return initialKnownOnline;
    }


    private bool IsDashboardIdleForWarmup()
    {
        if (IsDashboardScrollActive())
        {
            return false;
        }

        if (_dashboardDeferredRenderCts is not null
            || _dashboardDeferredLatestCts is not null
            || _dashboardDeferredPopularCts is not null)
        {
            return false;
        }

        if (_populateLatestChapterLabelsCts is not null || _latestLoadMoreInProgress)
        {
            return false;
        }

        return true;
    }

    private async Task StartDeferredSourceWarmupAsync()
    {
        try
        {
            if (UserPreferencesService.Instance.EnableFastStartup)
            {
                return;
            }

            await Task.Delay(DeferredSourceWarmupKickoffDelay);
            if (!CanTouchUi() || _dashboardSection != DashboardSectionMode.Home || _isSearchModeActive)
            {
                return;
            }


            for (var warmupIdleWait = 0; warmupIdleWait < 20 && !IsDashboardIdleForWarmup(); warmupIdleWait++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                if (!CanTouchUi() || _dashboardSection != DashboardSectionMode.Home || _isSearchModeActive)
                {
                    return;
                }
            }

            await PreloadSourcesInBackgroundAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "StartDeferredSourceWarmup failed.", ex);
        }
    }

    private async Task PreloadSourcesInBackgroundAsync()
    {
        var prefs = UserPreferencesService.Instance;
        if (_isWindowClosed || prefs.EnableFastStartup)
        {
            return;
        }

        var cts = new CancellationTokenSource(BackgroundSourceWarmupBudget);
        UiCts.CancelAndReplace(ref _sourcePreloadCts, cts);
        var token = cts.Token;

        try
        {
            var sources = SiteNameHelper.GetBrowsableSitesForMode(
                    prefs.AppMediaMode,
                    prefs.EnableAdultSources)
                .Where(site => prefs.IsSourceEnabled(site))
                .Where(site => !string.Equals(site, _currentSite, StringComparison.OrdinalIgnoreCase))
                .Where(site => !HasWarmSourcePayload(site))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(site => string.Equals(site, prefs.LastUsedSource, StringComparison.OrdinalIgnoreCase))
                .ThenBy(GetSourceOrder)
                .ThenBy(site => site, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sources.Count == 0)
            {
                return;
            }

            using var gate = new SemaphoreSlim(
                Math.Min(BackgroundSourceWarmupConcurrency, sources.Count),
                Math.Min(BackgroundSourceWarmupConcurrency, sources.Count));

            var preloadTasks = sources.Select(async site =>
            {
                try
                {
                    await gate.WaitAsync(token);
                }
                catch
                {
                    return;
                }

                try
                {
                    var payload = await TrackSourceOperationAsync(
                        site,
                        sourceToken => _scraperService.GetHomeAsync(site, sourceToken),
                        token);

                    if ((payload.Updated.Count + payload.Popular.Count) > 0)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (!CanTouchUi())
                            {
                                return;
                            }

                            RememberSourcePayload(site, payload);
                        }, DispatcherPriority.Background);
                    }
                }
                catch
                {

                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(preloadTasks);
        }
        catch (OperationCanceledException)
        {

        }
        finally
        {
            if (ReferenceEquals(_sourcePreloadCts, cts))
            {
                cts.Dispose();
                _sourcePreloadCts = null;
            }
            else
            {
                cts.Dispose();
            }
        }
    }


    private int _originalHue;
    private int _originalSat;
    private string _originalTheme = "default";
    private string _originalAccentColor = ThemeService.DefaultAccentHex;
    private double _originalThemeGradientDirection;
    private bool _originalThemeGradientEnabled;
    private string _originalThemeGradientLeftColor = string.Empty;
    private string _originalThemeGradientCenterColor = string.Empty;
    private string _originalThemeGradientRightColor = string.Empty;
    private string _originalThemeAccent2Color = string.Empty;
    private string _originalThemeSidebarColor = string.Empty;
    private double _originalThemeSidebarBlend = 65;
    private int _activeThemeColorSlot = 1;
    private int _currentHue = 215;
    private int _currentSat = 20;
    private int _currentValHsv = 80;
    private bool _suppressSliderEvent = false;
    private bool _isLiveThemeEditorSession;
    private readonly Dictionary<string, ThemePresetCardParts> _editorPresetCards = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _themeApplyDebounce;
    private const double ThemeEditorContentScale = 0.96;
    private const int ThemePreviewDebounceMs = 120;

    private string GetThemeGradientSlotColor(int slot)
    {
        var preferences = UserPreferencesService.Instance;
        var value = slot switch
        {
            0 => preferences.CustomThemeGradientLeftColor,
            2 => preferences.CustomThemeGradientRightColor,
            3 => preferences.CustomThemeAccent2Color,
            4 => preferences.CustomThemeSidebarColor,
            _ => preferences.CustomThemeGradientCenterColor
        };
        if (!string.IsNullOrWhiteSpace(value)) return value;
        if (slot == 1) return preferences.AccentColor ?? ThemeService.DefaultAccentHex;
        if (slot == 3) return AnalogousAccentHex(preferences.AccentColor ?? ThemeService.DefaultAccentHex);
        if (slot == 4) return SidebarAutoTintHex(preferences.AccentColor ?? ThemeService.DefaultAccentHex);
        var lightness = slot == 0 ? 7 : 3;
        return HslToHex(_currentHue, Math.Max(18, _currentSat), lightness);
    }

    private static string AnalogousAccentHex(string accentHex)
    {
        try
        {
            var accent = (Color)ColorConverter.ConvertFromString(accentHex);
            var shifted = ThemeService.AnalogousAccent(accent);
            return $"#{shifted.R:X2}{shifted.G:X2}{shifted.B:X2}";
        }
        catch
        {
            var muted = ThemeService.ResourceColor("ThemeText7A7A7AColor");
            return $"#{muted.R:X2}{muted.G:X2}{muted.B:X2}";
        }
    }

    private static string SidebarAutoTintHex(string accentHex)
    {
        try
        {
            var accent = (Color)ColorConverter.ConvertFromString(accentHex);
            var surface = ThemeService.ResourceColor("ThemeSurface0A0A0AColor");
            var mixed = ThemeService.MixThemeColors(surface, accent, 0.22);
            return $"#{mixed.R:X2}{mixed.G:X2}{mixed.B:X2}";
        }
        catch
        {
            var surface = ThemeService.ResourceColor("ThemeSurface222222Color");
            return $"#{surface.R:X2}{surface.G:X2}{surface.B:X2}";
        }
    }

    private void SetThemeGradientSlotColor(int slot, string value)
    {
        var preferences = UserPreferencesService.Instance;
        switch (slot)
        {
            case 0: preferences.CustomThemeGradientLeftColor = value; break;
            case 2: preferences.CustomThemeGradientRightColor = value; break;
            case 3: preferences.CustomThemeAccent2Color = value; break;
            case 4: preferences.CustomThemeSidebarColor = value; break;
            default: preferences.CustomThemeGradientCenterColor = value; break;
        }
    }

    private void UpdateThemeGradientSwatches()
    {
        var colours = new[] { GetThemeGradientSlotColor(0), GetThemeGradientSlotColor(1), GetThemeGradientSlotColor(2), GetThemeGradientSlotColor(3), GetThemeGradientSlotColor(4) };
        var swatches = new[] { ThemeGradientLeftSwatch, ThemeGradientCenterSwatch, ThemeGradientRightSwatch, ThemeAccent2Swatch, ThemeSidebarSwatch };
        for (var i = 0; i < swatches.Length; i++)
        {
            try { swatches[i].Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colours[i])); } // theme-audit: live swatch of the colour being picked
            catch { swatches[i].Background = Brushes.Transparent; }
            swatches[i].BorderThickness = new Thickness(i == _activeThemeColorSlot ? 2 : 1);
        }
    }

    private void SelectThemeGradientSlot(int slot)
    {
        _activeThemeColorSlot = Math.Clamp(slot, 0, 4);
        var value = GetThemeGradientSlotColor(_activeThemeColorSlot);
        if (value.Length == 7 && value.StartsWith("#"))
        {
            HexToHsl(value, out int h, out int s, out int l);
            _currentHue = h;
            var lNorm = l / 100.0;
            var sNorm = s / 100.0;
            var valHsv = lNorm + sNorm * Math.Min(lNorm, 1.0 - lNorm);
            var satHsv = valHsv > 0 ? 2.0 * (1.0 - lNorm / valHsv) * 100.0 : 0;
            _currentSat = (int)Math.Clamp(satHsv, 0, 100);
            _currentValHsv = (int)Math.Clamp(valHsv * 100, 0, 100);
        }
        _suppressSliderEvent = true;
        ThemeHueSlider.Value = _currentHue;
        ThemeSatSlider.Value = _currentSat;
        _suppressSliderEvent = false;
        if (ThemeHexInput is not null)
        {
            ThemeHexInput.TextChanged -= OnThemeHexInputChanged;
            ThemeHexInput.Text = value;
            ThemeHexInput.TextChanged += OnThemeHexInputChanged;
        }
        if (ColorPicker2DArea is not null)
        {
            // theme-audit: live hue field for the accent being picked
            try { ColorPicker2DArea.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(HslToHex(_currentHue, 100, 50))); }
            catch { }
        }
        UpdateColorPickerThumb(_currentHue, _currentSat);
        UpdateThemeGradientSwatches();
    }

    private void CommitActiveSlotColor(string hex)
    {
        // Slot 1 is the centre stop, and the main accent picker edits that stop.
        // Left, right, second accent, and sidebar must not replace the accent.
        if (_activeThemeColorSlot == 1)
        {
            UserPreferencesService.Instance.AccentColor = hex;
        }

        SetThemeGradientSlotColor(_activeThemeColorSlot, hex);
    }

    private void OnThemeGradientSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && int.TryParse(button.Tag?.ToString(), out var slot))
        {
            SelectThemeGradientSlot(slot);
        }
    }
    
    public void OpenCustomThemeEditor()
    {
        var editorPanel = ThemeEditorPanel;
        if (editorPanel is null)
        {
            return;
        }

        if (_isLiveThemeEditorSession || editorPanel.Visibility == Visibility.Visible)
        {
            return;
        }

        var preferences = UserPreferencesService.Instance;
        _originalTheme = preferences.ThemePreset ?? "default";
        _originalAccentColor = preferences.AccentColor ?? ThemeService.DefaultAccentHex;
        _originalHue = preferences.CustomThemeHue;
        _originalSat = preferences.CustomThemeSaturation;
        _originalThemeGradientDirection = preferences.CustomThemeGradientDirection;
        _originalThemeGradientEnabled = preferences.CustomThemeGradientEnabled;
        _originalThemeGradientLeftColor = preferences.CustomThemeGradientLeftColor;
        _originalThemeGradientCenterColor = preferences.CustomThemeGradientCenterColor;
        _originalThemeGradientRightColor = preferences.CustomThemeGradientRightColor;
        _originalThemeAccent2Color = preferences.CustomThemeAccent2Color;
        _originalThemeSidebarColor = preferences.CustomThemeSidebarColor;
        _originalThemeSidebarBlend = preferences.CustomThemeSidebarBlend;
        preferences.BeginLiveThemeEdit();
        _isLiveThemeEditorSession = true;

        if (ThemeEditorAdvancedToggle != null)
        {
            ThemeEditorAdvancedToggle.IsChecked = false;
        }

        if (ThemeEditorAdvancedPanel != null)
        {
            ThemeEditorAdvancedPanel.Visibility = Visibility.Collapsed;
        }

        if (ThemeEditorCustomColorPanel != null)
        {
            ThemeEditorCustomColorPanel.Visibility = Visibility.Collapsed;
        }

        SyncEditorControlsToAccent(_originalAccentColor);
        PopulateEditorThemePicker();

        ThemeEditorColumn.Width = new GridLength(360);
        editorPanel.Visibility = Visibility.Visible;


        AnimateMainContentForThemeEditor(ThemeEditorContentScale, TimeSpan.FromMilliseconds(240));
    }

    private void CloseCustomThemeEditor()
    {
        ThemeEditorColumn.Width = new GridLength(0);
        ThemeEditorPanel.Visibility = Visibility.Collapsed;


        AnimateMainContentForThemeEditor(1.0, TimeSpan.FromMilliseconds(200));
    }

    private void CompleteLiveThemeEditorSession(bool persist)
    {
        _themeApplyDebounce?.Stop();
        if (!_isLiveThemeEditorSession)
        {
            return;
        }

        _isLiveThemeEditorSession = false;
        UserPreferencesService.Instance.EndLiveThemeEdit(persist);
    }

    private void AnimateMainContentForThemeEditor(double targetScale, TimeSpan duration)
    {
        if (MainContentScaleTransform is null)
        {
            return;
        }


        var fromX = MainContentScaleTransform.ScaleX;
        var fromY = MainContentScaleTransform.ScaleY;
        MainContentScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MainContentScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        MainContentScaleTransform.ScaleX = targetScale;
        MainContentScaleTransform.ScaleY = targetScale;

        if (!ShouldRunDecorativeAnimations ||
            (Math.Abs(fromX - targetScale) < 0.001 && Math.Abs(fromY - targetScale) < 0.001))
        {
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        MainContentScaleTransform.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(fromX, targetScale, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        MainContentScaleTransform.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(fromY, targetScale, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void OnCloseThemeEditorClick(object sender, RoutedEventArgs e)
    {
        _themeApplyDebounce?.Stop();
        RestoreOpenedThemeSnapshot();
        CloseCustomThemeEditor();
        CompleteLiveThemeEditorSession(persist: false);
    }

    private void OnThemeEditorAdvancedToggle(object sender, RoutedEventArgs e)
    {
        if (ThemeEditorAdvancedPanel == null)
        {
            return;
        }

        ThemeEditorAdvancedPanel.Visibility = ThemeEditorAdvancedToggle?.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ApplyOpenedThemeSnapshot(UserPreferencesService preferences)
    {
        preferences.AccentColor = _originalAccentColor;
        preferences.CustomThemeHue = _originalHue;
        preferences.CustomThemeSaturation = _originalSat;
        preferences.CustomThemeGradientDirection = _originalThemeGradientDirection;
        preferences.CustomThemeGradientEnabled = _originalThemeGradientEnabled;
        preferences.CustomThemeGradientLeftColor = _originalThemeGradientLeftColor;
        preferences.CustomThemeGradientCenterColor = _originalThemeGradientCenterColor;
        preferences.CustomThemeGradientRightColor = _originalThemeGradientRightColor;
        preferences.CustomThemeAccent2Color = _originalThemeAccent2Color;
        preferences.CustomThemeSidebarColor = _originalThemeSidebarColor;
        preferences.CustomThemeSidebarBlend = _originalThemeSidebarBlend;
        preferences.ThemePreset = _originalTheme;
    }

    private void RestoreOpenedThemeSnapshot()
    {
        var preferences = UserPreferencesService.Instance;
        ApplyOpenedThemeSnapshot(preferences);
        if (string.Equals(_originalTheme, "custom", StringComparison.OrdinalIgnoreCase))
        {
            ThemeService.ApplyCustomTheme(_originalHue, _originalSat, livePreview: false);
        }
        else
        {
            ThemeService.ApplyTheme(_originalTheme, _originalAccentColor, animate: false);
        }

        // Applying a saved theme copies that theme's accent and HSL over the snapshot.
        ApplyOpenedThemeSnapshot(preferences);
        App.ApplyAccentColor(_originalAccentColor, livePreview: false);
    }

    private void SyncEditorControlsToAccent(string accentHex)
    {
        if (!ThemeService.TryAcceptAccent(accentHex, ThemeService.DefaultAccentHex, out var hex))
        {
            hex = ThemeService.DefaultAccentHex;
        }

        HexToHsl(hex, out int hue, out int saturation, out int lightness);
        var lightnessNorm = lightness / 100.0;
        var saturationNorm = saturation / 100.0;
        var value = lightnessNorm + saturationNorm * Math.Min(lightnessNorm, 1.0 - lightnessNorm);
        var valueSaturation = value > 0 ? 2.0 * (1.0 - lightnessNorm / value) * 100.0 : 0;
        _currentHue = hue;
        _currentSat = (int)Math.Clamp(valueSaturation, 0, 100);
        _currentValHsv = (int)Math.Clamp(value * 100, 0, 100);
        _activeThemeColorSlot = 1;

        var preferences = UserPreferencesService.Instance;
        preferences.CustomThemeHue = hue;
        preferences.CustomThemeSaturation = saturation;

        _suppressSliderEvent = true;
        if (ThemeHueSlider != null)
        {
            ThemeHueSlider.Value = _currentHue;
        }

        if (ThemeSatSlider != null)
        {
            ThemeSatSlider.Value = _currentSat;
        }

        if (ThemeGradientDirectionSlider != null)
        {
            ThemeGradientDirectionSlider.Value = preferences.CustomThemeGradientDirection;
        }

        if (ThemeSidebarBlendSlider != null)
        {
            ThemeSidebarBlendSlider.Value = preferences.CustomThemeSidebarBlend;
        }

        if (ThemeGradientEnabledCheckBox != null)
        {
            ThemeGradientEnabledCheckBox.Checked -= OnThemeGradientEnabledChanged;
            ThemeGradientEnabledCheckBox.Unchecked -= OnThemeGradientEnabledChanged;
            ThemeGradientEnabledCheckBox.IsChecked = preferences.CustomThemeGradientEnabled;
            ThemeGradientEnabledCheckBox.Checked += OnThemeGradientEnabledChanged;
            ThemeGradientEnabledCheckBox.Unchecked += OnThemeGradientEnabledChanged;
        }

        _suppressSliderEvent = false;

        if (SidebarBlendText != null)
        {
            SidebarBlendText.Text = $"{(int)preferences.CustomThemeSidebarBlend}%";
        }

        if (GradientDirectionText != null)
        {
            GradientDirectionText.Text = $"{(int)preferences.CustomThemeGradientDirection}°";
        }

        if (ColourIntensityText != null)
        {
            ColourIntensityText.Text = $"{_currentSat}%";
        }

        if (ThemeHexInput != null)
        {
            ThemeHexInput.TextChanged -= OnThemeHexInputChanged;
            ThemeHexInput.Text = hex;
            ThemeHexInput.TextChanged += OnThemeHexInputChanged;
        }

        if (ColorPicker2DArea != null)
        {
            try
            {
                ColorPicker2DArea.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(HslToHex(_currentHue, 100, 50))); // theme-audit: live hue field for the accent being picked
            }
            catch
            {
            }
        }

        UpdateColorPickerThumb(_currentHue, _currentSat);
        UpdateThemeGradientSwatches();
    }

    private void PopulateEditorThemePicker()
    {
        if (ThemeEditorPresetPanel == null)
        {
            return;
        }

        ThemeEditorPresetPanel.Children.Clear();
        _editorPresetCards.Clear();
        foreach (var preset in ThemeService.AvailablePresets)
        {
            AddEditorPresetCard(preset);
        }

        if (!_editorPresetCards.ContainsKey("custom"))
        {
            AddEditorPresetCard("custom");
        }

        RefreshEditorPresetSelection();
        PopulateEditorAccentSwatches();
    }

    private void AddEditorPresetCard(string preset)
    {
        var displayName = string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase)
            ? "Custom"
            : ThemeService.GetDisplayName(preset);
        var card = ThemePickerUi.CreatePresetCard(preset, displayName, OnEditorPresetClick);
        ThemeEditorPresetPanel.Children.Add(card.Button);
        _editorPresetCards[preset] = card;
    }

    private void RefreshEditorPresetSelection()
    {
        var current = UserPreferencesService.Instance.ThemePreset ?? "default";
        foreach (var (preset, card) in _editorPresetCards)
        {
            ThemePickerUi.ApplyPresetSelection(card, string.Equals(preset, current, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void PopulateEditorAccentSwatches()
    {
        if (ThemeEditorAccentSwatchPanel == null)
        {
            return;
        }

        ThemeEditorAccentSwatchPanel.Children.Clear();
        var current = UserPreferencesService.Instance.AccentColor ?? ThemeService.DefaultAccentHex;
        foreach (var hex in ThemeService.AccentChoices(current))
        {
            var selected = ThemeService.TryAcceptAccent(current, current, out var normalized)
                           && string.Equals(hex, normalized, StringComparison.OrdinalIgnoreCase);
            ThemeEditorAccentSwatchPanel.Children.Add(
                ThemePickerUi.CreateAccentSwatch(hex, selected, OnEditorAccentSwatchClick));
        }

        var customOpen = ThemeEditorCustomColorPanel?.Visibility == Visibility.Visible;
        ThemeEditorAccentSwatchPanel.Children.Add(
            ThemePickerUi.CreateCustomAccentButton(customOpen, OnEditorCustomAccentClick));
    }

    private void OnEditorPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset })
        {
            return;
        }

        var preferences = UserPreferencesService.Instance;
        if (string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            preferences.ThemePreset = "custom";
            ThemeService.ApplyCustomTheme(preferences.CustomThemeHue, preferences.CustomThemeSaturation, livePreview: true);
            RefreshEditorPresetSelection();
            return;
        }

        preferences.ThemePreset = preset;
        if (ThemeService.IsBuiltInPreset(preset)
            && ThemeService.TryAcceptAccent(ThemeService.GetRecommendedAccent(preset), preferences.AccentColor, out var recommended))
        {
            preferences.AccentColor = recommended;
        }

        ThemeService.ApplyTheme(preset, preferences.AccentColor, animate: false);
        SyncEditorControlsToAccent(preferences.AccentColor ?? ThemeService.DefaultAccentHex);
        RefreshEditorPresetSelection();
        PopulateEditorAccentSwatches();
    }

    private void OnEditorAccentSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string hex })
        {
            return;
        }

        var preferences = UserPreferencesService.Instance;
        if (!ThemeService.TryAcceptAccent(hex, preferences.AccentColor, out var normalized))
        {
            return;
        }

        preferences.AccentColor = normalized;
        if (string.Equals(preferences.ThemePreset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            ThemeService.ApplyCustomTheme(preferences.CustomThemeHue, preferences.CustomThemeSaturation, livePreview: true);
        }
        else
        {
            ThemeService.ApplyTheme(preferences.ThemePreset ?? "default", normalized, animate: false);
        }

        SyncEditorControlsToAccent(normalized);
        PopulateEditorAccentSwatches();
    }

    private void OnEditorCustomAccentClick(object sender, RoutedEventArgs e)
    {
        if (ThemeEditorCustomColorPanel == null)
        {
            return;
        }

        ThemeEditorCustomColorPanel.Visibility = ThemeEditorCustomColorPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        PopulateEditorAccentSwatches();
    }

    private bool _isDraggingColorPicker = false;

    private void UpdateColorPickerThumb(int hue, int sat)
    {
        if (ColorPicker2DArea == null || ColorPicker2DThumb == null) return;
        
        double width = ColorPicker2DArea.ActualWidth;
        double height = ColorPicker2DArea.ActualHeight;
        
        if (width == 0 || height == 0) return;
        
        double x = (_currentSat / 100.0) * width;
        double y = (1.0 - (_currentValHsv / 100.0)) * height;
        
        UpdateColorPickerThumbPosition(x, y);
    }

    private void UpdateColorPickerThumbPosition(double x, double y)
    {
        if (ColorPicker2DThumb == null) return;
        Canvas.SetLeft(ColorPicker2DThumb, x - (ColorPicker2DThumb.Width / 2));
        Canvas.SetTop(ColorPicker2DThumb, y - (ColorPicker2DThumb.Height / 2));
    }

    private void OnColorPicker2DMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingColorPicker = true;
        ColorPicker2DArea.CaptureMouse();
        UpdateColorFromMouse(e.GetPosition(ColorPicker2DArea));
    }

    private void OnColorPicker2DMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingColorPicker)
        {
            UpdateColorFromMouse(e.GetPosition(ColorPicker2DArea));
        }
    }

    private void OnColorPicker2DMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isDraggingColorPicker = false;
        ColorPicker2DArea.ReleaseMouseCapture();
    }

    private void UpdateColorFromMouse(Point pos)
    {
        double width = ColorPicker2DArea.ActualWidth;
        double height = ColorPicker2DArea.ActualHeight;
        
        if (width == 0 || height == 0) return;
        
        double x = Math.Max(0, Math.Min(width, pos.X));
        double y = Math.Max(0, Math.Min(height, pos.Y));
        
        _currentSat = (int)((x / width) * 100);
        _currentValHsv = (int)((1.0 - (y / height)) * 100);
        
        UpdateColorPickerThumbPosition(x, y);
        ScheduleThemeApply();
    }


    private void ScheduleThemeApply()
    {

        double lDouble = (_currentValHsv / 100.0) * (1.0 - (_currentSat / 100.0) / 2.0);
        double sDouble = 0;
        if (lDouble > 0 && lDouble < 1.0)
        {
            sDouble = ((_currentValHsv / 100.0) - lDouble) / Math.Min(lDouble, 1.0 - lDouble);
        }
        int satHsl = (int)Math.Clamp(sDouble * 100, 0, 100);
        int lightHsl = (int)Math.Clamp(lDouble * 100, 0, 100);
        
        var accentHex = HslToHex(_currentHue, satHsl, lightHsl);
        CommitActiveSlotColor(accentHex);
        
        if (ThemeHexInput != null)
        {
            ThemeHexInput.TextChanged -= OnThemeHexInputChanged;
            ThemeHexInput.Text = accentHex;
            ThemeHexInput.TextChanged += OnThemeHexInputChanged;
        }
        
        if (ColourIntensityText != null)
        {
            ColourIntensityText.Text = $"{_currentSat}%";
        }
        
        if (_themeApplyDebounce == null)
        {


            _themeApplyDebounce = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(ThemePreviewDebounceMs)
            };
            _themeApplyDebounce.Tick += OnThemeApplyDebounce;
        }
        _themeApplyDebounce.Stop();
        _themeApplyDebounce.Start();
    }

    private void OnThemeApplyDebounce(object? sender, EventArgs e)
    {
        _themeApplyDebounce?.Stop();
        ApplyActiveThemeValues();
    }

    private void ApplyActiveThemeValues()
    {

        double lDouble = (_currentValHsv / 100.0) * (1.0 - (_currentSat / 100.0) / 2.0);
        double sDouble = 0;
        if (lDouble > 0 && lDouble < 1.0)
        {
            sDouble = ((_currentValHsv / 100.0) - lDouble) / Math.Min(lDouble, 1.0 - lDouble);
        }
        int satHsl = (int)Math.Clamp(sDouble * 100, 0, 100);
        int lightHsl = (int)Math.Clamp(lDouble * 100, 0, 100);
        
        var accentHex = HslToHex(_currentHue, satHsl, lightHsl);
        CommitActiveSlotColor(accentHex);
        
        if (ThemeHexInput != null)
        {
            ThemeHexInput.TextChanged -= OnThemeHexInputChanged;
            ThemeHexInput.Text = accentHex;
            ThemeHexInput.TextChanged += OnThemeHexInputChanged;
        }
        
        if (ColourIntensityText != null)
        {
            ColourIntensityText.Text = $"{_currentSat}%";
        }
        UpdateThemeGradientSwatches();
        

        ThemeService.ApplyCustomTheme(_currentHue, satHsl, livePreview: _isLiveThemeEditorSession);
        if (_isLiveThemeEditorSession)
        {
            UserPreferencesService.Instance.ThemePreset = "custom";
            RefreshEditorPresetSelection();
        }
    }

    private void OnThemeHexInputChanged(object sender, TextChangedEventArgs e)
    {
        if (ThemeHexInput == null || _suppressSliderEvent)
        {
            return;
        }

        if (!ThemeService.TryAcceptAccent(ThemeHexInput.Text, UserPreferencesService.Instance.AccentColor, out var normalized))
        {
            return;
        }

        HexToHsl(normalized, out int h, out int s, out int l);
        _currentHue = h;

        double lNorm = l / 100.0;
        double sNorm = s / 100.0;
        double valHsv = lNorm + sNorm * Math.Min(lNorm, 1.0 - lNorm);
        double satHsv = valHsv > 0 ? 2.0 * (1.0 - lNorm / valHsv) * 100.0 : 0;

        _currentSat = (int)Math.Clamp(satHsv, 0, 100);
        _currentValHsv = (int)Math.Clamp(valHsv * 100, 0, 100);

        _suppressSliderEvent = true;
        ThemeHueSlider.Value = _currentHue;
        if (ThemeSatSlider != null)
        {
            ThemeSatSlider.Value = _currentSat;
        }

        _suppressSliderEvent = false;

        if (ColorPicker2DArea != null)
        {
            var pureColorHex = HslToHex(_currentHue, 100, 50);
            try
            {
                ColorPicker2DArea.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pureColorHex)); // theme-audit: live hue field for the accent being picked
            }
            catch { }
        }

        UpdateColorPickerThumb(_currentHue, _currentSat);
        if (ColourIntensityText != null)
        {
            ColourIntensityText.Text = $"{_currentSat}%";
        }

        CommitActiveSlotColor(normalized);
        ThemeService.ApplyCustomTheme(_currentHue, s, livePreview: _isLiveThemeEditorSession);
        UpdateThemeGradientSwatches();
        if (_isLiveThemeEditorSession)
        {
            UserPreferencesService.Instance.ThemePreset = "custom";
            RefreshEditorPresetSelection();
        }
    }

    private void OnThemeHexInputLostFocus(object sender, RoutedEventArgs e)
    {
        if (ThemeHexInput == null)
        {
            return;
        }

        var previous = GetThemeGradientSlotColor(_activeThemeColorSlot);
        if (ThemeService.TryAcceptAccent(ThemeHexInput.Text, previous, out var normalized))
        {
            if (!string.Equals(ThemeHexInput.Text, normalized, StringComparison.Ordinal))
            {
                ThemeHexInput.TextChanged -= OnThemeHexInputChanged;
                ThemeHexInput.Text = normalized;
                ThemeHexInput.TextChanged += OnThemeHexInputChanged;
            }

            return;
        }

        var restored = ThemeService.TryAcceptAccent(previous, ThemeService.DefaultAccentHex, out var prior) ? prior : ThemeService.DefaultAccentHex;
        ThemeHexInput.TextChanged -= OnThemeHexInputChanged;
        ThemeHexInput.Text = restored;
        ThemeHexInput.TextChanged += OnThemeHexInputChanged;
    }

    private void OnThemeHueSliderPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
        {
            var pos = e.GetPosition(slider);
            double percent = pos.X / slider.ActualWidth;
            slider.Value = slider.Minimum + (slider.Maximum - slider.Minimum) * percent;
        }
    }

    private void OnCustomThemeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThemeEditorPanel?.Visibility != Visibility.Visible) return;
        if (_suppressSliderEvent) return;
        
        _currentHue = (int)ThemeHueSlider.Value;
        

        if (ThemeSatSlider != null)
        {
            _currentSat = (int)ThemeSatSlider.Value;
        }
        
        if (ColorPicker2DArea != null)
        {
            var pureColorHex = HslToHex(_currentHue, 100, 50);
            try
            {
                ColorPicker2DArea.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pureColorHex)); // theme-audit: live hue field for the accent being picked
            }
            catch {}
        }
        
        if (GradientDirectionText != null && ThemeGradientDirectionSlider != null) 
            GradientDirectionText.Text = $"{(int)ThemeGradientDirectionSlider.Value}°";
        
        UserPreferencesService.Instance.CustomThemeGradientDirection = ThemeGradientDirectionSlider?.Value ?? 0;
        
        UpdateColorPickerThumb(_currentHue, _currentSat);
        ScheduleThemeApply();
    }

    private void OnSidebarBlendSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThemeEditorPanel?.Visibility != Visibility.Visible || _suppressSliderEvent)
        {
            return;
        }

        var preferences = UserPreferencesService.Instance;
        preferences.CustomThemeSidebarBlend = ThemeSidebarBlendSlider?.Value ?? 65;
        if (SidebarBlendText is not null)
        {
            SidebarBlendText.Text = $"{(int)preferences.CustomThemeSidebarBlend}%";
        }

        App.ApplyAccentColor(preferences.AccentColor ?? ThemeService.DefaultAccentHex, livePreview: true);
    }

    private void OnThemeGradientEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (ThemeEditorPanel?.Visibility != Visibility.Visible || _suppressSliderEvent)
        {
            return;
        }

        UserPreferencesService.Instance.CustomThemeGradientEnabled = ThemeGradientEnabledCheckBox?.IsChecked == true;
        ApplyActiveThemeValues();
    }

    private void OnRandomizeThemeClick(object sender, RoutedEventArgs e)
    {
        var rand = new Random();
        _currentHue = rand.Next(0, 360);
        _currentSat = rand.Next(30, 90);
        _currentValHsv = rand.Next(40, 90);
        _suppressSliderEvent = true;
        ThemeHueSlider.Value = _currentHue;
        ThemeGradientDirectionSlider.Value = rand.Next(0, 360);
        if (ThemeSatSlider != null)
        {
            ThemeSatSlider.Value = _currentSat;
        }

        _suppressSliderEvent = false;
        UserPreferencesService.Instance.CustomThemeGradientDirection = ThemeGradientDirectionSlider.Value;
        UserPreferencesService.Instance.CustomThemeGradientEnabled = true;
        UserPreferencesService.Instance.CustomThemeAccent2Color = string.Empty;
        UserPreferencesService.Instance.CustomThemeSidebarColor = string.Empty;
        if (ThemeGradientEnabledCheckBox is not null)
        {
            ThemeGradientEnabledCheckBox.IsChecked = true;
        }
        
        if (ColorPicker2DArea != null)
        {
            var pureColorHex = HslToHex(_currentHue, 100, 50);
            try
            {
                ColorPicker2DArea.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pureColorHex)); // theme-audit: live hue field for the accent being picked
            }
            catch {}
        }
        
        UpdateColorPickerThumb(_currentHue, _currentSat);
        ApplyActiveThemeValues();
    }

    private void OnResetThemeClick(object sender, RoutedEventArgs e)
    {
        var preferences = UserPreferencesService.Instance;
        preferences.ThemePreset = "default";
        preferences.AccentColor = ThemeService.DefaultAccentHex;
        preferences.CustomThemeGradientDirection = 0;
        preferences.CustomThemeGradientEnabled = true;
        preferences.CustomThemeGradientLeftColor = string.Empty;
        preferences.CustomThemeGradientCenterColor = string.Empty;
        preferences.CustomThemeGradientRightColor = string.Empty;
        preferences.CustomThemeAccent2Color = string.Empty;
        preferences.CustomThemeSidebarColor = string.Empty;
        preferences.CustomThemeSidebarBlend = 65;
        ThemeService.ApplyTheme("default", ThemeService.DefaultAccentHex, animate: false);
        SyncEditorControlsToAccent(ThemeService.DefaultAccentHex);
        _originalTheme = preferences.ThemePreset;
        _originalAccentColor = preferences.AccentColor;
        _originalHue = preferences.CustomThemeHue;
        _originalSat = preferences.CustomThemeSaturation;
        _originalThemeGradientDirection = preferences.CustomThemeGradientDirection;
        _originalThemeGradientEnabled = preferences.CustomThemeGradientEnabled;
        _originalThemeGradientLeftColor = preferences.CustomThemeGradientLeftColor;
        _originalThemeGradientCenterColor = preferences.CustomThemeGradientCenterColor;
        _originalThemeGradientRightColor = preferences.CustomThemeGradientRightColor;
        _originalThemeAccent2Color = preferences.CustomThemeAccent2Color;
        _originalThemeSidebarColor = preferences.CustomThemeSidebarColor;
        _originalThemeSidebarBlend = preferences.CustomThemeSidebarBlend;
        if (_isLiveThemeEditorSession)
        {
            preferences.EndLiveThemeEdit(persist: true);
            preferences.BeginLiveThemeEdit();
        }

        RefreshEditorPresetSelection();
        PopulateEditorAccentSwatches();
    }

    private void OnSaveCustomThemeClick(object sender, RoutedEventArgs e)
    {
        var (success, themeName) = DarkInputDialog.Show(this, "Save Custom Theme", "Enter a name for your custom theme:", "save1");
        if (!success || string.IsNullOrWhiteSpace(themeName))
        {
            return;
        }

        var savedThemes = UserPreferencesService.Instance.SavedThemes.ToList();
        var existing = savedThemes.FirstOrDefault(t => string.Equals(t.Name, themeName, StringComparison.OrdinalIgnoreCase));
        

        double lDouble = (_currentValHsv / 100.0) * (1.0 - (_currentSat / 100.0) / 2.0);
        double sDouble = 0;
        if (lDouble > 0 && lDouble < 1.0)
        {
            sDouble = ((_currentValHsv / 100.0) - lDouble) / Math.Min(lDouble, 1.0 - lDouble);
        }
        int satHsl = (int)Math.Clamp(sDouble * 100, 0, 100);

        if (existing != null)
        {
            existing.Hue = _currentHue;
            existing.Saturation = satHsl;
            existing.GradientDirection = ThemeGradientDirectionSlider?.Value ?? 0;
            existing.GradientEnabled = UserPreferencesService.Instance.CustomThemeGradientEnabled;
            existing.AccentColor = UserPreferencesService.Instance.AccentColor;
            existing.GradientLeftColor = UserPreferencesService.Instance.CustomThemeGradientLeftColor;
            existing.GradientCenterColor = UserPreferencesService.Instance.CustomThemeGradientCenterColor;
            existing.GradientRightColor = UserPreferencesService.Instance.CustomThemeGradientRightColor;
            existing.Accent2Color = UserPreferencesService.Instance.CustomThemeAccent2Color;
            existing.SidebarColor = UserPreferencesService.Instance.CustomThemeSidebarColor;
            existing.SidebarBlend = UserPreferencesService.Instance.CustomThemeSidebarBlend;
        }
        else
        {
            savedThemes.Add(new SavedTheme
            {
                Name = themeName.Trim(),
                Hue = _currentHue,
                Saturation = satHsl,
                GradientDirection = ThemeGradientDirectionSlider?.Value ?? 0,
                GradientEnabled = UserPreferencesService.Instance.CustomThemeGradientEnabled,
                AccentColor = UserPreferencesService.Instance.AccentColor,
                GradientLeftColor = UserPreferencesService.Instance.CustomThemeGradientLeftColor,
                GradientCenterColor = UserPreferencesService.Instance.CustomThemeGradientCenterColor,
                GradientRightColor = UserPreferencesService.Instance.CustomThemeGradientRightColor,
                Accent2Color = UserPreferencesService.Instance.CustomThemeAccent2Color,
                SidebarColor = UserPreferencesService.Instance.CustomThemeSidebarColor,
                SidebarBlend = UserPreferencesService.Instance.CustomThemeSidebarBlend,
            });
        }

        UserPreferencesService.Instance.SavedThemes = savedThemes;
        UserPreferencesService.Instance.ThemePreset = themeName.Trim().ToLowerInvariant();
        ThemeService.ApplyTheme(themeName.Trim(), animate: false);

        CloseCustomThemeEditor();
        CompleteLiveThemeEditorSession(persist: true);
    }

    private static string HslToHex(double h, double s, double l)
    {
        h /= 360.0; s /= 100.0; l /= 100.0;
        double r, g, b;
        if (s == 0)
        {
            r = g = b = l;
        }
        else
        {
            double HueToRgb(double p_v, double q_v, double t_v)
            {
                if (t_v < 0) t_v += 1;
                if (t_v > 1) t_v -= 1;
                if (t_v < 1.0 / 6.0) return p_v + (q_v - p_v) * 6.0 * t_v;
                if (t_v < 1.0 / 2.0) return q_v;
                if (t_v < 2.0 / 3.0) return p_v + (q_v - p_v) * (2.0 / 3.0 - t_v) * 6.0;
                return p_v;
            }
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            double pp = 2 * l - q;
            r = HueToRgb(pp, q, h + 1.0 / 3.0);
            g = HueToRgb(pp, q, h);
            b = HueToRgb(pp, q, h - 1.0 / 3.0);
        }
        return $"#{(int)(r * 255):X2}{(int)(g * 255):X2}{(int)(b * 255):X2}";
    }

    private static void HexToHsl(string hex, out int h, out int s, out int l)
    {
        h = 0; s = 0; l = 0;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            double r = color.R / 255.0;
            double g = color.G / 255.0;
            double b = color.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double ch = max - min;

            double hDouble = 0;
            if (ch > 0)
            {
                if (max == r) hDouble = (((g - b) / ch) % 6.0) * 60.0;
                else if (max == g) hDouble = (((b - r) / ch) + 2.0) * 60.0;
                else hDouble = (((r - g) / ch) + 4.0) * 60.0;
            }
            if (hDouble < 0) hDouble += 360.0;

            double lDouble = (max + min) / 2.0;
            double sDouble = 0;
            if (lDouble > 0 && lDouble < 1.0)
            {
                sDouble = ch / (1.0 - Math.Abs(2.0 * lDouble - 1.0));
            }

            h = (int)Math.Clamp(hDouble, 0, 360);
            s = (int)Math.Clamp(sDouble * 100, 0, 100);
            l = (int)Math.Clamp(lDouble * 100, 0, 100);
        }
        catch {}
    }

    private void OnBackToSettingsClick(object sender, RoutedEventArgs e)
    {
        OnCloseThemeEditorClick(sender, e);
        var settings = new SettingsWindow();
        settings.Owner = this;
        settings.ShowDialog();
        RestoreChromeAfterModalDialog();
    }

    private static SolidColorBrush GetThemeBrushOrFrozen(string themeKey)
    {
        if (ThemeService.ResourceBrush(themeKey) is SolidColorBrush brush)
        {
            return brush;
        }

        return (SolidColorBrush)ThemeService.ResourceBrush("ThemeText7A7A7ABrush");
    }

}
