using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;


internal static class ThemeCrossfade
{
    private const int FadeInMs = 160;
    private const int FadeOutMs = 240;
    private const double ScrimPeakOpacity = 0.5;

    private static int _transitionGeneration;
    private static bool _isRunning;
    private static ThemeTransition? _activeTransition;

    private sealed class ThemeTransition
    {
        public required int Generation { get; init; }
        public required IReadOnlyList<(Panel Host, Border Overlay)> Overlays { get; init; }
        public DispatcherTimer? FailsafeTimer { get; set; }
        public EventHandler? FailsafeTickHandler { get; set; }
        public bool Completed { get; set; }
    }

    public static void RunIfEnabled(Action applyThemeCore)
    {
        ArgumentNullException.ThrowIfNull(applyThemeCore);

        if (UserPreferencesService.Instance.ReduceMotion)
        {
            applyThemeCore();
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            applyThemeCore();
            return;
        }

        if (!app.Dispatcher.CheckAccess())
        {
            if (!UiDispatcher.CanDispatch(app.Dispatcher))
            {
                applyThemeCore();
                return;
            }

            try
            {

                app.Dispatcher.BeginInvoke(() => RunIfEnabled(applyThemeCore));
            }
            catch (InvalidOperationException)
            {
                applyThemeCore();
            }
            catch (TaskCanceledException)
            {
                applyThemeCore();
            }

            return;
        }

        if (!UiDispatcher.CanDispatch(app.Dispatcher))
        {
            applyThemeCore();
            return;
        }


        if (_isRunning)
        {


            Interlocked.Increment(ref _transitionGeneration);
            CancelActiveTransition();
            applyThemeCore();
            return;
        }

        var hosts = CollectHosts(app).ToList();
        if (hosts.Count == 0)
        {
            applyThemeCore();
            return;
        }

        _isRunning = true;
        var generation = Interlocked.Increment(ref _transitionGeneration);
        RunFade(hosts, applyThemeCore, generation);
    }

    private static IEnumerable<(Window Window, Panel Host)> CollectHosts(Application app)
    {
        var seen = new HashSet<Panel>();
        foreach (Window window in app.Windows)
        {
            if (window is null || !window.IsLoaded || !window.IsVisible)
            {
                continue;
            }

            if (window.Content is not Panel host || !seen.Add(host))
            {
                continue;
            }

            yield return (window, host);
        }
    }

    private static void RunFade(
        IReadOnlyList<(Window Window, Panel Host)> hosts,
        Action applyThemeCore,
        int generation)
    {
        var overlays = new List<(Panel Host, Border Overlay)>();
        try
        {
            foreach (var (_, host) in hosts)
            {
                var overlay = new Border
                {
                    Tag = "ThemeCrossfadeScrim",
                    Background = CreateScrimBrush(),
                    Opacity = 0,
                    IsHitTestVisible = false,
                    SnapsToDevicePixels = true,
                };
                if (host is Grid grid)
                {


                    Grid.SetRowSpan(overlay, Math.Max(1, grid.RowDefinitions.Count));
                    Grid.SetColumnSpan(overlay, Math.Max(1, grid.ColumnDefinitions.Count));
                }
                Panel.SetZIndex(overlay, 50_000);
                host.Children.Add(overlay);
                overlays.Add((host, overlay));
            }
        }
        catch (Exception ex)
        {
            Cleanup(overlays);
            _isRunning = false;
            AppLogger.Warn("theme", $"Theme crossfade setup failed; applying theme directly: {ex.Message}");
            applyThemeCore();
            return;
        }

        if (overlays.Count == 0)
        {
            _isRunning = false;
            applyThemeCore();
            return;
        }

        var transition = new ThemeTransition
        {
            Generation = generation,
            Overlays = overlays,
        };
        _activeTransition = transition;
        ArmFailsafe(transition);

        var pendingIn = overlays.Count;
        foreach (var entry in overlays)
        {
            var fadeIn = new DoubleAnimation(0, ScrimPeakOpacity, TimeSpan.FromMilliseconds(FadeInMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            fadeIn.Completed += (_, _) =>
            {
                if (Interlocked.Decrement(ref pendingIn) != 0)
                {
                    return;
                }

                if (generation != Volatile.Read(ref _transitionGeneration))
                {
                    CompleteTransition(transition, removeOverlays: true);
                    return;
                }

                try
                {
                    applyThemeCore();
                }
                catch (Exception ex)
                {
                    AppLogger.Error("theme", "Theme apply failed during crossfade.", ex);
                }


                foreach (var o in overlays)
                {
                    o.Overlay.Background = CreateScrimBrush();
                }

                var pendingOut = overlays.Count;
                foreach (var o in overlays)
                {
                    var fadeOut = new DoubleAnimation(o.Overlay.Opacity, 0, TimeSpan.FromMilliseconds(FadeOutMs))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop,
                    };
                    fadeOut.Completed += (_, _) =>
                    {
                        try
                        {
                            o.Overlay.BeginAnimation(UIElement.OpacityProperty, null);
                            o.Host.Children.Remove(o.Overlay);
                        }
                        catch
                        {

                        }

                        if (Interlocked.Decrement(ref pendingOut) == 0)
                        {
                            CompleteTransition(transition, removeOverlays: true);
                        }
                    };
                    o.Overlay.BeginAnimation(UIElement.OpacityProperty, fadeOut);
                }
            };

            entry.Overlay.BeginAnimation(UIElement.OpacityProperty, fadeIn);
        }
    }

    private static void ArmFailsafe(ThemeTransition transition)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {


            Interval = TimeSpan.FromMilliseconds(FadeInMs + FadeOutMs + 700),
        };
        EventHandler? handler = null;
        handler = (_, _) => CompleteTransition(transition, removeOverlays: true);
        transition.FailsafeTimer = timer;
        transition.FailsafeTickHandler = handler;
        timer.Tick += handler;
        timer.Start();
    }

