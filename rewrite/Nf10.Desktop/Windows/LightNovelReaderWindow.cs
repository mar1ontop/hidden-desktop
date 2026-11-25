using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nf10.Core.Models;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;
using Nf10.Desktop.Utilities;
using SmoothScroll = Nf10.Desktop.SmoothScroll;
using ScrollOrientation = Nf10.Desktop.ScrollOrientation;

namespace Nf10.Desktop.Windows;

public sealed class LightNovelReaderWindow : Window
{
    private const double MinZoom = 0.7;
    private const double MaxZoom = 1.8;

    private readonly string _site;
    private readonly MangaDetails _details;
    private readonly IReadOnlyList<ChapterItem> _readingOrder;
    private readonly Func<ChapterItem, CancellationToken, Task<string?>>? _loadChapter;
    private readonly double _baseFontSize;
    private readonly double _baseLineWidth;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _flow;
    private readonly TextBlock _footer;
    private readonly TextBlock _titleText;
    private readonly TextBlock _metaText;
    private readonly TextBlock _zoomText;
    private readonly Button _prevButton;
    private readonly Button _nextButton;
    private readonly Button _listenButton;
    private CancellationTokenSource? _narration;
    private bool _narratorOn;
    private string? _prefetchedChapterId;
    private Task<string?>? _prefetchedChapterText;
    private CancellationTokenSource? _prefetchedChapterTextCancellation;
    private Task? _prefetchedChapterSpeechTask;
    private CancellationTokenSource? _prefetchedChapterSpeechCancellation;
    private string? _prefetchedChapterSpeechTargetId;
    private Point _sentencePress;
    private bool _sentencePressing;
    private int _followGeneration;
    private bool _applyingFollow;
    private bool _followHold;
    private DateTime _userScrollUtc = DateTime.MinValue;
    private LightNovelNarrator.MappedWord[]? _spokenWords;
    private int _cachedChunk = -1;
    private TimeSpan _cachedDuration;
    private LightNovelNarrator.SpokenWord[]? _cachedMarks;
    private Run? _activeWord;
    private int _activeWordStart = -1;
    private Run? _seekTargetWord;
    private int _seekTargetStart = -1;
    private ChapterBlock? _seekTargetBlock;
    private Run? _hoveredWord;
    private int _hoveredWordStart = -1;
    private ChapterBlock? _hoveredBlock;
    private ChapterBlock? _lyricBlock;
    private readonly Dictionary<TextBlock, ChapterBlock> _bodyBlocks = new();
    private readonly Dictionary<TextBlock, List<WordRun>> _wordRuns = new();
    private readonly Dictionary<TextBlock, TextRunSpanMap> _textRunSpans = new();
    private static readonly Brush WordPillBrush = FreezeBrush(Color.FromRgb(58, 58, 58));
    private static readonly Brush WordInkBrush = FreezeBrush(Color.FromRgb(255, 255, 255));
    private static readonly Brush LyricDimBrush = FreezeBrush(Color.FromRgb(122, 122, 122));
    private static readonly Brush LyricBrightBrush = FreezeBrush(Color.FromRgb(242, 242, 242));
    private static readonly Brush LeaveOffBrush = FreezeBrush(Color.FromRgb(110, 28, 28));
    private static readonly Brush LeaveOffInk = FreezeBrush(Color.FromRgb(255, 236, 236));
    private static readonly TextDecorationCollection SeekUnderline = CreateSeekUnderline();
    private readonly Dictionary<TextBlock, List<(int Start, int End)>> _materializedRanges = new();
    private int _styledSentence = -1;
    private int _leaveOffSentence = -1;
    private string? _leaveOffChapterId;
    private DateTime _leaveOffSavedUtc = DateTime.MinValue;
    private int _leaveOffScrollTries;
    private readonly Border _topBar;
    private readonly Border _revealZone;
    private readonly DispatcherTimer _hideTimer;
    private readonly Grid _narratorLoading;
    private readonly Border _narratorLoadingCard;
    private readonly TextBlock _narratorLoadingDetail;
    private readonly RotateTransform _narratorSpin;
    private readonly ScaleTransform _narratorLoadingScale;
    private readonly TranslateTransform _narratorLoadingSlide;
    private int _narratorLoadingVersion;
    private bool _narratorLoadingOpen;
    private Guid _analyticsSessionToken = Guid.Empty;
    private bool _analyticsChapterOpen;
    private string _analyticsSite = string.Empty;
    private string _analyticsSeriesId = string.Empty;
    private string _analyticsItemId = string.Empty;
    private string _analyticsItemName = string.Empty;
    private int? _analyticsProgressPercent;
    private readonly List<ChapterBlock> _blocks = new();
    private readonly HashSet<string> _recordedChapters = new(StringComparer.OrdinalIgnoreCase);
    private double _zoom = 1;
    private bool _restored;
    private bool _loadBusy;
    private string? _blockedChapterId;
    private string? _visibleChapterId;
    private DateTime _lastPersistUtc = DateTime.MinValue;
    private bool _topBarHidden;
    private bool _isFullscreen;
    private WindowState _preFullscreenWindowState;
    private WindowStyle _preFullscreenWindowStyle;
    private ResizeMode _preFullscreenResizeMode;
    private double _preFullscreenWidth;
    private double _preFullscreenHeight;

    public LightNovelReaderWindow(
        string site,
        MangaDetails details,
        ChapterItem chapter,
        string prose,
        double resumeFraction,
        double fontSize,
        double lineWidth,
        IReadOnlyList<ChapterItem>? chapters = null,
        Func<ChapterItem, CancellationToken, Task<string?>>? loadChapter = null)
    {
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        _site = site.Trim();
        _details = details;
        _loadChapter = loadChapter;
        _baseFontSize = fontSize;
        _baseLineWidth = lineWidth;
        var listed = chapters?.Where(item => !string.IsNullOrWhiteSpace(item.Id)).ToList() ?? new List<ChapterItem>();
        if (!listed.Any(item => string.Equals(item.Id, chapter.Id, StringComparison.OrdinalIgnoreCase)))
        {
            listed.Insert(0, chapter);
        }

        _readingOrder = LightNovelReadingOrder.InReadingOrder(listed);
        Title = ChapterWindowTitle(chapter);
        WindowState = WindowState.Maximized;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("ThemePrimaryBlackBrush", Color.FromRgb(0, 0, 0));
        Foreground = Brush("ThemeTextF2F2F2Brush", Color.FromRgb(242, 242, 242));
        FontFamily = new FontFamily("Segoe UI Variable Display");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _flow = new StackPanel();
        _footer = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(28, 12, 28, 96),
            FontSize = 13,
            Foreground = Brush("ThemeText7A7A7ABrush", Color.FromRgb(122, 122, 122)),
            Visibility = Visibility.Collapsed,
        };
        _flow.Children.Add(_footer);

