using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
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

namespace Nf10.Desktop;

public partial class MainWindow
{
    private bool? TryShowOwnedDialog(Window dialog)
    {
        if (!CanTouchUi())
        {
            return null;
        }

        try
        {
            dialog.Owner ??= this;
            if (dialog.WindowStartupLocation == WindowStartupLocation.Manual)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            return dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", $"Owned dialog ShowDialog failed ({dialog.GetType().Name}).", ex);
            if (CanTouchUi())
            {
                Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this,
                    "Dialog Error",
                    "Could not open this dialog. Please try again.",
                    "OK");
            }

            return null;
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi())
        {
            return;
        }

        AnimateSettingsIconSpin();
        if (TryShowOwnedDialog(new SettingsWindow()) is null)
        {
            return;
        }

        if (!CanTouchUi())
        {
            return;
        }

        ApplyHeroBackdropRenderQuality();
        UpdateSourceHealthPanel();


        RestoreChromeAfterModalDialog();
    }


    private bool ShouldShowHomeDashboardChrome()
        => Utilities.DashboardChromeLayout.ShouldShowHomeDashboardChrome(
            isHomeSection: _dashboardSection == DashboardSectionMode.Home,
            isSearchModeActive: _isSearchModeActive,
            isBookmarksDashboardActive: _isBookmarksDashboardActive,
            isSeriesViewActive: IsSeriesViewActive(),
            isInsightsViewActive: IsInsightsViewActive(),
            isProfileViewActive: IsProfileViewActive());

    private bool IsSeriesViewActive()
    {
        try
        {


            return SeriesScrollViewer is not null && SeriesScrollViewer.Visibility == Visibility.Visible;
        }
        catch
        {
            return false;
        }
    }

    private bool IsInsightsViewActive()
    {
        try
        {
            return InsightsGrid is not null && InsightsGrid.Visibility == Visibility.Visible;
        }
        catch
        {
            return false;
        }
    }

    private bool IsProfileViewActive()
    {
        try
        {
            return ProfileGrid is not null && ProfileGrid.Visibility == Visibility.Visible;
        }
        catch
        {
            return false;
        }
    }

    private void RestoreChromeAfterModalDialog()
    {
        if (!IsLoaded || !CanTouchUi())
        {
            return;
        }


        if (IsProfileViewActive())
        {
            HideHeroRailInstant();
            StopHeroAutoScroll();
            return;
        }

        if (IsSeriesViewActive())
        {
            HideHeroRailInstant();
            StopHeroAutoScroll();

            return;
        }

        if (IsInsightsViewActive())
        {
            HideHeroRailInstant();
            StopHeroAutoScroll();
            return;
        }

        SyncDashboardChromeForCurrentSection();
    }

    private void HideHeroRailInstant()
    {
        try
        {
            HeroRailContainer.BeginAnimation(OpacityProperty, null);
            if (HeroRailTranslate is not null)
            {
                HeroRailTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                HeroRailTranslate.Y = 0;
            }

            HeroRailContainer.Opacity = 0;
            HeroRailContainer.Visibility = Visibility.Collapsed;
        }
        catch
        {

        }
    }

    private void ShowHeroRailInstant()
    {
        try
        {
            HeroRailContainer.BeginAnimation(OpacityProperty, null);
            if (HeroRailTranslate is not null)
            {
                HeroRailTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                HeroRailTranslate.Y = 0;
            }

            HeroRailContainer.Visibility = Visibility.Visible;
            HeroRailContainer.Opacity = 1;
        }
        catch
        {

        }
    }

    private void SyncDashboardChromeForCurrentSection()
    {
        if (!IsLoaded)
        {
            return;
        }

        var isSeries = IsSeriesViewActive();
        var isInsights = IsInsightsViewActive();
        var isProfile = IsProfileViewActive();

        var plan = Utilities.DashboardChromeLayout.PlanFor(
            isHomeSection: _dashboardSection == DashboardSectionMode.Home,
            isSearchModeActive: _isSearchModeActive,
            isBookmarksDashboardActive: _isBookmarksDashboardActive,
            isSeriesViewActive: isSeries,
            isInsightsViewActive: isInsights,
            isProfileViewActive: isProfile);

        if (isSeries || isInsights || isProfile)
        {
            HideHeroRailInstant();
            StopHeroAutoScroll();
            HidePopularSectionChrome();
            DashboardMainColumn.Width = new GridLength(plan.MainStar, GridUnitType.Star);
            DashboardGapColumn.Width = new GridLength(plan.GapPixels);
            DashboardPopularColumn.Width = new GridLength(0);
            Grid.SetColumnSpan(LatestSectionContainer, plan.LatestColumnSpan);
            return;
        }

        if (plan.ShowHeroWhenHasItems && HeroRailPanel.Children.Count > 0)
        {
            ShowHeroRailInstant();
            EnsureHeroAutoScrollRunning();
        }
        else
        {
            HideHeroRailInstant();
            StopHeroAutoScroll();
        }

        if (plan.ShowPopular)
        {
            ShowPopularSectionChrome();
        }
        else
        {
            HidePopularSectionChrome();
        }

        var mainWidth = new GridLength(plan.MainStar, GridUnitType.Star);
        if (DashboardMainColumn.Width != mainWidth)
        {
            DashboardMainColumn.Width = mainWidth;
        }

        var gapWidth = new GridLength(plan.GapPixels);
        if (DashboardGapColumn.Width != gapWidth)
        {
            DashboardGapColumn.Width = gapWidth;
        }

        var popularWidth = plan.PopularStar > 0
            ? new GridLength(plan.PopularStar, GridUnitType.Star)
            : new GridLength(0);
        if (DashboardPopularColumn.Width != popularWidth)
        {
            DashboardPopularColumn.Width = popularWidth;
        }
        Grid.SetColumnSpan(LatestSectionContainer, plan.LatestColumnSpan);
    }


    private void ShowPopularSectionChrome()
    {
        if (PopularSectionBorder is null)
        {
            return;
        }

        try
        {
            ++_searchPopularSectionTransitionVersion;
            PopularSectionBorder.BeginAnimation(UIElement.OpacityProperty, null);
            PopularSectionBorder.Visibility = Visibility.Visible;
            PopularSectionBorder.Opacity = 1;
        }
        catch
        {
            try
            {
                PopularSectionBorder.Visibility = Visibility.Visible;
                PopularSectionBorder.Opacity = 1;
            }
            catch { }
        }
    }

    private void HidePopularSectionChrome()
    {
        if (PopularSectionBorder is null)
        {
            return;
        }

        try
        {
            PopularSectionBorder.BeginAnimation(UIElement.OpacityProperty, null);
            PopularSectionBorder.Visibility = Visibility.Collapsed;
            AppLogger.Debug("chrome", $"Popular hidden: section={_dashboardSection} search={_isSearchModeActive} bookmarks={_isBookmarksDashboardActive}");
            PopularSectionBorder.Opacity = 0;
        }
        catch
        {
            try
            {
                PopularSectionBorder.Visibility = Visibility.Collapsed;
                PopularSectionBorder.Opacity = 0;
            }
            catch { }
        }
    }

    private async void OnSearchTextKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (!CanTouchUi())
        {
            return;
        }

        try
        {
            if (_searchInProgress)
            {
                _pendingSearchRestart = true;
                CancelActiveSearch("Stopping search...");
                return;
            }

            await SearchAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("search", "OnSearchTextKeyDown failed.", ex);
            if (CanTouchUi())
            {
                AppLogger.Error("search", "Search failed.", ex);
                StatusTextBlock.Text = UiCopy.SearchFailed(ex.Message);
            }
        }
    }

    private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi() || SearchWatermark is null)
        {
            return;
        }

        SearchWatermark.Visibility = Visibility.Collapsed;

        UpdateSearchFocusVisual(active: true);
    }

    private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi() || SearchWatermark is null || SearchTextBox is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(SearchTextBox.Text))
        {
            SearchWatermark.Visibility = Visibility.Visible;
        }


        UpdateSearchFocusVisual(active: false);
    }

    private readonly HashSet<string> _cfAutoAttemptedSites = new(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> TryAutomaticCloudflareClearanceAsync(string? site)
    {
        if (!CanTouchUi()
            || string.IsNullOrWhiteSpace(site)
            || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase)
            || !_cfAutoAttemptedSites.Add(site))
        {
            return false;
        }

        var siteUrl = SiteNameHelper.GetBaseUrl(site);
        if (string.IsNullOrWhiteSpace(siteUrl))
        {
            return false;
        }

        StatusTextBlock.Text = $"Checking Cloudflare for {SiteNameHelper.FormatDisplayName(site)}...";
        var passed = false;
        try
        {
            var verifyWindow = new CloudflareChallengeWindow(site, siteUrl, automaticAttempt: true);
            passed = TryShowOwnedDialog(verifyWindow) == true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("cloudflare", $"Automatic Cloudflare check failed for '{site}': {ex.Message}");
        }

        if (!CanTouchUi() || !passed || !CloudflareChallengeWindow.HasSavedClearance(site))
        {
            return false;
        }

        _cloudflareVerifiedAtUtc[site] = DateTime.UtcNow.ToString("O");
        SaveCloudflareState();
        UpdateCloudflareStateUi();
        ApplicationCacheCoordinator.InvalidateSiteCaches(site, includeDisk: true);
        StatusTextBlock.Text = $"Cloudflare cleared for {SiteNameHelper.FormatDisplayName(site)}. Loading source...";
        return true;
    }

    private async void OnCloudflareBypassClick(object sender, RoutedEventArgs e)
    {
        if (!CanTouchUi())
        {
            return;
        }

        try
        {
            if (string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))
            {
                StatusTextBlock.Text = "CF verification runs per source. Choose a specific source to verify Cloudflare.";
                return;
            }

            var siteUrl = SiteNameHelper.GetBaseUrl(_currentSite);
            if (string.IsNullOrWhiteSpace(siteUrl))
            {
                StatusTextBlock.Text = $"Cloudflare verification is not configured for source adapter '{_currentSite}'.";
                return;
            }

            var verifyWindow = new CloudflareChallengeWindow(_currentSite, siteUrl);
            var result = TryShowOwnedDialog(verifyWindow);
            if (result != true || !CanTouchUi())
            {
                return;
            }

            _cloudflareVerifiedAtUtc[_currentSite] = DateTime.UtcNow.ToString("O");
            SaveCloudflareState();
            UpdateCloudflareStateUi();
            UpdateSourceHealthPanel();
            ApplicationCacheCoordinator.InvalidateSiteCaches(_currentSite, includeDisk: true);
            StatusTextBlock.Text = $"Cloudflare verification completed for {SiteNameHelper.FormatDisplayName(_currentSite)}. Reloading source...";
            await LoadHomeAsync(showSkeleton: true, forceLatestRefresh: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("cloudflare", "OnCloudflareBypassClick failed.", ex);
            if (CanTouchUi())
            {
                AppLogger.Error("cloudflare", "Cloudflare verification failed.", ex);
                StatusTextBlock.Text = $"Cloudflare verification failed: {UiCopy.SanitizeDetail(ex.Message)}";
            }
        }
    }

    internal static int MergeReadHistoryChapterIdsStatic(
        string? site,
        string? mangaId,
        IEnumerable<string>? chapterIds,
        string? historyPathOverride = null,
        bool advanceHistoryEpoch = true)
    {
        var ids = chapterIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids is null || ids.Count == 0)
        {
            return 0;
        }

        var key = $"{NormalizeSiteTag(site)}|{(mangaId ?? string.Empty).Trim()}";
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith('|') || key.EndsWith('|'))
        {
            return 0;
        }

        try
        {
            var added = 0;
            lock (ReadHistoryFileGate)
            {
                var path = historyPathOverride;
                if (string.IsNullOrWhiteSpace(path))
                {
                    var root = ResolveRepoRoot();
                    ProjectPaths.EnsureDataLayout(root);
                    path = ProjectPaths.ReadHistoryPath(root);
                }

                if (!ReadHistoryStorage.TryRead(path, out var parsed) || parsed is null)
                {
                    parsed = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                }

                var history = parsed;
                if (!history.TryGetValue(key, out var set) || set is null)
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    history[key] = set;
                }

                foreach (var id in ids)
                {
                    if (set.Add(id))
                    {
                        added++;
                    }
                }

                if (added == 0)
                {
                    return 0;
                }

                var dictToSave = ReadHistoryStorage.ToSerializable(history.Select(static pair =>
                    new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value)));
                AtomicFileWriter.WriteJsonAtomic(
                    path,
                    dictToSave,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true },
                    createBackup: historyPathOverride is null);
            }

            NotifyReadHistoryPersisted(advanceHistoryEpoch);
            return added;
        }
        catch (Exception ex)
        {
            AppLogger.Error("series.migrate", "MergeReadHistoryChapterIdsStatic failed.", ex);
            return 0;
        }
    }

    private int RemoveReadHistoryChapterIds(string? site, string? mangaId, IEnumerable<string>? chapterIds)
    {
        var ids = chapterIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids is null || ids.Count == 0 || string.IsNullOrWhiteSpace(mangaId))
        {
            return 0;
        }

        var key = $"{NormalizeSiteTag(site)}|{mangaId.Trim()}";
        if (key.StartsWith('|') || key.EndsWith('|')) return 0;
        try
        {
            var removed = 0;
            lock (ReadHistoryFileGate)
            {
                var path = ProjectPaths.ReadHistoryPath(ResolveRepoRoot());
                if (!ReadHistoryStorage.TryRead(path, out var history)
                    || !history.TryGetValue(key, out var readSet)) return 0;

                foreach (var id in ids)
                {
                    if (readSet.Remove(id)) removed++;
                }
                if (removed == 0) return 0;
                if (readSet.Count == 0) history.Remove(key);
                AtomicFileWriter.WriteJsonAtomic(
                    path,
                    ReadHistoryStorage.ToSerializable(history.Select(static pair =>
                        new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value))),
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true },
                    createBackup: true);
            }

            NotifyReadHistoryPersisted();
            return removed;
        }
        catch (Exception ex)
        {
            AppLogger.Error("series", "RemoveReadHistoryChapterIds failed.", ex);
            return 0;
        }
    }

    private Dictionary<string, HashSet<string>> LoadReadHistory()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var root = ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var path = ProjectPaths.ReadHistoryPath(root);
            lock (ReadHistoryFileGate)
            {
                if (!ReadHistoryStorage.TryRead(path, out var parsed))
                {
                    return result;
                }

                return parsed;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("bookmarks", "LoadReadHistory failed.", ex);
            return result;
        }
    }

    private void ClearReadHistoryFile()
    {
        var root = ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        var path = ProjectPaths.ReadHistoryPath(root);


        lock (ReadHistoryFileGate)
        {
            AtomicFileWriter.WriteTextAtomic(path, "{}", createBackup: false);


            AtomicFileWriter.DeleteRecoveryArtifacts(path);
        }


        NotifyReadHistoryCleared();


        try
        {
            ReadingProgressService.Instance.ClearAll();
        }
        catch
        {
            try
            {
                var progressPath = ProjectPaths.ReadingProgressPath(root);
                AtomicFileWriter.WriteTextAtomic(progressPath, "{}", createBackup: false);
            }
            catch
            {

            }
        }

        InvalidateBookmarkReadHistoryCache();
    }

    private static string ResolveRepoRoot() => ProjectPaths.ResolveRepoRoot();
}
