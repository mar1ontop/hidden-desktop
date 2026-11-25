using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nf10.Desktop.Models;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;


public partial class MainWindow
{
    private Border? _downloadQueueFlyout;
    private TranslateTransform? _downloadQueueFlyoutTranslate;
    private TextBlock? _downloadQueueTitle;
    private TextBlock? _downloadQueueDetail;
    private ProgressBar? _downloadQueueOverallProgress;
    private StackPanel? _downloadQueueList;
    private TextBlock? _downloadQueueEmptyText;
    private TextBlock? _downloadQueueOverflowText;
    private Button? _downloadQueuePauseBtn;
    private TextBlock? _downloadQueueIndicatorText;
    private Border? _downloadQueueIndicator;
    private Border? _downloadedActiveTransfersPanel;
    private StackPanel? _downloadedActiveTransfersList;
    private TextBlock? _downloadedActiveTransfersTitle;
    private TextBlock? _downloadedActiveTransfersDetail;
    private readonly Dictionary<string, DownloadedTransferRow> _downloadedTransferRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DownloadQueueFlyoutRow> _downloadQueueFlyoutRows = new(StringComparer.Ordinal);
    private readonly List<string> _downloadQueueFlyoutOrder = [];
    private DateTime _downloadQueueFlyoutLastRenderUtc = DateTime.MinValue;
    private bool _downloadQueueFlyoutRenderPending;
    private long _downloadQueueFlyoutVersion;
    private bool _downloadQueueFlyoutShown;
    private bool _downloadQueueDismissHooked;
    private bool _downloadQueueReconnectHooked;
    private DateTime _downloadedTransfersLastRenderUtc = DateTime.MinValue;
    private bool _downloadedTransfersRenderPending;
    private static readonly TimeSpan DownloadQueueFlyoutThrottle = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DownloadedTransfersThrottle = TimeSpan.FromMilliseconds(250);
    private const int DownloadQueueFlyoutMaxRows = 40;

    private sealed class DownloadedTransferRow
    {
        public required TextBlock Detail { get; init; }
        public required ProgressBar Progress { get; init; }
    }

    private sealed class DownloadQueueFlyoutRow
    {
        public required Border Root { get; init; }
        public required TextBlock Status { get; init; }
        public required ProgressBar Bar { get; init; }
        public Grid? ActionHost { get; set; }
        public Button? Action { get; set; }
        public string ActionKind { get; set; } = string.Empty;
        public bool StatusFailed { get; set; }
    }

    private void ConfigureOfflineDownloadQueue()
    {
        OfflineDownloadQueue.Instance.Configure(_scraperService);
        OfflineDownloadQueue.Instance.QueueChanged += OnDownloadQueueChanged;
        OfflineDownloadQueue.Instance.JobUpdated += OnDownloadQueueJobUpdated;
        _downloadQueueIndicator = DownloadedQueueIndicator;
        _downloadQueueIndicatorText = DownloadedQueueIndicatorText;
        ReevaluateStuckDownloadJobs();
        if (!_downloadQueueReconnectHooked)
        {
            _downloadQueueReconnectHooked = true;
            ConnectivityService.Instance.ConnectionStatusChanged += OnDownloadQueueConnectionStatusChanged;
        }
        UpdateDownloadQueueBadge();
    }

    private void OnDownloadQueueConnectionStatusChanged(object? sender, bool online)
    {
        if (!online || _isWindowClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnDownloadQueueConnectionStatusChanged(sender, online), DispatcherPriority.Background);
            return;
        }