        _scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            PanningMode = PanningMode.VerticalOnly,
            Focusable = true,
            Content = _flow,
            Background = Brushes.Transparent,
        };
        SmoothScroll.SetIsEnabled(_scroll, true);
        SmoothScroll.SetOrientation(_scroll, ScrollOrientation.Vertical);
        SmoothScroll.SetAnimateWheelFromFirstStep(_scroll, true);
        _scroll.ScrollChanged += OnScrollChanged;

        _titleText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brush("ThemeTextE8E8E8Brush", Color.FromRgb(232, 232, 232)),
        };
        _metaText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            FontSize = 12,
            Foreground = Brush("ThemeText7A7A7ABrush", Color.FromRgb(122, 122, 122)),
        };
        _prevButton = MakeButton("← Prev", "Previous chapter", "Previous chapter.", OnPreviousClick, 34);
        _nextButton = MakeButton("Next →", "Next chapter", "Next chapter. Scrolling to the end also continues.", OnNextClick, 34);
        var zoomOut = MakeButton("−", "Zoom out", "Zoom out. Ctrl and minus do the same.", (_, _) => ChangeZoom(-0.1), 34);
        var zoomIn = MakeButton("+", "Zoom in", "Zoom in. Ctrl and plus do the same.", (_, _) => ChangeZoom(0.1), 34);
        zoomOut.Width = 34;
        zoomIn.Width = 34;
        zoomOut.Padding = new Thickness(0);
        zoomIn.Padding = new Thickness(0);
        zoomOut.FontSize = 16;
        zoomIn.FontSize = 16;
        _zoomText = new TextBlock
        {
            Text = "100%",
            Width = 52,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Foreground = Foreground,
        };

        var bar = new Grid { Margin = new Thickness(0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var home = MakeButton("⌂  Home", "Home", "Return to the series", (_, _) => Close(), 34);
        _listenButton = MakeButton(
            "Listen",
            "Listen",
            "Listen with the narrator. Stays on when you skip a chapter. Press again to stop. Space pauses and resumes. The spoken word stays lit, and the page follows it. It keeps playing when the window is in the background. The sentence you leave on stays marked.",
            (_, _) => OnListenClick(),
            34);
        Grid.SetColumn(home, 0);
        Grid.SetColumn(_titleText, 2);
        Grid.SetColumn(_prevButton, 4);
        Grid.SetColumn(_nextButton, 6);
        Grid.SetColumn(_listenButton, 8);
        var zoomRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        zoomRow.Children.Add(new TextBlock
        {
            Text = "Zoom",
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11,
            Foreground = Brush("ThemeText7A7A7ABrush", Color.FromRgb(122, 122, 122)),
        });
        zoomRow.Children.Add(zoomOut);
        zoomRow.Children.Add(_zoomText);
        zoomRow.Children.Add(zoomIn);
        Grid.SetColumn(zoomRow, 10);
        Grid.SetColumn(_metaText, 11);
        bar.Children.Add(home);
        bar.Children.Add(_titleText);
        bar.Children.Add(_prevButton);
        bar.Children.Add(_nextButton);
        bar.Children.Add(_listenButton);
        bar.Children.Add(zoomRow);
        bar.Children.Add(_metaText);

        var chrome = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Background = Brush("ThemeSurface0D0D0DBrush", Color.FromRgb(13, 13, 13)),
            BorderBrush = Brush("ThemeBorder232323Brush", Color.FromRgb(35, 35, 35)),
            BorderThickness = new Thickness(1),
            Child = bar,
        };
        _topBar = new Border
        {
            Padding = new Thickness(12, 10, 12, 8),
            Child = chrome,
        };
        _topBar.MouseEnter += (_, _) => ShowTopBar();
        _topBar.MouseLeave += (_, _) => ScheduleHideTopBar();
        _revealZone = new Border
        {
            Height = 14,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        Panel.SetZIndex(_revealZone, 20);
        _revealZone.MouseEnter += (_, _) => ShowTopBar();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_topBar.IsMouseOver)
            {
                HideTopBar();
            }
        };

        var readerHost = new Grid();
        readerHost.Children.Add(_scroll);
        readerHost.Children.Add(_revealZone);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _narratorLoadingDetail = new TextBlock
        {
            Text = "Preparing the voice…",
            Foreground = Brush("ThemeTextA9A9A9Brush", Color.FromRgb(169, 169, 169)),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 260,
        };
        _narratorSpin = new RotateTransform(0);
        var spinArc = new Ellipse
        {
            Width = 36,
            Height = 36,
            Stroke = Brush("ThemeTextE8E8E8Brush", Color.FromRgb(232, 232, 232)),
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeDashArray = new DoubleCollection { 14, 88 },
            Fill = Brushes.Transparent,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _narratorSpin,
        };
        var spinHost = new Grid
        {
            Width = 36,
            Height = 36,
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        spinHost.Children.Add(new Ellipse
        {
            Width = 36,
            Height = 36,
            Stroke = Brush("ThemeBorder292929Brush", Color.FromRgb(41, 41, 41)),
            StrokeThickness = 2.5,
            Fill = Brushes.Transparent,
        });
        spinHost.Children.Add(spinArc);
        var loadingCopy = new StackPanel
        {
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        loadingCopy.Children.Add(new TextBlock
        {
            Text = "Loading narrator",
            Foreground = Brush("ThemeTextF2F2F2Brush", Color.FromRgb(242, 242, 242)),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
        });
        loadingCopy.Children.Add(_narratorLoadingDetail);
        var cancelLoading = MakeButton("✕", "Cancel narrator loading", "Stop loading the narrator.", (_, _) => StopNarration(), 30);
        cancelLoading.Width = 30;
        cancelLoading.Padding = new Thickness(0);
        var loadingRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
        loadingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        loadingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        loadingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(spinHost, 0);
        Grid.SetColumn(loadingCopy, 1);
        Grid.SetColumn(cancelLoading, 2);
        loadingRow.Children.Add(spinHost);
        loadingRow.Children.Add(loadingCopy);
        loadingRow.Children.Add(cancelLoading);
        _narratorLoadingScale = new ScaleTransform(1, 1);
        _narratorLoadingSlide = new TranslateTransform();
        var loadingMotion = new TransformGroup();
        loadingMotion.Children.Add(_narratorLoadingScale);
        loadingMotion.Children.Add(_narratorLoadingSlide);
        var loadingCard = new Border
        {
            Width = 400,
            MinHeight = 72,
            MaxWidth = 440,
            CornerRadius = new CornerRadius(14),
            BorderBrush = Brush("ThemeBorder292929Brush", Color.FromRgb(41, 41, 41)),
            BorderThickness = new Thickness(1),
            Background = Brush("ThemeSurface101010Brush", Color.FromRgb(16, 16, 16)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(18, 16, 18, 16),
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = loadingMotion,
            Effect = new DropShadowEffect
            {
                BlurRadius = 28,
                ShadowDepth = 0,
                Opacity = 0.45,
                Color = Colors.Black,
            },
            Child = loadingRow,
        };
        _narratorLoadingCard = loadingCard;
        _narratorLoading = new Grid
        {
            Background = Brush("ThemePrimaryOverlayStrongBrush", Color.FromArgb(170, 0, 0, 0)),
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            IsHitTestVisible = true,
        };
        AutomationProperties.SetName(_narratorLoading, "Narrator loading");
        Panel.SetZIndex(_narratorLoading, 40);
        _narratorLoading.Children.Add(loadingCard);

        Grid.SetRow(_topBar, 0);
        Grid.SetRow(readerHost, 1);
        Grid.SetRow(_narratorLoading, 1);
        root.Children.Add(_topBar);
        root.Children.Add(readerHost);
        root.Children.Add(_narratorLoading);
        Content = root;

        AddBlock(chapter, prose ?? string.Empty, prepend: false);
        UpdateChrome(chapter);
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseWheel += OnPreviewMouseWheel;
        PreviewMouseMove += OnReaderMouseMove;
        StateChanged += OnReaderStateChanged;
        Loaded += (_, _) =>
        {
            _scroll.Focus();
            if (!_topBar.IsMouseOver)
            {
                ScheduleHideTopBar();
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => RestoreOffset(resumeFraction));
            if (LightNovelNarrator.IsInstalled)
            {
                _ = LightNovelNarrator.WarmupAsync(CancellationToken.None).ContinueWith(
                    task => AppLogger.Warn("ln.narrator", task.Exception?.GetBaseException().Message ?? "Could not warm the narrator."),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
        };
        Closed += (_, _) =>
        {
            if (_narratorOn)
            {
                SaveLeaveOff();
            }
            else
            {
                LightNovelLeaveOff.Forget(_site, _details.Id, _blocks.FirstOrDefault()?.Chapter.Id);
            }

            EndReadingAnalytics();
            StopNarration(clearPlace: false);
            Persist(force: true);
            DiscordRichPresenceService.Instance.PublishSeriesPresence(
                _details.Title,
                _site,
                _readingOrder.Count,
                _details.ImageUrl);
        };
    }

    private void RestoreOffset(double fraction)
    {
        if (_restored)
        {
            return;
        }

        var block = _blocks.FirstOrDefault();
        var height = block?.Root.ActualHeight ?? _scroll.ExtentHeight;
        var offset = ReadingResumeHelper.RestoreScrollOffset(height, fraction);
        if (height <= 1 && fraction > 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => RestoreOffset(fraction));
            return;
        }

        MoveTo(offset);
        _restored = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, ApplySavedLeaveOff);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_restored)
        {
            return;
        }

        var visible = VisibleBlock();
        if (visible is not null)
        {
            UpdateChrome(visible.Chapter);
        }

        if (!_applyingFollow && Math.Abs(e.VerticalChange) > 0.5)
        {
            _followHold = true;
            _userScrollUtc = DateTime.UtcNow;
        }

        if (e.VerticalChange == 0 && e.ExtentHeightChange == 0)
        {
            return;
        }

        Persist(force: false);
        if (IsNearEnd())
        {
            _ = ContinueForwardAsync(scrollToLoaded: false);
        }
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            ChangeZoom(e.Delta > 0 ? 0.1 : -0.1);
            e.Handled = true;
            return;
        }

        if (e.Delta < 0 && IsNearEnd())
        {
            _ = ContinueForwardAsync(scrollToLoaded: false);
        }
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await GoToRelativeAsync(+1);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.reader", $"Next chapter failed: {ex.Message}");
        }
    }

    private async void OnPreviousClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await GoToRelativeAsync(-1);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.reader", $"Previous chapter failed: {ex.Message}");
        }
    }

    private async Task GoToRelativeAsync(int direction)
    {
        var visible = VisibleBlock() ?? _blocks.FirstOrDefault();
        if (visible is null)
        {
            return;
        }

        var target = direction > 0
            ? LightNovelReadingOrder.Next(_readingOrder, visible.Chapter.Id)
            : LightNovelReadingOrder.Previous(_readingOrder, visible.Chapter.Id);
        if (target is null)
        {
            return;
        }

        var existing = FindBlock(target.Id);
        if (existing is not null)
        {
            ScrollToBlock(existing);
            ContinueNarration(existing);
            return;
        }

        _blockedChapterId = null;
        if (direction > 0)
        {
            await ContinueForwardAsync(scrollToLoaded: true);
            return;
        }

        await PrependPreviousAsync();
    }

    private async Task ContinueForwardAsync(bool scrollToLoaded)
    {
        if (_loadBusy || _blocks.Count == 0)
        {
            return;
        }

        var last = _blocks[^1];
        var next = LightNovelReadingOrder.Next(_readingOrder, last.Chapter.Id);
        if (next is null)
        {
            ShowFooter("End of available chapters");
            return;
        }

        if (string.Equals(_blockedChapterId, next.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (FindBlock(next.Id) is { } loaded)
        {
            if (scrollToLoaded)
            {
                ScrollToBlock(loaded);
                ContinueNarration(loaded);
            }

            return;
        }

        _loadBusy = true;
        ShowFooter("Loading next chapter…");
        try
        {
            var text = await LoadTextAsync(next);
            if (string.IsNullOrWhiteSpace(text))
            {
                _blockedChapterId = next.Id;
                ShowFooter("The next chapter has no saved text yet.");
                return;
            }

            var oldMax = SmoothScroll.GetMaxVerticalOffset(_scroll);
            var block = AddBlock(next, text, prepend: false);
            _scroll.UpdateLayout();
            HideFooter();
            if (scrollToLoaded)
            {
                ScrollToBlock(block);
                ContinueNarration(block);
            }
            else
            {
                SmoothScroll.AdjustTargetForExtentGrowth(_scroll, oldMax, SmoothScroll.GetMaxVerticalOffset(_scroll));
            }
        }
        catch (Exception ex)
        {
            _blockedChapterId = next.Id;
            ShowFooter("The next chapter could not be loaded.");
            AppLogger.Warn("ln.reader", $"Could not append the next chapter: {ex.Message}");
        }
        finally
        {
            _loadBusy = false;
            UpdateNavigation();
        }
    }

    private async Task PrependPreviousAsync()
    {
        if (_loadBusy || _blocks.Count == 0)
        {
            return;
        }

        var first = _blocks[0];
        var previous = LightNovelReadingOrder.Previous(_readingOrder, first.Chapter.Id);
        if (previous is null || FindBlock(previous.Id) is not null)
        {
            return;
        }

        _loadBusy = true;
        ShowFooter("Loading previous chapter…");
        try
        {
            var text = await LoadTextAsync(previous);
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowFooter("The previous chapter has no saved text yet.");
                return;
            }

            var block = AddBlock(previous, text, prepend: true);
            _scroll.UpdateLayout();
            var shift = block.Root.ActualHeight;
            if (SmoothScroll.GetIsEnabled(_scroll))
            {
                SmoothScroll.AdjustOffsetsForHeaderChange(_scroll, shift);
            }
            else
            {
                _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + shift);
            }

            ScrollToBlock(block);
            HideFooter();
            ContinueNarration(block);
        }
        catch (Exception ex)
        {
            ShowFooter("The previous chapter could not be loaded.");
            AppLogger.Warn("ln.reader", $"Could not prepend the previous chapter: {ex.Message}");
        }
        finally
        {
            _loadBusy = false;
            UpdateNavigation();
        }
    }

    private async Task<string?> LoadTextAsync(ChapterItem chapter)
    {
        if (_loadChapter is null)
        {
            return null;
        }

        if (_prefetchedChapterText is { } prefetched
            && string.Equals(_prefetchedChapterId, chapter.Id, StringComparison.OrdinalIgnoreCase))
        {
            _prefetchedChapterText = null;
            _prefetchedChapterId = null;
            try
            {
                var prefetchedText = await prefetched.ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(prefetchedText))
                {
                    return prefetchedText.Trim();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("ln.reader", $"Prefetched chapter text was unavailable; retrying on demand: {ex.Message}");
            }
        }

        var text = await FetchChapterTextAsync(chapter, CancellationToken.None).ConfigureAwait(true);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private async Task<string?> FetchChapterTextAsync(ChapterItem chapter, CancellationToken cancellationToken)
    {
        if (_loadChapter is null)
        {
            return null;
        }

        var text = await _loadChapter(chapter, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private void PrefetchNextChapter(ChapterBlock afterBlock, System.Threading.CancellationToken cancellationToken)
    {
        if (_loadChapter is null || !UserPreferencesService.Instance.LightNovelNarratorPrefetchParagraphs)
        {
            return;
        }

        var next = LightNovelReadingOrder.Next(_readingOrder, afterBlock.Chapter.Id);
        if (next is null || FindBlock(next.Id) is not null)
        {
            return;
        }

        if (_prefetchedChapterText is not null
            && string.Equals(_prefetchedChapterId, next.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CancelChapterPrefetch();
        _prefetchedChapterId = next.Id;
        _prefetchedChapterTextCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var task = FetchChapterTextAsync(next, _prefetchedChapterTextCancellation.Token);
        _prefetchedChapterText = task;
        _listenButton.Content = "Buffering";
        _listenButton.ToolTip = "Preparing a few paragraphs from the next chapter. Press to stop narration.";
        _ = UpdateChapterPrefetchIndicatorAsync(task);
    }

    private void PrefetchNextChapterSpeech(string chapterId, CancellationToken cancellationToken)
    {
        if (!UserPreferencesService.Instance.LightNovelNarratorPrefetchParagraphs
            || !string.Equals(_prefetchedChapterId, chapterId, StringComparison.OrdinalIgnoreCase)
            || _prefetchedChapterText is not { } textTask
            || string.Equals(_prefetchedChapterSpeechTargetId, chapterId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _prefetchedChapterSpeechTargetId = chapterId;
        _prefetchedChapterSpeechCancellation?.Cancel();
        _prefetchedChapterSpeechCancellation?.Dispose();
        _prefetchedChapterSpeechCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var task = WarmNextChapterSpeechAsync(textTask, _prefetchedChapterSpeechCancellation.Token);
        _prefetchedChapterSpeechTask = task;
        _ = UpdateChapterPrefetchIndicatorAsync(task);
    }

    private async Task WarmNextChapterSpeechAsync(Task<string?> textTask, System.Threading.CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = await textTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text) || !LightNovelNarrator.IsInstalled)
        {
            return;
        }

        await LightNovelNarrator.WaitForCrossChapterPrefetchWindowAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!UserPreferencesService.Instance.LightNovelNarratorPrefetchParagraphs)
        {
            return;
        }

        var voice = LightNovelNarrator.VoiceOrDefault(UserPreferencesService.Instance.LightNovelNarratorVoice);
        var speed = UserPreferencesService.Instance.LightNovelNarratorSpeed;
        await Task.Run(() =>
        {
            foreach (var paragraph in LightNovelNarrator.CrossChapterPrefetchChunks(text))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var clip = LightNovelNarrator.Synthesize(voice, paragraph.Text, speed);
                    if (clip is not null)
                    {
                        try { File.Delete(clip.Path); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("ln.reader", $"Could not prepare next chapter narrator audio: {ex.Message}");
                    break;
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private bool IsChapterPrefetchPending => _prefetchedChapterText is { IsCompleted: false }
        || _prefetchedChapterSpeechTask is { IsCompleted: false };

    private async Task UpdateChapterPrefetchIndicatorAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("ln.reader", $"Next chapter prefetch failed: {ex.Message}");
        }

        if (IsLoaded
            && _narratorOn
            && (ReferenceEquals(_prefetchedChapterText, task)
                || ReferenceEquals(_prefetchedChapterSpeechTask, task)))
        {
            if (IsChapterPrefetchPending)
            {
                _listenButton.Content = "Buffering";
                _listenButton.ToolTip = "Preparing the next paragraphs. Press to stop narration.";
            }
            else
            {
                _listenButton.Content = LightNovelNarrator.IsUserPaused ? "Paused" : "Stop";
                _listenButton.ToolTip = "Press to stop narration.";
            }
        }

        if (ReferenceEquals(_prefetchedChapterSpeechTask, task))
        {
            _prefetchedChapterSpeechCancellation?.Dispose();
            _prefetchedChapterSpeechCancellation = null;
        }
        if (ReferenceEquals(_prefetchedChapterText, task))
        {
            _prefetchedChapterTextCancellation?.Dispose();
            _prefetchedChapterTextCancellation = null;
        }
    }

    private void CancelChapterPrefetch()
    {
        _prefetchedChapterTextCancellation?.Cancel();
        _prefetchedChapterSpeechCancellation?.Cancel();
        _prefetchedChapterTextCancellation?.Dispose();
        _prefetchedChapterSpeechCancellation?.Dispose();
        _prefetchedChapterTextCancellation = null;
        _prefetchedChapterSpeechCancellation = null;
        _prefetchedChapterId = null;
        _prefetchedChapterText = null;
        _prefetchedChapterSpeechTask = null;
        _prefetchedChapterSpeechTargetId = null;
    }

    private async void OnListenClick()
    {
        if (_narratorOn)
        {
            StopNarration();
            return;
        }

        var block = VisibleBlock();
        var sentence = 0;
        if (block != null
            && _leaveOffSentence >= 0
            && string.Equals(_leaveOffChapterId, block.Chapter.Id, StringComparison.OrdinalIgnoreCase))
        {
            sentence = _leaveOffSentence;
        }

        await StartNarrationAsync(block, promptToInstall: true, sentenceStart: sentence);
    }

    private void ContinueNarration(ChapterBlock block)
    {
        if (!_narratorOn)
        {
            return;
        }

        _ = StartNarrationAsync(block, promptToInstall: false, sentenceStart: 0);
    }

    private async Task StartNarrationAsync(ChapterBlock? from, bool promptToInstall, int sentenceStart, int? selectedWordStart = null)
    {
        if (!LightNovelNarrator.IsInstalled)
        {
            if (!promptToInstall)
            {
                return;
            }

            var choice = DarkMessageBox.Show(
                this,
                "Narrator voices",
                "The narrator voices are not installed. Download the expanded voice pack with Bella, Sarah, Heart, Nicole, Emma, Jessica, Sky, Isabella, Adam, and Michael? You can also do this later in Settings.",
                "Install",
                "Not now");
            if (!string.Equals(choice, "Install", StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                if (!await LightNovelNarratorPrompts.InstallAndPreviewAsync(this))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ln.narrator", ex.Message);
                DarkMessageBox.Show(this, "Narrator voices", ex.Message, "OK");
                return;
            }
        }

        if (_narratorOn && _leaveOffSentence >= 0)
        {
            SaveLeaveOff();
        }

        LightNovelNarrator.ClearUserPause();
        _narratorOn = true;
        CancelNarrationPlayback(keepChapterPrefetchFor: from?.Chapter.Id);
        var narration = new CancellationTokenSource();
        _narration = narration;
        _listenButton.Content = "Loading…";
        ShowNarratorLoading("Preparing the voice…");
        // Let WPF paint the loading surface before snapshotting and mapping a
        // potentially long chapter on a worker thread.
        await Dispatcher.Yield(DispatcherPriority.Render);
        if (!ReferenceEquals(_narration, narration) || narration.IsCancellationRequested)
        {
            return;
        }

        var blockSnapshot = _blocks.ToArray();
        var visible = from ?? VisibleBlock();
        var visibleIndex = visible is null ? -1 : Array.IndexOf(blockSnapshot, visible);
        var start = visibleIndex < 0 ? 0 : visibleIndex;
        var bodies = blockSnapshot.Select(block => block.Prose ?? string.Empty).ToArray();
        (string Text, LightNovelNarrator.MappedWord[] Words, int ChunkCount) prepared;
        try
        {
            prepared = await Task.Run(() =>
            {
                var text = NarrationText(bodies, start, sentenceStart);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return (Text: text, Words: Array.Empty<LightNovelNarrator.MappedWord>(), ChunkCount: 0);
                }

                var chunks = LightNovelNarrator.SplitForSpeech(text);
                var words = LightNovelNarrator.MapSpokenWords(bodies, start, sentenceStart, chunks);
                return (Text: text, Words: words, ChunkCount: chunks.Count);
            }, narration.Token);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_narration, narration))
            {
                _narration = null;
                _narratorOn = false;
                _listenButton.Content = "Listen";
                HideNarratorLoading();
            }
            return;
        }
        var generation = PrepareFollow(prepared.Words);
        if (prepared.Text.Length == 0)
        {
            HideNarratorLoading();
            _narratorOn = false;
            _listenButton.Content = "Listen";
            _narration = null;
            return;
        }
        if (selectedWordStart is int selectedWord && from is not null)
        {
            UnderlineSeekTarget(from, selectedWord);
        }

        var prefetchFromBlockIndex = blockSnapshot.Length - 1;
        var prefetchThreshold = Math.Max(0, prepared.ChunkCount - 6);
        var speechPrefetchThreshold = Math.Max(0, prepared.ChunkCount - LightNovelNarrator.CrossChapterPrefetchChunkCount);

        var completedNaturally = false;
        try
        {
            await LightNovelNarrator.SpeakAsync(
                prepared.Text,
                UserPreferencesService.Instance.LightNovelNarratorVoice,
                narration.Token,
                phase => ApplyNarratorPhase(narration, phase),
                cue =>
                {
                    var mapped = OnNarrationCue(generation, narration, cue);
                    if (cue.ChunkIndex >= prefetchThreshold
                        && mapped is { } spoken
                        && spoken.BlockIndex == prefetchFromBlockIndex)
                    {
                        PrefetchNextChapter(blockSnapshot[prefetchFromBlockIndex], narration.Token);
                    }
                    if (cue.ChunkIndex >= speechPrefetchThreshold
                        && mapped is { } speechSpoken
                        && speechSpoken.BlockIndex == prefetchFromBlockIndex)
                    {
                        var nextChapter = LightNovelReadingOrder.Next(
                            _readingOrder,
                            blockSnapshot[prefetchFromBlockIndex].Chapter.Id);
                        if (nextChapter is not null)
                        {
                            PrefetchNextChapterSpeech(nextChapter.Id, narration.Token);
                        }
                    }
                });
            completedNaturally = !narration.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", ex.Message);
        }
        finally
        {
            HideNarratorLoading();
            if (ReferenceEquals(_narration, narration))
            {
                _narration = null;
                _listenButton.Content = _narratorOn
                    ? IsChapterPrefetchPending ? "Buffering" : "Listening"
                    : "Listen";
            }

            narration.Dispose();
        }

        if (completedNaturally && _narratorOn && _narration is null)
        {
            await ContinueAfterNarrationAsync();
        }
    }

    private async Task ContinueAfterNarrationAsync()
    {
        if (!_narratorOn || !IsLoaded)
        {
            return;
        }

        var lastSpoken = _blocks.FirstOrDefault(block =>
            string.Equals(block.Chapter.Id, _leaveOffChapterId, StringComparison.OrdinalIgnoreCase))
            ?? VisibleBlock();
        if (lastSpoken is null)
        {
            StopNarration(clearPlace: false);
            return;
        }

        var next = LightNovelReadingOrder.Next(_readingOrder, lastSpoken.Chapter.Id);
        if (next is null)
        {
            StopNarration(clearPlace: false);
            return;
        }

        var loaded = FindBlock(next.Id);
        if (loaded is not null)
        {
            ScrollToBlock(loaded);
            ContinueNarration(loaded);
            return;
        }

        while (_loadBusy && _narratorOn && IsLoaded)
        {
            await Task.Delay(100);
        }

        if (!_narratorOn || !IsLoaded)
        {
            return;
        }

        loaded = FindBlock(next.Id);
        if (loaded is not null)
        {
            ScrollToBlock(loaded);
            ContinueNarration(loaded);
            return;
        }

        await ContinueForwardAsync(scrollToLoaded: true);
        if (_narratorOn && IsLoaded && FindBlock(next.Id) is null && _narration is null)
        {
            StopNarration(clearPlace: false);
        }
    }

    private void ApplyNarratorPhase(CancellationTokenSource narration, string phase)
    {
        if (Dispatcher.CheckAccess())
        {
            ApplyNarratorPhaseCore(narration, phase);
            return;
        }

        Dispatcher.BeginInvoke(new Action(() => ApplyNarratorPhaseCore(narration, phase)));
    }

    private void ApplyNarratorPhaseCore(CancellationTokenSource narration, string phase)
    {
        if (!ReferenceEquals(_narration, narration))
        {
            return;
        }

        if (phase.StartsWith("Buffering", StringComparison.Ordinal))
        {
            HideNarratorLoading();
            _listenButton.Content = "Buffering";
            _listenButton.ToolTip = "Preparing the next narration paragraph. Press to stop narration.";
            return;
        }

        if (phase.StartsWith("Playing", StringComparison.Ordinal))
        {
            HideNarratorLoading();
            _listenButton.Content = LightNovelNarrator.IsUserPaused
                ? "Paused"
                : IsChapterPrefetchPending ? "Buffering" : "Stop";
            _listenButton.ToolTip = IsChapterPrefetchPending
                ? "Preparing a few paragraphs from the next chapter. Press to stop narration."
                : "Press to stop narration.";
            return;
        }

        _listenButton.Content = "Loading…";
        ShowNarratorLoading(string.IsNullOrWhiteSpace(phase) ? "Preparing the voice…" : phase);
    }

    private void ShowNarratorLoading(string detail)
    {
        _narratorLoadingDetail.Text = detail;
        if (_narratorLoadingOpen)
        {
            _narratorLoading.Visibility = Visibility.Visible;
            return;
        }

        _narratorLoadingOpen = true;
        _narratorLoadingVersion++;
        _narratorLoading.Visibility = Visibility.Visible;
        _narratorLoading.BeginAnimation(OpacityProperty, null);
        _narratorLoadingCard.BeginAnimation(OpacityProperty, null);
        _narratorLoadingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _narratorLoadingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _narratorLoadingSlide.BeginAnimation(TranslateTransform.YProperty, null);
        var reduce = UserPreferencesService.Instance.ReduceMotion;
        if (reduce)
        {
            _narratorLoading.Opacity = 1;
            _narratorLoadingCard.Opacity = 1;
            _narratorLoadingScale.ScaleX = 1;
            _narratorLoadingScale.ScaleY = 1;
            _narratorLoadingSlide.Y = 0;
            _narratorSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            _narratorSpin.Angle = 0;
            return;
        }

        _narratorLoading.Opacity = 0;
        _narratorLoadingCard.Opacity = 0;
        _narratorLoadingScale.ScaleX = 0.96;
        _narratorLoadingScale.ScaleY = 0.96;
        _narratorLoadingSlide.Y = 8;
        _narratorLoading.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        _narratorLoadingCard.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
        _narratorLoadingScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        _narratorLoadingScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        _narratorLoadingSlide.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        _narratorSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        _narratorSpin.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            });
    }

    private void HideNarratorLoading()
    {
        _narratorSpin.BeginAnimation(RotateTransform.AngleProperty, null);
        _narratorSpin.Angle = 0;
        if (!_narratorLoadingOpen && _narratorLoading.Visibility != Visibility.Visible)
        {
            return;
        }

        _narratorLoadingOpen = false;
        var version = ++_narratorLoadingVersion;
        if (UserPreferencesService.Instance.ReduceMotion)
        {
            _narratorLoading.BeginAnimation(OpacityProperty, null);
            _narratorLoading.Opacity = 0;
            _narratorLoading.Visibility = Visibility.Collapsed;
            return;
        }

        var fade = new DoubleAnimation(_narratorLoading.Opacity, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) =>
        {
            if (version != _narratorLoadingVersion)
            {
                return;
            }

            _narratorLoading.BeginAnimation(OpacityProperty, null);
            _narratorLoading.Opacity = 0;
            _narratorLoading.Visibility = Visibility.Collapsed;
        };
        _narratorLoading.BeginAnimation(OpacityProperty, fade);
    }

    private void StopNarration(bool clearPlace = true)
    {
        if (clearPlace)
        {
            LightNovelLeaveOff.Forget(_site, _details.Id, _leaveOffChapterId ?? _visibleChapterId);
            _leaveOffSentence = -1;
            _leaveOffChapterId = null;
        }

        _narratorOn = false;
        LightNovelNarrator.ClearUserPause();
        CancelNarrationPlayback();
        ClearFollow();
        HideNarratorLoading();
    }

    private void SaveLeaveOff()
    {
        if (_leaveOffSentence < 0 || string.IsNullOrWhiteSpace(_leaveOffChapterId))
        {
            return;
        }

        LightNovelLeaveOff.Remember(_site, _details.Id, _leaveOffChapterId, _leaveOffSentence);
        _leaveOffSavedUtc = DateTime.UtcNow;
    }

    private void ApplySavedLeaveOff()
    {
        var block = _blocks.FirstOrDefault();
        if (block == null || _narratorOn)
        {
            return;
        }

        var saved = LightNovelLeaveOff.Recall(_site, _details.Id, block.Chapter.Id);
        var marked = LightNovelLeaveOff.SentenceToMark(saved.HasValue, block.Prose, saved ?? 0);
        if (marked is not int sentence)
        {
            return;
        }

        _leaveOffSentence = sentence;
        _leaveOffChapterId = block.Chapter.Id;
        _leaveOffScrollTries = 0;
        PaintLeaveOff(block, sentence);
    }

    private void PaintLeaveOff(ChapterBlock block, int sentenceStart)
    {
        EnsureSpokenParagraph(block, sentenceStart, MaterializationReason.LeaveOff);
        if (!_wordRuns.TryGetValue(block.Body, out var runs))
        {
            return;
        }

        var sentenceEnd = SentenceEnd(block.Prose, sentenceStart);
        WordRun? first = null;
        foreach (var run in runs)
        {
            if (run.Start < sentenceStart || run.Start >= sentenceEnd)
            {
                continue;
            }

            run.Run.Background = LeaveOffBrush;
            run.Run.Foreground = LeaveOffInk;
            first ??= run;
        }

        if (first == null)
        {
            return;
        }

        ScrollWordIntoView(block.Body, first.Run);
        if (_leaveOffScrollTries < 4)
        {
            _leaveOffScrollTries++;
            var retryBlock = block;
            var retryRun = first.Run;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_narratorOn || !_materializedRanges.ContainsKey(retryBlock.Body))
                {
                    return;
                }

                ScrollWordIntoView(retryBlock.Body, retryRun);
            });
        }
    }

    private void CancelNarrationPlayback(string? keepChapterPrefetchFor = null)
    {
        _narration?.Cancel();
        if (string.IsNullOrWhiteSpace(keepChapterPrefetchFor)
            || (!string.Equals(_prefetchedChapterId, keepChapterPrefetchFor, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(_prefetchedChapterSpeechTargetId, keepChapterPrefetchFor, StringComparison.OrdinalIgnoreCase)))
        {
            CancelChapterPrefetch();
        }
        LightNovelNarrator.Stop();
        _listenButton.Content = "Listen";
        _listenButton.ToolTip = "Listen with the narrator.";
    }

    private static string NarrationText(IReadOnlyList<string> bodies, int start, int sentenceStart)
    {
        var builder = new StringBuilder();
        for (var index = start; index < bodies.Count; index++)
        {
            var raw = bodies[index];
            var prose = raw.Trim();
            if (index == start && sentenceStart > 0)
            {
                var cut = Math.Clamp(sentenceStart, 0, raw.Length);
                prose = raw[cut..].Trim();
            }

            if (string.IsNullOrWhiteSpace(prose))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append("\n\n");
            }

            builder.Append(prose);
        }

        return builder.ToString();
    }

    private void OnBodyPress(object sender, MouseButtonEventArgs e)
    {
        _sentencePressing = true;
        _sentencePress = e.GetPosition((IInputElement)sender);
    }

    private void OnBodyMouseMove(object sender, MouseEventArgs e)
    {
        if (!_narratorOn || sender is not TextBlock body)
        {
            ClearHoveredWord();
            return;
        }

        if (!_bodyBlocks.TryGetValue(body, out var block) || string.IsNullOrWhiteSpace(block.Prose))
        {
            ClearHoveredWord();
            return;
        }

        var point = e.GetPosition(body);
        var pointer = body.GetPositionFromPoint(point, snapToText: true);
        var characterIndex = -1;
        if (!_wordRuns.TryGetValue(body, out var runs))
        {
            characterIndex = CharacterIndexAt(body, block.Prose, point, pointer);
            ClearHoveredWord();
            EnsureSpokenParagraph(block, characterIndex, MaterializationReason.Hover);
            if (!_wordRuns.TryGetValue(body, out runs))
            {
                ClearHoveredWord();
                return;
            }

            pointer = body.GetPositionFromPoint(point, snapToText: true);
        }

        var match = FindWordRunAt(runs, pointer);
        if (match == null)
        {
            if (characterIndex < 0)
            {
                characterIndex = CharacterIndexAt(body, block.Prose, point, pointer);
            }

            if (!IsMaterialized(body, characterIndex))
            {
                ClearHoveredWord();
                EnsureSpokenParagraph(block, characterIndex, MaterializationReason.Hover);
            }

            if (_wordRuns.TryGetValue(body, out runs))
            {
                pointer = body.GetPositionFromPoint(point, snapToText: true);
                match = FindWordRunForHover(runs, pointer, characterIndex);
            }
        }

        if (match == null)
        {
            ClearHoveredWord();
            return;
        }

        if (ReferenceEquals(_hoveredWord, match.Run) && ReferenceEquals(_hoveredBlock, block))
        {
            if (!ReferenceEquals(_hoveredWord, _seekTargetWord)
                && !ReferenceEquals(_hoveredWord.TextDecorations, SeekUnderline))
            {
                _hoveredWord.TextDecorations = SeekUnderline;
            }

            return;
        }

        ClearHoveredWord();
        _hoveredWord = match.Run;
        _hoveredBlock = block;
        _hoveredWordStart = match.Start;
        if (!ReferenceEquals(_hoveredWord, _seekTargetWord))
        {
            _hoveredWord.TextDecorations = SeekUnderline;
        }
        TrimMaterializedBodies(block);
    }

    private static WordRun? FindWordRunAt(IReadOnlyList<WordRun> runs, TextPointer? pointer)
    {
        if (pointer == null)
        {
            return null;
        }

        var low = 0;
        var high = runs.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var run = runs[middle];
            if (pointer.CompareTo(run.Run.ContentStart) < 0)
            {
                high = middle - 1;
            }
            else if (pointer.CompareTo(run.Run.ContentEnd) >= 0)
            {
                low = middle + 1;
            }
            else
            {
                return run;
            }
        }

        return null;
    }

    internal static WordRun? FindWordRunForHover(
        IReadOnlyList<WordRun> runs,
        TextPointer? pointer,
        int characterIndex)
    {
        return FindWordRunAt(runs, pointer) ?? FindWordRunAtIndex(runs, characterIndex);
    }

    private static WordRun? FindWordRunAtIndex(IReadOnlyList<WordRun> runs, int characterIndex)
    {
        var low = 0;
        var high = runs.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var run = runs[middle];
            if (characterIndex < run.Start)
            {
                high = middle - 1;
            }
            else if (characterIndex >= run.Start + run.Length)
            {
                low = middle + 1;
            }
            else
            {
                return run;
            }
        }

        return null;
    }

    private bool IsMaterialized(TextBlock body, int characterIndex)
    {
        return _materializedRanges.TryGetValue(body, out var ranges)
            && ranges.Any(range => characterIndex >= range.Start && characterIndex < range.End);
    }

    private void OnBodyMouseLeave(object sender, MouseEventArgs e)
    {
        ClearHoveredWord();
        TrimMaterializedBodies();
    }

    private void ClearHoveredWord()
    {
        if (_hoveredWord != null && !ReferenceEquals(_hoveredWord, _seekTargetWord))
        {
            _hoveredWord.TextDecorations = null;
        }

        _hoveredWord = null;
        _hoveredBlock = null;
        _hoveredWordStart = -1;
    }

    private void OnBodyRelease(object sender, MouseButtonEventArgs e)
    {
        if (!_sentencePressing || sender is not TextBlock body)
        {
            _sentencePressing = false;
            return;
        }

        _sentencePressing = false;
        var release = e.GetPosition(body);
        if (!LightNovelNarrator.ShouldJumpToSentence(_narratorOn, release.X - _sentencePress.X, release.Y - _sentencePress.Y))
        {
            return;
        }

        var block = _blocks.FirstOrDefault(candidate => ReferenceEquals(candidate.Body, body));
        if (block == null || string.IsNullOrWhiteSpace(block.Prose))
        {
            return;
        }

        int index;
        try
        {
            index = CharacterIndexAt(body, block.Prose, release);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.narrator", $"Could not hit-test the chapter text: {ex.Message}");
            return;
        }

        var sentence = LightNovelNarrator.SentenceStart(block.Prose, index);
        e.Handled = true;
        _followHold = false;
        _ = StartNarrationAsync(block, promptToInstall: false, sentence, selectedWordStart: index);
    }

    private int CharacterIndexAt(TextBlock body, string? source, Point point, TextPointer? pointer = null)
    {
        var text = string.IsNullOrEmpty(source) ? body.Text ?? string.Empty : source;
        if (text.Length == 0 || body.ActualWidth < 1)
        {
            return 0;
        }

        pointer ??= body.GetPositionFromPoint(point, snapToText: true);
        if (pointer == null) return 0;

        if (!_textRunSpans.TryGetValue(body, out var spanMap))
        {
            spanMap = BuildTextRunSpans(body);
            _textRunSpans[body] = spanMap;
        }

        if (pointer.Parent is Run parentRun && spanMap.ByRun.TryGetValue(parentRun, out var parentSpan))
        {
            return CharacterIndexInRun(parentSpan, pointer);
        }

        var ordered = spanMap.Ordered;
        var low = 0;
        var high = ordered.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var span = ordered[middle];
            if (pointer.CompareTo(span.Run.ContentStart) < 0)
            {
                high = middle - 1;
            }
            else if (pointer.CompareTo(span.Run.ContentEnd) > 0)
            {
                low = middle + 1;
            }
            else
            {
                return CharacterIndexInRun(span, pointer);
            }
        }

        return ordered.Count == 0 ? 0 : ordered[Math.Clamp(low, 0, ordered.Count - 1)].Start;
    }

    internal static TextRunSpanMap BuildTextRunSpans(TextBlock body)
    {
        var byRun = new Dictionary<Run, TextRunSpan>();
        var ordered = new List<TextRunSpan>();
        var start = 0;
        foreach (var inline in body.Inlines)
        {
            if (inline is Run run)
            {
                var length = run.Text?.Length ?? 0;
                var span = new TextRunSpan(run, start, length);
                byRun[run] = span;
                ordered.Add(span);
                start += length;
            }
            else if (inline is LineBreak)
            {
                start++;
            }
        }

        return new TextRunSpanMap(byRun, ordered);
    }

    internal static int CharacterIndexInRun(TextRunSpan span, TextPointer pointer)
    {
        if (span.Length <= 0) return span.Start;
        var localOffset = span.Run.ContentStart.GetOffsetToPosition(pointer);
        var localIndex = pointer.LogicalDirection == LogicalDirection.Backward
            ? localOffset - 1
            : localOffset;
        return span.Start + Math.Clamp(localIndex, 0, span.Length - 1);
    }

    private int PrepareFollow(LightNovelNarrator.MappedWord[] words)
    {
        ClearFollow();
        _spokenWords = words;
        _followGeneration++;
        return _followGeneration;
    }

    private LightNovelNarrator.MappedWord? OnNarrationCue(int generation, CancellationTokenSource narration, NarrationCue cue)
    {
        if (generation != _followGeneration || !ReferenceEquals(_narration, narration) || !_narratorOn || _spokenWords == null)
        {
            return null;
        }

        if (_cachedChunk != cue.ChunkIndex || _cachedDuration != cue.Duration || _cachedMarks == null)
        {
            _cachedChunk = cue.ChunkIndex;
            _cachedDuration = cue.Duration;
            _cachedMarks = LightNovelNarrator.WordsInClip(cue.Text, cue.Duration);
        }

        var wordIndex = LightNovelNarrator.WordIndexAt(_cachedMarks, cue.Position + TimeSpan.FromMilliseconds(120));
        if (wordIndex < 0)
        {
            return null;
        }

        if (!TryFindSpokenWord(cue.ChunkIndex, wordIndex, out var mapped)
            || mapped.BlockIndex < 0
            || mapped.BlockIndex >= _blocks.Count)
        {
            return null;
        }

        var spoken = _blocks[mapped.BlockIndex];
        var sentence = LightNovelNarrator.SentenceStart(spoken.Prose, mapped.Start);
        _leaveOffSentence = sentence;
        _leaveOffChapterId = spoken.Chapter.Id;
        if (DateTime.UtcNow - _leaveOffSavedUtc > TimeSpan.FromSeconds(2))
        {
            SaveLeaveOff();
        }

        ShowSpokenWord(spoken, mapped.Start, mapped.Length);
        return mapped;
    }

    private bool TryFindSpokenWord(int chunkIndex, int wordIndex, out LightNovelNarrator.MappedWord mapped)
    {
        var words = _spokenWords;
        if (words is null)
        {
            mapped = default;
            return false;
        }

        // MapSpokenWords emits words sorted by chunk and word index. The player raises
        // a cue every 50 ms, so a binary lookup avoids rescanning a whole chapter each tick.
        var low = 0;
        var high = words.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var candidate = words[middle];
            var compare = candidate.ChunkIndex != chunkIndex
                ? candidate.ChunkIndex.CompareTo(chunkIndex)
                : candidate.WordIndex.CompareTo(wordIndex);
            if (compare == 0)
            {
                mapped = candidate;
                return true;
            }

            if (compare < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        mapped = default;
        return false;
    }

    private void ShowSpokenWord(ChapterBlock block, int start, int length)
    {
        EnsureSpokenParagraph(block, start, MaterializationReason.Narration);
        if (!_wordRuns.TryGetValue(block.Body, out var runs))
        {
            return;
        }

        if (!ReferenceEquals(_lyricBlock, block))
        {
            if (_lyricBlock != null)
            {
                RestorePlain(_lyricBlock);
            }

            _lyricBlock = block;
            _styledSentence = -1;
            _activeWord = null;
            _activeWordStart = -1;
        }

        var wordEnd = start + Math.Max(1, length);
        var match = FindWordRunAtIndex(runs, start);
        if (match == null || match.Start >= wordEnd)
        {
            return;
        }

        if (ReferenceEquals(_seekTargetWord, match.Run))
        {
            match.Run.TextDecorations = ReferenceEquals(_hoveredWord, match.Run)
                ? SeekUnderline
                : null;
            _seekTargetWord = null;
            _seekTargetStart = -1;
            _seekTargetBlock = null;
        }

        if (ReferenceEquals(_activeWord, match.Run))
        {
            return;
        }

        var sentenceStart = LightNovelNarrator.SentenceStart(block.Prose, start);
        var sentenceEnd = SentenceEnd(block.Prose, sentenceStart);
        if (_styledSentence != sentenceStart)
        {
            foreach (var run in runs)
            {
                var inside = run.Start >= sentenceStart && run.Start < sentenceEnd;
                run.Run.Foreground = inside ? LyricBrightBrush : LyricDimBrush;
                run.Run.Background = Brushes.Transparent;
            }

            _styledSentence = sentenceStart;
        }
        else if (_activeWord != null)
        {
            _activeWord.Background = Brushes.Transparent;
            _activeWord.Foreground = LyricBrightBrush;
        }

        match.Run.Background = WordPillBrush;
        match.Run.Foreground = WordInkBrush;
        _activeWord = match.Run;
        _activeWordStart = match.Start;
        ScrollWordIntoView(block.Body, match.Run);
    }

    private void UnderlineSeekTarget(ChapterBlock block, int characterIndex)
    {
        EnsureSpokenParagraph(block, characterIndex, MaterializationReason.SeekTarget);
        if (!_wordRuns.TryGetValue(block.Body, out var runs))
        {
            return;
        }

        var target = runs.FirstOrDefault(run =>
            characterIndex >= run.Start && characterIndex < run.Start + run.Length);
        if (target is null)
        {
            return;
        }

        ClearHoveredWord();
        target.Run.TextDecorations = SeekUnderline;
        _seekTargetWord = target.Run;
        _seekTargetStart = target.Start;
        _seekTargetBlock = block;
    }

    private static TextDecorationCollection CreateSeekUnderline()
    {
        var underlineBrush = Application.Current?.TryFindResource("ThemeTextF2F2F2Brush") as Brush;
        if (underlineBrush == null)
        {
            return System.Windows.TextDecorations.Underline;
        }

        var decorations = new TextDecorationCollection
        {
            new TextDecoration
            {
                Location = TextDecorationLocation.Underline,
                Pen = new Pen(underlineBrush, 1.5),
                PenThicknessUnit = TextDecorationUnit.FontRecommended,
            },
        };
        decorations.Freeze();
        return decorations;
    }

    /// <summary>
    /// Splits only the focused text windows into word runs. The rest of the chapter stays plain,
    /// so narration and hover seeking avoid building an inline for every word in the chapter.
    /// </summary>
    private void EnsureSpokenParagraph(ChapterBlock block, int focus, MaterializationReason reason)
    {
        var text = string.IsNullOrEmpty(block.Prose) ? block.Body.Text ?? string.Empty : block.Prose;
        if (text.Length == 0)
        {
            return;
        }

        var activeStart = _narratorOn && ReferenceEquals(_lyricBlock, block)
            && reason != MaterializationReason.Narration ? _activeWordStart : -1;
        var hoveredStart = ReferenceEquals(_hoveredBlock, block)
            && reason != MaterializationReason.Hover ? _hoveredWordStart : -1;
        var seekStart = ReferenceEquals(_seekTargetBlock, block)
            && reason != MaterializationReason.SeekTarget ? _seekTargetStart : -1;
        var requestedRanges = MaterializationRangesFor(text, focus, activeStart, hoveredStart, seekStart);
        if (_wordRuns.ContainsKey(block.Body)
            && _materializedRanges.TryGetValue(block.Body, out var currentRanges)
            && RangesCover(currentRanges, requestedRanges))
        {
            return;
        }

        // Save offsets before replacing Inline objects, then bind narration and pointer state
        // to the replacement Runs after all required windows have been materialized.
        if (ReferenceEquals(_hoveredBlock, block)) _hoveredWord = null;
        if (ReferenceEquals(_seekTargetBlock, block)) _seekTargetWord = null;
        if (ReferenceEquals(_lyricBlock, block)) _activeWord = null;
        var ink = block.Body.Foreground;
        block.Body.Inlines.Clear();
        var runs = new List<WordRun>();
        var cursor = 0;
        foreach (var range in requestedRanges)
        {
            if (cursor < range.Start)
            {
                block.Body.Inlines.Add(new Run(text[cursor..range.Start]) { Foreground = ink });
            }

            var index = range.Start;
            while (index < range.End)
            {
                var wordStart = index;
                if (char.IsWhiteSpace(text[index]))
                {
                    while (index < range.End && char.IsWhiteSpace(text[index])) index++;
                    block.Body.Inlines.Add(new Run(text[wordStart..index]) { Foreground = ink });
                    continue;
                }

                while (index < range.End && !char.IsWhiteSpace(text[index])) index++;
                var run = new Run(text[wordStart..index]) { Foreground = ink };
                block.Body.Inlines.Add(run);
                runs.Add(new WordRun(run, wordStart, index - wordStart));
            }

            cursor = range.End;
        }

        if (cursor < text.Length)
        {
            block.Body.Inlines.Add(new Run(text[cursor..]) { Foreground = ink });
        }

        _wordRuns[block.Body] = runs;
        _textRunSpans[block.Body] = BuildTextRunSpans(block.Body);
        _materializedRanges[block.Body] = requestedRanges;
        RebindMaterializedWord(block, runs, activeStart, MaterializedWordState.Active);
        RebindMaterializedWord(block, runs, hoveredStart, MaterializedWordState.Hovered);
        RebindMaterializedWord(block, runs, seekStart, MaterializedWordState.SeekTarget);
        if (ReferenceEquals(_lyricBlock, block))
        {
            _styledSentence = activeStart >= 0
                ? LightNovelNarrator.SentenceStart(text, activeStart)
                : -1;
        }

        TrimMaterializedBodies(block);
    }

    internal static List<(int Start, int End)> MaterializationRangesFor(
        string text,
        int focus,
        params int[] additionalFocuses)
    {
        if (text.Length == 0) return [];
        var focuses = new[] { focus }.Concat(additionalFocuses).Where(index => index >= 0).Distinct();
        var ranges = focuses.Select(index => SpokenWordWindow(text, index)).OrderBy(range => range.Start).ToList();
        var merged = new List<(int Start, int End)>();
        foreach (var range in ranges)
        {
            if (merged.Count == 0 || range.Start > merged[^1].End)
            {
                merged.Add(range);
            }
            else
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            }
        }

        return merged;
    }

    private static (int Start, int End) SpokenWordWindow(string text, int focus)
    {
        var span = LightNovelNarrator.ParagraphSpan(text, Math.Clamp(focus, 0, text.Length - 1));
        if (span.End - span.Start <= 700) return span;

        var focusAt = Math.Clamp(focus, span.Start, Math.Max(span.Start, span.End - 1));
        var windowStart = Math.Max(span.Start, focusAt - 160);
        while (windowStart > span.Start && !char.IsWhiteSpace(text[windowStart])) windowStart--;
        var windowEnd = Math.Min(span.End, Math.Max(windowStart + 1, focusAt + 480));
        while (windowEnd < span.End && windowEnd < text.Length && !char.IsWhiteSpace(text[windowEnd])) windowEnd++;
        return (windowStart, Math.Min(span.End, windowEnd));
    }

    private static bool RangesCover(
        IReadOnlyList<(int Start, int End)> current,
        IReadOnlyList<(int Start, int End)> requested)
    {
        return requested.All(needed => current.Any(existing =>
            needed.Start >= existing.Start && needed.End <= existing.End));
    }

    private void RebindMaterializedWord(
        ChapterBlock block,
        IReadOnlyList<WordRun> runs,
        int characterIndex,
        MaterializedWordState state)
    {
        if (characterIndex < 0) return;
        var match = FindWordRunAtIndex(runs, characterIndex);
        if (match is null) return;

        switch (state)
        {
            case MaterializedWordState.Active when ReferenceEquals(_lyricBlock, block):
                ApplyNarrationHighlight(block, runs, match);
                break;
            case MaterializedWordState.Hovered when ReferenceEquals(_hoveredBlock, block):
                _hoveredWord = match.Run;
                _hoveredWordStart = match.Start;
                if (!ReferenceEquals(match.Run, _seekTargetWord)) match.Run.TextDecorations = SeekUnderline;
                break;
            case MaterializedWordState.SeekTarget when ReferenceEquals(_seekTargetBlock, block):
                _seekTargetWord = match.Run;
                _seekTargetStart = match.Start;
                match.Run.TextDecorations = SeekUnderline;
                break;
        }
    }

    private void ApplyNarrationHighlight(ChapterBlock block, IReadOnlyList<WordRun> runs, WordRun active)
    {
        var sentenceStart = LightNovelNarrator.SentenceStart(block.Prose, active.Start);
        var sentenceEnd = SentenceEnd(block.Prose, sentenceStart);
        foreach (var run in runs)
        {
            var inside = run.Start >= sentenceStart && run.Start < sentenceEnd;
            run.Run.Foreground = inside ? LyricBrightBrush : LyricDimBrush;
            run.Run.Background = Brushes.Transparent;
        }

        active.Run.Background = WordPillBrush;
        active.Run.Foreground = WordInkBrush;
        _activeWord = active.Run;
        _activeWordStart = active.Start;
        _styledSentence = sentenceStart;
    }

    private void TrimMaterializedBodies(ChapterBlock? focusedBlock = null)
    {
        var keep = new HashSet<TextBlock>();
        if (focusedBlock != null) keep.Add(focusedBlock.Body);
        if (_lyricBlock != null) keep.Add(_lyricBlock.Body);
        if (_hoveredBlock != null) keep.Add(_hoveredBlock.Body);
        if (_seekTargetBlock != null) keep.Add(_seekTargetBlock.Body);
        foreach (var body in _wordRuns.Keys.Where(body => !keep.Contains(body)).ToArray())
        {
            if (_bodyBlocks.TryGetValue(body, out var block))
            {
                RestorePlain(block);
            }
            else
            {
                _wordRuns.Remove(body);
                _textRunSpans.Remove(body);
                _materializedRanges.Remove(body);
            }
        }
    }

    private enum MaterializedWordState
    {
        Active,
        Hovered,
        SeekTarget,
    }

    private enum MaterializationReason
    {
        Narration,
        Hover,
        SeekTarget,
        LeaveOff,
    }

    private void RestorePlain(ChapterBlock block)
    {
        if (!_wordRuns.ContainsKey(block.Body))
        {
            return;
        }

        var text = string.IsNullOrEmpty(block.Prose) ? block.Body.Text ?? string.Empty : block.Prose;
        block.Body.Inlines.Clear();
        block.Body.Text = text;
        _wordRuns.Remove(block.Body);
        _textRunSpans.Remove(block.Body);
        _materializedRanges.Remove(block.Body);
        if (ReferenceEquals(_seekTargetBlock, block))
        {
            _seekTargetWord = null;
            _seekTargetStart = -1;
            _seekTargetBlock = null;
        }
        if (ReferenceEquals(_hoveredBlock, block))
        {
            _hoveredWord = null;
            _hoveredWordStart = -1;
            _hoveredBlock = null;
        }
        if (ReferenceEquals(_lyricBlock, block))
        {
            _activeWord = null;
            _activeWordStart = -1;
            _styledSentence = -1;
        }
    }

    private void ScrollWordIntoView(TextBlock body, Run run)
    {
        if (_followHold && DateTime.UtcNow - _userScrollUtc < TimeSpan.FromMilliseconds(1500))
        {
            return;
        }

        _followHold = false;
        var rect = run.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty || rect.Height < 1 || _scroll.ViewportHeight < 1)
        {
            return;
        }

        Point origin;
        try
        {
            origin = body.TranslatePoint(new Point(rect.Left, rect.Top), _scroll);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var wordY = _scroll.VerticalOffset + origin.Y;
        var bandTop = _scroll.VerticalOffset + (_scroll.ViewportHeight * 0.30);
        var bandBottom = _scroll.VerticalOffset + (_scroll.ViewportHeight * 0.68);
        if (wordY >= bandTop && wordY + rect.Height <= bandBottom)
        {
            return;
        }

        var target = Math.Max(0, wordY - (_scroll.ViewportHeight * 0.34));
        _applyingFollow = true;
        try
        {
            if (SmoothScroll.GetIsEnabled(_scroll))
            {
                SmoothScroll.ForceOffset(_scroll, target);
            }
            else
            {
                _scroll.ScrollToVerticalOffset(target);
            }
        }
        finally
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _applyingFollow = false);
        }
    }

    private void ClearFollow()
    {
        _followGeneration++;
        _spokenWords = null;
        _cachedChunk = -1;
        _cachedMarks = null;
        _activeWord = null;
        _activeWordStart = -1;
        _seekTargetWord = null;
        _seekTargetStart = -1;
        _seekTargetBlock = null;
        _hoveredWord = null;
        _hoveredBlock = null;
        _hoveredWordStart = -1;
        _lyricBlock = null;
        _styledSentence = -1;
        foreach (var block in _blocks.ToList())
        {
            RestorePlain(block);
        }

        _wordRuns.Clear();
        _textRunSpans.Clear();
        _materializedRanges.Clear();
    }

    private static int SentenceEnd(string? text, int sentenceStart)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var index = Math.Clamp(sentenceStart, 0, text.Length);
        while (index < text.Length)
        {
            var character = text[index];
            if (character is '.' or '!' or '?')
            {
                var end = index + 1;
                while (end < text.Length && text[end] is '"' or '\'' or '”' or '’' or ')' or ']' or '»')
                {
                    end++;
                }

                return end;
            }

            if (character == '\n' && index + 1 < text.Length && text[index + 1] == '\n')
            {
                return index;
            }

            index++;
        }

        return text.Length;
    }

    private static Brush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal sealed class WordRun
    {
        public WordRun(Run run, int start, int length)
        {
            Run = run;
            Start = start;
            Length = length;
        }

        public Run Run { get; }
        public int Start { get; }
        public int Length { get; }
    }

    private ChapterBlock AddBlock(ChapterItem chapter, string prose, bool prepend)
    {
        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(chapter.Name) ? "Chapter" : chapter.Name.Trim(),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Georgia"),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 16),
            Foreground = Foreground,
        };
        var body = new TextBlock
        {
            Text = prose.Trim(),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Georgia"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = Foreground,
        };
        body.PreviewMouseLeftButtonDown += OnBodyPress;
        body.PreviewMouseLeftButtonUp += OnBodyRelease;
        body.MouseMove += OnBodyMouseMove;
        body.MouseLeave += OnBodyMouseLeave;
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        stack.Children.Add(title);
        stack.Children.Add(body);
        var root = new Border
        {
            Padding = new Thickness(28, prepend || _blocks.Count == 0 ? 28 : 48, 28, 24),
            Child = stack,
            BorderBrush = Brush("ThemeBorder232323Brush", Color.FromRgb(35, 35, 35)),
            BorderThickness = prepend || _blocks.Count == 0 ? new Thickness(0) : new Thickness(0, 1, 0, 0),
        };
        var block = new ChapterBlock(chapter, root, title, body, prose.Trim());
        _bodyBlocks[body] = block;
        if (prepend)
        {
            _blocks.Insert(0, block);
            _flow.Children.Insert(0, root);
        }
        else
        {
            _blocks.Add(block);
            _flow.Children.Insert(_flow.Children.Count - 1, root);
        }

        ApplyZoomTo(block);
        return block;
    }

    private void ChangeZoom(double delta)
    {
        var next = Math.Clamp(Math.Round((_zoom + delta) * 10) / 10, MinZoom, MaxZoom);
        if (Math.Abs(next - _zoom) < 0.001)
        {
            return;
        }

        _zoom = next;
        _zoomText.Text = $"{Math.Round(_zoom * 100)}%";
        foreach (var block in _blocks)
        {
            ApplyZoomTo(block);
        }
    }

    private void ApplyZoomTo(ChapterBlock block)
    {
        var font = Math.Clamp(_baseFontSize * _zoom, 12, 48);
        var width = Math.Clamp(_baseLineWidth * _zoom, 420, 1400);
        block.Title.FontSize = font + 6;
        block.Title.MaxWidth = width;
        block.Body.FontSize = font;
        block.Body.LineHeight = Math.Round(font * 1.55);
        block.Body.MaxWidth = width;
    }

    private void UpdateChrome(ChapterItem chapter)
    {
        var changed = !string.Equals(_visibleChapterId, chapter.Id, StringComparison.OrdinalIgnoreCase);
        _visibleChapterId = chapter.Id;
        _titleText.Text = ChapterWindowTitle(chapter);
        Title = _titleText.Text;
        var index = LightNovelReadingOrder.IndexOf(_readingOrder, chapter.Id);
        _metaText.Text = index >= 0 ? $"{index + 1} / {_readingOrder.Count}" : string.Empty;
        UpdateNavigation();
        if (changed)
        {
            BeginReadingAnalytics(chapter);
            DiscordRichPresenceService.Instance.PublishReadingPresence(
                _details.Title,
                chapter.Name ?? string.Empty,
                _site,
                _details.ImageUrl);
        }

        if (changed && _restored)
        {
            Persist(force: true);
        }
    }

    private void BeginReadingAnalytics(ChapterItem chapter)
    {
        EndReadingAnalytics();
        _analyticsSite = _site ?? string.Empty;
        _analyticsSeriesId = _details.Id ?? string.Empty;
        _analyticsItemId = chapter.Id ?? string.Empty;
        _analyticsItemName = chapter.Name ?? string.Empty;
        _analyticsProgressPercent = null;
        _analyticsChapterOpen = !string.IsNullOrWhiteSpace(_analyticsSeriesId)
            && !string.IsNullOrWhiteSpace(_analyticsItemId);
        if (!UserPreferencesService.Instance.EnableReadingInsights)
        {
            return;
        }

        var seriesId = _analyticsSeriesId;
        var chapterId = _analyticsItemId;
        if (!_analyticsChapterOpen)
        {
            return;
        }

        _analyticsSessionToken = ReadingAnalyticsService.Instance.BeginChapterSession(
            _analyticsSite,
            seriesId,
            chapterId,
            chapter.Name ?? string.Empty,
            _details.Title ?? string.Empty,
            _details.ImageUrl ?? string.Empty);
    }

    private void EndReadingAnalytics()
    {
        if (_analyticsChapterOpen)
        {
            CaptureAnalyticsPercent();
            _analyticsChapterOpen = false;
            ActivityTrackingService.Instance.Record(
                ActivityTrackingService.BucketReading,
                ActivityTrackingService.CompletionOrDropoff(_analyticsProgressPercent),
                site: _analyticsSite,
                seriesId: _analyticsSeriesId,
                itemId: _analyticsItemId,
                itemName: _analyticsItemName,
                progressPercent: _analyticsProgressPercent);
        }

        if (_analyticsSessionToken == Guid.Empty)
        {
            return;
        }

        ReadingAnalyticsService.Instance.EndChapterSession(_analyticsSessionToken);
        _analyticsSessionToken = Guid.Empty;
    }

    private void CaptureAnalyticsPercent()
    {
        if (!_analyticsChapterOpen)
        {
            return;
        }

        var block = VisibleBlock();
        var chapterId = block?.Chapter.Id?.Trim();
        if (block is null
            || string.IsNullOrWhiteSpace(chapterId)
            || !string.Equals(chapterId, _analyticsItemId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var height = block.Root.ActualHeight;
        if (height <= 1)
        {
            return;
        }

        var into = Math.Clamp(_scroll.VerticalOffset - BlockTop(block), 0, height);
        var fraction = ReadingResumeHelper.CaptureScrollFraction(into, height);
        var percent = (int)Math.Round(ReadingResumeHelper.SanitizePageFraction(fraction) * 100);
        _analyticsProgressPercent = Math.Clamp(percent, 0, 100);
    }

    private void UpdateNavigation()
    {
        var visible = VisibleBlock()?.Chapter.Id ?? _visibleChapterId;
        _prevButton.IsEnabled = LightNovelReadingOrder.Previous(_readingOrder, visible) is not null;
        _nextButton.IsEnabled = LightNovelReadingOrder.Next(_readingOrder, visible) is not null;
    }

    private ChapterBlock? VisibleBlock()
    {
        if (_blocks.Count == 0)
        {
            return null;
        }

        ChapterBlock chosen = _blocks[0];
        var marker = _scroll.VerticalOffset + 24;
        foreach (var block in _blocks)
        {
            if (BlockTop(block) <= marker)
            {
                chosen = block;
            }
        }

        return chosen;
    }

    private ChapterBlock? FindBlock(string? chapterId) =>
        _blocks.FirstOrDefault(block => string.Equals(block.Chapter.Id, chapterId, StringComparison.OrdinalIgnoreCase));

    private double BlockTop(ChapterBlock block)
    {
        try
        {
            var point = block.Root.TranslatePoint(new Point(0, 0), _flow);
            return double.IsFinite(point.Y) ? point.Y : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void ScrollToBlock(ChapterBlock block)
    {
        _scroll.UpdateLayout();
        var delta = BlockTop(block) - _scroll.VerticalOffset;
        ScrollBy(delta);
        UpdateChrome(block.Chapter);
    }

    private bool IsNearEnd()
    {
        var max = SmoothScroll.GetMaxVerticalOffset(_scroll);
        var position = _scroll.VerticalOffset;
        if (SmoothScroll.TryGetVerticalTarget(_scroll, out var target))
        {
            position = Math.Max(position, target);
        }

        var remaining = max - position;
        return remaining < Math.Max(320, _scroll.ViewportHeight * 0.9);
    }

    private void ScrollBy(double delta)
    {
        if (Math.Abs(delta) < 0.5)
        {
            return;
        }

        if (SmoothScroll.GetIsEnabled(_scroll))
        {
            SmoothScroll.ScrollBy(_scroll, delta);
            return;
        }

        _scroll.ScrollToVerticalOffset(_scroll.VerticalOffset + delta);
    }

    private void MoveTo(double offset)
    {
        if (SmoothScroll.GetIsEnabled(_scroll))
        {
            SmoothScroll.ForceOffset(_scroll, Math.Max(0, offset));
            return;
        }

        _scroll.ScrollToVerticalOffset(Math.Max(0, offset));
    }

    private void ShowFooter(string text)
    {
        _footer.Text = text;
        _footer.Visibility = Visibility.Visible;
    }

    private void HideFooter()
    {
        _footer.Visibility = Visibility.Collapsed;
    }

    private void OnReaderMouseMove(object sender, MouseEventArgs e)
    {
        if (_topBar.IsMouseOver || e.GetPosition(this).Y <= 16)
        {
            ShowTopBar();
            return;
        }

        if (!_topBarHidden)
        {
            ScheduleHideTopBar();
        }
    }

    private void ScheduleHideTopBar()
    {
        if (!_hideTimer.IsEnabled)
        {
            _hideTimer.Start();
        }
    }

    private void ShowTopBar()
    {
        _hideTimer.Stop();
        _topBarHidden = false;
        _topBar.BeginAnimation(UIElement.OpacityProperty, null);
        _topBar.Opacity = 1;
        _topBar.Visibility = Visibility.Visible;
        _topBar.IsHitTestVisible = true;
        _revealZone.Visibility = Visibility.Collapsed;
        _revealZone.IsHitTestVisible = false;
    }

    private void HideTopBar()
    {
        if (_topBar.IsMouseOver || _topBarHidden)
        {
            return;
        }

        _topBarHidden = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) =>
        {
            if (!_topBarHidden)
            {
                return;
            }

            _topBar.Visibility = Visibility.Collapsed;
            _topBar.IsHitTestVisible = false;
            _revealZone.Visibility = Visibility.Visible;
            _revealZone.IsHitTestVisible = true;
        };
        _topBar.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void EnterFullscreen()
    {
        if (_isFullscreen)
        {
            return;
        }

        _preFullscreenWindowState = WindowState;
        _preFullscreenWindowStyle = WindowStyle;
        _preFullscreenResizeMode = ResizeMode;
        _preFullscreenWidth = Width > 0 ? Width : 1100;
        _preFullscreenHeight = Height > 0 ? Height : 800;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Normal;
        WindowState = WindowState.Maximized;
        _isFullscreen = true;
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
        {
            return;
        }

        _isFullscreen = false;
        WindowStyle = _preFullscreenWindowStyle;
        ResizeMode = _preFullscreenResizeMode;
        WindowState = _preFullscreenWindowState;
        if (WindowState == WindowState.Normal)
        {
            Width = _preFullscreenWidth;
            Height = _preFullscreenHeight;
        }
    }

    private void OnReaderStateChanged(object? sender, EventArgs e)
    {
        if (!_isFullscreen || WindowState is not (WindowState.Normal or WindowState.Minimized))
        {
            return;
        }

        _isFullscreen = false;
        WindowStyle = _preFullscreenWindowStyle;
        ResizeMode = _preFullscreenResizeMode;
        if (WindowState == WindowState.Normal)
        {
            Width = _preFullscreenWidth;
            Height = _preFullscreenHeight;
        }
    }

    private string ChapterWindowTitle(ChapterItem chapter)
    {
        var series = _details.Title?.Trim();
        var name = string.IsNullOrWhiteSpace(chapter.Name) ? chapter.Id : chapter.Name.Trim();
        if (string.IsNullOrWhiteSpace(series))
        {
            return name ?? "Chapter";
        }

        return $"{series} — {name}";
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.Right)
            {
                OnNextClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Left)
            {
                OnPreviousClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }

            if (e.Key is Key.OemPlus or Key.Add)
            {
                ChangeZoom(0.1);
                e.Handled = true;
                return;
            }

            if (e.Key is Key.OemMinus or Key.Subtract)
            {
                ChangeZoom(-0.1);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.F11)
        {
            if (_isFullscreen)
            {
                ExitFullscreen();
            }
            else
            {
                EnterFullscreen();
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_isFullscreen)
            {
                ExitFullscreen();
                e.Handled = true;
                return;
            }

            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space
            && Keyboard.Modifiers == ModifierKeys.None
            && _narratorOn
            && Keyboard.FocusedElement is not TextBox)
        {
            var paused = !LightNovelNarrator.IsUserPaused;
            LightNovelNarrator.SetUserPaused(paused);
            if (!paused)
            {
                _followHold = false;
            }

            _listenButton.Content = paused ? "Paused" : "Stop";
            e.Handled = true;
            return;
        }

        var viewport = Math.Max(24, _scroll.ViewportHeight);
        var line = Math.Max(16, _baseFontSize * _zoom * 1.6);
        var delta = e.Key switch
        {
            Key.Down or Key.Right => line,
            Key.Up or Key.Left => -line,
            Key.PageDown => viewport * 0.9,
            Key.PageUp => -viewport * 0.9,
            Key.Space => (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -viewport : viewport) * 0.9,
            Key.Home => double.NaN,
            Key.End => double.PositiveInfinity,
            _ => 0,
        };
        if (delta == 0)
        {
            return;
        }

        if (double.IsNaN(delta))
        {
            MoveTo(0);
        }
        else if (double.IsPositiveInfinity(delta))
        {
            MoveTo(SmoothScroll.GetMaxVerticalOffset(_scroll));
            _ = ContinueForwardAsync(scrollToLoaded: false);
        }
        else
        {
            ScrollBy(delta);
            if (delta > 0 && IsNearEnd())
            {
                _ = ContinueForwardAsync(scrollToLoaded: false);
            }
        }

        e.Handled = true;
    }

    private void Persist(bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastPersistUtc < TimeSpan.FromMilliseconds(400))
        {
            return;
        }

        var block = VisibleBlock();
        if (block is null)
        {
            return;
        }

        _lastPersistUtc = now;
        var height = Math.Max(1, block.Root.ActualHeight);
        var into = Math.Clamp(_scroll.VerticalOffset - BlockTop(block), 0, height);
        var fraction = ReadingResumeHelper.CaptureScrollFraction(into, height);
        var seriesId = _details.Id?.Trim() ?? string.Empty;
        var chapterId = block.Chapter.Id?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(seriesId) || string.IsNullOrWhiteSpace(chapterId))
        {
            return;
        }

        try
        {
            ReadingProgressService.Instance.Save(
                _site,
                seriesId,
                chapterId,
                pageIndex: 0,
                pageFraction: fraction,
                pageCount: 1,
                chapterScrollFraction: fraction);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ln.reader", $"Could not save light-novel progress: {ex.Message}");
        }

        var percent = (int)Math.Round(ReadingResumeHelper.SanitizePageFraction(fraction) * 100);
        if (_analyticsChapterOpen
            && string.Equals(chapterId, _analyticsItemId, StringComparison.OrdinalIgnoreCase))
        {
            _analyticsProgressPercent = Math.Clamp(percent, 0, 100);
        }

        QueueHistory(block.Chapter, seriesId, chapterId, fraction);
    }

    private void QueueHistory(ChapterItem chapter, string seriesId, string chapterId, double fraction)
    {
        var recordLocal = _recordedChapters.Add(chapterId);
        var chapterName = string.IsNullOrWhiteSpace(chapter.Name) ? chapterId : chapter.Name;
        var site = _site;
        var historyEpoch = Volatile.Read(ref MainWindow.ReadHistoryEpoch);
        var cloudOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
        var percent = (int)Math.Round(ReadingResumeHelper.SanitizePageFraction(fraction) * 100);
        _ = Task.Run(async () =>
        {
            try
            {
                if (recordLocal)
                {
                    var root = ProjectPaths.ResolveRepoRoot();
                    ProjectPaths.EnsureDataLayout(root);
                    var path = ProjectPaths.ReadHistoryPath(root);
                    var added = false;
                    lock (MainWindow.ReadHistoryFileGate)
                    {
                        if (historyEpoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
                        {
                            return;
                        }

                        var history = ReadHistoryStorage.TryRead(path, out var loaded)
                            ? loaded
                            : new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                        var key = $"{site}|{seriesId}";
                        if (!history.TryGetValue(key, out var entries))
                        {
                            entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            history[key] = entries;
                        }

                        added = entries.Add(chapterId);
                        if (added)
                        {
                            AtomicFileWriter.WriteJsonAtomic(
                                path,
                                ReadHistoryStorage.ToSerializable(history.Select(static pair =>
                                    new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value))),
                                new System.Text.Json.JsonSerializerOptions { WriteIndented = true },
                                createBackup: true);
                        }
                    }

                    if (added)
                    {
                        MainWindow.NotifyReadHistoryPersisted();
                    }
                }

                if (cloudOwner is null)
                {
                    return;
                }

                await OfflineSyncQueue.Instance.EnqueueReadHistoryAsync(
                    site,
                    seriesId,
                    chapterId,
                    chapterName,
                    cloudOwner.Value,
                    readPercent: percent,
                    progressPageIndex: 0,
                    progressPageCount: 1,
                    progressPageFraction: fraction).ConfigureAwait(false);
                OfflineSyncQueue.Instance.RequestSyncIfReady();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ln.reader", $"Could not queue light-novel history: {ex.Message}");
            }
        });
    }

    private Button MakeButton(string text, string automationName, string tip, RoutedEventHandler click, double height)
    {
        var button = new Button
        {
            Content = text,
            ToolTip = tip,
            Height = height,
            MinWidth = 34,
            MinHeight = height,
            Padding = new Thickness(14, 0, 14, 0),
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Cursor = Cursors.Hand,
            Focusable = true,
        };
        AutomationProperties.SetName(button, automationName);
        if (Application.Current?.TryFindResource("SharedDarkButtonStyle") is Style style)
        {
            button.Style = style;
        }

        button.Click += click;
        return button;
    }

    private Brush Brush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }

    private sealed class ChapterBlock
    {
        public ChapterBlock(ChapterItem chapter, Border root, TextBlock title, TextBlock body, string prose)
        {
            Chapter = chapter;
            Root = root;
            Title = title;
            Body = body;
            Prose = prose ?? string.Empty;
        }

        public ChapterItem Chapter { get; }
        public Border Root { get; }
        public TextBlock Title { get; }
        public TextBlock Body { get; }
        public string Prose { get; }
    }

    internal sealed class TextRunSpanMap(
        Dictionary<Run, TextRunSpan> byRun,
        List<TextRunSpan> ordered)
    {
        public Dictionary<Run, TextRunSpan> ByRun { get; } = byRun;
        public List<TextRunSpan> Ordered { get; } = ordered;
    }

    internal readonly record struct TextRunSpan(Run Run, int Start, int Length);
}
