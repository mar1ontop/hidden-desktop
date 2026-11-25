using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class ReadingStreakWindow : Window
{
    public bool NavigateToProfile { get; private set; }
    public bool DontShowAgain => DontShowAgainCheck?.IsChecked == true;

    private readonly int _streakDays;
    private readonly int _bestDays;
    private readonly StreakPresentation.Tier _tier;
    private bool _isClosed;

    public ReadingStreakWindow(int currentStreakDays, int longestStreakDays)
    {
        _streakDays = Math.Max(0, currentStreakDays);
        _bestDays = Math.Max(_streakDays, longestStreakDays);
        _tier = StreakPresentation.Resolve(_streakDays);
        InitializeComponent();
        ApplyTierPresentation();
        Closed += OnClosed;
    }

    private void ApplyTierPresentation()
    {
        DaysText.Text = StreakPresentation.DayLabel(_streakDays);
        TierText.Text = _tier.Name;
        SubtitleText.Text = _tier.Subtitle;
        BestValueText.Text = StreakPresentation.DayLabel(_bestDays);

        foreach (var candidate in StreakPresentation.Tiers)
        {
            if (candidate.MinDays <= _streakDays)
            {
                continue;
            }

            var remaining = candidate.MinDays - _streakDays;
            NextMilestoneText.Text = $"{remaining} day{(remaining == 1 ? string.Empty : "s")} to {candidate.Name}";
            return;
        }

        NextMilestoneText.Text = "Legend tier reached";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ContinueButton.Focus();
        if (_isClosed || UserPreferencesService.Instance.ReduceMotion)
        {
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ChromeRoot.Opacity = 1;
        ChromeEntryScale.ScaleX = 1;
        ChromeEntryScale.ScaleY = 1;
        ChromeEntryTranslate.Y = 0;

        ChromeRoot.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
        ChromeEntryScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
        ChromeEntryScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
        ChromeEntryTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        Closed -= OnClosed;
        ChromeRoot.BeginAnimation(UIElement.OpacityProperty, null);
        ChromeEntryScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ChromeEntryScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ChromeEntryTranslate.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        DismissToReading();
        e.Handled = true;
    }

    private void OnContinueClick(object sender, RoutedEventArgs e) => DismissToReading();

    private void DismissToReading()
    {
        NavigateToProfile = false;
        CloseWithSuccess();
    }

    private void OnViewProfileClick(object sender, RoutedEventArgs e)
    {
        NavigateToProfile = true;
        CloseWithSuccess();
    }

    private void CloseWithSuccess()
    {
        PersistDontShow();
        try { DialogResult = true; } catch { Close(); }
    }

    private void PersistDontShow()
    {
        if (DontShowAgain)
        {
            UserPreferencesService.Instance.SuppressReadingStreakPopup = true;
        }
    }

    public static bool TryShow(Window owner, int currentStreakDays, int longestStreakDays)
    {
        if (currentStreakDays < 2)
        {
            return false;
        }

        var prefs = UserPreferencesService.Instance;
        if (!prefs.EnableReadingInsights || prefs.SuppressReadingStreakPopup)
        {
            return false;
        }

        try
        {
            var dlg = new ReadingStreakWindow(currentStreakDays, longestStreakDays)
            {
                Owner = owner,
            };
            dlg.ShowDialog();
            _ = owner.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(() =>
            {
                if (owner.IsVisible && owner.WindowState != WindowState.Minimized)
                {
                    owner.Activate();
                    owner.Focus();
                }
            }));
            return dlg.NavigateToProfile;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("streak.ui", $"Streak popup failed: {ex.Message}");
            return false;
        }
    }
}