        ReevaluateStuckDownloadJobs();
    }

    private void ReevaluateStuckDownloadJobs()
    {
        var queue = OfflineDownloadQueue.Instance;
        if (queue.IsPaused || !OfflineSessionPolicy.CanScrapeOnline)
        {
            return;
        }

        var hasStuck = queue.Snapshot().Any(job =>
            job.Status is DownloadJobStatus.WaitingForNetwork or DownloadJobStatus.Paused);
        if (!hasStuck)
        {
            return;
        }

        queue.ResumeAll();
    }

    private void OnDownloadQueueChanged()
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(OnDownloadQueueChanged, DispatcherPriority.Background);
            return;
        }

        UpdateDownloadQueueBadge();
        ScheduleDownloadedTransfersRender(force: true);
        if (_downloadQueueFlyoutShown)
        {
            ScheduleDownloadQueueFlyoutRender(force: true);
        }
    }

    private void OnDownloadQueueJobUpdated(DownloadQueueItemVm job)
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnDownloadQueueJobUpdated(job), DispatcherPriority.Background);
            return;
        }


        if (SeriesScrollViewer?.Visibility == Visibility.Visible
            && string.Equals(_activeSeriesSite, job.Site, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_activeSeriesDetails?.Id, job.MangaId, StringComparison.OrdinalIgnoreCase))
        {
            var done = job.Status == DownloadJobStatus.Completed
                && (SiteNameHelper.IsLightNovelSite(job.Site)
                    ? OfflineLightNovelService.Instance.HasChapter(job.Site, job.MangaId, job.ChapterId)
                    : SiteNameHelper.IsAnimeSite(job.Site)
                        ? OfflineAnimeService.Instance.HasEpisode(job.Site, job.MangaId, job.ChapterId)
                        : OfflineChapterService.Instance.HasChapter(job.Site, job.MangaId, job.ChapterId));
            if (job.Status == DownloadJobStatus.Failed && !done)
            {
                UpdateSeriesChapterRowDownloadState(job.ChapterId, isDownloaded: false, isDownloading: false);
                if (CanTouchMainWindowUi() && StatusTextBlock is not null)
                {
                    var reason = string.IsNullOrWhiteSpace(job.LastError) ? "Download failed." : $"Download failed: {job.LastError}";
                    StatusTextBlock.Text = $"{reason} ({job.ChapterName})";
                }
            }
            else
            {
                var active = job.IsActive && !done;
                var progressText = job.Status == DownloadJobStatus.Running
                    ? $"{Math.Clamp((int)(job.Progress * 100), 0, 99)}%"
                    : active ? job.StatusText : string.Empty;
                UpdateSeriesChapterRowDownloadState(job.ChapterId, done, active, progressText);
            }
        }

        if (_downloadQueueFlyoutShown)
        {

            var force = job.Status is DownloadJobStatus.Completed
                or DownloadJobStatus.Failed
                or DownloadJobStatus.Canceled
                or DownloadJobStatus.Queued
                or DownloadJobStatus.Paused
                or DownloadJobStatus.WaitingForNetwork;
            ScheduleDownloadQueueFlyoutRender(force);
        }

        UpdateDownloadQueueBadge();
        ScheduleDownloadedTransfersRender(job.Status is DownloadJobStatus.Completed
            or DownloadJobStatus.Failed
            or DownloadJobStatus.Canceled
            or DownloadJobStatus.Queued
            or DownloadJobStatus.Paused
            or DownloadJobStatus.WaitingForNetwork);
    }

    private void ScheduleDownloadQueueFlyoutRender(bool force)
    {
        if (!_downloadQueueFlyoutShown || _downloadQueueFlyout is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (!force && (now - _downloadQueueFlyoutLastRenderUtc) < DownloadQueueFlyoutThrottle)
        {
            if (_downloadQueueFlyoutRenderPending)
            {
                return;
            }

            _downloadQueueFlyoutRenderPending = true;
            var capturedVersion = _downloadQueueFlyoutVersion;
            var delay = DownloadQueueFlyoutThrottle - (now - _downloadQueueFlyoutLastRenderUtc);
            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(true);
                }
                catch
                {

                }

                _downloadQueueFlyoutRenderPending = false;
                if (_downloadQueueFlyoutShown
                    && capturedVersion == _downloadQueueFlyoutVersion
                    && _downloadQueueFlyout?.Visibility == Visibility.Visible)
                {
                    _downloadQueueFlyoutLastRenderUtc = DateTime.UtcNow;
                    RenderDownloadQueueFlyout();
                }
            }, DispatcherPriority.Background);
            return;
        }

        _downloadQueueFlyoutLastRenderUtc = now;
        _downloadQueueFlyoutRenderPending = false;
        RenderDownloadQueueFlyout();
    }

    private bool _downloadQueueIndicatorVisible;

    private void UpdateDownloadQueueBadge()
    {
        if (_downloadQueueIndicator is null || _downloadQueueIndicatorText is null)
        {
            return;
        }

        var snapshot = OfflineDownloadQueue.Instance.Snapshot();
        var count = snapshot.Count(job => job.IsActive);
        if (count > 0)
        {
            _downloadQueueIndicatorText.Text = count.ToString();
            DownloadedButton.ToolTip = DescribeDownloadQueueBadge(snapshot, count);

            if (!_downloadQueueIndicatorVisible)
            {
                _downloadQueueIndicatorVisible = true;
                AnimateDownloadQueueIndicator(show: true);
            }
        }
        else
        {
            DownloadedButton.ToolTip = "Downloaded";
            if (_downloadQueueIndicatorVisible)
            {
                _downloadQueueIndicatorVisible = false;
                AnimateDownloadQueueIndicator(show: false);
            }
        }
    }

    private static string DescribeDownloadQueueBadge(IReadOnlyList<DownloadQueueItemVm> snapshot, int activeCount)
    {
        var running = 0;
        var paused = 0;
        var waiting = 0;
        var queued = 0;
        var failed = 0;
        foreach (var job in snapshot)
        {
            switch (job.Status)
            {
                case DownloadJobStatus.Running: running++; break;
                case DownloadJobStatus.Paused: paused++; break;
                case DownloadJobStatus.WaitingForNetwork: waiting++; break;
                case DownloadJobStatus.Queued: queued++; break;
                case DownloadJobStatus.Failed: failed++; break;
                default: break;
            }
        }

        string head;
        if (running > 0)
        {
            head = activeCount == 1 ? "1 active download" : $"{activeCount} active downloads";
        }
        else if (paused > 0 && running == 0 && queued == 0 && waiting == 0)
        {
            head = activeCount == 1 ? "1 download paused" : $"{activeCount} downloads paused";
        }
        else if (waiting > 0 && running == 0)
        {
            head = activeCount == 1 ? "1 download waiting for network" : $"{activeCount} downloads waiting for network";
        }
        else
        {
            head = activeCount == 1 ? "1 queued download" : $"{activeCount} queued downloads";
        }

        var detail = failed > 0 ? $"{head} · {failed} failed" : head;
        return $"{DetailToSentence(detail)}. Open Downloaded.";
    }

    private static string DetailToSentence(string detail) =>
        detail.Length == 0 ? detail : char.ToUpperInvariant(detail[0]) + detail[1..];

    private void AnimateDownloadQueueIndicator(bool show)
    {
        if (_downloadQueueIndicator is null)
        {
            return;
        }

        var currentOpacity = _downloadQueueIndicator.Opacity;
        _downloadQueueIndicator.BeginAnimation(UIElement.OpacityProperty, null);
        _downloadQueueIndicator.Opacity = currentOpacity;
        var currentScale = DownloadedQueueIndicatorScale?.ScaleX ?? 1.0;
        if (DownloadedQueueIndicatorScale is not null)
        {
            DownloadedQueueIndicatorScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            DownloadedQueueIndicatorScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            DownloadedQueueIndicatorScale.ScaleX = currentScale;
            DownloadedQueueIndicatorScale.ScaleY = currentScale;
        }

        if (!ShouldRunDecorativeAnimations)
        {
            SetDownloadQueueIndicatorLayout(show);
            _downloadQueueIndicator.Opacity = show ? 1 : 0;
            if (DownloadedQueueIndicatorScale is not null)
            {
                DownloadedQueueIndicatorScale.ScaleX = show ? 1 : 0.9;
                DownloadedQueueIndicatorScale.ScaleY = show ? 1 : 0.9;
            }
            return;
        }

        if (show)
        {
            SetDownloadQueueIndicatorLayout(visible: true);
            if (currentOpacity <= 0)
            {
                _downloadQueueIndicator.Opacity = 0;
                currentOpacity = 0;
            }
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(show ? 160 : 120);
        var opacityAnimation = new DoubleAnimation(currentOpacity, show ? 1 : 0, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
        };
        if (!show)
        {
            opacityAnimation.Completed += (_, _) =>
            {
                if (!_downloadQueueIndicatorVisible)
                {
                    SetDownloadQueueIndicatorLayout(visible: false);
                }
            };
        }
        _downloadQueueIndicator.BeginAnimation(UIElement.OpacityProperty, opacityAnimation);
        if (DownloadedQueueIndicatorScale is not null)
        {
            var scale = new DoubleAnimation(currentScale, show ? 1 : 0.9, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd,
            };
            DownloadedQueueIndicatorScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            DownloadedQueueIndicatorScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale.Clone());
        }
    }

    private void SetDownloadQueueIndicatorLayout(bool visible)
    {
        if (_downloadQueueIndicator is null)
        {
            return;
        }

        _downloadQueueIndicator.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _downloadQueueIndicator.IsHitTestVisible = false;
    }

    private void AddDownloadedActiveTransfersPanel()
    {
        RemoveDownloadedActiveTransfersPanel();
        var jobs = GetActiveDownloadJobs();
        if (jobs.Count == 0)
        {
            return;
        }

        var content = new StackPanel { Orientation = Orientation.Vertical };
        _downloadedActiveTransfersDetail = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _downloadedActiveTransfersDetail.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");

        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _downloadedActiveTransfersTitle = new TextBlock
        {
            Text = DescribeActiveTransfersTitle(jobs),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        };
        _downloadedActiveTransfersTitle.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        header.Children.Add(_downloadedActiveTransfersTitle);
        Grid.SetColumn(_downloadedActiveTransfersDetail, 1);
        header.Children.Add(_downloadedActiveTransfersDetail);
        content.Children.Add(header);

        _downloadedActiveTransfersList = new StackPanel { Orientation = Orientation.Vertical };
        content.Children.Add(_downloadedActiveTransfersList);
        _downloadedActiveTransfersPanel = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = content,
        };
        _downloadedActiveTransfersPanel.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");
        _downloadedActiveTransfersPanel.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");
        _latestItems.Insert(0, _downloadedActiveTransfersPanel);
        RebuildDownloadedActiveTransferRows(jobs);
    }

    private void RemoveDownloadedActiveTransfersPanel()
    {
        if (_downloadedActiveTransfersPanel is not null)
        {
            _latestItems.Remove(_downloadedActiveTransfersPanel);
        }

        _downloadedActiveTransfersPanel = null;
        _downloadedActiveTransfersList = null;
        _downloadedActiveTransfersDetail = null;
        _downloadedActiveTransfersTitle = null;
        _downloadedTransferRows.Clear();
    }

    private List<DownloadQueueItemVm> GetActiveDownloadJobs() =>
        OfflineDownloadQueue.Instance.Snapshot()
            .Where(job => job.IsActive)
            .OrderByDescending(job => job.Status == DownloadJobStatus.Running)
            .ThenByDescending(job => job.UpdatedAtUtc)
            .Take(4)
            .ToList();

    private void ScheduleDownloadedTransfersRender(bool force)
    {
        if (_dashboardSection != DashboardSectionMode.Downloaded || _isWindowClosed)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (!force && now - _downloadedTransfersLastRenderUtc < DownloadedTransfersThrottle)
        {
            if (_downloadedTransfersRenderPending)
            {
                return;
            }

            _downloadedTransfersRenderPending = true;
            var delay = DownloadedTransfersThrottle - (now - _downloadedTransfersLastRenderUtc);
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay).ConfigureAwait(true);
                }
                catch
                {
                }

                _downloadedTransfersRenderPending = false;
                RefreshDownloadedActiveTransfersPanel();
            }, DispatcherPriority.Background);
            return;
        }

        RefreshDownloadedActiveTransfersPanel();
    }

    private void RefreshDownloadedActiveTransfersPanel()
    {
        if (_dashboardSection != DashboardSectionMode.Downloaded || _isWindowClosed)
        {
            return;
        }

        _downloadedTransfersLastRenderUtc = DateTime.UtcNow;
        var jobs = GetActiveDownloadJobs();
        if (jobs.Count == 0)
        {
            RemoveDownloadedActiveTransfersPanel();
            return;
        }

        if (_downloadedActiveTransfersPanel is null || _downloadedActiveTransfersList is null
            || !_downloadedTransferRows.Keys.OrderBy(id => id).SequenceEqual(jobs.Select(job => job.JobId).OrderBy(id => id)))
        {
            AddDownloadedActiveTransfersPanel();
            return;
        }

        if (_downloadedActiveTransfersDetail is not null)
        {
            _downloadedActiveTransfersDetail.Text = DescribeActiveDownloadCount();
        }

        if (_downloadedActiveTransfersTitle is not null)
        {
            _downloadedActiveTransfersTitle.Text = DescribeActiveTransfersTitle(jobs);
        }

        foreach (var job in jobs)
        {
            if (_downloadedTransferRows.TryGetValue(job.JobId, out var row))
            {
                UpdateDownloadedTransferRow(row, job);
            }
        }
    }

    private void RebuildDownloadedActiveTransferRows(IReadOnlyList<DownloadQueueItemVm> jobs)
    {
        if (_downloadedActiveTransfersList is null)
        {
            return;
        }

        _downloadedActiveTransfersList.Children.Clear();
        _downloadedTransferRows.Clear();
        if (_downloadedActiveTransfersDetail is not null)
        {
            _downloadedActiveTransfersDetail.Text = DescribeActiveDownloadCount();
        }

        foreach (var job in jobs)
        {
            var row = CreateDownloadedTransferRow(job, out var rowState);
            _downloadedTransferRows.Add(job.JobId, rowState);
            _downloadedActiveTransfersList.Children.Add(row);
        }
    }

    private Border CreateDownloadedTransferRow(DownloadQueueItemVm job, out DownloadedTransferRow rowState)
    {
        var row = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = new Border
        {
            Width = 44,
            Height = 58,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Child = CreateLatestThumbPosterImage(job.CoverUrl),
        };
        cover.SetResourceReference(Border.BackgroundProperty, "ThemeSurface181818Brush");
        grid.Children.Add(cover);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock
        {
            Text = job.MangaTitle,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
        text.Children.Add(title);
        var chapter = new TextBlock
        {
            Text = job.ChapterName,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 5),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        chapter.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        text.Children.Add(chapter);
        var detail = new TextBlock
        {
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        text.Children.Add(detail);

        var progressHost = new Grid
        {
            Height = 5,
            Margin = new Thickness(0, 5, 0, 0),
            ClipToBounds = true,
        };
        var progress = UiControls.CreateProgressBar("PanelDeterminateProgressBarStyle");
        progress.Height = 5;
        progressHost.Children.Add(progress);
        text.Children.Add(progressHost);

        Grid.SetColumn(text, 2);
        grid.Children.Add(text);
        row.Child = grid;
        rowState = new DownloadedTransferRow { Detail = detail, Progress = progress };
        UpdateDownloadedTransferRow(rowState, job);
        return row;
    }

    private void UpdateDownloadedTransferRow(DownloadedTransferRow row, DownloadQueueItemVm job)
    {
        var percent = Math.Clamp((int)Math.Round(job.Progress * 100), 0, 100);
        row.Progress.Value = percent;
        row.Detail.Text = job.Status == DownloadJobStatus.Running
            ? $"Downloading · {percent}%"
            : job.StatusText;
    }

    private static string DescribeActiveDownloadCount()
    {
        var count = OfflineDownloadQueue.Instance.ActiveCount;
        return count == 1 ? "1 in queue" : $"{count} in queue";
    }

    private static string DescribeActiveTransfersTitle(IReadOnlyList<DownloadQueueItemVm> jobs)
    {
        if (jobs.Any(job => job.Status == DownloadJobStatus.Running))
        {
            return "Downloading";
        }

        if (jobs.Count > 0 && jobs.All(job => job.Status == DownloadJobStatus.Paused))
        {
            return "Downloads paused";
        }

        if (jobs.Any(job => job.Status == DownloadJobStatus.WaitingForNetwork))
        {
            return "Waiting for network";
        }

        return "Queued";
    }

    private void EnsureDownloadQueueFlyout()
    {
        if (_downloadQueueFlyout is not null || MainWindowRootGrid is null)
        {
            return;
        }

        var popup = new Border
        {
            Width = 420,
            MaxHeight = 520,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 64, 18, 0),
            SnapsToDevicePixels = true,
        };
        popup.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0A0A0ABrush");
        popup.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        _downloadQueueFlyoutTranslate = new TranslateTransform(0, 8);
        popup.RenderTransform = _downloadQueueFlyoutTranslate;

        var root = new DockPanel { LastChildFill = true };
        var header = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 8) };
        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _downloadQueueTitle = new TextBlock
        {
            Text = "Downloads",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _downloadQueueTitle.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        titleRow.Children.Add(_downloadQueueTitle);
        var closeButton = MakeQueueActionButton("✕", OnDownloadQueueCloseClick);
        closeButton.Margin = new Thickness(8, 0, 0, 0);
        closeButton.MinWidth = 28;
        closeButton.ToolTip = "Close (Esc)";
        Grid.SetColumn(closeButton, 1);
        titleRow.Children.Add(closeButton);
        header.Children.Add(titleRow);
        _downloadQueueDetail = new TextBlock
        {
            Text = "Idle",
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 8),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _downloadQueueDetail.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        _downloadQueueOverallProgress = UiControls.CreateProgressBar("PopupDeterminateProgressBarStyle");
        header.Children.Add(_downloadQueueDetail);
        header.Children.Add(_downloadQueueOverallProgress);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        _downloadQueuePauseBtn = MakeQueueActionButton("Pause", OnDownloadQueuePauseClick);
        footer.Children.Add(_downloadQueuePauseBtn);
        footer.Children.Add(MakeQueueActionButton("Cancel all", OnDownloadQueueCancelAllClick));
        var retryBtn = MakeQueueActionButton("Retry failed", OnDownloadQueueRetryClick);
        retryBtn.ToolTip = "Retry failed downloads without changing the queue pause state.";
        footer.Children.Add(retryBtn);
        var clearBtn = MakeQueueActionButton("Clear done", OnDownloadQueueClearClick);
        clearBtn.ToolTip = "Clear finished downloads. Failed downloads are kept for retry.";
        footer.Children.Add(clearBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 320,
        };
        var listHost = new StackPanel { Orientation = Orientation.Vertical };
        _downloadQueueList = new StackPanel { Orientation = Orientation.Vertical };
        listHost.Children.Add(_downloadQueueList);
        _downloadQueueEmptyText = new TextBlock
        {
            Text = "Queue is empty. Download a chapter from a series page.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 8),
        };
        _downloadQueueEmptyText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        listHost.Children.Add(_downloadQueueEmptyText);
        _downloadQueueOverflowText = new TextBlock
        {
            FontSize = 10,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        _downloadQueueOverflowText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        listHost.Children.Add(_downloadQueueOverflowText);
        scroll.Content = listHost;
        root.Children.Add(scroll);

        popup.Child = root;
        _downloadQueueFlyout = popup;
        Panel.SetZIndex(popup, 9100);
        if (MainWindowRootGrid.ColumnDefinitions.Count > 1)
        {
            Grid.SetColumn(popup, 1);
        }
        if (MainWindowRootGrid.RowDefinitions.Count > 0)
        {
            Grid.SetRowSpan(popup, Math.Max(1, MainWindowRootGrid.RowDefinitions.Count));
        }

        MainWindowRootGrid.Children.Add(popup);

        if (!_downloadQueueDismissHooked)
        {
            _downloadQueueDismissHooked = true;
            PreviewMouseLeftButtonDown += OnDownloadQueueFlyoutOutsideClick;
        }
    }

    private void OnDownloadQueueFlyoutOutsideClick(object sender, MouseButtonEventArgs e)
    {
        if (!_downloadQueueFlyoutShown || _downloadQueueFlyout is null)
        {
            return;
        }

        var position = e.GetPosition(_downloadQueueFlyout);
        var bounds = new Rect(0, 0, _downloadQueueFlyout.ActualWidth, _downloadQueueFlyout.ActualHeight);
        if (!bounds.Contains(position))
        {
            HideDownloadQueueFlyout();
        }
    }

    private void OnDownloadQueueCloseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HideDownloadQueueFlyout();
    }

    internal bool IsDownloadQueueFlyoutOpen => _downloadQueueFlyoutShown;

    private Button MakeQueueActionButton(string content, RoutedEventHandler handler)
    {
        var btn = new Button
        {
            Content = content,
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
        };
        btn.SetResourceReference(Button.BackgroundProperty, "ThemeSurface141414Brush");
        btn.SetResourceReference(Button.ForegroundProperty, "ThemeTextE8E8E8Brush");
        btn.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder232323Brush");
        btn.Click += handler;
        return btn;
    }

    private void ShowDownloadQueueFlyout()
    {
        if (!CanTouchMainWindowUi())
        {
            return;
        }

        EnsureDownloadQueueFlyout();
        if (_downloadQueueFlyout is null)
        {
            return;
        }

        _downloadQueueFlyoutVersion++;
        _downloadQueueFlyoutShown = true;
        RenderDownloadQueueFlyout();
        _downloadQueueFlyout.Visibility = Visibility.Visible;

        if (ShouldRunDecorativeAnimations)
        {
            _downloadQueueFlyout.Opacity = 0;
            if (_downloadQueueFlyoutTranslate is not null)
            {
                _downloadQueueFlyoutTranslate.Y = 8;
            }

            var ease = TryFindResource("EaseOutCubic") as IEasingFunction;
            SafeBeginAnimation(_downloadQueueFlyout, UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            if (_downloadQueueFlyoutTranslate is not null)
            {
                SafeBeginAnimation(_downloadQueueFlyoutTranslate, TranslateTransform.YProperty,
                    new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            }
        }
        else
        {
            _downloadQueueFlyout.Opacity = 1;
            if (_downloadQueueFlyoutTranslate is not null)
            {
                _downloadQueueFlyoutTranslate.Y = 0;
            }
        }
    }

    private void HideDownloadQueueFlyout()
    {
        if (_downloadQueueFlyout is null)
        {
            return;
        }

        _downloadQueueFlyoutVersion++;
        _downloadQueueFlyoutShown = false;
        _downloadQueueFlyoutRenderPending = false;

        if (ShouldRunDecorativeAnimations)
        {
            var capturedVersion = _downloadQueueFlyoutVersion;
            var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160));
            anim.Completed += (_, _) =>
            {
                if (_downloadQueueFlyout is not null
                    && capturedVersion == _downloadQueueFlyoutVersion
                    && !_downloadQueueFlyoutShown)
                {
                    _downloadQueueFlyout.Visibility = Visibility.Collapsed;
                }
            };
            SafeBeginAnimation(_downloadQueueFlyout, UIElement.OpacityProperty, anim);
        }
        else
        {
            _downloadQueueFlyout.Opacity = 0;
            _downloadQueueFlyout.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderDownloadQueueFlyout()
    {
        if (_downloadQueueList is null || _downloadQueueDetail is null || _downloadQueueOverallProgress is null)
        {
            return;
        }

        var snapshot = OfflineDownloadQueue.Instance.Snapshot();
        var byId = snapshot.ToDictionary(job => job.JobId, StringComparer.Ordinal);

        var running = 0;
        var queued = 0;
        var paused = 0;
        var waiting = 0;
        var failed = 0;
        foreach (var job in snapshot)
        {
            switch (job.Status)
            {
                case DownloadJobStatus.Running: running++; break;
                case DownloadJobStatus.Queued: queued++; break;
                case DownloadJobStatus.Paused: paused++; break;
                case DownloadJobStatus.WaitingForNetwork: waiting++; break;
                case DownloadJobStatus.Failed: failed++; break;
                default: break;
            }
        }

        var parts = new List<string>();
        if (running > 0) parts.Add($"{running} downloading");
        if (queued > 0) parts.Add($"{queued} queued");
        if (paused > 0) parts.Add($"{paused} paused");
        if (waiting > 0) parts.Add($"{waiting} waiting");
        if (failed > 0) parts.Add($"{failed} failed");
        _downloadQueueDetail.Text = parts.Count == 0 ? "Idle" : string.Join(" · ", parts);

        if (_downloadQueuePauseBtn is not null)
        {
            _downloadQueuePauseBtn.Content = OfflineDownloadQueue.Instance.IsPaused ? "Resume" : "Pause";
        }

        var runningJobs = snapshot.Where(job => job.Status == DownloadJobStatus.Running).ToList();
        if (runningJobs.Count > 0)
        {
            _downloadQueueOverallProgress.IsIndeterminate = false;
            _downloadQueueOverallProgress.Value = runningJobs.Average(job => job.Progress) * 100;
        }
        else if (queued + waiting + paused > 0)
        {
            _downloadQueueOverallProgress.IsIndeterminate = true;
        }
        else
        {
            _downloadQueueOverallProgress.IsIndeterminate = false;
            _downloadQueueOverallProgress.Value = 0;
        }

        var membershipChanged = SyncDownloadQueueFlyoutRows(snapshot, byId);

        if (_downloadQueueEmptyText is not null)
        {
            _downloadQueueEmptyText.Visibility = _downloadQueueFlyoutOrder.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (_downloadQueueOverflowText is not null)
        {
            var hidden = _downloadQueueFlyoutOrder.Count - DownloadQueueFlyoutMaxRows;
            _downloadQueueOverflowText.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
            _downloadQueueOverflowText.Text = hidden > 0 ? $"…and {hidden} more in queue." : string.Empty;
        }

        if (membershipChanged)
        {
            _downloadQueueList.Children.Clear();
            foreach (var jobId in _downloadQueueFlyoutOrder.Take(DownloadQueueFlyoutMaxRows))
            {
                if (_downloadQueueFlyoutRows.TryGetValue(jobId, out var rowState))
                {
                    _downloadQueueList.Children.Add(rowState.Root);
                }
            }
        }

        foreach (var jobId in _downloadQueueFlyoutOrder)
        {
            if (_downloadQueueFlyoutRows.TryGetValue(jobId, out var rowState) && byId.TryGetValue(jobId, out var job))
            {
                UpdateDownloadQueueFlyoutRow(rowState, job);
            }
        }
    }

    private bool SyncDownloadQueueFlyoutRows(
        IReadOnlyList<DownloadQueueItemVm> snapshot,
        Dictionary<string, DownloadQueueItemVm> byId)
    {
        var changed = false;

        for (var index = _downloadQueueFlyoutOrder.Count - 1; index >= 0; index--)
        {
            var jobId = _downloadQueueFlyoutOrder[index];
            if (!byId.ContainsKey(jobId))
            {
                _downloadQueueFlyoutOrder.RemoveAt(index);
                _downloadQueueFlyoutRows.Remove(jobId);
                changed = true;
            }
        }

        var fresh = snapshot
            .Where(job => !_downloadQueueFlyoutRows.ContainsKey(job.JobId))
            .OrderByDescending(job => job.EnqueuedAtUtc)
            .ToList();
        if (fresh.Count > 0)
        {
            foreach (var job in fresh)
            {
                BuildDownloadQueueRow(job, out var rowState);
                _downloadQueueFlyoutRows[job.JobId] = rowState;
            }

            _downloadQueueFlyoutOrder.InsertRange(0, fresh.Select(job => job.JobId));
            changed = true;
        }

        return changed;
    }

    private Border BuildDownloadQueueRow(DownloadQueueItemVm job, out DownloadQueueFlyoutRow rowState)
    {
        var row = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textCol = new StackPanel();
        var title = new TextBlock
        {
            Text = job.MangaTitle,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
        textCol.Children.Add(title);
        var chapter = new TextBlock
        {
            Text = job.ChapterName,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 4),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        chapter.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        textCol.Children.Add(chapter);
        var status = new TextBlock
        {
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        textCol.Children.Add(status);

        var bar = UiControls.CreateProgressBar("PanelDeterminateProgressBarStyle");
        bar.Margin = new Thickness(0, 6, 0, 0);
        textCol.Children.Add(bar);

        Grid.SetColumn(textCol, 0);
        grid.Children.Add(textCol);

        row.Child = grid;
        rowState = new DownloadQueueFlyoutRow
        {
            Root = row,
            Status = status,
            Bar = bar,
            ActionHost = grid,
        };
        UpdateDownloadQueueFlyoutRow(rowState, job);
        return row;
    }

    private void UpdateDownloadQueueFlyoutRow(DownloadQueueFlyoutRow rowState, DownloadQueueItemVm job)
    {
        rowState.Status.Text = string.IsNullOrWhiteSpace(job.LastError)
            ? job.StatusText
            : $"{job.StatusText}: {job.LastError}";
        var isFailed = job.Status == DownloadJobStatus.Failed;
        if (rowState.StatusFailed != isFailed)
        {
            rowState.StatusFailed = isFailed;
            rowState.Status.SetResourceReference(TextBlock.ForegroundProperty,
                isFailed ? "ThemeStatusErrorBrush" : "ThemeText7A7A7ABrush");
        }

        var isRunning = job.Status == DownloadJobStatus.Running;
        rowState.Bar.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
        if (isRunning)
        {
            rowState.Bar.Value = job.Progress * 100;
        }

        var wantKind = job.CanRetry ? "retry" : job.CanCancel ? "cancel" : string.Empty;
        if (!string.Equals(rowState.ActionKind, wantKind, StringComparison.Ordinal))
        {
            if (rowState.Action is not null && rowState.ActionHost is not null)
            {
                rowState.Action.Click -= OnDownloadQueueRowActionClick;
                rowState.ActionHost.Children.Remove(rowState.Action);
            }

            rowState.Action = null;
            rowState.ActionKind = wantKind;

            if (!string.IsNullOrEmpty(wantKind) && rowState.ActionHost is not null)
            {
                var action = new Button
                {
                    Content = wantKind == "retry" ? "Retry" : "X",
                    Width = wantKind == "retry" ? 52 : 28,
                    Height = 28,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11,
                    Cursor = Cursors.Hand,
                    BorderThickness = new Thickness(1),
                    Tag = job.JobId,
                };
                action.SetResourceReference(Button.BackgroundProperty, "ThemeSurface141414Brush");
                action.SetResourceReference(Button.ForegroundProperty, "ThemeTextE8E8E8Brush");
                action.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder232323Brush");
                action.Click += OnDownloadQueueRowActionClick;
                Grid.SetColumn(action, 1);
                rowState.ActionHost.Children.Add(action);
                rowState.Action = action;
            }
        }
        else if (rowState.Action is not null && !string.Equals(rowState.Action.Tag as string, job.JobId, StringComparison.Ordinal))
        {
            rowState.Action.Tag = job.JobId;
        }
    }

    private void OnDownloadQueueRowActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string jobId)
        {
            return;
        }

        e.Handled = true;
        var job = OfflineDownloadQueue.Instance.Snapshot()
            .FirstOrDefault(candidate => string.Equals(candidate.JobId, jobId, StringComparison.Ordinal));
        if (job is null)
        {
            return;
        }

        if (job.CanRetry)
        {
            RetrySingleDownloadJob(jobId);
        }
        else if (job.CanCancel)
        {
            OfflineDownloadQueue.Instance.Cancel(jobId);
        }
    }

    private void OnDownloadQueuePauseClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (OfflineDownloadQueue.Instance.IsPaused)
        {
            OfflineDownloadQueue.Instance.ResumeAll();
        }
        else
        {
            OfflineDownloadQueue.Instance.PauseAll();
        }

        RenderDownloadQueueFlyout();
    }

    private void OnDownloadQueueCancelAllClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var confirm = Controls.DarkMessageBox.Show(this, "Cancel downloads", "Cancel all queued and running downloads?", "Yes", "No");
        if (confirm == "Yes")
        {
            OfflineDownloadQueue.Instance.CancelAll();
        }
    }

    private void OnDownloadQueueRetryClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        RetryFailedDownloadJobsPreservingPause();
    }

    private void OnDownloadQueueClearClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ClearFinishedDownloadJobsPreservingFailed();
        RenderDownloadQueueFlyout();
    }

    private void RetrySingleDownloadJob(string jobId)
    {
        var job = OfflineDownloadQueue.Instance.Snapshot()
            .FirstOrDefault(candidate => string.Equals(candidate.JobId, jobId, StringComparison.Ordinal));
        if (job is not { CanRetry: true })
        {
            return;
        }

        RequeueDownloadJobForRetry(job);
        OfflineDownloadQueue.Instance.Configure(_scraperService);
        UpdateDownloadQueueBadge();
        ScheduleDownloadedTransfersRender(force: true);
        if (_downloadQueueFlyoutShown)
        {
            RenderDownloadQueueFlyout();
        }
    }

    private void RetryFailedDownloadJobsPreservingPause()
    {
        var retryable = OfflineDownloadQueue.Instance.Snapshot()
            .Where(job => job.CanRetry)
            .ToList();
        if (retryable.Count == 0)
        {
            return;
        }

        foreach (var job in retryable)
        {
            RequeueDownloadJobForRetry(job);
        }

        OfflineDownloadQueue.Instance.Configure(_scraperService);
        UpdateDownloadQueueBadge();
        ScheduleDownloadedTransfersRender(force: true);
        if (_downloadQueueFlyoutShown)
        {
            RenderDownloadQueueFlyout();
        }
    }

    private static void RequeueDownloadJobForRetry(DownloadQueueItemVm job)
    {
        OfflineDownloadQueue.Instance.RequeueForRetry(job?.JobId);
    }

    private void ClearFinishedDownloadJobsPreservingFailed()
    {
        OfflineDownloadQueue.Instance.ClearCompleted();

        UpdateDownloadQueueBadge();
        ScheduleDownloadedTransfersRender(force: true);
    }
}
