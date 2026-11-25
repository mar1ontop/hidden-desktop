using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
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
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop;

public partial class MainWindow
{
    private const string LocalOnlyCommunityPauseMessage =
        "Community is paused while Local-only mode is on. Turn it off in Settings > Account & Sync to view, post, or react to comments.";

    private const string LocalOnlyProfilePauseMessage =
        "Local-only data mode — Hidden cloud account and community are paused.";
    private readonly HashSet<string> _activeSeriesUserReactions = new(StringComparer.OrdinalIgnoreCase);
    private Border? _pendingCommentVisual;
    private TextBlock? _pendingCommentStatusText;
    private (string Site, string MangaId)? _pendingCommentTarget;
    private readonly Dictionary<long, Border> _commentVisuals = [];
    private readonly Dictionary<long, PendingCommentDeletion> _pendingCommentDeletions = [];
    private int _commentsLoadVersion;
    private DateTime? _sourceCommentsFetchedAt;
    private bool _sourceCommentsHasMore;
    private int _sourceCommentsNextOffset;
    private int _sourceCommentSyncVersion;
    private bool _sourceCommentsLoadMoreBusy;
    private ScaleTransform? _loadMoreCommentsScale;
    private readonly Dictionary<long, TextBlock> _commentLikeCounts = [];
    private readonly Dictionary<long, TextBlock> _commentDislikeCounts = [];
    private readonly Dictionary<long, Button> _commentLikeButtons = [];
    private readonly Dictionary<long, Button> _commentDislikeButtons = [];

    private sealed record PendingCommentDeletion(Border Visual, UIElement? OriginalContent);

    private (string Site, string MangaId)? TryGetActiveSeriesCommentTarget()
    {
        if (_activeSeriesDetails is null || string.IsNullOrWhiteSpace(_activeSeriesDetails.Id))
        {
            return null;
        }

        var site = string.IsNullOrWhiteSpace(_activeSeriesSite)
            ? _activeSeriesDetails.Source
            : _activeSeriesSite;
        site = NormalizeSiteTag(site);
        if (string.IsNullOrWhiteSpace(site))
        {
            return null;
        }

        return (site, _activeSeriesDetails.Id);
    }

    private bool MatchesActiveSeriesCommentTarget(string site, string mangaId) =>
        TryGetActiveSeriesCommentTarget() is { } current
        && string.Equals(current.Site, site, StringComparison.OrdinalIgnoreCase)
        && string.Equals(current.MangaId, mangaId, StringComparison.OrdinalIgnoreCase);

