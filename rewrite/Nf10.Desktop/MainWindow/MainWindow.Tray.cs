using System;
using System.ComponentModel;
using System.Windows;
using Nf10.Desktop.Services;
using System.Runtime.Versioning;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

[SupportedOSPlatform("windows")]
public partial class MainWindow
{
    private readonly object _trayIconLock = new();
    private WindowState _preTrayWindowState = WindowState.Normal;
    private bool _wasFullscreenBeforeTray;
    private System.Drawing.Icon? _trayBaseIcon;
    private long _trayBalloonGeneration;

    private static System.Drawing.Icon LoadTrayIcon()
    {
        return Services.AppIconService.LoadAppIcon();
    }

    private void EnsureTrayIcon()
    {
        lock (_trayIconLock)
        {
            if (_trayIcon is not null)
            {
                return;
            }

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Text = "Hidden",
                Icon = LoadTrayIcon(),
                Visible = false,
            };
            _trayBaseIcon = _trayIcon.Icon;

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("Open Hidden", null, OnTrayOpenMenuClick);
            menu.Items.Add("Exit Hidden", null, OnTrayExitMenuClick);
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += OnTrayIconDoubleClick;
        }
    }

    private void InvokeTrayAction(Action action)
    {
        if (_isWindowClosed || !UiDispatcher.CanDispatch(Dispatcher))
        {
            return;
        }

        try
        {
            UiDispatcher.TryBeginInvoke(Dispatcher, action, System.Windows.Threading.DispatcherPriority.Send);
        }
        catch (Exception ex)
        {
            AppLogger.Error("tray", "Tray action failed.", ex);
        }
    }

    private void OnTrayOpenMenuClick(object? sender, EventArgs e)
    {
        InvokeTrayAction(RestoreFromTray);
    }

    private void OnTrayExitMenuClick(object? sender, EventArgs e)
    {
        InvokeTrayAction(ExitFromTray);
    }

    private void OnTrayIconDoubleClick(object? sender, EventArgs e)
    {
        InvokeTrayAction(RestoreFromTray);
    }

    private System.Windows.Forms.NotifyIcon? GetTrayIconSnapshot()
    {
        lock (_trayIconLock)
        {
            return _trayIcon;
        }
    }

    private void SetTrayIconVisible(bool visible)
    {
        lock (_trayIconLock)
        {
            if (_trayIcon is not null)
            {
                try
                {
                    _trayIcon.Visible = visible;
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private void DisposeTrayIcon()
    {
        System.Windows.Forms.NotifyIcon? trayIcon;
        lock (_trayIconLock)
        {
            trayIcon = _trayIcon;
            _trayIcon = null;
            _isTrayMinimized = false;
            _wasFullscreenBeforeTray = false;
            _trayBaseIcon = null;
            _trayBalloonGeneration++;
        }

        if (trayIcon is null)
        {
            return;
        }


        System.Drawing.Icon? trayIconImage = null;
        try
        {
            trayIconImage = trayIcon.Icon;
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            trayIcon.Icon = null;
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            trayIcon.Visible = false;
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            trayIcon.DoubleClick -= OnTrayIconDoubleClick;
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            trayIcon.ContextMenuStrip?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            trayIcon.ContextMenuStrip = null;
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            trayIconImage?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            trayIcon.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void MinimizeToTray(bool showNotification)
    {
        EnsureTrayIcon();
        var trayIcon = GetTrayIconSnapshot();
        if (trayIcon is null)
        {
            return;
        }

        if (_isTrayMinimized)
        {
            return;
        }

        _wasFullscreenBeforeTray = _isFullscreen;
        _preTrayWindowState = _isFullscreen ? WindowState.Maximized : WindowState;
        SetTrayIconVisible(true);
        _isTrayMinimized = true;

        if (showNotification)
        {
            ShowTrayBalloon("Hidden", "Hidden is still running in the background.", 1600);
        }

        ShowInTaskbar = false;
        Hide();
        UpdateGpuRenderingSuspended();
    }


    private void ShowTrayBalloon(string title, string text, int timeoutMs = 4500, string? coverPath = null)
    {
        try
        {
            EnsureTrayIcon();
            var trayIcon = GetTrayIconSnapshot();
            if (trayIcon is null)
            {
                return;
            }


            var wasVisible = trayIcon.Visible;
            trayIcon.Visible = true;

            System.Drawing.Icon? coverIcon = null;
            var balloonGeneration = 0L;
            try
            {
                coverIcon = Services.NewChapterNotificationService.TryCreateCoverIcon(coverPath);
                if (coverIcon is not null)
                {
                    lock (_trayIconLock)
                    {
                        balloonGeneration = ++_trayBalloonGeneration;
                    }

                    trayIcon.Icon = coverIcon;
                }

                trayIcon.BalloonTipTitle = string.IsNullOrWhiteSpace(title) ? "Hidden" : title;
                trayIcon.BalloonTipText = text ?? string.Empty;
                trayIcon.ShowBalloonTip(Math.Clamp(timeoutMs, 500, 10000));
            }
            catch
            {
                try
                {
                    trayIcon.BalloonTipTitle = string.IsNullOrWhiteSpace(title) ? "Hidden" : title;
                    trayIcon.BalloonTipText = text ?? string.Empty;
                    trayIcon.ShowBalloonTip(Math.Clamp(timeoutMs, 500, 10000));
                }
                catch { }
            }


            var hideTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(timeoutMs + 400, 2000)),
            };
            hideTimer.Tick += (_, _) =>
            {
                hideTimer.Stop();
                try
                {
                    if (coverIcon is not null)
                    {


                        var isCurrentBalloon = balloonGeneration != 0 &&
                            balloonGeneration == _trayBalloonGeneration;
                        if (isCurrentBalloon)
                        {
                            try
                            {
                                lock (_trayIconLock)
                                {
                                    if (ReferenceEquals(_trayIcon, trayIcon) && _trayBaseIcon is not null)
                                    {
                                        trayIcon.Icon = _trayBaseIcon;
                                    }
                                }
                            }
                            catch { }
                        }

                        try { coverIcon.Dispose(); } catch { }
                        coverIcon = null;
                    }

                    if (!wasVisible && !_isTrayMinimized)
                    {
                        SetTrayIconVisible(false);
                    }
                }
                catch { }
            };
            hideTimer.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("tray", $"ShowTrayBalloon failed: {ex.Message}");
        }
    }

    private void NotifyNewChapterFromBookmark(
        string? site,
        string? mangaId,
        string? title,
        string? coverUrl,
        string? latestChapterName,
        bool hasUpdate)
    {
        try
        {
            Services.NewChapterNotificationService.Instance.TryNotify(
                site,
                mangaId,
                title,
                latestChapterName,
                coverUrl,
                hasUpdate,
                showBalloon: (t, b, coverPath) =>
                {
                    if (!Dispatcher.CheckAccess())
                    {
                        _ = Dispatcher.BeginInvoke(new Action(() => ShowTrayBalloon(t, b, coverPath: coverPath)));
                        return;
                    }

                    ShowTrayBalloon(t, b, coverPath: coverPath);
                });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("notify.newchapter", $"NotifyNewChapterFromBookmark failed: {ex.Message}");
        }
    }

    private void RestoreFromTray()
    {
        if (_isWindowClosed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            InvokeTrayAction(RestoreFromTray);
            return;
        }

        if (!_isTrayMinimized && IsVisible)
        {
            Activate();
            Focus();
            return;
        }

        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        var restoreFullscreen = _wasFullscreenBeforeTray;
        _wasFullscreenBeforeTray = false;
        if (restoreFullscreen)
        {
            if (!_isFullscreen)
            {
                EnterFullscreen();
            }
            else if (WindowState != WindowState.Maximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        else if (WindowState != _preTrayWindowState)
        {
            WindowState = _preTrayWindowState;
        }

        Topmost = true;
        Topmost = false;
        Activate();
        Focus();


        UpdateTopNavActivePill(immediate: true);

        SetTrayIconVisible(false);
        _isTrayMinimized = false;
    }

    internal void RestoreFromActivationRequest()
    {
        if (_isWindowClosed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            InvokeTrayAction(RestoreFromActivationRequest);
            return;
        }

        if (_isTrayMinimized)
        {
            RestoreFromTray();
            return;
        }

        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        Activate();
        Focus();


        UpdateTopNavActivePill(immediate: true);
        UpdateGpuRenderingSuspended();
    }

    private void ExitFromTray()
    {
        if (_isWindowClosed)
        {
            return;
        }

        _allowExit = true;
        DisposeTrayIcon();

        if (Application.Current is App app)
        {
            app.RequestApplicationShutdown();
            return;
        }

        Application.Current.Shutdown();
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateGpuRenderingSuspended();
        OnHeroAutoScrollWindowPresentationChanged();
        OnSeriesBackdropWindowPresentationChanged();

        if (!_isFullscreen)
        {
            return;
        }


        if (_isTrayMinimized)
        {
            return;
        }

        if (WindowState == WindowState.Normal || WindowState == WindowState.Minimized)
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
        }
    }


    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowExit || App.ApplicationExitRequested)
        {
            DisposeTrayIcon();
            return;
        }


        if (_isTrayMinimized)
        {
            _allowExit = true;
            DisposeTrayIcon();
            return;
        }

        if (UserPreferencesService.Instance.MinimizeToTray)
        {
            e.Cancel = true;
            MinimizeToTray(showNotification: true);
            return;
        }

        DisposeTrayIcon();
    }
}
