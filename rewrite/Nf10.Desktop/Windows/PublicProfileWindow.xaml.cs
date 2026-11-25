using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;

namespace Nf10.Desktop
{
    public partial class PublicProfileWindow : Window
    {
        private readonly string _targetUserId;
        private bool _isClosed;
        private bool _reduceMotion;
        private CancellationTokenSource? _loadCts;
        private readonly List<DispatcherTimer> _activeTimers = [];

        public PublicProfileWindow(string targetUserId)
        {
            if (string.IsNullOrWhiteSpace(targetUserId))
            {
                throw new ArgumentException("A valid user id is required.", nameof(targetUserId));
            }

            InitializeComponent();
            _targetUserId = targetUserId.Trim();
            Closed += OnClosed;
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            Closed -= OnClosed;
            _isClosed = true;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
            StopActiveTimers();
            SetEntranceFinalState();
        }

        private bool CanUpdateUi() => !_isClosed && IsLoaded;

        private void StopActiveTimers()
        {
            foreach (var timer in _activeTimers)
            {
                timer.Stop();
            }

            _activeTimers.Clear();
        }

        private void StopTimer(DispatcherTimer timer)
        {
            timer.Stop();
            _activeTimers.Remove(timer);
        }

        private void TrackTimer(DispatcherTimer timer)
        {
            _activeTimers.Add(timer);
            timer.Tick += (_, _) =>
            {
                if (_isClosed)
                {
                    timer.Stop();
                    _activeTimers.Remove(timer);
                }
            };
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Loaded -= OnLoaded;
            _reduceMotion = UserPreferencesService.Instance.ReduceMotion;
            _loadCts = new CancellationTokenSource();

            try
            {
                var profile = await SupabaseApiService.Instance
                    .GetPublicProfileAsync(_targetUserId, _loadCts.Token)
                    .ConfigureAwait(true);

                if (!CanUpdateUi() || _loadCts.IsCancellationRequested)
                {
                    return;
                }

                if (profile == null)
                {
                    ShowLoadFailureState("Unknown");
                    DarkMessageBox.Show(this, "Error", "Could not load user profile. They might not exist.", "OK");
                    Close();
                    return;
                }

                ApplyProfile(profile);
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {
                AppLogger.Error("profile.public", "Failed to load public profile UI.", ex);
                if (!CanUpdateUi())
                {
                    return;
                }

                ShowLoadFailureState("Unavailable");
                DarkMessageBox.Show(this, "Error", "Failed to load profile. Please try again later.", "OK");
                Close();
            }
        }

        private void ApplyProfile(SupabaseApiService.PublicUserProfile profile)
        {
            if (!CanUpdateUi())
            {
                return;
            }

            ProfileUsernameText.Text = string.IsNullOrWhiteSpace(profile.DisplayName) ? "Anonymous" : profile.DisplayName;
            ProfileJoinedText.Text = profile.CreatedAt == DateTime.MinValue
                ? "Joined: -"
                : $"Joined: {profile.CreatedAt.ToLocalTime():MMM dd, yyyy}";

            if (!profile.IncludesPrivateDetails)
            {
                CardChapters.Visibility = Visibility.Collapsed;
                CardComments.Visibility = Visibility.Collapsed;
                CardRuntime.Visibility = Visibility.Collapsed;
                SetEntranceFinalState();
                return;
            }

            BadgeAdmin.Visibility = profile.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
            BadgeMuted.Visibility = profile.IsMuted ? Visibility.Visible : Visibility.Collapsed;
            BadgeDonator.Visibility = profile.IsSupporter ? Visibility.Visible : Visibility.Collapsed;
            BadgeVip.Visibility = profile.IsVip ? Visibility.Visible : Visibility.Collapsed;
            BadgeVerified.Visibility = profile.IsVerified ? Visibility.Visible : Visibility.Collapsed;
            BadgeBeta.Visibility = profile.IsBetaTester ? Visibility.Visible : Visibility.Collapsed;

            BadgeMember.Visibility = profile.IsMember
                && !profile.IsAdmin
                && !profile.IsSupporter
                && !profile.IsVip
                && !profile.IsVerified
                && !profile.IsBetaTester
                ? Visibility.Visible
                : Visibility.Collapsed;


            double secs = profile.TotalAppRuntimeSeconds;
            if (secs > TimeSpan.MaxValue.TotalSeconds) secs = TimeSpan.MaxValue.TotalSeconds;
            if (secs < 0) secs = 0;

            var ts = TimeSpan.FromSeconds(secs);
            var totalHours = (int)ts.TotalHours;
            var parts = new List<string>();
            if (totalHours > 0)
            {
                parts.Add($"{totalHours}h");
                parts.Add($"{ts.Minutes}m");
            }
            else if (ts.Minutes > 0)
            {
                parts.Add($"{ts.Minutes}m");
                if (ts.Seconds > 0)
                {
                    parts.Add($"{ts.Seconds}s");
                }
            }
            else
            {
                parts.Add($"{ts.Seconds}s");
            }

            var runtimeLabel = string.Join(" ", parts);

            if (_reduceMotion)
            {
                SetEntranceFinalState();
                ChaptersReadText.Text = profile.ChaptersReadCount.ToString("N0");
                CommentsPostedText.Text = profile.CommentsCount.ToString("N0");
                AppRuntimeText.Text = runtimeLabel;
                return;
            }

            AnimateAvatarEntrance();
            AnimateStatCardEntrance(CardChapters, 0);
            AnimateStatCardEntrance(CardComments, 80);
            AnimateStatCardEntrance(CardRuntime, 160);

            AnimateCountUp(ChaptersReadText, 0, profile.ChaptersReadCount, 120, 650, "N0");
            AnimateCountUp(CommentsPostedText, 0, profile.CommentsCount, 200, 650, "N0");

            var runtimeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(560) };
            runtimeTimer.Tick += (_, _) =>
            {
                StopTimer(runtimeTimer);
                if (!CanUpdateUi())
                {
                    return;
                }

                AppRuntimeText.Text = runtimeLabel;
            };
            TrackTimer(runtimeTimer);
            runtimeTimer.Start();
        }