    private static bool ShouldBlockCommentInput(SupabaseApiService db)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return true;
        }

        if (!db.IsLoggedIn && !SupabaseApiService.Instance.HasRefreshableSession())
        {
            return false;
        }


        if (db.IsMuted)
        {
            if (db.IsPermanentlyMuted)
            {
                return true;
            }
            if (!db.MutedUntil.HasValue || db.MutedUntil.Value > DateTime.UtcNow)
            {
                return true;
            }
        }


        if (db.CommentsDisabled)
        {
            return true;
        }

        return false;
    }

    private void OnProfileClick(object sender, RoutedEventArgs e) => ToggleProfileView();

    private void OnAuthStateChanged(bool isLoggedIn)
    {
        if (!CanTouchUi())
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnAuthStateChanged(isLoggedIn), System.Windows.Threading.DispatcherPriority.Normal);
            return;
        }

        if (isLoggedIn && !OfflineSessionPolicy.IsLocalOnlyMode)
        {
            _ = Task.Run(async () =>
            {
                if (OfflineSessionPolicy.IsLocalOnlyMode)
                {
                    return;
                }

                await SupabaseApiService.Instance.RestoreCloudUserDataAsync().ConfigureAwait(false);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (CanTouchUi())
                    {
                        var currentRows = LoadBookmarkRows();
                        SyncInMemoryBookmarkRows(currentRows);
                        if (IsBookmarksSectionActive() && !_isWindowClosed)
                        {
                            _ = PopulateBookmarksDashboardSafeAsync(currentRows, "cloud restore");
                        }
                    }
                }, System.Windows.Threading.DispatcherPriority.Background);
            });
        }

        _ = UpdateProfileUi();
    }

    private async void OnProfileRefreshClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi())
        {
            return;
        }

        try
        {


            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                await UpdateProfileUi();
                return;
            }

            if (sender is Button refreshBtn)
            {
                var target = SmoothScroll.FindDescendant<System.Windows.Shapes.Path>(refreshBtn) as UIElement ?? refreshBtn;
                target.RenderTransformOrigin = new Point(0.5, 0.5);
                var rotate = target.RenderTransform as RotateTransform ?? new RotateTransform(0);
                target.RenderTransform = rotate;
                var currentAngle = rotate.Angle % 360;
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                if (!ShouldRunDecorativeAnimations)
                {
                    rotate.Angle = 0;
                }
                else
                {
                    rotate.Angle = 0;
                    var spin = new DoubleAnimation(currentAngle, currentAngle + 360, TimeSpan.FromMilliseconds(420))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop,
                    };
                    rotate.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
                }
            }

            await UpdateProfileUi();
        }
        catch (Exception ex)
        {
            AppLogger.Error("profile.ui", "OnProfileRefreshClick failed.", ex);
        }
    }

    private void ToggleProfileView()
    {
        var isVisible = ProfileGrid.Visibility == Visibility.Visible;
        if (!isVisible)
        {
            _ = BeginViewTransition();
            _wasInSeriesModeBeforeProfile = _activeSeriesDetails is not null
                && SeriesScrollViewer.Visibility == Visibility.Visible;


            _profileResumeSeriesCard = null;
            _profileSeriesLoadWasIncomplete = false;
            if (_wasInSeriesModeBeforeProfile && _activeSeriesDetails is not null)
            {
                var site = string.IsNullOrWhiteSpace(_activeSeriesSite)
                    ? _activeSeriesDetails.Source
                    : _activeSeriesSite;
                _profileResumeSeriesCard = new MangaCard
                {
                    Id = _activeSeriesDetails.Id ?? string.Empty,
                    Title = _activeSeriesDetails.Title ?? string.Empty,
                    ImageUrl = _activeSeriesDetails.ImageUrl,
                    Source = site ?? string.Empty,
                };

                _profileSeriesLoadWasIncomplete =
                    (SeriesLoadingOverlay is not null && SeriesLoadingOverlay.Visibility == Visibility.Visible)
                    || _activeSeriesChapters.Count == 0
                    || (_seriesLoadCts is not null && !_seriesLoadCts.IsCancellationRequested);
            }

            CancelActiveSearch();
            SetSearchModeLayout(active: false);
            HideSeriesLoadingOverlay();


            InvalidateActiveSeriesLoad(clearChapterUiState: _profileSeriesLoadWasIncomplete);
            ResetCommentsSectionTransform();
            Panel.SetZIndex(ProfileGrid, 90);


            StopHeroAutoScroll();
            _heroManualScrollTimer?.Stop();
            _heroManualScrollTimer = null;
            HideHeroRailInstant();
            DashboardGrid.Visibility = Visibility.Collapsed;
            SeriesGrid.Visibility = Visibility.Collapsed;
            SeriesScrollViewer.Visibility = Visibility.Collapsed;
            InsightsGrid.Visibility = Visibility.Collapsed;
            ProfileGrid.Visibility = Visibility.Visible;
            _ = UpdateProfileUi();
        }
        else
        {
            ProfileGrid.Visibility = Visibility.Collapsed;
            

            if (_wasInSeriesModeBeforeProfile)
            {
                if (_profileSeriesLoadWasIncomplete
                    && _profileResumeSeriesCard is not null
                    && !string.IsNullOrWhiteSpace(_profileResumeSeriesCard.Id))
                {

                    var card = _profileResumeSeriesCard;
                    _profileResumeSeriesCard = null;
                    _profileSeriesLoadWasIncomplete = false;
                    _ = OpenSeriesAsync(card);
                }
                else
                {
                    _profileResumeSeriesCard = null;
                    _profileSeriesLoadWasIncomplete = false;
                    ShowSeriesMode();


                    if (_activeSeriesDetails is not null
                        && _activeSeriesChapters.Count > 0
                        && _seriesChapterRowById.Count == 0)
                    {
                        _ = RenderSeriesChapterListAsync();
                        UpdateSeriesReadFirstButtonLabel();
                        ReadFirstButton.IsEnabled = _activeSeriesChapters.Count > 0;
                        ReadLatestButton.IsEnabled = _activeSeriesChapters.Count > 0;
                    }
                }
            }
            else
            {
                _profileResumeSeriesCard = null;
                _profileSeriesLoadWasIncomplete = false;
                switch (_dashboardSection)
                {
                    case DashboardSectionMode.Insights:
                        ShowInsightsMode();
                        break;
                    case DashboardSectionMode.Bookmarks:
                        ShowDashboardMode();
                        SetDashboardBookmarkMode(true);
                        SyncDashboardChromeForCurrentSection();
                        break;
                    case DashboardSectionMode.History:
                    case DashboardSectionMode.Downloaded:
                        ShowDashboardMode();
                        SyncDashboardChromeForCurrentSection();
                        break;
                    default:
                        ShowDashboardMode();
                        SyncDashboardChromeForCurrentSection();
                        break;
                }
            }
        }
    }

    private async Task UpdateProfileUi()
    {
        if (!CanTouchUi())
        {
            return;
        }

        var db = SupabaseApiService.Instance;

        var mediaMode = UserPreferencesService.Instance.AppMediaMode;
        var animeMode = mediaMode == Nf10.Core.Models.AppMediaMode.Anime;
        var lightNovelMode = mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel;
        IReadOnlyList<BookmarkRow> bookmarkSnapshot;
        try
        {
            bookmarkSnapshot = _bookmarkRows?.Count > 0
                ? _bookmarkRows.ToList()
                : GetBookmarkRowsForDashboard(forceReload: false);
        }
        catch
        {
            bookmarkSnapshot = [];
        }

        var insights = await Task.Run(() => ReadingAnalyticsService.Instance.BuildSummary(
            (site, mangaId) => LookupMangaMetadata(site, mangaId, bookmarkSnapshot),
            mediaMode: UserPreferencesService.Instance.AppMediaMode)).ConfigureAwait(true);
        var localHistoryChapters = await Task.Run(CountLocalReadHistoryChapters).ConfigureAwait(true);
        if (!CanTouchUi())
        {
            return;
        }

        var bookmarkCount = bookmarkSnapshot.Count;


        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ProfileUsernameText.Text = db.CurrentDisplayName ?? db.CurrentUsername ?? "Local profile";
            if (ProfileDatabaseStatusText is not null)
            {
                ProfileDatabaseStatusText.Text = LocalOnlyProfilePauseMessage;
                ProfileDatabaseStatusText.Visibility = Visibility.Visible;
            }

            SetProfileRoleBadges(isGuest: false);
            ApplyLocalReadingInsights(
                insights,
                bookmarkCount,
                cloudSync: false,
                commentsCount: null,
                joinedAt: null,
                mediaMode: mediaMode,
                localHistoryChapters: localHistoryChapters);
            return;
        }


        if (!db.IsLoggedIn && db.HasRefreshableSession())
        {
            try
            {
                await db.RefreshCurrentUserStateAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Error("profile.ui", "Failed to refresh auth state during profile UI update.", ex);
            }
        }

        if (!CanTouchUi())
        {
            return;
        }

        if (!db.IsLoggedIn && !db.HasRefreshableSession())
        {
            ProfileUsernameText.Text = "Guest User";
            if (ProfileDatabaseStatusText is not null) ProfileDatabaseStatusText.Visibility = Visibility.Collapsed;
            SetProfileRoleBadges(isGuest: true);
            ApplyLocalReadingInsights(insights, bookmarkCount, cloudSync: false, commentsCount: null, joinedAt: null, mediaMode: mediaMode, localHistoryChapters: localHistoryChapters);
            return;
        }

        ProfileUsernameText.Text = db.CurrentDisplayName ?? db.CurrentUsername ?? "Unknown";
        if (ProfileDatabaseStatusText is not null) ProfileDatabaseStatusText.Visibility = Visibility.Collapsed;
        ApplyLocalReadingInsights(insights, bookmarkCount, cloudSync: true, commentsCount: null, joinedAt: null, mediaMode: mediaMode, localHistoryChapters: localHistoryChapters);
        SetProfileRoleBadges(
            isGuest: false,
            isAdmin: db.CurrentUserIsAdmin,
            isVip: db.CurrentUserIsVip,
            isSupporter: db.CurrentUserIsSupporter,
            isVerified: db.CurrentUserIsVerified,
            isBeta: db.CurrentUserIsBetaTester,
            isMember: true);

        try
        {
            if (string.IsNullOrEmpty(db.CurrentUserId))
                return;

            var profile = await db.GetPublicProfileAsync(db.CurrentUserId);
            if (!CanTouchUi())
            {
                return;
            }

            if (profile != null)
            {
                ProfileUsernameText.Text = string.IsNullOrWhiteSpace(profile.DisplayName)
                    ? db.CurrentDisplayName ?? db.CurrentUsername ?? "Unknown"
                    : profile.DisplayName;

                var chapters = animeMode
                    ? Math.Max(insights.TotalChapters, insights.ChapterCount)
                    : lightNovelMode
                        ? Math.Max(insights.TotalChapters, Math.Max(insights.ChapterCount, localHistoryChapters))
                        : Math.Max(profile.ChaptersReadCount, Math.Max(insights.TotalChapters, Math.Max(insights.ChapterCount, localHistoryChapters)));
                if (ProfileChaptersReadText is not null)
                    ProfileChaptersReadText.Text = chapters > 0 ? chapters.ToString("N0") : "0";

                var hours = lightNovelMode
                    ? insights.LifetimeHours
                    : Math.Max(insights.LifetimeHours, profile.TotalAppRuntimeSeconds / 3600.0);
                if (ProfileTimeSpentText is not null)
                {
                    if (hours >= 1)
                        ProfileTimeSpentText.Text = $"{hours:F1}h";
                    else if (hours > 0.001)
                        ProfileTimeSpentText.Text = $"{(hours * 60):F0}m";
                    else
                        ProfileTimeSpentText.Text = "0m";
                }

                var streak = Math.Max(0, insights.CurrentStreakDays);
                if (ProfileStreakText is not null)
                {
                    ProfileStreakText.Text = streak.ToString("N0");
                    ProfileStreakText.Foreground = StreakPresentation.AccentBrush(Math.Max(1, streak));
                }

                var activeDays = Math.Max(0, insights.ActiveDaysLast30);
                if (ProfileActiveSeriesText is not null)
                    ProfileActiveSeriesText.Text = activeDays.ToString("N0");

                if (ProfileCommentsCountText is not null)
                    ProfileCommentsCountText.Text = profile.CommentsCount.ToString("N0");

                if (ProfileBookmarksCountText is not null)
                    ProfileBookmarksCountText.Text = bookmarkCount.ToString("N0");

                if (profile.CreatedAt != DateTime.MinValue && ProfileJoinedFooterText is not null)
                    ProfileJoinedFooterText.Text = animeMode
                        ? $"Watcher since {profile.CreatedAt.ToLocalTime():MMM yyyy} · Cloud sync on"
                        : $"Reader since {profile.CreatedAt.ToLocalTime():MMM yyyy} · Cloud sync on";

                SetProfileRoleBadges(
                    isGuest: false,
                    isAdmin: db.CurrentUserIsAdmin || profile.IsAdmin,
                    isVip: db.CurrentUserIsVip || profile.IsVip,
                    isSupporter: db.CurrentUserIsSupporter || profile.IsSupporter,
                    isVerified: db.CurrentUserIsVerified || profile.IsVerified,
                    isBeta: db.CurrentUserIsBetaTester || profile.IsBetaTester,
                    isMember: profile.IsMember || true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("profile.ui", "Failed to enrich profile UI with cloud data (still showing basic logged-in state)", ex);
        }
    }

    private void ApplyLocalReadingInsights(
        ReadingAnalyticsService.ReadingInsightsSummary insights,
        int bookmarkCount,
        bool cloudSync,
        int? commentsCount,
        DateTime? joinedAt,
        Nf10.Core.Models.AppMediaMode mediaMode = Nf10.Core.Models.AppMediaMode.Manga,
        int localHistoryChapters = 0)
    {
        var animeMode = mediaMode == Nf10.Core.Models.AppMediaMode.Anime;
        var lightNovelMode = mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel;
        try
        {
            if (ProfileStatsHeadingText is not null)
                ProfileStatsHeadingText.Text = animeMode ? "Your Watching Stats" : lightNovelMode ? "Your Light Novel Stats" : "Your Reading Stats";
            if (ProfileChaptersLabelText is not null)
                ProfileChaptersLabelText.Text = animeMode ? "Episodes" : "Chapters";
            if (ProfileChaptersSubText is not null)
                ProfileChaptersSubText.Text = animeMode ? "watched · all time" : lightNovelMode ? "light novels · all time" : "all time";
            if (ProfileTimeLabelText is not null)
                ProfileTimeLabelText.Text = animeMode ? "Time watching" : "Time reading";
            if (ProfileTopSeriesHeadingText is not null)
                ProfileTopSeriesHeadingText.Text = animeMode ? "Top anime" : lightNovelMode ? "Top light novels" : "Top series";
        }
        catch { }

        if (ProfileChaptersReadText is not null)
        {
            var chapters = insights.TotalChapters > 0 ? insights.TotalChapters : Math.Max(insights.ChapterCount, localHistoryChapters);
            ProfileChaptersReadText.Text = chapters > 0 ? chapters.ToString("N0") : "0";
        }

        if (ProfileTimeSpentText is not null)
        {
            if (insights.LifetimeHours >= 1)
                ProfileTimeSpentText.Text = $"{insights.LifetimeHours:F1}h";
            else if (insights.LifetimeHours > 0.001)
                ProfileTimeSpentText.Text = $"{(insights.LifetimeHours * 60):F0}m";
            else
                ProfileTimeSpentText.Text = "0m";
        }

        if (ProfileTimeSpentSubText is not null)
        {
            ProfileTimeSpentSubText.Text = insights.WeeklyTotalHours > 0.01
                ? $"{insights.WeeklyTotalHours:F1}h this week"
                : (animeMode ? "anime sessions" : lightNovelMode ? "light novel sessions" : "tracked sessions");
        }

        var streakDays = Math.Max(0, insights.CurrentStreakDays);
        if (ProfileStreakText is not null)
        {
            ProfileStreakText.Text = streakDays.ToString("N0");

            ProfileStreakText.Foreground = StreakPresentation.AccentBrush(Math.Max(1, streakDays));
            try
            {
                ProfileStreakText.Effect = new DropShadowEffect
                {
                    Color = StreakPresentation.Resolve(Math.Max(1, streakDays)).Glow,
                    BlurRadius = streakDays >= 7 ? 16 : 10,
                    ShadowDepth = 0,
                    Opacity = streakDays >= 14 ? 0.75 : 0.45,
                };
            }
            catch
            {
                ProfileStreakText.Effect = null;
            }
        }

        if (ProfileStreakSubText is not null)
        {
            var tier = StreakPresentation.Resolve(Math.Max(1, streakDays));
            ProfileStreakSubText.Text = insights.LongestStreakDays > 0
                ? $"{tier.Name} · best {insights.LongestStreakDays}d"
                : tier.Name;

            ProfileStreakSubText.ClearValue(TextBlock.ForegroundProperty);
            ProfileStreakSubText.Opacity = 1.0;
        }

        if (ProfileActiveSeriesText is not null)
            ProfileActiveSeriesText.Text = insights.ActiveDaysLast30.ToString("N0");

        if (ProfileFavoriteSourceText is not null)
        {
            var src = insights.PreferredSource;
            var favorite = string.IsNullOrWhiteSpace(src) || IsEmptyStat(src)
                ? "-"
                : ReadingAnalyticsService.HumanizeId(src);
            ProfileFavoriteSourceText.Text = favorite;
            ProfileFavoriteSourceText.ToolTip = favorite;
        }

        if (ProfilePeakTimeText is not null)
        {
            var peak = insights.PeakHourLabel;
            var peakLabel = string.IsNullOrWhiteSpace(peak) || IsEmptyStat(peak)
                ? "-"
                : peak;
            ProfilePeakTimeText.Text = peakLabel;
            ProfilePeakTimeText.ToolTip = peakLabel;
        }

        if (ProfilePeakDayText is not null)
        {
            var day = insights.PeakDayLabel;
            ProfilePeakDayText.Text = string.IsNullOrWhiteSpace(day) || IsEmptyStat(day)
                ? "peak day -"
                : $"usually {day}s";
        }

        if (ProfileCommentsCountText is not null)
            ProfileCommentsCountText.Text = commentsCount.HasValue ? commentsCount.Value.ToString("N0") : "0";

        if (ProfileBookmarksCountText is not null)
            ProfileBookmarksCountText.Text = bookmarkCount.ToString("N0");

        if (ProfileBookmarksSyncText is not null)
            ProfileBookmarksSyncText.Text = cloudSync ? "cloud sync on" : "local only";

        if (ProfileJoinedFooterText is not null)
        {
            if (joinedAt is { } j && j != DateTime.MinValue)
                ProfileJoinedFooterText.Text = (animeMode ? "Watcher since " : "Reader since ")
                    + $"{j.ToLocalTime():MMM yyyy}"
                    + (cloudSync ? " · Cloud sync on" : " · Local");
            else
                ProfileJoinedFooterText.Text = cloudSync ? "Cloud sync on" : "Local profile";
        }

        if (ProfileVibeLineText is not null)
            ProfileVibeLineText.Text = BuildProfileVibeLine(insights, mediaMode);

        PopulateProfileTopSeries(insights, mediaMode);
    }

    private int CountLocalReadHistoryChapters()
    {
        try
        {
            return CountHistoryChaptersForMode(LoadReadHistory(), UserPreferencesService.Instance.AppMediaMode);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Shared history file. Each mode counts only its own sites, including anime.
    /// </summary>
    internal static int CountHistoryChaptersForMode(
        IReadOnlyDictionary<string, HashSet<string>>? history,
        Nf10.Core.Models.AppMediaMode mode)
    {
        if (history is null || history.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var pair in history)
        {
            if (!TryParseHistoryKey(pair.Key, out var site, out _))
            {
                continue;
            }

            if (!SiteNameHelper.SiteBelongsToMode(NormalizeSiteTag(site), mode))
            {
                continue;
            }

            if (pair.Value != null)
            {
                total += pair.Value.Count;
            }
        }

        return total;
    }

    private static bool IsEmptyStat(string? value) =>
        value is "—" or "\u2014" or "-" or "N/A" or "n/a";

    private static string BuildProfileVibeLine(
        ReadingAnalyticsService.ReadingInsightsSummary insights,
        Nf10.Core.Models.AppMediaMode mediaMode)
    {
        var animeMode = mediaMode == Nf10.Core.Models.AppMediaMode.Anime;
        var lightNovelMode = mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel;
        var parts = new List<string>();
        if (insights.CurrentStreakDays >= 2)
            parts.Add($"On a {insights.CurrentStreakDays}-day streak");
        else if (insights.CurrentStreakDays == 1)
            parts.Add(animeMode ? "Watched today" : "Read today");

        if (!string.IsNullOrWhiteSpace(insights.PeakHourLabel) && insights.PeakHourLabel is not "N/A")
        {
            var h = insights.PeakHourLabel;
            if (h.StartsWith("22") || h.StartsWith("23") || h.StartsWith("00") || h.StartsWith("01") || h.StartsWith("02") || h.StartsWith("03"))
                parts.Add("night owl");
            else if (h.StartsWith("05") || h.StartsWith("06") || h.StartsWith("07") || h.StartsWith("08") || h.StartsWith("09"))
                parts.Add("early bird");
        }

        if (!string.IsNullOrWhiteSpace(insights.PreferredSource) && !IsEmptyStat(insights.PreferredSource))
        {
            parts.Add($"mostly {ReadingAnalyticsService.HumanizeId(insights.PreferredSource)}");
        }

        if (parts.Count == 0)
        {
            return animeMode
                ? "Start a few sessions and your watching personality shows up here."
                : lightNovelMode
                    ? "Start a few light novel sessions and your reading personality shows up here."
                    : "Start a few sessions and your reading personality shows up here.";
        }

        return string.Join(" · ", parts);
    }

    private void PopulateProfileTopSeries(
        ReadingAnalyticsService.ReadingInsightsSummary insights,
        Nf10.Core.Models.AppMediaMode mediaMode)
    {
        var animeMode = mediaMode == Nf10.Core.Models.AppMediaMode.Anime;
        var lightNovelMode = mediaMode == Nf10.Core.Models.AppMediaMode.LightNovel;
        if (ProfileTopSeriesPanel is null)
        {
            return;
        }


        ProfileTopSeriesPanel.Children.Clear();
        var top = insights.TopManga?.Take(3).ToList() ?? [];
        if (top.Count == 0)
        {
            var empty = animeMode
                ? "Start a few episodes to unlock your top anime."
                : lightNovelMode
                    ? "Start a few chapters to unlock your top light novels."
                    : "Start a few chapters to unlock your top series.";
            if (ProfileTopSeriesEmptyText is not null)
            {
                ProfileTopSeriesEmptyText.Text = empty;
                ProfileTopSeriesEmptyText.Visibility = Visibility.Visible;
                ProfileTopSeriesPanel.Children.Add(ProfileTopSeriesEmptyText);
            }
            else
            {
                ProfileTopSeriesPanel.Children.Add(new TextBlock
                {
                    Text = empty,
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                if (ProfileTopSeriesPanel.Children[^1] is TextBlock tb)
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            }

            return;
        }

        if (ProfileTopSeriesEmptyText is not null)
            ProfileTopSeriesEmptyText.Visibility = Visibility.Collapsed;

        foreach (var entry in top)
        {
            var (metaTitle, metaCover) = LookupMangaMetadata(entry.Site, entry.MangaId);
            var coverUrl = !string.IsNullOrWhiteSpace(entry.CoverUrl) ? entry.CoverUrl : metaCover;
            var displayTitle = !string.IsNullOrWhiteSpace(entry.Title) ? entry.Title : (!string.IsNullOrWhiteSpace(metaTitle) ? metaTitle : "Unknown series");

            var card = new Border
            {
                Width = 220,
                Height = 88,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 12, 10),
                Padding = new Thickness(10),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
            };
            card.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");
            card.BorderThickness = new Thickness(0);

            var site = entry.Site;
            var mangaId = entry.MangaId;
            var cardHost = new Button
            {
                Content = card,
                Template = DashboardCardFactory.SharedFlatCardButtonTemplate,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Cursor = Cursors.Hand,
            };
            AutomationProperties.SetName(cardHost, $"Open {displayTitle}");
            AutomationProperties.SetHelpText(cardHost, "Open series details");
            cardHost.Click += async (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(site) && !string.IsNullOrWhiteSpace(mangaId))
                {
                    ProfileGrid.Visibility = Visibility.Collapsed;
                    await OpenSeriesAsync(new MangaCard { Source = site, Id = mangaId, Title = displayTitle });
                }
            };
            CardFocusRing.Attach(cardHost);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var coverBorder = new Border
            {
                Width = 48,
                Height = 68,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center,
            };
            coverBorder.SetResourceReference(Border.BackgroundProperty, "ThemeSurface151515Brush");

            var coverImage = new Image
            {
                Stretch = Stretch.UniformToFill,
            };
            coverBorder.Child = coverImage;

            if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                ScheduleCoverBitmapLoad(
                    normalizedImageUrl: coverUrl,
                    targetImage: coverImage,
                    decodePixelWidth: 120,
                    host: grid,
                    missingCoverFontSize: 10,
                    loadToken: CancellationToken.None);
            }

            Grid.SetColumn(coverBorder, 0);
            grid.Children.Add(coverBorder);

            var meta = new StackPanel
            {
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var title = new TextBlock
            {
                Text = displayTitle,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 120,
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
            var sub = new TextBlock
            {
                Text = entry.ChaptersRead > 0
                    ? $"{entry.ChaptersRead} ch · {entry.TotalHours:F1}h"
                    : $"{entry.TotalHours:F1}h",
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
            meta.Children.Add(title);
            meta.Children.Add(sub);
            Grid.SetColumn(meta, 1);
            grid.Children.Add(meta);

            card.Child = grid;
            ProfileTopSeriesPanel.Children.Add(cardHost);
        }
    }

    private void SetProfileRoleBadges(
        bool isGuest,
        bool isAdmin = false,
        bool isVip = false,
        bool isSupporter = false,
        bool isVerified = false,
        bool isBeta = false,
        bool isMember = false)
    {
        if (ProfileRoleBadgesPanel is null)
        {
            return;
        }

        ProfileRoleBadgesPanel.Children.Clear();

        void Add(string label, string bgKey, string fgKey)
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 4),
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.SetResourceReference(Border.BackgroundProperty, bgKey);
            var tb = new TextBlock
            {
                Text = label,
                FontSize = 10,
                FontWeight = FontWeights.ExtraBold,
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            badge.Child = tb;
            ProfileRoleBadgesPanel.Children.Add(badge);
        }

        if (isGuest)
        {
            Add("GUEST", "ThemeRoleGuestBrush", "ThemeRoleOnAccentBrush");
            return;
        }

        if (isAdmin)
            Add("ADMIN", "ThemeRoleAdminBrush", "ThemeRoleOnAccentBrush");
        if (isVip)
            Add("VIP", "ThemeRoleVipBrush", "ThemeRoleOnAccentBrush");
        if (isSupporter)
            Add("SUPPORTER", "ThemeRoleSupporterBrush", "ThemeRoleOnGoldBrush");
        if (isVerified)
            Add("VERIFIED", "ThemeRoleVerifiedBrush", "ThemeRoleOnAccentBrush");
        if (isBeta)
            Add("BETA", "ThemeRoleBetaBrush", "ThemeRoleOnAccentBrush");


        if (!isAdmin && !isVip && !isSupporter && !isVerified && !isBeta && isMember)
            Add("MEMBER", "ThemeRoleMemberBrush", "ThemeRoleOnAccentBrush");
    }


    private void ApplyCommunityAvailabilityState(bool localOnlyMode)
    {
        var reactionPauseTip = "Community reactions are paused while Local-only mode is enabled.";
        foreach (var button in new[] { ReactionLikeButton, ReactionDislikeButton, ReactionFireButton })
        {
            if (button is null)
            {
                continue;
            }

            button.IsEnabled = !localOnlyMode;
            button.ToolTip = localOnlyMode ? reactionPauseTip : null;
        }

        if (SeriesReactionsPanel is not null)
        {
            SeriesReactionsPanel.Opacity = localOnlyMode ? 0.56 : 1.0;
            ToolTipService.SetToolTip(SeriesReactionsPanel, localOnlyMode ? reactionPauseTip : null);
        }

        if (!localOnlyMode)
        {
            return;
        }

        if (MutedNotificationPanel is not null && MutedNotificationText is not null)
        {
            MutedNotificationPanel.Visibility = Visibility.Visible;
            MutedNotificationText.Text = LocalOnlyCommunityPauseMessage;
        }

        if (CommentInputGrid is not null)
        {
            CommentInputGrid.Visibility = Visibility.Collapsed;
        }

        CommentsListPanel?.Children.Clear();
        ClearPendingCommentReference();
        if (CommentsEmptyPanel is not null)
        {
            CommentsEmptyPanel.Visibility = Visibility.Collapsed;
        }
    }


    private void OnLocalOnlyModeChanged(bool enabled)
    {
        if (_isWindowClosed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                _ = Dispatcher.BeginInvoke(
                    () => OnLocalOnlyModeChanged(enabled),
                    DispatcherPriority.Background);
            }
            catch
            {


            }

            return;
        }

        if (!CanTouchUi())
        {
            return;
        }

        ApplyCommunityAvailabilityState(enabled);

        if (ProfileGrid.Visibility == Visibility.Visible)
        {
            _ = UpdateProfileUi();
        }

        if (TryGetActiveSeriesCommentTarget() is null)
        {
            return;
        }

        if (enabled)
        {


            _ = LoadAndRenderCommentsAsync();
            return;
        }


        _ = LoadAndRenderCommentsAsync();
        _ = RefreshReactionCountsAsync();
    }

    private async void OnReactionClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi() || sender is not Button btn || btn.Tag is not string reactionType)
        {
            return;
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            StatusTextBlock.Text = "Community reactions are paused while Local-only mode is enabled.";
            return;
        }

        var target = TryGetActiveSeriesCommentTarget();
        if (target is null)
        {
            return;
        }

        var db = SupabaseApiService.Instance;
        if (!db.IsLoggedIn && !SupabaseApiService.Instance.HasRefreshableSession())
        {
            StatusTextBlock.Text = "Sign in to react to series.";
            return;
        }

        var (site, mangaId) = target.Value;
        var originalReactions = new HashSet<string>(_activeSeriesUserReactions, StringComparer.OrdinalIgnoreCase);
        var optimisticReactions = new HashSet<string>(originalReactions, StringComparer.OrdinalIgnoreCase);
        var originalCounts = SnapshotReactionCounts();
        var optimisticCounts = new Dictionary<string, int>(originalCounts, StringComparer.OrdinalIgnoreCase);
        var adding = optimisticReactions.Add(reactionType);
        if (!adding)
        {
            optimisticReactions.Remove(reactionType);
        }
        optimisticCounts[reactionType] = Math.Max(
            0,
            optimisticCounts.GetValueOrDefault(reactionType) + (adding ? 1 : -1));
        ApplyReactionSnapshot(optimisticCounts, optimisticReactions);
        AnimateReactionConfirmation(btn);
        btn.IsEnabled = false;
        try
        {
            var saved = await db.ToggleReactionAsync(site, mangaId, reactionType);
            if (!CanTouchUi() || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }

            if (!saved)
            {
                ApplyReactionSnapshot(originalCounts, originalReactions);
                StatusTextBlock.Text = "Could not save reaction. Please try again.";
                return;
            }

            _ = RefreshReactionCountsAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("reactions", "Reaction toggle failed.", ex);
            if (CanTouchUi() && MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                ApplyReactionSnapshot(originalCounts, originalReactions);
                StatusTextBlock.Text = "Could not save reaction. Please try again.";
            }
        }
        finally
        {
            if (CanTouchUi())
            {
                btn.IsEnabled = true;
            }
        }
    }

    private async void OnPostCommentClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi())
        {
            return;
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            StatusTextBlock.Text = "Comments are paused while Local-only mode is enabled.";
            return;
        }

        var target = TryGetActiveSeriesCommentTarget();
        if (target is null)
        {
            return;
        }

        var db = SupabaseApiService.Instance;
        if (!db.IsLoggedIn && !SupabaseApiService.Instance.HasRefreshableSession())
        {
            StatusTextBlock.Text = "You must be logged in to post comments.";
            return;
        }

        if (ShouldBlockCommentInput(db))
        {
            if (db.CommentsDisabled)
            {
                StatusTextBlock.Text = "Commenting is disabled due to multiple warnings.";
            }
            else
            {
                StatusTextBlock.Text = "You are muted and cannot post comments.";
            }
            return;
        }

        if (CommentInputBox is null || CommentPostButton is null)
        {
            return;
        }

        var text = CommentInputBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusTextBlock.Text = "Comment cannot be empty.";
            return;
        }


        var localPolicy = CommentContentPolicy.Validate(text);
        if (!localPolicy.Ok && !CommentContentPolicy.TriggersServerWarning(localPolicy.Code))
        {
            StatusTextBlock.Text = localPolicy.Message ?? "Comment blocked.";
            return;
        }

        var (site, mangaId) = target.Value;
        CommentRateLimitMessage.Visibility = Visibility.Collapsed;
        ShowPendingComment(site, mangaId, text);
        CommentPostButton.IsEnabled = false;
        try
        {
            var result = await db.AddCommentDetailedAsync(site, mangaId, text);
            if (!CanTouchUi() || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }

            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                ApplyCommunityAvailabilityState(localOnlyMode: true);
                StatusTextBlock.Text = "Comments are paused while Local-only mode is enabled.";
                return;
            }

            if (result.Success)
            {
                if (string.Equals(CommentInputBox.Text?.Trim(), text, StringComparison.Ordinal))
                {
                    CommentInputBox.Clear();
                }
                StatusTextBlock.Text = string.Empty;
                MarkPendingCommentPosted(site, mangaId);
                await RefreshCommentsAfterPostAsync(site, mangaId, result.CommentId);
                return;
            }

            RemovePendingComment(site, mangaId);
            var message = BuildCommentFailureMessage(result, db);
            if (string.Equals(result.ErrorCode, "rate_limited", StringComparison.OrdinalIgnoreCase))
            {
                CommentRateLimitMessage.Text = message;
                CommentRateLimitMessage.Visibility = Visibility.Visible;
                return;
            }

            StatusTextBlock.Text = message;
            Nf10.Desktop.Controls.DarkMessageBox.Show(
                this,
                result.WarningIssued ? "Comment blocked — warning issued" : "Comment blocked",
                message,
                "OK");


            try { await LoadAndRenderCommentsAsync(); } catch { }
        }
        catch (Exception ex)
        {
            RemovePendingComment(site, mangaId);
            if (OfflineSessionPolicy.IsLocalOnlyMode || ex is LocalOnlyModeException)
            {
                ApplyCommunityAvailabilityState(localOnlyMode: true);
                StatusTextBlock.Text = "Comments are paused while Local-only mode is enabled.";
                return;
            }

            AppLogger.Error("comments", "Post comment failed.", ex);
            if (CanTouchUi())
            {
                StatusTextBlock.Text = $"Comment failed: {UiCopy.SanitizeDetail(ex.Message)}";
                Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Comment Error", $"An error occurred: {ex.Message}", "OK");
            }
        }
        finally
        {
            if (CanTouchUi() && CommentPostButton is not null)
            {
                CommentPostButton.IsEnabled = true;
            }
        }
    }

    private void OnCommentInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (CommentRateLimitMessage is not null)
        {
            CommentRateLimitMessage.Visibility = Visibility.Collapsed;
            CommentRateLimitMessage.Text = string.Empty;
        }
    }

    private static string BuildCommentFailureMessage(
        SupabaseApiService.CommentPostResult result,
        SupabaseApiService db)
    {
        if (string.Equals(result.ErrorCode, "rate_limited", StringComparison.OrdinalIgnoreCase))
        {
            return "You're posting comments too quickly. Wait a bit, then try again.";
        }

        var baseMsg = result.ErrorMessage?.Trim();
        if (string.IsNullOrWhiteSpace(baseMsg))
        {
            if (db.CommentsDisabled)
            {
                baseMsg = "Failed to post comment. Commenting is disabled.";
            }
            else if (db.IsMuted)
            {
                baseMsg = "Failed to post comment. You may be muted.";
            }
            else
            {
                baseMsg = "Failed to post comment.";
            }
        }

        if (result.WarningIssued)
        {
            var count = result.WarningCount ?? db.WarningCount;
            var warnLine = $"A warning was issued ({count}/3). Each warning expires after 7 days.";
            if (result.CommentsDisabledAfter || count >= 3)
            {
                warnLine += " Commenting has been disabled until warnings expire.";
            }

            return $"{baseMsg}\n\n{warnLine}";
        }

        if (string.Equals(result.ErrorCode, "comment_policy_violation", StringComparison.OrdinalIgnoreCase)
            || CommentContentPolicy.TriggersServerWarning(result.PolicyCode))
        {
            var count = result.WarningCount ?? db.WarningCount;
            if (count > 0)
            {
                return $"{baseMsg}\n\nActive warnings: {count}/3. (Each warning expires after 7 days.)";
            }
        }

        return baseMsg;
    }

    private async Task RefreshCommentsAfterPostAsync(string site, string mangaId, long? commentId)
    {
        if (!CanTouchUi() || !MatchesActiveSeriesCommentTarget(site, mangaId))
        {
            return;
        }

        try
        {
            await LoadAndRenderCommentsAsync(commentId, refreshUserState: false, expectedCommentId: commentId);
            if (CanTouchUi() && PendingCommentMatches(site, mangaId))
            {
                StatusTextBlock.Text = "Comment posted, but the comments could not be refreshed.";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("comments", "Failed to refresh comments after posting.", ex);
            if (CanTouchUi() && PendingCommentMatches(site, mangaId))
            {
                StatusTextBlock.Text = "Comment posted, but the comments could not be refreshed.";
            }
        }
    }

    private void ShowPendingComment(string site, string mangaId, string text)
    {
        if (CommentsListPanel is null || CommentsEmptyPanel is null)
        {
            return;
        }

        if (_pendingCommentVisual is not null)
        {
            CommentsListPanel.Children.Remove(_pendingCommentVisual);
            ClearPendingCommentReference();
        }
        var pending = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 8),
        };
        pending.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");
        pending.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

        var grid = new Grid();
        var accentRail = new Border
        {
            Width = 3,
            Margin = new Thickness(0, 5, 0, 5),
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsHitTestVisible = false,
            Opacity = 0,
        };
        accentRail.SetResourceReference(Border.BackgroundProperty, "ThemeAccentBrush");
        grid.Children.Add(accentRail);

        var content = new StackPanel();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var author = new TextBlock
        {
            Text = SupabaseApiService.Instance.CurrentDisplayName
                ?? SupabaseApiService.Instance.CurrentUsername
                ?? "You",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        author.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        header.Children.Add(author);

        var status = new TextBlock
        {
            Text = "Posting…",
            FontSize = 11,
            Margin = new Thickness(8, 1, 0, 0),
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        header.Children.Add(status);
        content.Children.Add(header);

        var body = new TextBlock
        {
            Text = SanitizeCommentForDisplay(text),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        content.Children.Add(body);
        grid.Children.Add(content);
        pending.Child = grid;

        _pendingCommentVisual = pending;
        _pendingCommentStatusText = status;
        _pendingCommentTarget = (site, mangaId);
        CommentsEmptyPanel.Visibility = Visibility.Collapsed;
        CommentsListPanel.Children.Insert(0, pending);
        AnimatePostedComment(pending, accentRail);
    }

    private void MarkPendingCommentPosted(string site, string mangaId)
    {
        if (PendingCommentMatches(site, mangaId) && _pendingCommentStatusText is not null)
        {
            _pendingCommentStatusText.Text = "Posted";
        }
    }

    private void RemovePendingComment(string site, string mangaId, bool animate = true)
    {
        if (!PendingCommentMatches(site, mangaId) || _pendingCommentVisual is not { } pending)
        {
            return;
        }

        _pendingCommentVisual = null;
        _pendingCommentStatusText = null;
        _pendingCommentTarget = null;
        if (!animate || !ShouldRunDecorativeAnimations)
        {
            CommentsListPanel?.Children.Remove(pending);
            return;
        }

        var fadeOut = new DoubleAnimation(pending.Opacity, 0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        fadeOut.Completed += (_, _) => CommentsListPanel?.Children.Remove(pending);
        pending.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    private bool PendingCommentMatches(string site, string mangaId) =>
        _pendingCommentTarget is { } pending
        && string.Equals(pending.Site, site, StringComparison.OrdinalIgnoreCase)
        && string.Equals(pending.MangaId, mangaId, StringComparison.OrdinalIgnoreCase);

    private void ClearPendingCommentReference()
    {
        _pendingCommentVisual = null;
        _pendingCommentStatusText = null;
        _pendingCommentTarget = null;
    }

    private bool SourceCommentsNeedRefresh(SupabaseApiService db)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return false;
        if (!db.IsLoggedIn && !db.HasRefreshableSession())
            return false;
        return _sourceCommentsFetchedAt is not DateTime fetched
            || fetched.ToUniversalTime() <= DateTime.UtcNow.AddDays(-1);
    }

    private async void OnLoadMoreSourceCommentsClick(object sender, RoutedEventArgs e)
    {
        if (_sourceCommentsLoadMoreBusy)
            return;
        var target = TryGetActiveSeriesCommentTarget();
        if (target is null || !_sourceCommentsHasMore)
            return;
        var (site, mangaId) = target.Value;
        _sourceCommentsLoadMoreBusy = true;
        SetLoadMoreCommentsBusy(true);
        try
        {
            await RefreshSourceCommentsAsync(site, mangaId, Volatile.Read(ref _commentsLoadVersion), _sourceCommentsNextOffset);
        }
        finally
        {
            _sourceCommentsLoadMoreBusy = false;
            SetLoadMoreCommentsBusy(false);
        }
    }

    private async Task RefreshSourceCommentsAsync(string site, string mangaId, int loadVersion, int offset)
    {
        var syncVersion = Interlocked.Increment(ref _sourceCommentSyncVersion);
        try
        {
            var page = await PythonScraperService.SharedInstance.GetSeriesCommentsAsync(site, mangaId, offset);
            if (page is null
                || syncVersion != Volatile.Read(ref _sourceCommentSyncVersion)
                || loadVersion != Volatile.Read(ref _commentsLoadVersion)
                || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }

            if (page.Supported && page.Comments.Count > 0)
            {
                var append = offset > 0;
                var parentCount = page.Comments.Count(item => string.IsNullOrWhiteSpace(item.ParentKey));
                await LoadAndRenderCommentsAsync(
                    refreshUserState: false,
                    refreshSource: false,
                    seededComments: BuildSourcePreviewComments(page),
                    seededHasMore: page.HasMore,
                    seededNextOffset: offset + parentCount,
                    appendSeeded: append,
                    advanceLoadVersion: false);
                if (syncVersion != Volatile.Read(ref _sourceCommentSyncVersion)
                    || loadVersion != Volatile.Read(ref _commentsLoadVersion)
                    || !MatchesActiveSeriesCommentTarget(site, mangaId))
                {
                    return;
                }
            }

            var saved = await SupabaseApiService.Instance.SyncSourceCommentsAsync(
                site,
                mangaId,
                page,
                replace: offset == 0 && page.Supported,
                offset);
            if (!saved
                || syncVersion != Volatile.Read(ref _sourceCommentSyncVersion)
                || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }

            await LoadAndRenderCommentsAsync(refreshSource: false, refreshUserState: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("comments", $"Source comments were not saved: {ex.Message}");
        }
    }

    private void ApplyCommentComposerState(SupabaseApiService db)
    {
        if (MutedNotificationPanel is null || MutedNotificationText is null || CommentInputGrid is null)
            return;

        var blocked = ShouldBlockCommentInput(db);
        if (blocked)
        {
            MutedNotificationPanel.Visibility = Visibility.Visible;
            if (db.CommentsDisabled)
            {
                MutedNotificationText.Text = db.WarningCount > 0
                    ? $"Commenting has been disabled due to {db.WarningCount} active administrator warning(s). Warnings expire after 7 days."
                    : "Commenting has been disabled by an administrator.";
            }
            else if (db.IsMuted && db.MutedUntil.HasValue)
            {
                var remaining = db.MutedUntil.Value - DateTime.UtcNow;
                if (remaining.TotalDays >= 1)
                    MutedNotificationText.Text = $"You are currently muted. Your mute expires in {remaining.Days} day(s).";
                else if (remaining.TotalHours >= 1)
                    MutedNotificationText.Text = $"You are currently muted. Your mute expires in {Math.Max(0, (int)remaining.TotalHours)} hour(s).";
                else
                    MutedNotificationText.Text = $"You are currently muted. Your mute expires in {Math.Max(0, (int)Math.Ceiling(remaining.TotalMinutes))} minute(s).";
            }
            else if (db.IsMuted)
            {
                MutedNotificationText.Text = "You are permanently muted by an administrator.";
            }
            else
            {
                MutedNotificationText.Text = "Commenting is currently unavailable.";
            }

            CommentInputGrid.Visibility = Visibility.Collapsed;
            return;
        }

        if (db.WarningCount > 0)
        {
            MutedNotificationPanel.Visibility = Visibility.Visible;
            MutedNotificationText.Text =
                $"Warning: {db.WarningCount}/3 active. Each expires after 7 days. " +
                "Links, invites, HTML, NSFW, and racist/hateful language are blocked — posting them issues a warning automatically.";
        }
        else
        {
            MutedNotificationPanel.Visibility = Visibility.Collapsed;
        }

        CommentInputGrid.Visibility = (db.IsLoggedIn || SupabaseApiService.Instance.HasRefreshableSession())
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static int DisplayedLikeCount(SupabaseApiService.SeriesComment comment)
    {
        var hidden = Math.Max(0, comment.LikeCount);
        var source = comment.IsSourceComment ? Math.Max(0, comment.SourceLikeCount) : 0;
        var total = hidden + source;
        return total > 1_000_000 ? 1_000_000 : total;
    }

    private static List<SupabaseApiService.SeriesComment> BuildSourcePreviewComments(PythonScraperService.SourceCommentPage page)
    {
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        var next = -1L;
        foreach (var item in page.Comments)
        {
            if (string.IsNullOrWhiteSpace(item.Key) || !ids.TryAdd(item.Key, next))
                continue;
            next--;
        }

        var comments = new List<SupabaseApiService.SeriesComment>();
        foreach (var item in page.Comments)
        {
            if (!ids.TryGetValue(item.Key, out var id))
                continue;
            long? parentId = null;
            if (!string.IsNullOrWhiteSpace(item.ParentKey) && ids.TryGetValue(item.ParentKey, out var parsedParent))
                parentId = parsedParent;
            comments.Add(new SupabaseApiService.SeriesComment
            {
                Id = id,
                ParentCommentId = parentId,
                Text = item.Text,
                DisplayName = string.IsNullOrWhiteSpace(item.Author) ? "Reader" : item.Author,
                CreatedAt = DateTime.UtcNow,
                IsSourceComment = true,
                SourceLikeCount = Math.Max(0, item.Likes),
            });
        }
        return comments;
    }

    private async Task ApplyCommentVotesAsync(
        List<SupabaseApiService.SeriesComment> comments,
        int loadVersion,
        string site,
        string mangaId)
    {
        try
        {
            var votes = await SupabaseApiService.Instance.GetCommentVotesAsync(
                comments.Where(comment => comment.Id > 0).Select(comment => comment.Id).ToList());
            await Dispatcher.InvokeAsync(() =>
            {
                if (loadVersion != Volatile.Read(ref _commentsLoadVersion) || !MatchesActiveSeriesCommentTarget(site, mangaId))
                    return;
                foreach (var comment in comments)
                {
                    if (!votes.TryGetValue(comment.Id, out var vote))
                        continue;
                    comment.LikeCount = vote.Likes;
                    comment.DislikeCount = vote.Dislikes;
                    comment.UserVote = vote.UserVote;
                    if (_commentLikeCounts.TryGetValue(comment.Id, out var likeText))
                        likeText.Text = DisplayedLikeCount(comment).ToString(CultureInfo.InvariantCulture);
                    if (_commentDislikeCounts.TryGetValue(comment.Id, out var dislikeText))
                        dislikeText.Text = Math.Max(0, comment.DislikeCount).ToString(CultureInfo.InvariantCulture);
                    if (_commentLikeButtons.TryGetValue(comment.Id, out var likeButton))
                        ApplyVoteButtonChrome(likeButton, "like", string.Equals(comment.UserVote, "like", StringComparison.OrdinalIgnoreCase));
                    if (_commentDislikeButtons.TryGetValue(comment.Id, out var dislikeButton))
                        ApplyVoteButtonChrome(dislikeButton, "dislike", string.Equals(comment.UserVote, "dislike", StringComparison.OrdinalIgnoreCase));
                }
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("comments", $"Failed to load comment votes: {ex.Message}");
        }
    }

    private async Task FinishCommentUserStateAsync(Task userStateTask, int loadVersion)
    {
        try
        {
            await userStateTask;
        }
        catch (Exception ex)
        {
            AppLogger.Error("comments", "Failed to refresh auth state before rendering comments.", ex);
            return;
        }

        if (loadVersion != Volatile.Read(ref _commentsLoadVersion) || !CanTouchUi())
            return;
        await Dispatcher.InvokeAsync(() => ApplyCommentComposerState(SupabaseApiService.Instance));
    }

    private void AnimateLoadMoreCommentsEntrance(Button button)
    {
        if (!ShouldRunDecorativeAnimations)
            return;
        var translate = new TranslateTransform(0, 8);
        button.RenderTransformOrigin = new Point(0.5, 0.5);
        button.RenderTransform = translate;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        button.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void SetLoadMoreCommentsBusy(bool busy)
    {
        if (SourceCommentsLoadMoreButton is not Button button)
            return;
        button.IsEnabled = !busy;
        if (!busy)
        {
            button.BeginAnimation(UIElement.OpacityProperty, null);
            _loadMoreCommentsScale?.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _loadMoreCommentsScale?.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _loadMoreCommentsScale = null;
            button.Opacity = 1;
            button.RenderTransform = null;
            button.Content = "Load more comments";
            return;
        }

        button.Content = "Loading comments";
        if (!ShouldRunDecorativeAnimations)
            return;

        var scale = new ScaleTransform(1, 1);
        _loadMoreCommentsScale = scale;
        button.RenderTransformOrigin = new Point(0.5, 0.5);
        button.RenderTransform = scale;
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(380);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.96, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease,
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.96, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease,
        });
        button.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.62, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease,
        });
    }

    private async Task LoadAndRenderCommentsAsync(
        long? highlightCommentId = null,
        bool refreshUserState = true,
        long? expectedCommentId = null,
        bool refreshSource = true,
        IReadOnlyList<SupabaseApiService.SeriesComment>? seededComments = null,
        bool? seededHasMore = null,
        int? seededNextOffset = null,
        bool appendSeeded = false,
        bool advanceLoadVersion = true)
    {
        var loadVersion = advanceLoadVersion
            ? Interlocked.Increment(ref _commentsLoadVersion)
            : Volatile.Read(ref _commentsLoadVersion);
        var target = TryGetActiveSeriesCommentTarget();
        if (target is null || !CanTouchUi())
        {
            return;
        }


        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            return;
        }

        var (site, mangaId) = target.Value;
        var db = SupabaseApiService.Instance;

        Task? userStateTask = null;
        Task<SupabaseApiService.CommentFetchResult>? commentTask = null;
        if (seededComments is null)
        {
            if (refreshUserState && (db.IsLoggedIn || db.HasRefreshableSession()))
                userStateTask = db.RefreshCurrentUserStateAsync();
            commentTask = db.GetCommentsAsync(site, mangaId);
            if (userStateTask is not null)
            {
                await Task.WhenAny(userStateTask, commentTask);
                if (userStateTask.IsCompleted)
                {
                    try
                    {
                        await userStateTask;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error("comments", "Failed to refresh auth state before rendering comments.", ex);
                    }
                }
            }
        }

        if (loadVersion != Volatile.Read(ref _commentsLoadVersion)
            || !CanTouchUi()
            || !MatchesActiveSeriesCommentTarget(site, mangaId))
        {
            return;
        }


        ApplyCommentComposerState(db);

        try
        {
            var commentFetch = seededComments is not null
                ? new SupabaseApiService.CommentFetchResult(
                    true,
                    seededComments.ToList(),
                    null,
                    _sourceCommentsFetchedAt,
                    seededHasMore ?? _sourceCommentsHasMore,
                    seededNextOffset ?? _sourceCommentsNextOffset)
                : await commentTask!;
            if (loadVersion != Volatile.Read(ref _commentsLoadVersion)
                || !CanTouchUi()
                || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }
            if (!commentFetch.Success)
            {
                AppLogger.Warn("comments", commentFetch.ErrorMessage ?? "Comments could not be refreshed.");
                StatusTextBlock.Text = "Comments could not be refreshed. Your existing comments were kept.";
                return;
            }

            var comments = commentFetch.Comments;
            if (expectedCommentId.HasValue && !comments.Any(comment => comment.Id == expectedCommentId.Value))
            {
                StatusTextBlock.Text = "Comment posted, but it is not visible in the refreshed list yet.";
                return;
            }


            if (!CanTouchUi() || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }

            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                ApplyCommunityAvailabilityState(localOnlyMode: true);
                return;
            }

            if (CommentsListPanel is null || CommentsEmptyPanel is null)
            {
                return;
            }

            if (!appendSeeded)
            {
                CommentsListPanel.Children.Clear();
                ClearPendingCommentReference();
                _commentVisuals.Clear();
                _commentLikeCounts.Clear();
                _commentDislikeCounts.Clear();
                _commentLikeButtons.Clear();
                _commentDislikeButtons.Clear();
                _pendingCommentDeletions.Clear();
            }
            CommentsEmptyPanel.Visibility = comments.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var commentById = comments.ToDictionary(c => c.Id);
            var commentOrder = comments
                .Where(c => c.ParentCommentId is null)
                .OrderByDescending(c => c.IsSourceComment)
                .ThenByDescending(c => DisplayedLikeCount(c))
                .ThenByDescending(c => c.CreatedAt)
                .SelectMany(root => new[] { root }.Concat(
                    comments.Where(reply => reply.ParentCommentId == root.Id)
                        .OrderByDescending(reply => reply.IsSourceComment ? reply.SourceLikeCount : reply.LikeCount)
                        .ThenBy(reply => reply.CreatedAt)))
                .ToList();

            var threadAnchorMap = new Dictionary<long, (FrameworkElement AnchorElement, TextBlock Text, Border Border, bool IsParent)>();

            foreach (var comment in commentOrder)
            {
                var parentComment = comment.ParentCommentId is { } parentId && commentById.TryGetValue(parentId, out var parent)
                    ? parent
                    : null;
                var commentBorder = new Border
                {
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(parentComment is null ? 8 : 6),
                    Padding = new Thickness(parentComment is null ? 16 : 12, parentComment is null ? 12 : 10, parentComment is null ? 16 : 12, parentComment is null ? 12 : 10),
                    Margin = new Thickness(parentComment is null ? 0 : 28, 0, 0, 10),
                };
                commentBorder.SetResourceReference(Border.BackgroundProperty, "ThemeSurface111111Brush");
                commentBorder.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var accentRail = new Border
                {
                    Width = 3,
                    Margin = new Thickness(0, 5, 0, 5),
                    CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    IsHitTestVisible = false,
                    Opacity = 0,
                };
                accentRail.SetResourceReference(Border.BackgroundProperty, "ThemeAccentBrush");
                Grid.SetColumnSpan(accentRail, 2);
                grid.Children.Add(accentRail);

                var contentPanel = new StackPanel();


                var authorRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
                var sanitizedDisplayName = SanitizeCommentForDisplay(comment.DisplayName);
                var authorName = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(sanitizedDisplayName) ? "Unknown" : sanitizedDisplayName,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Cursor = comment.IsSourceComment ? Cursors.Arrow : Cursors.Hand,
                    Focusable = !comment.IsSourceComment,
                    ToolTip = comment.IsSourceComment ? "From the source site" : "View profile",
                };
                if (comment.IsAdmin)
                {
                    authorName.SetResourceReference(TextBlock.ForegroundProperty, "ThemeRoleAdminBrush");
                }
                else if (comment.IsVip)
                {
                    authorName.SetResourceReference(TextBlock.ForegroundProperty, "ThemeRoleVipBrush");
                }
                else if (comment.IsSupporter)
                {
                    authorName.SetResourceReference(TextBlock.ForegroundProperty, "ThemeRoleSupporterBrush");
                }
                else if (comment.IsVerified)
                {
                    authorName.SetResourceReference(TextBlock.ForegroundProperty, "ThemeRoleVerifiedBrush");
                }
                else if (comment.IsBetaTester)
                {
                    authorName.SetResourceReference(TextBlock.ForegroundProperty, "ThemeRoleBetaBrush");
                }
                else
                {
                    authorName.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
                }
                void OpenAuthorProfile()
                {
                    if (string.IsNullOrEmpty(comment.UserId) || !CanTouchUi())
                    {
                        return;
                    }

                    if (OfflineSessionPolicy.IsLocalOnlyMode)
                    {
                        ApplyCommunityAvailabilityState(localOnlyMode: true);
                        StatusTextBlock.Text = "Community profiles are paused while Local-only mode is enabled.";
                        return;
                    }

                    TryShowOwnedDialog(new PublicProfileWindow(comment.UserId));
                }

                authorName.MouseLeftButtonUp += (_, _) => OpenAuthorProfile();
                authorName.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter || e.Key == Key.Space)
                    {
                        e.Handled = true;
                        OpenAuthorProfile();
                    }
                };
                authorName.GotKeyboardFocus += (_, _) => authorName.TextDecorations = TextDecorations.Underline;
                authorName.LostKeyboardFocus += (_, _) => authorName.TextDecorations = null;
                authorRow.Children.Add(authorName);

                void AddRoleBadge(string label, string bgKey, string fgKey)
                {
                    var badge = new Border
                    {
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(5, 1, 5, 1),
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    badge.SetResourceReference(Border.BackgroundProperty, bgKey);
                    var tb = new TextBlock { Text = label, FontSize = 9, FontWeight = FontWeights.Bold };
                    tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
                    badge.Child = tb;
                    authorRow.Children.Add(badge);
                }


                if (comment.IsAdmin)
                    AddRoleBadge("ADMIN", "ThemeRoleAdminBrush", "ThemeRoleOnAccentBrush");
                if (comment.IsVip)
                    AddRoleBadge("VIP", "ThemeRoleVipBrush", "ThemeRoleOnAccentBrush");
                if (comment.IsSupporter)
                    AddRoleBadge("SUPPORTER", "ThemeRoleSupporterBrush", "ThemeRoleOnGoldBrush");
                if (comment.IsVerified)
                    AddRoleBadge("VERIFIED", "ThemeRoleVerifiedBrush", "ThemeRoleOnAccentBrush");
                if (comment.IsBetaTester)
                    AddRoleBadge("BETA", "ThemeRoleBetaBrush", "ThemeRoleOnAccentBrush");
                if (!comment.IsAdmin && !comment.IsVip && !comment.IsSupporter && !comment.IsVerified && !comment.IsBetaTester && comment.IsMember)
                    AddRoleBadge("MEMBER", "ThemeBorder292929Brush", "ThemeTextA9A9A9Brush");

                var timestamp = new TextBlock
                {
                    Text = FormatCommentTimestamp(comment.CreatedAt),
                    FontSize = 11,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                timestamp.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
                authorRow.Children.Add(timestamp);
                contentPanel.Children.Add(authorRow);

                if (parentComment is not null)
                {
                    var replyContext = new TextBlock
                    {
                        Text = $"Replying to @{SanitizeCommentForDisplay(parentComment.DisplayName)}",
                        FontSize = 11,
                        Margin = new Thickness(0, 0, 0, 5),
                        FontStyle = FontStyles.Italic,
                    };
                    replyContext.SetResourceReference(TextBlock.ForegroundProperty, "ThemeAccentBrush");
                    contentPanel.Children.Add(replyContext);
                }


                var commentText = new TextBlock
                {
                    Text = SanitizeCommentForDisplay(comment.Text),
                    FontSize = 13,
                    LineHeight = 20,
                    TextWrapping = TextWrapping.Wrap,
                };
                commentText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextE8E8E8Brush");
                contentPanel.Children.Add(commentText);

                var actionRow = BuildCommentVoteRow(comment, db);

                var canReply = !OfflineSessionPolicy.IsLocalOnlyMode
                    && (db.IsLoggedIn || SupabaseApiService.Instance.HasRefreshableSession())
                    && !ShouldBlockCommentInput(db)
                    && parentComment is null;
                if (canReply)
                {
                    var replyButton = new Button
                    {
                        Content = "Reply",
                        Padding = new Thickness(8, 0, 8, 0),
                        Margin = new Thickness(2, 0, 0, 0),
                        Height = 24,
                        MinHeight = 0,
                        BorderThickness = new Thickness(1),
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Cursor = Cursors.Hand,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Tag = comment,
                    };
                    replyButton.SetResourceReference(Button.BackgroundProperty, "ThemeSurface181818Brush");
                    replyButton.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder333333Brush");
                    replyButton.SetResourceReference(Button.ForegroundProperty, "ThemeTextCFCFCFBrush");
                    replyButton.Click += (_, _) => ShowReplyComposer(
                        comment,
                        contentPanel,
                        site,
                        mangaId,
                        replyButton);
                    actionRow.Children.Add(replyButton);
                }
                contentPanel.Children.Add(actionRow);

                Grid.SetColumn(contentPanel, 0);
                grid.Children.Add(contentPanel);

                var primaryPill = (actionRow.Children.Count > 0 ? actionRow.Children[0] as FrameworkElement : null) ?? commentText;

                if (parentComment is not null && threadAnchorMap.TryGetValue(parentComment.Id, out var anchor))
                {
                    AttachReplyConnector(commentBorder, grid, commentText, anchor.AnchorElement, anchor.Border, anchor.IsParent);
                    threadAnchorMap[parentComment.Id] = (commentText, commentText, commentBorder, false);
                }
                else
                {
                    threadAnchorMap[comment.Id] = (primaryPill, commentText, commentBorder, true);
                }

                var canActAsUser = db.IsLoggedIn || SupabaseApiService.Instance.HasRefreshableSession();
                var isOwnComment = canActAsUser
                    && !string.IsNullOrWhiteSpace(db.CurrentUserId)
                    && !string.IsNullOrWhiteSpace(comment.UserId)
                    && string.Equals(db.CurrentUserId, comment.UserId, StringComparison.OrdinalIgnoreCase);
                var isAdmin = canActAsUser && db.CurrentUserIsAdmin;


                if (isOwnComment || isAdmin)
                {
                    var deleteBtn = new Button
                    {
                        Content = "Delete",
                        Padding = new Thickness(8, 0, 8, 0),
                        MinWidth = 48,
                        Height = 22,
                        MinHeight = 0,
                        BorderThickness = new Thickness(1),
                        FontSize = 10,
                        FontWeight = FontWeights.Normal,
                        Cursor = Cursors.Hand,
                        VerticalAlignment = VerticalAlignment.Top,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(8, 0, 0, 0),
                        ToolTip = isOwnComment ? "Delete your comment" : "Delete comment (admin)",
                        Tag = comment.Id,
                    };
                    deleteBtn.SetResourceReference(Button.BackgroundProperty, "ThemeSurface161616Brush");
                    deleteBtn.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder292929Brush");
                    deleteBtn.SetResourceReference(Button.ForegroundProperty, "ThemeText7A7A7ABrush");
                    deleteBtn.Click += OnDeleteCommentClick;
                    Grid.SetColumn(deleteBtn, 1);
                    grid.Children.Add(deleteBtn);
                }

                var menuStyle = TryFindResource("BookmarkContextMenuStyle") as Style;
                var itemStyle = TryFindResource("BookmarkContextMenuItemStyle") as Style;


                if (isAdmin)
                {
                    var contextMenu = new ContextMenu
                    {
                        Style = menuStyle,
                    };
                    var deleteItem = new MenuItem { Header = "Delete Comment", Style = itemStyle };
                    deleteItem.Click += async (_, _) =>
                    {
                        try
                        {
                            if (!await ConfirmAndDeleteCommentAsync(comment.Id, isOwnComment: isOwnComment))
                            {
                                return;
                            }

                            _ = RefreshCommentsAfterDeleteAsync(site, mangaId);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Error("comments", "Admin delete comment failed.", ex);
                        }
                    };
                    contextMenu.Items.Add(deleteItem);

                    if (!isOwnComment && !string.IsNullOrWhiteSpace(comment.UserId))
                    {
                        var muteItem = new MenuItem { Header = $"Mute {comment.DisplayName}", Style = itemStyle };
                        muteItem.Click += async (_, _) =>
                        {
                            try
                            {
                                if (OfflineSessionPolicy.IsLocalOnlyMode)
                                {
                                    ApplyCommunityAvailabilityState(localOnlyMode: true);
                                    StatusTextBlock.Text = "Community moderation is paused while Local-only mode is enabled.";
                                    return;
                                }

                                var muteWindow = new MuteUserWindow(comment.DisplayName ?? "User");
                                if (TryShowOwnedDialog(muteWindow) == true && muteWindow.Confirmed)
                                {
                                    if (OfflineSessionPolicy.IsLocalOnlyMode)
                                    {
                                        ApplyCommunityAvailabilityState(localOnlyMode: true);
                                        StatusTextBlock.Text = "Community moderation is paused while Local-only mode is enabled.";
                                        return;
                                    }

                                    await db.MuteUserAsync(comment.UserId, muteWindow.SelectedExpirationUtc);
                                    await LoadAndRenderCommentsAsync();
                                }
                            }
                            catch (Exception ex)
                            {
                                AppLogger.Error("comments", "Mute user from comment menu failed.", ex);
                            }
                        };
                        contextMenu.Items.Add(muteItem);
                    }
                    commentBorder.ContextMenu = contextMenu;
                }

                else if (isOwnComment)
                {
                    var ownMenu = new ContextMenu
                    {
                        Style = menuStyle,
                    };
                    var deleteOwn = new MenuItem { Header = "Delete my comment", Style = itemStyle };
                    deleteOwn.Click += async (_, _) =>
                    {
                        try
                        {
                            if (!await ConfirmAndDeleteCommentAsync(comment.Id, isOwnComment: true))
                            {
                                return;
                            }

                            _ = RefreshCommentsAfterDeleteAsync(site, mangaId);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Error("comments", "Delete own comment failed.", ex);
                        }
                    };
                    ownMenu.Items.Add(deleteOwn);
                    commentBorder.ContextMenu = ownMenu;
                }

                commentBorder.Child = grid;
                CommentsListPanel.Children.Add(commentBorder);
                _commentVisuals[comment.Id] = commentBorder;
                if (appendSeeded || highlightCommentId == comment.Id)
                {
                    AnimatePostedComment(commentBorder, accentRail);
                }
            }

            _sourceCommentsFetchedAt = commentFetch.SourceFetchedAt;
            _sourceCommentsHasMore = commentFetch.SourceHasMore;
            _sourceCommentsNextOffset = commentFetch.SourceNextOffset;
            if (SourceCommentsLoadMoreButton is not null)
            {
                var canLoadMore = _sourceCommentsHasMore
                    && (db.IsLoggedIn || db.HasRefreshableSession())
                    && !OfflineSessionPolicy.IsLocalOnlyMode;
                var wasHidden = SourceCommentsLoadMoreButton.Visibility != Visibility.Visible;
                SourceCommentsLoadMoreButton.Visibility = canLoadMore ? Visibility.Visible : Visibility.Collapsed;
                if (canLoadMore && wasHidden && !_sourceCommentsLoadMoreBusy)
                    AnimateLoadMoreCommentsEntrance(SourceCommentsLoadMoreButton);
            }
            if (seededComments is null && comments.Any(comment => comment.Id > 0))
                _ = ApplyCommentVotesAsync(comments, loadVersion, site, mangaId);
            if (userStateTask is not null && !userStateTask.IsCompleted)
                _ = FinishCommentUserStateAsync(userStateTask, loadVersion);
            if (refreshSource && SourceCommentsNeedRefresh(db))
            {
                _ = RefreshSourceCommentsAsync(site, mangaId, loadVersion, 0);
            }
        }
        catch (Exception ex)
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode || ex is LocalOnlyModeException)
            {
                ApplyCommunityAvailabilityState(localOnlyMode: true);
                return;
            }

            AppLogger.Error("comments", "Failed to load comments.", ex);
        }
    }

    private StackPanel BuildCommentVoteRow(SupabaseApiService.SeriesComment comment, SupabaseApiService db)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var canVote = comment.Id > 0
            && !OfflineSessionPolicy.IsLocalOnlyMode
            && (db.IsLoggedIn || SupabaseApiService.Instance.HasRefreshableSession())
            && !ShouldBlockCommentInput(db);

        var likeActive  = string.Equals(comment.UserVote, "like",    StringComparison.OrdinalIgnoreCase);
        var dislikeActive = string.Equals(comment.UserVote, "dislike", StringComparison.OrdinalIgnoreCase);

        var likeBtn = BuildVoteButton("like", DisplayedLikeCount(comment), likeActive, canVote, comment.Id > 0 ? "Sign in to vote" : null);
        var dislikeBtn = BuildVoteButton("dislike", comment.DislikeCount, dislikeActive, canVote, comment.Id > 0 ? "Sign in to vote" : null);
        if (likeBtn.Content is StackPanel likeContent && likeContent.Children.OfType<TextBlock>().FirstOrDefault() is TextBlock likeCountText)
            _commentLikeCounts[comment.Id] = likeCountText;
        if (dislikeBtn.Content is StackPanel dislikeContent && dislikeContent.Children.OfType<TextBlock>().FirstOrDefault() is TextBlock dislikeCountText)
            _commentDislikeCounts[comment.Id] = dislikeCountText;
        _commentLikeButtons[comment.Id] = likeBtn;
        _commentDislikeButtons[comment.Id] = dislikeBtn;

        if (canVote)
        {
            likeBtn.Click += async (_, _) =>
            {
                try
                {
                    if (OfflineSessionPolicy.IsLocalOnlyMode) return;
                    var result = await db.VoteCommentAsync(comment.Id, "like").ConfigureAwait(false);
                    if (result?.Success == true)
                    {
                        _ = Dispatcher.BeginInvoke(() => { _ = LoadAndRenderCommentsAsync(refreshUserState: false); });
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("comments", "Like vote failed.", ex);
                }
            };

            dislikeBtn.Click += async (_, _) =>
            {
                try
                {
                    if (OfflineSessionPolicy.IsLocalOnlyMode) return;
                    var result = await db.VoteCommentAsync(comment.Id, "dislike").ConfigureAwait(false);
                    if (result?.Success == true)
                    {
                        _ = Dispatcher.BeginInvoke(() => { _ = LoadAndRenderCommentsAsync(refreshUserState: false); });
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("comments", "Dislike vote failed.", ex);
                }
            };
        }

        row.Children.Add(likeBtn);
        row.Children.Add(dislikeBtn);
        return row;
    }

    private void ShowReplyComposer(
        SupabaseApiService.SeriesComment parent,
        Panel host,
        string site,
        string mangaId,
        Button trigger)
    {
        if (host.Children.OfType<FrameworkElement>().Any(child => Equals(child.Tag, "reply-composer")))
        {
            return;
        }

        var composer = new Border
        {
            Tag = "reply-composer",
            Margin = new Thickness(0, 8, 0, 4),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(2, 1, 1, 1),
        };
        composer.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        composer.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder333333Brush");

        var composerContent = new StackPanel();
        var contextRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6),
        };
        var contextPrefix = new TextBlock
        {
            Text = "Replying to ",
            FontSize = 11,
        };
        contextPrefix.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        var contextAuthor = new TextBlock
        {
            Text = $"@{SanitizeCommentForDisplay(parent.DisplayName)}",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };
        contextAuthor.SetResourceReference(TextBlock.ForegroundProperty, "ThemeAccentBrush");
        contextRow.Children.Add(contextPrefix);
        contextRow.Children.Add(contextAuthor);

        var input = new TextBox
        {
            MinHeight = 56,
            MaxHeight = 120,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(8),
            FontSize = 12,
            Tag = "reply-input",
            BorderThickness = new Thickness(1),
        };
        input.SetResourceReference(TextBox.BackgroundProperty, "ThemeSurface141414Brush");
        input.SetResourceReference(TextBox.ForegroundProperty, "ThemeTextE8E8E8Brush");
        input.SetResourceReference(TextBox.BorderBrushProperty, "ThemeBorder333333Brush");

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var send = new Button
        {
            Content = "Post reply",
            Height = 26,
            MinHeight = 0,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1),
        };
        send.SetResourceReference(Button.BackgroundProperty, "ThemeAccentBrush");
        send.SetResourceReference(Button.BorderBrushProperty, "ThemeAccentBrush");
        send.SetResourceReference(Button.ForegroundProperty, "ThemeRoleOnAccentBrush");

        var cancel = new Button
        {
            Content = "Cancel",
            Height = 26,
            MinHeight = 0,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(10, 0, 10, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontSize = 11,
        };
        cancel.SetResourceReference(Button.ForegroundProperty, "ThemeText7A7A7ABrush");

        actions.Children.Add(send);
        actions.Children.Add(cancel);
        composerContent.Children.Add(contextRow);
        composerContent.Children.Add(input);
        composerContent.Children.Add(actions);
        composer.Child = composerContent;
        host.Children.Add(composer);
        input.Focus();

        SetReplyTriggerActive(trigger, true);
        cancel.Click += (_, _) =>
        {
            host.Children.Remove(composer);
            SetReplyTriggerActive(trigger, false);
        };
        send.Click += async (_, _) =>
        {
            var text = input.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                StatusTextBlock.Text = "Reply cannot be empty.";
                return;
            }

            var policy = CommentContentPolicy.Validate(text);
            if (!policy.Ok && !CommentContentPolicy.TriggersServerWarning(policy.Code))
            {
                StatusTextBlock.Text = policy.Message ?? "Reply blocked.";
                return;
            }

            send.IsEnabled = false;
            try
            {
                var result = await SupabaseApiService.Instance.AddCommentDetailedAsync(
                    site,
                    mangaId,
                    text,
                    parentCommentId: parent.Id);
                if (!CanTouchUi() || !MatchesActiveSeriesCommentTarget(site, mangaId))
                {
                    return;
                }

                if (result.Success)
                {
                    host.Children.Remove(composer);
                    SetReplyTriggerActive(trigger, false);
                    StatusTextBlock.Text = string.Empty;
                    await LoadAndRenderCommentsAsync(result.CommentId, refreshUserState: false);
                }
                else
                {
                    StatusTextBlock.Text = BuildCommentFailureMessage(result, SupabaseApiService.Instance);
                    send.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("comments", "Post reply failed.", ex);
                SetReplyTriggerActive(trigger, false);
                StatusTextBlock.Text = $"Reply failed: {UiCopy.SanitizeDetail(ex.Message)}";
                send.IsEnabled = true;
            }
        };
    }

    private void SetReplyTriggerActive(Button trigger, bool active)
    {
        if (active)
        {
            trigger.SetResourceReference(Button.BackgroundProperty, "ThemeAccentBrush");
            trigger.SetResourceReference(Button.ForegroundProperty, "ThemeRoleOnAccentBrush");
            trigger.SetResourceReference(Button.BorderBrushProperty, "ThemeAccentBrush");
        }
        else
        {
            trigger.SetResourceReference(Button.BackgroundProperty, "ThemeSurface181818Brush");
            trigger.SetResourceReference(Button.ForegroundProperty, "ThemeTextCFCFCFBrush");
            trigger.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder333333Brush");
        }
    }

    private static Button BuildVoteButton(string reactionType, int count, bool isActive, bool isEnabled, string? disabledToolTip = "Sign in to vote")
    {
        var icon = CreateReactionIconPath(reactionType, 13);
        var countText = new TextBlock
        {
            Text = count.ToString(CultureInfo.InvariantCulture),
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        countText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(icon);
        content.Children.Add(countText);

        var btn = new Button
        {
            Content = content,
            Height = 24,
            MinHeight = 0,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = isEnabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = isEnabled,
            ToolTip = isEnabled ? null : disabledToolTip,
            BorderThickness = new Thickness(1),
        };
        ApplyVoteButtonChrome(btn, reactionType, isActive);
        return btn;
    }

    private static void ApplyVoteButtonChrome(Button button, string reactionType, bool isActive)
    {
        var icon = button.Content is StackPanel panel
            ? panel.Children.OfType<System.Windows.Shapes.Path>().FirstOrDefault()
            : null;
        if (!isActive)
        {
            button.Background = Brushes.Transparent;
            button.SetResourceReference(Button.BorderBrushProperty, "ThemeBorder333333Brush");
            icon?.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ThemeTextCFCFCFBrush");
            return;
        }

        var accentKey = ReactionAccentKeyFor(reactionType);
        button.SetResourceReference(Button.BackgroundProperty, "ThemeSurface181818Brush");
        button.SetResourceReference(Button.BorderBrushProperty, accentKey);
        icon?.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, accentKey);
    }

    private static System.Windows.Shapes.Path CreateReactionIconPath(string reactionType, double size)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty,
            string.Equals(reactionType, "dislike", StringComparison.OrdinalIgnoreCase)
                ? "LucideThumbsDownIconGeometry"
                : "LucideThumbsUpIconGeometry");
        return icon;
    }

    private static string ReactionAccentKeyFor(string reactionType)
        => string.Equals(reactionType, "dislike", StringComparison.OrdinalIgnoreCase) ? "ThemeRoleAdminBrush" : "ThemeStatusOkBrush";

    private static void AttachReplyConnector(
        Border replyBorder,
        Grid replyGrid,
        TextBlock replyCommentText,
        FrameworkElement anchorElement,
        Border anchorBorder,
        bool isParentAnchor)
    {
        replyBorder.ClipToBounds = false;
        replyGrid.ClipToBounds = false;

        var threadConnector = new System.Windows.Shapes.Path
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Stretch = Stretch.None,
            StrokeThickness = 1.5,
            Opacity = 1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        threadConnector.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "ThemeBorder333333Brush");
        Panel.SetZIndex(threadConnector, 2);
        replyGrid.Children.Add(threadConnector);

        const double trackX = -26.0;
        const double targetX = 0.0;
        const double radius = 8.0;

        void UpdateGeometry()
        {
            try
            {
                if (!replyBorder.IsLoaded || !anchorBorder.IsLoaded)
                {
                    return;
                }

                if (PresentationSource.FromVisual(replyGrid) is null ||
                    PresentationSource.FromVisual(anchorElement) is null ||
                    PresentationSource.FromVisual(replyCommentText) is null)
                {
                    return;
                }

                var anchorPt = anchorElement.TranslatePoint(new Point(0, 0), replyGrid);
                var replyPt = replyCommentText.TranslatePoint(new Point(0, 0), replyGrid);

                double startY;
                if (isParentAnchor)
                {

                    var parentBottomPt = anchorBorder.TranslatePoint(new Point(0, anchorBorder.ActualHeight), replyGrid);
                    var parentBottomY = anchorBorder.ActualHeight > 0 ? parentBottomPt.Y : -22.0;
                    startY = parentBottomY + 2.0;
                }
                else
                {

                    startY = anchorPt.Y + 10.0 - radius;
                }

                var endY = replyPt.Y + 10.0;

                if (endY - startY < radius + 4)
                {
                    startY = endY - radius - 4;
                }

                var figure = new PathFigure
                {
                    StartPoint = new Point(trackX, startY),
                    IsFilled = false,
                    IsClosed = false,
                };
                figure.Segments.Add(new LineSegment(new Point(trackX, endY - radius), true));
                figure.Segments.Add(new QuadraticBezierSegment(
                    new Point(trackX, endY),
                    new Point(trackX + radius, endY),
                    true));
                figure.Segments.Add(new LineSegment(new Point(targetX, endY), true));

                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                threadConnector.Data = geometry;
            }
            catch
            {

            }
        }

        replyBorder.Loaded += (_, _) => UpdateGeometry();
        replyBorder.SizeChanged += (_, _) => UpdateGeometry();
        anchorBorder.SizeChanged += (_, _) => UpdateGeometry();
        anchorElement.SizeChanged += (_, _) => UpdateGeometry();

        var initialFigure = new PathFigure
        {
            StartPoint = new Point(trackX, -20.0),
            IsFilled = false,
            IsClosed = false,
        };
        initialFigure.Segments.Add(new LineSegment(new Point(trackX, 44), true));
        initialFigure.Segments.Add(new QuadraticBezierSegment(new Point(trackX, 52), new Point(trackX + radius, 52), true));
        initialFigure.Segments.Add(new LineSegment(new Point(targetX, 52), true));
        var initialGeo = new PathGeometry();
        initialGeo.Figures.Add(initialFigure);
        threadConnector.Data = initialGeo;

        _ = replyBorder.Dispatcher.BeginInvoke(UpdateGeometry, DispatcherPriority.Loaded);
    }

    private void AnimatePostedComment(Border commentBorder, Border accentRail)
    {
        if (!ShouldRunDecorativeAnimations)
        {
            return;
        }

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        commentBorder.RenderTransformOrigin = new Point(0.5, 0);
        commentBorder.RenderTransform = new TransformGroup
        {
            Children = { scale, translate },
        };

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        commentBorder.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.965, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        var accent = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(620),
            FillBehavior = FillBehavior.Stop,
        };
        accent.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        accent.KeyFrames.Add(new EasingDoubleKeyFrame(0.85, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), ease));
        accent.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(620)), ease));
        accentRail.BeginAnimation(UIElement.OpacityProperty, accent, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimateReactionConfirmation(Button button)
    {
        if (!ShouldRunDecorativeAnimations)
        {
            return;
        }

        if (button.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            button.RenderTransformOrigin = new Point(0.5, 0.5);
            button.RenderTransform = scale;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        var pulse = new DoubleAnimation(1, 1.055, TimeSpan.FromMilliseconds(110))
        {
            AutoReverse = true,
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse.Clone(), HandoffBehavior.SnapshotAndReplace);
    }

    private async void OnDeleteCommentClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi() || sender is not Button btn)
        {
            return;
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            StatusTextBlock.Text = "Comments are paused while Local-only mode is enabled.";
            return;
        }


        long commentId;
        if (btn.Tag is long l)
            commentId = l;
        else if (btn.Tag is int i)
            commentId = i;
        else if (btn.Tag is not null && long.TryParse(btn.Tag.ToString(), out var parsed))
            commentId = parsed;
        else
            return;

        if (commentId <= 0)
        {
            return;
        }

        var target = TryGetActiveSeriesCommentTarget();
        if (target is null)
        {
            return;
        }

        var (site, mangaId) = target.Value;
        btn.IsEnabled = false;
        try
        {
            if (!await ConfirmAndDeleteCommentAsync(commentId, isOwnComment: true))
            {
                return;
            }

            if (CanTouchUi() && MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                _ = RefreshCommentsAfterDeleteAsync(site, mangaId);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("comments", "Delete comment failed.", ex);
            if (CanTouchUi())
            {
                Controls.DarkMessageBox.Show(this, "Delete failed", "Could not delete that comment. Please try again.", "OK");
            }
        }
        finally
        {
            if (CanTouchUi())
            {
                btn.IsEnabled = true;
            }
        }
    }

    private async Task<bool> ConfirmAndDeleteCommentAsync(long commentId, bool isOwnComment)
    {
        if (!CanTouchUi() || commentId <= 0)
        {
            return false;
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            StatusTextBlock.Text = "Comments are paused while Local-only mode is enabled.";
            return false;
        }

        var confirm = Controls.DarkMessageBox.Show(
            this,
            isOwnComment ? "Delete your comment?" : "Delete comment?",
            isOwnComment
                ? "This removes your comment permanently."
                : "This removes the comment permanently.",
            "Delete",
            "Cancel");
        if (confirm != "Delete")
        {
            return false;
        }

        BeginPendingCommentDeletion(commentId, isOwnComment);
        (bool ok, string? errorMsg) deleteResult;
        try
        {
            deleteResult = await SupabaseApiService.Instance.DeleteCommentExAsync(commentId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RestorePendingCommentDeletion(commentId);
            AppLogger.Error("comments", "Delete comment request failed.", ex);
            return false;
        }

        var (ok, errorMsg) = deleteResult;
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            RestorePendingCommentDeletion(commentId);
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            StatusTextBlock.Text = "Comments are paused while Local-only mode is enabled.";
            return false;
        }

        if (!ok)
        {
            RestorePendingCommentDeletion(commentId);
            if (CanTouchUi())
            {
                var displayErr = string.IsNullOrWhiteSpace(errorMsg)
                    ? (isOwnComment ? "Could not delete your comment." : "Could not delete comment.")
                    : errorMsg;

                Controls.DarkMessageBox.Show(
                    this,
                    "Delete failed",
                    displayErr,
                    "OK");
            }

            return false;
        }

        CompletePendingCommentDeletion(commentId);
        return true;
    }

    private async Task RefreshCommentsAfterDeleteAsync(string site, string mangaId)
    {
        await Task.Delay(220);
        if (CanTouchUi() && MatchesActiveSeriesCommentTarget(site, mangaId))
        {
            await LoadAndRenderCommentsAsync(refreshUserState: false);
        }
    }

    private void BeginPendingCommentDeletion(long commentId, bool isOwnComment)
    {
        if (!_commentVisuals.TryGetValue(commentId, out var visual)
            || _pendingCommentDeletions.ContainsKey(commentId))
        {
            return;
        }

        var originalContent = visual.Child;
        var status = new StackPanel();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var author = new TextBlock
        {
            Text = isOwnComment ? "You" : "Comment",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        author.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        header.Children.Add(author);

        var deleting = new TextBlock
        {
            Text = "Deleting comment…",
            FontSize = 11,
            Margin = new Thickness(8, 1, 0, 0),
        };
        deleting.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");
        header.Children.Add(deleting);
        status.Children.Add(header);
        visual.Child = status;
        visual.IsHitTestVisible = false;
        _pendingCommentDeletions[commentId] = new PendingCommentDeletion(visual, originalContent);
    }

    private void RestorePendingCommentDeletion(long commentId)
    {
        if (!_pendingCommentDeletions.Remove(commentId, out var pending))
        {
            return;
        }

        pending.Visual.Child = pending.OriginalContent;
        pending.Visual.IsHitTestVisible = true;
        if (!ShouldRunDecorativeAnimations)
        {
            return;
        }

        var scale = new ScaleTransform(1, 1);
        pending.Visual.RenderTransformOrigin = new Point(0.5, 0.5);
        pending.Visual.RenderTransform = scale;
        pending.Visual.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0.7, 1, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
        var settle = new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, settle, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, settle.Clone(), HandoffBehavior.SnapshotAndReplace);
    }

    private void CompletePendingCommentDeletion(long commentId)
    {
        if (!_pendingCommentDeletions.Remove(commentId, out var pending))
        {
            return;
        }

        _commentVisuals.Remove(commentId);
        if (!ShouldRunDecorativeAnimations)
        {
            CommentsListPanel?.Children.Remove(pending.Visual);
            return;
        }

        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        pending.Visual.RenderTransformOrigin = new Point(0.5, 0.5);
        pending.Visual.RenderTransform = new TransformGroup
        {
            Children = { scale, translate },
        };
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        fadeOut.Completed += (_, _) => CommentsListPanel?.Children.Remove(pending.Visual);
        pending.Visual.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
        var shrink = new DoubleAnimation(1, 0.97, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink.Clone(), HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(0, -8, TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            },
            HandoffBehavior.SnapshotAndReplace);
    }

    private async Task RefreshReactionCountsAsync()
    {
        var target = TryGetActiveSeriesCommentTarget();
        if (target is null || !CanTouchUi())
        {
            return;
        }

        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            ApplyCommunityAvailabilityState(localOnlyMode: true);
            return;
        }

        var (site, mangaId) = target.Value;
        try
        {
            var (counts, userReactions) = await SupabaseApiService.Instance.GetReactionsAsync(site, mangaId);
            if (!CanTouchUi() || !MatchesActiveSeriesCommentTarget(site, mangaId))
            {
                return;
            }

            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                ApplyCommunityAvailabilityState(localOnlyMode: true);
                return;
            }

            ApplyReactionSnapshot(counts, userReactions);
        }
        catch (Exception ex)
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode || ex is LocalOnlyModeException)
            {
                ApplyCommunityAvailabilityState(localOnlyMode: true);
                return;
            }

            AppLogger.Error("reactions", "Failed to refresh reaction counts.", ex);
        }
    }

    private Dictionary<string, int> SnapshotReactionCounts()
    {
        return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["like"] = ParseReactionCount(ReactionLikeCount),
            ["dislike"] = ParseReactionCount(ReactionDislikeCount),
            ["fire"] = ParseReactionCount(ReactionFireCount),
        };
    }

    private static int ParseReactionCount(TextBlock? countText)
    {
        return int.TryParse(countText?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? Math.Max(0, count)
            : 0;
    }

    private void ApplyReactionSnapshot(
        IReadOnlyDictionary<string, int> counts,
        IEnumerable<string> userReactions)
    {
        _activeSeriesUserReactions.Clear();
        _activeSeriesUserReactions.UnionWith(userReactions);

        if (ReactionLikeCount is not null)
        {
            ReactionLikeCount.Text = counts.GetValueOrDefault("like", 0).ToString(CultureInfo.InvariantCulture);
        }

        if (ReactionDislikeCount is not null)
        {
            ReactionDislikeCount.Text = counts.GetValueOrDefault("dislike", 0).ToString(CultureInfo.InvariantCulture);
        }

        if (ReactionFireCount is not null)
        {
            ReactionFireCount.Text = counts.GetValueOrDefault("fire", 0).ToString(CultureInfo.InvariantCulture);
        }

        ApplyReactionButtonVisual("like", ReactionLikeButton, ReactionLikePath, _activeSeriesUserReactions);
        ApplyReactionButtonVisual("dislike", ReactionDislikeButton, ReactionDislikePath, _activeSeriesUserReactions);
        ApplyReactionButtonVisual("fire", ReactionFireButton, ReactionFirePath, _activeSeriesUserReactions);
    }

    private static void ApplyReactionButtonVisual(
        string reactionType,
        Button? button,
        System.Windows.Shapes.Path? iconPath,
        HashSet<string> userReactions)
    {
        if (button is null)
        {
            return;
        }

        var isActive = userReactions.Contains(reactionType);
        var accentKey = reactionType switch
        {
            "like" => "ThemeStatusOkBrush",
            "dislike" => "ThemeRoleAdminBrush",
            "fire" => "ThemeRoleSupporterBrush",
            _ => "ThemeTextE8E8E8Brush",
        };

        if (!isActive)
        {
            button.SetResourceReference(Control.BorderBrushProperty, "ThemeBorder333333Brush");
            button.Background = Brushes.Transparent;
            if (iconPath is not null)
            {
                iconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ThemeTextCFCFCFBrush");
            }
        }
        else
        {
            button.SetResourceReference(Control.BorderBrushProperty, accentKey);
            button.SetResourceReference(Control.BackgroundProperty, "ThemeSurface181818Brush");
            if (iconPath is not null)
            {
                iconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, accentKey);
            }
        }
    }

    private static string FormatCommentTimestamp(DateTime utcTime)
    {
        if (utcTime == DateTime.MinValue)
        {
            return "unknown time";
        }

        var elapsed = DateTime.UtcNow - utcTime;
        if (elapsed.TotalMinutes < 1) return "just now";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours}h ago";
        if (elapsed.TotalDays < 30) return $"{(int)elapsed.TotalDays}d ago";
        return utcTime.ToString("MMM d, yyyy");
    }

    private static string SanitizeCommentForDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sanitized = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (IsBidiControlCharacter(ch))
            {
                continue;
            }

            sanitized.Append(ch);
        }

        return sanitized.ToString();
    }

    private static bool IsBidiControlCharacter(char ch) =>
        ch is '\u200E' or '\u200F'
            or '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
            or '\u2066' or '\u2067' or '\u2068' or '\u2069'
            or '\u061C';
}