    private static void CancelActiveTransition()
    {
        if (_activeTransition is { } transition)
        {
            CompleteTransition(transition, removeOverlays: true);
            return;
        }

        _isRunning = false;
    }

    private static void CompleteTransition(ThemeTransition transition, bool removeOverlays)
    {
        if (transition.Completed)
        {
            return;
        }

        transition.Completed = true;
        if (transition.FailsafeTimer is not null)
        {
            if (transition.FailsafeTickHandler is not null)
            {
                transition.FailsafeTimer.Tick -= transition.FailsafeTickHandler;
            }

            transition.FailsafeTimer.Stop();
            transition.FailsafeTimer = null;
            transition.FailsafeTickHandler = null;
        }

        if (removeOverlays)
        {
            Cleanup(transition.Overlays);
        }

        if (ReferenceEquals(_activeTransition, transition))
        {
            _activeTransition = null;
            _isRunning = false;
        }
    }

    private static void Cleanup(IReadOnlyList<(Panel Host, Border Overlay)> overlays)
    {
        foreach (var (host, overlay) in overlays)
        {
            try
            {
                overlay.BeginAnimation(UIElement.OpacityProperty, null);
                host.Children.Remove(overlay);
            }
            catch
            {

            }
        }
    }

    // theme-audit-begin: Crossfade scrim is the theme base colour darkened for the overlay.
    private static Brush CreateScrimBrush()
    {
        Color baseColor = ThemeService.ResourceColor("ThemePrimaryBlackColor");
        try
        {
            if (Application.Current?.TryFindResource("ThemePrimaryBlackColor") is Color c)
            {
                baseColor = c;
            }
            else if (Application.Current?.TryFindResource("ThemePrimaryBlackBrush") is SolidColorBrush scb)
            {
                baseColor = scb.Color;
            }
            else if (Application.Current?.TryFindResource("ThemePrimaryBlackBrush") is LinearGradientBrush lgb
                     && lgb.GradientStops.Count > 0)
            {
                baseColor = lgb.GradientStops[0].Color;
            }
        }
        catch
        {

        }

        var deep = Color.FromRgb(
            (byte)Math.Max(0, baseColor.R * 0.5),
            (byte)Math.Max(0, baseColor.G * 0.5),
            (byte)Math.Max(0, baseColor.B * 0.5));

        return new SolidColorBrush(deep);
    }
    // theme-audit-end
}