        private void ShowLoadFailureState(string username)
        {
            SetEntranceFinalState();
            ProfileUsernameText.Text = username;
            ProfileJoinedText.Text = "Joined: -";
            ChaptersReadText.Text = "-";
            CommentsPostedText.Text = "-";
            AppRuntimeText.Text = "-";
        }

        private void SetEntranceFinalState()
        {
            AvatarBorder.BeginAnimation(OpacityProperty, null);
            if (AvatarBorder.RenderTransform is ScaleTransform avatarScale)
            {
                avatarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                avatarScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                avatarScale.ScaleX = 1;
                avatarScale.ScaleY = 1;
            }

            AvatarBorder.Opacity = 1;
            SetStatCardFinalState(CardChapters);
            SetStatCardFinalState(CardComments);
            SetStatCardFinalState(CardRuntime);
        }

        private static void SetStatCardFinalState(Border card)
        {
            card.BeginAnimation(OpacityProperty, null);
            if (card.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            }

            card.Opacity = 1;
        }

        private void AnimateAvatarEntrance()
        {
            var ease = FindResource("EaseOutCubic") as CubicEase ?? new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(500);

            var fadeIn = new DoubleAnimation(0, 1, duration) { EasingFunction = ease };
            AvatarBorder.BeginAnimation(OpacityProperty, fadeIn);

            if (AvatarBorder.RenderTransform is ScaleTransform scale)
            {
                var scaleAnim = new DoubleAnimation(0.8, 1.0, duration) { EasingFunction = ease };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            }
        }

        private static void AnimateStatCardEntrance(Border card, int delayMs)
        {
            var ease = Application.Current?.FindResource("EaseOutCubic") as CubicEase ?? new CubicEase { EasingMode = EasingMode.EaseOut };
            var begin = TimeSpan.FromMilliseconds(delayMs);

            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(400))
            {
                BeginTime = begin,
                EasingFunction = ease,
            };
            card.BeginAnimation(OpacityProperty, fadeIn);

            if (card.RenderTransform is TranslateTransform translate)
            {
                var slideUp = new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(400))
                {
                    BeginTime = begin,
                    EasingFunction = ease,
                };
                translate.BeginAnimation(TranslateTransform.YProperty, slideUp);
            }
        }

        private void AnimateCountUp(TextBlock target, int from, int to, int delayMs, int durationMs, string format)
        {
            if (to <= from)
            {
                target.Text = to.ToString(format);
                return;
            }

            var startTime = DateTime.UtcNow.AddMilliseconds(delayMs);
            var dur = TimeSpan.FromMilliseconds(durationMs);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };

            timer.Tick += (_, _) =>
            {
                if (!CanUpdateUi())
                {
                    StopTimer(timer);
                    return;
                }

                var elapsed = DateTime.UtcNow - startTime;
                if (elapsed < TimeSpan.Zero)
                {
                    return;
                }

                var t = Math.Clamp(elapsed.TotalMilliseconds / dur.TotalMilliseconds, 0, 1);
                var eased = 1.0 - Math.Pow(1.0 - t, 3);
                var current = (int)(from + (to - from) * eased);

                target.Text = current.ToString(format);

                if (t >= 1.0)
                {
                    target.Text = to.ToString(format);
                    StopTimer(timer);
                }
            };

            TrackTimer(timer);
            timer.Start();
        }

        private void OnTitleBarMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!WindowDragHelper.ShouldBeginDrag(e))
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch
            {

            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                Close();
            }
        }
    }
}
