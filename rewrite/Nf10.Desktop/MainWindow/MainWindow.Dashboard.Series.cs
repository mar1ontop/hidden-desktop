using System;
using System.Collections.Concurrent;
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
using System.Threading;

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

    private bool _readerDialogOpen;

    private int _seriesCoverGlowVersion;
    private CancellationTokenSource? _seriesCoverGlowCts;


    private CancellationTokenSource? _seriesEpisodeVariantCts;
    private int _seriesEpisodeVariantRequestVersion;
    private int _seriesEpisodeVariantSwitchVersion;
    private bool _suppressSeriesEpisodeVariantSelection;
    private readonly Dictionary<string, EpisodeVariant> _activeSeriesEpisodeVariants = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<EpisodePlayerServer> _activeSeriesEpisodePlayerServers = Array.Empty<EpisodePlayerServer>();
    private string _activeSeriesEpisodeVariantId = string.Empty;
    private bool _suppressSeriesEpisodePlayerSelection;


    private string _activeSeriesEpisodePlayerId = "auto";
    private string? _lastOpenedSeriesEpisodeId;
    private string? _lastOpenedSeriesEpisodeName;


    private void PrefetchSeriesDataForCard(MangaCard card)
    {
        if (card is null || string.IsNullOrWhiteSpace(card.Id))
        {
            return;
        }


        if (IsDashboardScrollActive())
        {
            return;
        }

        var site = string.IsNullOrWhiteSpace(card.Source) ? _currentSite : card.Source;
        if (string.IsNullOrWhiteSpace(site))
        {
            return;
        }

        PythonScraperService.PrefetchSeriesData(site, card.Id, includeChapters: true);
    }


    private static bool ShouldReuseCachedSeriesDetails(MangaDetails? details)
    {
        if (!HasUsableSeriesDetails(details))
        {
            return false;
        }

        if (string.Equals(details!.Description, "Loading synopsis...", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(details.Description) || !string.IsNullOrWhiteSpace(details.ImageUrl);
    }

    private static bool HasUsableSeriesDetails(MangaDetails? details) =>
        details is not null
        && !string.IsNullOrWhiteSpace(details.Title)
        && (!string.IsNullOrWhiteSpace(details.Description) || !string.IsNullOrWhiteSpace(details.ImageUrl));


    internal static bool ShouldApplyRefreshedSeriesDetails(
        MangaDetails? renderedDetails,
        MangaDetails? refreshedDetails)
    {
        if (!HasUsableSeriesDetails(refreshedDetails))
        {
            return false;
        }

        if (renderedDetails is null)
        {
            return true;
        }

        return !string.Equals(renderedDetails.Title, refreshedDetails!.Title, StringComparison.Ordinal)
            || !string.Equals(renderedDetails.Description, refreshedDetails.Description, StringComparison.Ordinal)
            || !string.Equals(renderedDetails.ImageUrl, refreshedDetails.ImageUrl, StringComparison.Ordinal)
            || !string.Equals(renderedDetails.Source, refreshedDetails.Source, StringComparison.OrdinalIgnoreCase);
    }


private string ResolveSeriesSiteForCard(MangaCard card)
    => Utilities.DashboardChromeLayout.ResolveSeriesSite(
        card.Source,
        _currentSite) ?? string.Empty;

private async Task OpenSeriesAsync(MangaCard card)

{

    if (_heroRailSuppressNextClick)

    {

        _heroRailSuppressNextClick = false;

        return;

    }


    var seriesSiteEarly = ResolveSeriesSiteForCard(card);
    if (!Utilities.DashboardChromeLayout.CanOpenSeriesWithSite(seriesSiteEarly))
    {
        StatusTextBlock.Text = "Cannot open series: its source is unavailable. Pick a specific source or re-add the bookmark.";
        return;
    }

    var hasOfflineCatalogEarly = !OfflineSessionPolicy.IsOffline
        || await Task.Run(() => OfflineSessionPolicy.ShouldPreferOfflineCatalog(seriesSiteEarly, card.Id));
    if (!hasOfflineCatalogEarly)
    {
        StatusTextBlock.Text = UiCopy.OfflineSeriesUnavailable;
        Nf10.Desktop.Controls.DarkMessageBox.Show(
            this,
            "Offline",
            UiCopy.OfflineSeriesUnavailable,
            "OK");
        return;
    }


    PrefetchSeriesDataForCard(card);


    var thisSeriesLoadVersion = ++_seriesLoadVersion;

    CancelPendingDashboardDeferredRenders();


    try
    {
        SetLoadingState(false);
        if (!_searchInProgress && TopLoadingBar is not null)
        {
            TopLoadingBar.Visibility = Visibility.Collapsed;
        }
    }
    catch
    {

    }


    _seriesLoadCancelledByUser = false;

    var cts = new CancellationTokenSource(TimeSpan.FromSeconds(36));

    UiCts.CancelAndReplace(ref _seriesLoadCts, cts);

    var seriesToken = cts.Token;


    var seriesSite = seriesSiteEarly;


    var hasWarmDetails = PythonScraperService.TryGetWarmMangaDetails(seriesSite, card.Id, out var warmDetails)

        && warmDetails is not null

        && ShouldReuseCachedSeriesDetails(warmDetails);

    PrepareSeriesLoadingState(card, seriesSite, hasWarmDetails ? warmDetails : null);

    var isAnimeOpen = SiteNameHelper.IsAnimeSite(seriesSite)
        || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
    ShowSeriesLoadingOverlay(
        card.Title,
        hasWarmDetails
            ? (isAnimeOpen ? "Loading episodes..." : "Loading chapters...")
            : (isAnimeOpen ? "Fetching episode list..." : "Fetching chapter list..."));


    try

    {

        StatusTextBlock.Text = $"Opening {card.Title} from {SiteNameHelper.FormatDisplayName(seriesSite)}...";

        IReadOnlyList<ChapterItem> chapters;

        var usedOfflineChapters = false;


        Task<MangaDetails>? detailsTask = null;


        var offlineCounts = await Task.Run(() => (
            Anime: OfflineAnimeService.Instance.GetDownloadedEpisodeCount(seriesSite, card.Id),
            Manga: OfflineChapterService.Instance.GetDownloadedChapterCount(seriesSite, card.Id),
            LightNovel: OfflineLightNovelService.Instance.GetDownloadedChapterCount(seriesSite, card.Id)));
        var offlineAnimeCount = offlineCounts.Anime;
        var offlineMangaCount = offlineCounts.Manga;
        var offlineLightNovelCount = offlineCounts.LightNovel;
        var preferOfflineAnime = isAnimeOpen || offlineAnimeCount > 0;
        var preferOfflineLightNovel = SiteNameHelper.IsLightNovelSite(seriesSite);

        var hasOfflineContent = offlineAnimeCount > 0 || offlineMangaCount > 0 || offlineLightNovelCount > 0;
        if (OfflineSessionPolicy.IsOffline && hasOfflineContent)
        {
            if (preferOfflineLightNovel && offlineLightNovelCount > 0)
            {
                chapters = OfflineLightNovelService.Instance.GetChapterItemsForSeries(seriesSite, card.Id);
            }
            else if (preferOfflineAnime && offlineAnimeCount > 0)
            {
                chapters = OfflineAnimeService.Instance.GetEpisodeItemsForSeries(seriesSite, card.Id);
            }
            else if (offlineMangaCount > 0)
            {
                chapters = OfflineChapterService.Instance.GetChapterItemsForSeries(seriesSite, card.Id);
            }
            else
            {
                chapters = OfflineLightNovelService.Instance.GetChapterItemsForSeries(seriesSite, card.Id);
            }

            usedOfflineChapters = chapters.Count > 0;
            if (!usedOfflineChapters)
            {
                throw new InvalidOperationException(UiCopy.OfflineSeriesUnavailable);
            }
        }
        else
        {

            var chaptersTask = TrackSourceOperationAsync(
                seriesSite,
                token => _scraperService.GetChaptersAsync(seriesSite, card.Id, token),
                seriesToken);


            if (OfflineSessionPolicy.CanScrapeOnline)
            {
                detailsTask = TrackSourceOperationAsync(
                    seriesSite,
                    token => _scraperService.GetMangaDetailsAsync(
                        seriesSite,
                        card.Id,
                        token,
                        forceRefresh: hasWarmDetails),
                    seriesToken);
            }

            try
            {
                chapters = await chaptersTask;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {

                if (preferOfflineLightNovel && offlineLightNovelCount > 0)
                {
                    chapters = OfflineLightNovelService.Instance.GetChapterItemsForSeries(seriesSite, card.Id);
                }
                else if (preferOfflineAnime && offlineAnimeCount > 0)
                {
                    chapters = OfflineAnimeService.Instance.GetEpisodeItemsForSeries(seriesSite, card.Id);
                }
                else if (offlineMangaCount > 0)
                {
                    chapters = OfflineChapterService.Instance.GetChapterItemsForSeries(seriesSite, card.Id);
                }
                else
                {
                    chapters = OfflineLightNovelService.Instance.GetChapterItemsForSeries(seriesSite, card.Id);
                }

                if (chapters.Count == 0)
                {
                    throw;
                }

                usedOfflineChapters = true;
            }
        }


        if (thisSeriesLoadVersion != _seriesLoadVersion)

        {

            return;

        }


        _activeSeriesChapters = chapters;

        _activeSeriesSite = seriesSite;

        if (_activeSeriesDetails is null)

        {

            _activeSeriesDetails = new MangaDetails

            {

                Id = card.Id,

                Title = card.Title,

                Description = hasWarmDetails ? (warmDetails!.Description ?? string.Empty) : "Loading synopsis...",

                ImageUrl = card.ImageUrl,

                Source = seriesSite,

            };

        }


        await PopulateSeriesViewAsync(_activeSeriesDetails, chapters);


        if (SiteNameHelper.IsAnimeSite(seriesSite) && !usedOfflineChapters && OfflineSessionPolicy.CanScrapeOnline)
        {
            BeginSeriesEpisodeVariantLoad(seriesSite, card.Id, thisSeriesLoadVersion);
        }

        if (thisSeriesLoadVersion != _seriesLoadVersion)

        {

            return;

        }


        HideSeriesLoadingOverlay();
        StatusTextBlock.Text = $"{card.Title} · {chapters.Count} chapters · {SiteNameHelper.FormatDisplayName(seriesSite)}";

        MangaDetails details;

        var detailsLoaded = true;

        if (usedOfflineChapters)

        {
            MangaDetails detailsFromOffline;
            var animeSummary = OfflineAnimeService.Instance.GetSeriesSummary(seriesSite, card.Id);
            if (preferOfflineAnime && animeSummary is not null)
            {
                var localCoverPath = OfflineAnimeService.ResolveLocalPath(animeSummary.LocalCoverPath);
                var offlineCover = !string.IsNullOrWhiteSpace(localCoverPath) && System.IO.File.Exists(localCoverPath)
                    ? new Uri(localCoverPath).AbsoluteUri
                    : animeSummary.CoverUrl ?? card.ImageUrl;
                detailsFromOffline = new MangaDetails
                {
                    Id = card.Id,
                    Title = animeSummary.Title,
                    Description = $"{animeSummary.EpisodeCount} episode(s) saved offline.",
                    ImageUrl = offlineCover,
                    Source = seriesSite,
                };
                detailsLoaded = true;
            }
            else
            {
                var offlineSummary = OfflineChapterService.Instance.GetSeriesSummary(seriesSite, card.Id);
                var offlineCover = OfflineChapterService.Instance.ResolveSeriesCoverDisplayUrl(
                    seriesSite,
                    card.Id,
                    fallbackRemoteUrl: offlineSummary?.CoverUrl ?? card.ImageUrl);

                detailsFromOffline = new MangaDetails
                {
                    Id = card.Id,
                    Title = offlineSummary?.Title ?? card.Title,
                    Description = offlineSummary?.Synopsis ?? string.Empty,
                    ImageUrl = offlineCover ?? offlineSummary?.CoverUrl ?? card.ImageUrl,
                    Source = seriesSite,
                };
                detailsLoaded = offlineSummary is not null;
            }

            details = detailsFromOffline;


            if ((!detailsLoaded || string.IsNullOrWhiteSpace(details.Description)) && hasWarmDetails && warmDetails is not null)

            {

                details = warmDetails;

                detailsLoaded = true;

            }

            else if ((!detailsLoaded || string.IsNullOrWhiteSpace(details.Description)) && detailsTask is not null)

            {

                try

                {

                    var networkDetails = await detailsTask;

                    if (!string.IsNullOrWhiteSpace(networkDetails.Description) || !string.IsNullOrWhiteSpace(networkDetails.ImageUrl))

                    {

                        details = networkDetails;

                        detailsLoaded = true;

                    }

                }

                catch (OperationCanceledException)

                {

                    throw;

                }

                catch

                {


                }

            }

        }

        else

        {


            details = hasWarmDetails && warmDetails is not null
                ? warmDetails
                : _activeSeriesDetails ?? new MangaDetails
                {
                    Id = card.Id,
                    Title = card.Title,
                    Description = "Loading synopsis...",
                    ImageUrl = card.ImageUrl,
                    Source = seriesSite,
                };
            detailsLoaded = hasWarmDetails;

            if (!hasWarmDetails)
            {
                StatusTextBlock.Text = $"{card.Title} · {chapters.Count} chapters · loading details...";
            }

            try

            {

                var networkDetails = detailsTask is not null

                    ? await detailsTask

                    : await TrackSourceOperationAsync(

                        seriesSite,

                        token => _scraperService.GetMangaDetailsAsync(seriesSite, card.Id, token),

                        seriesToken);

                if (ShouldApplyRefreshedSeriesDetails(details, networkDetails))
                {
                    details = networkDetails;
                    detailsLoaded = true;
                }

            }

            catch (OperationCanceledException)

            {

                throw;

            }

            catch

            {


                detailsLoaded = hasWarmDetails;

            }

        }


        if (thisSeriesLoadVersion != _seriesLoadVersion)

        {

            return;

        }


        if (!detailsLoaded && string.Equals(details.Description, "Loading synopsis...", StringComparison.OrdinalIgnoreCase))

        {

            details = new MangaDetails

            {

                Id = details.Id,

                Title = details.Title,

                Description = string.Empty,

                ImageUrl = details.ImageUrl,

                Source = details.Source,

            };

        }


        var renderedDetailsBeforeRefresh = _activeSeriesDetails;

        details = PreserveSeriesTitleFromCard(details, card);
        details = PreserveSeriesCoverFromCard(details, card);


        details = EnsureSeriesDetailsSource(details, seriesSite);

        var shouldRefreshRenderedDetails = !hasWarmDetails
            || ShouldApplyRefreshedSeriesDetails(renderedDetailsBeforeRefresh, details);

        _activeSeriesDetails = details;

        _activeSeriesSite = seriesSite;

        if (shouldRefreshRenderedDetails)
        {
            await PopulateSeriesViewAsync(details, chapters, renderChapterList: false);
        }


        if (thisSeriesLoadVersion != _seriesLoadVersion)

        {

            return;

        }


        var unit = SiteNameHelper.IsAnimeSite(seriesSite) || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime
            ? "episodes"
            : "chapters";
        StatusTextBlock.Text = $"{details.Title} · {chapters.Count} {unit} · {SiteNameHelper.FormatDisplayName(seriesSite)}";

        UpdateSeriesBookmarkButtonState();

        ShowSeriesMode(animate: false);

        await TryCompletePendingSeriesMigrationAsync(seriesSite, details, chapters);

        if (ShouldAnimateViewTransition(true))

        {

            AnimateSeriesCoverSharedTransition();

        }


        _ = LoadAndRenderCommentsAsync();

        _ = RefreshReactionCountsAsync();

    }

    catch (OperationCanceledException)

    {

        if (thisSeriesLoadVersion == _seriesLoadVersion)

        {

            StatusTextBlock.Text = _seriesLoadCancelledByUser

                ? $"Canceled loading {card.Title}."

                : $"Opening {card.Title} took too long and was canceled. Try again.";

            if (!_seriesLoadCancelledByUser)

            {

                await ReturnToDashboardFromSeriesAsync();

            }

        }

    }

    catch (Exception ex)

    {

        if (thisSeriesLoadVersion == _seriesLoadVersion)

        {

            AppLogger.Error("dashboard.series", "Failed opening series.", ex);

            StatusTextBlock.Text = $"Failed opening series: {UiCopy.SanitizeDetail(ex.Message)}";

            await ReturnToDashboardFromSeriesAsync();

        }

    }

    finally

    {

        if (ReferenceEquals(_seriesLoadCts, cts))

        {


            UiCts.CancelAndClear(ref _seriesLoadCts);

        }

        else

        {

            try { cts.Cancel(); } catch { }

            _ = Task.Run(async () =>

            {

                try { await Task.Delay(2000).ConfigureAwait(false); cts.Dispose(); }

                catch { }

            });

        }


        _seriesLoadCancelledByUser = false;


        if (thisSeriesLoadVersion == _seriesLoadVersion)

        {

            HideSeriesLoadingOverlay();

        }

    }

}

private void SetLoadingState(bool loading)

    {

        SearchButton.IsEnabled = _searchInProgress || !loading;

        UpdateSearchButtonContent(_searchInProgress);

        bool showTopBar = loading && !_searchInProgress;
        if (TopLoadingBar != null)
        {
            TopLoadingBar.IsIndeterminate = showTopBar && ShouldRunDecorativeAnimations;
            TopLoadingBar.Opacity = TopLoadingBar.IsIndeterminate ? 0.9 : 0.65;
            TopLoadingBar.Visibility = showTopBar ? Visibility.Visible : Visibility.Collapsed;
        }

        RefreshButton.IsEnabled = !loading;

        SourcePickerButton.IsEnabled = !loading;

        CloudflareButton.IsEnabled = !loading &&

                                      !string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase);


        if (_searchInProgress)

        {

            StartSearchActivePulse();

        }

        else

        {

            StopSearchActivePulse();

        }


        UpdateSearchFocusVisual(SearchTextBox?.IsKeyboardFocusWithin == true);

    }


    private void UpdateSearchButtonContent(bool isStop)

    {

        if (SearchButtonLabel is not null)

        {

            SearchButtonLabel.Text = isStop ? "Stop" : "Search";

        }

    }


    private void OnSearchActivePulseTick(object? sender, EventArgs e)

    {


    }


    private void StartSearchActivePulse()

    {

        if (SearchButton is null || !ShouldRunDecorativeAnimations || _searchActivePulseStoryboard is not null)

        {

            return;

        }


        _searchActivePulseTimer.Stop();

        SearchButton.BeginAnimation(UIElement.OpacityProperty, null);

        SearchButton.Opacity = 1.0;


        var pulse = new DoubleAnimation(1.0, 0.88, TimeSpan.FromMilliseconds(200))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        Storyboard.SetTarget(pulse, SearchButton);
        Storyboard.SetTargetProperty(pulse, new PropertyPath(UIElement.OpacityProperty));

        _searchActivePulseStoryboard = new Storyboard();
        _searchActivePulseStoryboard.Children.Add(pulse);
        _searchActivePulseStoryboard.Begin();

    }


    private void StopSearchActivePulse()

    {

        _searchActivePulseTimer.Stop();

        if (_searchActivePulseStoryboard is not null)

        {

            _searchActivePulseStoryboard.Stop();

            _searchActivePulseStoryboard = null;

        }


        if (SearchButton is not null)

        {

            SearchButton.BeginAnimation(UIElement.OpacityProperty, null);

            SearchButton.Opacity = 1.0;

        }

    }


    private void ApplyTopCommandBarResponsiveLayout(double width)
    {
        if (width <= 0 || TopCommandPrimaryRow is null || TopCommandSecondaryRow is null)
        {
            return;
        }


        var density = width switch
        {
            >= 1780.0 => TopCommandBarDensity.Full,
            >= 1500.0 => TopCommandBarDensity.Compact,
            _ => TopCommandBarDensity.IconOnly,
        };

        if (_topCommandBarDensity == density)
        {
            ApplyHeaderSearchWidth();
            return;
        }

        _topCommandBarDensity = density;
        TopCommandPrimaryRow.Height = new GridLength(1, GridUnitType.Star);
        TopCommandSecondaryRow.Height = new GridLength(0);

        Grid.SetRow(SourceSelectorShell, 0);
        Grid.SetColumn(SourceSelectorShell, 5);
        Grid.SetColumnSpan(SourceSelectorShell, 1);
        Grid.SetRow(SourcePillBorder, 0);
        Grid.SetColumn(SourcePillBorder, 3);
        Grid.SetColumnSpan(SourcePillBorder, 1);
        SourcePillBorder.HorizontalAlignment = HorizontalAlignment.Right;

        ApplyTopCommandBarDensity(density);

        TopCommandBarGrid.InvalidateMeasure();
        UpdateTopNavActivePill(immediate: true);
    }

    private void ApplyTopCommandBarDensity(TopCommandBarDensity density)
    {
        var iconOnly = density == TopCommandBarDensity.IconOnly;
        var compact = density == TopCommandBarDensity.Compact;
        var navGap = iconOnly ? 6.0 : 8.0;
        var navPadding = iconOnly ? 0.0 : compact ? 6.0 : 10.0;
        var navFontSize = compact ? 11.0 : 12.0;

        ConfigureTopNavButton(HomeButton, iconOnly ? 34 : compact ? 76 : 88, navPadding, navFontSize);
        ConfigureTopNavButton(HistoryButton, iconOnly ? 34 : compact ? 86 : 100, navPadding, navFontSize);
        ConfigureTopNavButton(BookmarksButton, iconOnly ? 34 : compact ? 86 : 96, navPadding, navFontSize);
        ConfigureTopNavButton(DownloadedButton, iconOnly ? 34 : compact ? 112 : 134, navPadding, navFontSize);
        ConfigureTopNavButton(InsightsButton, iconOnly ? 34 : compact ? 86 : 102, navPadding, navFontSize);

        HistoryButton.Margin = new Thickness(navGap, 0, 0, 0);
        BookmarksButton.Margin = new Thickness(navGap, 0, 0, 0);
        DownloadedButton.Margin = new Thickness(navGap, 0, 0, 0);
        InsightsButton.Margin = new Thickness(navGap, 0, 0, 0);

        SetHeaderLabelVisibility(!iconOnly);
        SetTopNavIconMargins(iconOnly ? 0.0 : compact ? 4.0 : 6.0);
        UpdateBookmarkNavUnreadBadgeLayout(animateExpansion: false);

        SourcePillBorder.Width = iconOnly ? 108 : compact ? 120 : 136;

        MediaModeMangaButton.Width = iconOnly ? 44 : double.NaN;
        MediaModeLightNovelButton.Width = iconOnly ? 44 : double.NaN;
        MediaModeAnimeButton.Width = iconOnly ? 44 : double.NaN;
        MediaModeMangaButton.MinWidth = iconOnly ? 44 : compact ? 48 : 54;
        MediaModeLightNovelButton.MinWidth = iconOnly ? 44 : compact ? 48 : 54;
        MediaModeAnimeButton.MinWidth = iconOnly ? 44 : compact ? 48 : 54;
        MediaModeMangaButton.Padding = new Thickness(iconOnly ? 2 : compact ? 8 : 12, 0, iconOnly ? 2 : compact ? 8 : 12, 0);
        MediaModeLightNovelButton.Padding = new Thickness(iconOnly ? 2 : compact ? 8 : 12, 0, iconOnly ? 2 : compact ? 8 : 12, 0);
        MediaModeAnimeButton.Padding = new Thickness(iconOnly ? 2 : compact ? 8 : 12, 0, iconOnly ? 2 : compact ? 8 : 12, 0);

        SourceSelectorMediaGapColumn.Width = new GridLength(iconOnly ? 4 : compact ? 6 : 8);
        SourceSelectorPickerGapColumn.Width = new GridLength(iconOnly ? 4 : compact ? 6 : 8);
        SourceSelectorSearchGapColumn.Width = new GridLength(iconOnly ? 6 : compact ? 8 : 12);

        SourcePickerButton.MinWidth = iconOnly ? 126 : compact ? 152 : 176;
        SourcePickerButton.MaxWidth = iconOnly ? 142 : compact ? 174 : 210;
        SourcePickerButton.Padding = new Thickness(iconOnly ? 6 : compact ? 8 : 12, 0, iconOnly ? 8 : compact ? 10 : 14, 0);
        SourcePickerButton.FontSize = iconOnly ? 11 : compact ? 12 : 13;
        SourcePickerIcon.Margin = new Thickness(0, 0, iconOnly ? 4 : compact ? 6 : 9, 0);
        SourcePickerLabel.MaxWidth = iconOnly ? 66 : compact ? 96 : 118;

        SearchButton.Width = iconOnly ? 34 : double.NaN;
        SearchButton.MinWidth = iconOnly ? 34 : compact ? 76 : 84;
        SearchButton.Padding = new Thickness(iconOnly ? 0 : compact ? 8 : 12, 0, iconOnly ? 0 : compact ? 8 : 12, 0);
        SearchButton.FontSize = compact ? 11 : 13;
        SearchButtonLabel.Visibility = iconOnly ? Visibility.Collapsed : Visibility.Visible;
        SearchButtonIcon.Margin = new Thickness(0, 0, iconOnly ? 0 : compact ? 4 : 6, 0);
        if (SearchActionColumn is not null)
        {
            SearchActionColumn.Width = GridLength.Auto;
        }

        RefreshButton.Width = iconOnly ? 34 : compact ? 82 : 100;
        RefreshButton.Padding = new Thickness(iconOnly ? 0 : compact ? 8 : 12, 0, iconOnly ? 0 : compact ? 8 : 12, 0);
        RefreshButton.FontSize = compact ? 11 : 12;
        RefreshButtonLabel.Visibility = iconOnly ? Visibility.Collapsed : Visibility.Visible;
        RefreshButtonIcon.Margin = new Thickness(0, 0, iconOnly ? 0 : compact ? 4 : 6, 0);

        ApplyHeaderSearchWidth();
    }

    private static void ConfigureTopNavButton(Button button, double minWidth, double horizontalPadding, double fontSize)
    {
        button.MinWidth = minWidth;
        button.Padding = new Thickness(horizontalPadding, 0, horizontalPadding, 0);
        button.FontSize = fontSize;
    }

    private void SetHeaderLabelVisibility(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        HomeNavLabel.Visibility = visibility;
        HistoryNavLabel.Visibility = visibility;
        BookmarksNavLabel.Visibility = visibility;
        DownloadedNavLabel.Visibility = visibility;
        InsightsNavLabel.Visibility = visibility;
    }

    private void SetTopNavIconMargins(double right)
    {
        var margin = new Thickness(0, 0, right, 0);
        HomeNavIcon.Margin = margin;
        HistoryNavIcon.Margin = margin;
        BookmarkNavIcon.Margin = margin;
        DownloadedNavIcon.Margin = margin;
        InsightsNavIcon.Margin = margin;
    }

    // LostFocus runs before IsKeyboardFocusWithin clears, so width follows this flag instead of re-reading focus.
    private bool _searchHeaderExpanded;

    private static double GetHeaderSearchIdleWidth(TopCommandBarDensity density) => density switch
    {
        TopCommandBarDensity.IconOnly => 128.0,
        TopCommandBarDensity.Compact => 174.0,
        _ => SearchInputIdleWidth,
    };

    private void ApplyHeaderSearchWidth()
    {
        if (SearchInputBorder is null)
        {
            return;
        }

        var baseWidth = _searchHeaderExpanded
            ? GetAdaptiveSearchInputFocusedWidth()
            : GetHeaderSearchIdleWidth(_topCommandBarDensity ?? TopCommandBarDensity.Full);
        SearchInputBorder.Width = baseWidth;
    }

    private double GetAdaptiveSearchInputFocusedWidth()
    {
        if (_topCommandBarDensity == TopCommandBarDensity.IconOnly)
        {
            return 144.0;
        }

        if (_topCommandBarDensity == TopCommandBarDensity.Compact)
        {
            return 208.0;
        }

        var barWidth = TopCommandBarGrid?.ActualWidth ?? 0;
        if (barWidth <= 0)
        {
            barWidth = ActualWidth > 0 ? ActualWidth : 1600;
        }

        if (barWidth >= 1750)
        {
            return 320.0;
        }
        if (barWidth >= 1550)
        {
            return 270.0;
        }
        if (barWidth >= 1400)
        {
            return 245.0;
        }

        return SearchInputIdleWidth;
    }
    private void UpdateSearchFocusVisual(bool active)
    {
        if (SearchInputBorder is null || SearchTextBox is null)
        {
            return;
        }

        _searchHeaderExpanded = active || !string.IsNullOrEmpty(SearchTextBox.Text);

        var borderBrushKey = active ? "ThemeInputFocusBorderBrush" : "ThemeBorder282828Brush";

        SearchInputBorder.SetResourceReference(Border.BorderBrushProperty, borderBrushKey);
        if (SearchButton is not null)
        {
            SearchButton.SetResourceReference(Button.BorderBrushProperty, borderBrushKey);
        }

        if (!active && string.IsNullOrEmpty(SearchTextBox?.Text))
        {
            SearchWatermark.Visibility = Visibility.Visible;
        }
        else
        {
            SearchWatermark.Visibility = Visibility.Collapsed;
        }

        ApplyHeaderSearchWidth();

        var currentBarWidth = TopCommandBarGrid?.ActualWidth ?? 0;
        if (currentBarWidth > 0)
        {
            ApplyTopCommandBarResponsiveLayout(currentBarWidth);
        }
    }


    private async Task PopulateDashboardAsync(

        HomePayload? payload,

        int expectedVersion,

        DashboardPopulateMode mode = DashboardPopulateMode.Content,

        bool showLoadingSkeletons = false)

    {


        if (expectedVersion != _loadVersion)

        {


            return;

        }


        UiCts.CancelAndClear(ref _dashboardDeferredRenderCts);

        UiCts.CancelAndClear(ref _dashboardDeferredLatestCts);

        UiCts.CancelAndClear(ref _dashboardDeferredPopularCts);


        var hasCards = payload is not null && (payload.Updated.Count + payload.Popular.Count) > 0;

        var skeletonsAlreadyVisible = IsDashboardShowingLoadingSkeletons();


        if (!hasCards)

        {

            _lastDashboardRenderSignature = null;

            StopHeroAutoScroll();


            if (mode == DashboardPopulateMode.LoadingSkeleton)

            {

                if (!skeletonsAlreadyVisible)

                {

                    await PopulateDashboardLoadingSkeletonsPhasedAsync();

                }

            }

            else

            {


                ShowDashboardEmptyState(
                    isError: false,
                    action: ("Refresh Feed", () => { if (CanTouchUi()) _ = LoadHomeAsync(showSkeleton: true); }));

            }


            return;

        }


        using var dashboardRenderMetric = PerfTelemetry.Track("dashboard.render.ms");


        DashboardRenderPlan plan;

        try

        {

            plan = _dashboardRenderer.BuildPlan(payload!, _isSearchModeActive);

        }

        catch (Exception ex)

        {

            if (expectedVersion != _loadVersion)

            {

                return;

            }


            AppLogger.Error("mainwindow", "PopulateDashboardAsync plan build failed.", ex);

            StatusTextBlock.Text = UiCopy.CouldNotLoad("feed", ex.Message);


            ShowDashboardEmptyState(UiCopy.HomeFeedErrorTitle, UiCopy.HomeFeedErrorDetail, isError: true,
                action: ("Retry", () => { if (CanTouchUi()) _ = LoadHomeAsync(showSkeleton: true); }));

            return;

        }


        if (expectedVersion != _loadVersion)

        {

            return;

        }


        if (showLoadingSkeletons && skeletonsAlreadyVisible)

        {

            await EnsureDashboardLoadingSkeletonSectionsPhasedAsync();

            showLoadingSkeletons = false;

        }


        if (!showLoadingSkeletons && TryReuseExistingDashboard(plan))

        {

            SeedLatestChapterHints(plan.LatestCards.Concat(plan.PopularCards));


            var reusedLabelCards = plan.LatestCards
                .GroupBy(BuildCardKey, StringComparer.OrdinalIgnoreCase)

                .Select(group => group.First())

                .ToList();

            PopulateDashboardLabelsForced(reusedLabelCards, expectedVersion);

            RefreshLatestLoadMoreButton();


            if (plan.HeroCards.Count > 0)

            {

                SetHeroBackdrop(plan.HeroCards[0].ImageUrl);

            }


            UpdateHeroBackdropForCenteredCard();
            EnsureHeroAutoScrollRunning();

            return;

        }


        CacheDashboardContinueMap(plan.LatestCards, expectedVersion);


        _lastDashboardRenderSignature = null;

        StopHeroAutoScroll();


        if (showLoadingSkeletons && !skeletonsAlreadyVisible)

        {

            await PopulateDashboardLoadingSkeletonsPhasedAsync();

        }


        try

        {

            var (heroCards, deferredHeroCards) = DashboardRenderer.PartitionHeroCards(

                plan.HeroCards,

                InitialStartupHeroImmediateCount);

            var (immediateLatestCards, deferredLatestCards) = DashboardRenderer.PartitionLatestCards(

                plan.LatestCards,

                InitialStartupLatestImmediateCount);


            var popularImmediateCount = Math.Max(
                InitialStartupPopularImmediateCount,
                ResolvePopularFillCount());

            var (immediatePopularCards, deferredPopularCards) = DashboardRenderer.PartitionPopularCards(

                plan.PopularCards,

                popularImmediateCount);


            SeedLatestChapterHints(plan.LatestCards.Concat(plan.PopularCards));


            if (!plan.SkipHeroPopularRender)

            {

                await RenderHeroCardsAsync(heroCards, expectedVersion, 0, animate: false);


                if (expectedVersion != _loadVersion)

                {

                    return;

                }

            }


            await RenderLatestCardsAsync(immediateLatestCards, expectedVersion, append: false, animateRows: false, hydrateLatestLabels: false);


            if (expectedVersion != _loadVersion)

            {

                return;

            }


            if (!plan.SkipHeroPopularRender)

            {

                await RenderPopularCardsAsync(immediatePopularCards, expectedVersion, startingRank: 1, visualIndexStart: 0, animate: false, hydrateLatestLabels: false);


                if (expectedVersion != _loadVersion)

                {

                    return;

                }

            }


            RefreshLatestLoadMoreButton();


            if (!plan.SkipHeroPopularRender && heroCards.Count > 0)

            {

                SetHeroBackdrop(heroCards[0].ImageUrl);

            }


            _lastDashboardRenderSignature = DashboardRenderer.BuildRenderSignature(

                plan.HeroCards,

                plan.LatestCards,

                plan.PopularCards,

                _isSearchModeActive);

            _lastDashboardLayoutFingerprint = DashboardRenderer.BuildLayoutFingerprint(_isSearchModeActive);


            if (!plan.SkipHeroPopularRender)

            {

                ScheduleDeferredHeroCardsRender(deferredHeroCards, expectedVersion, heroCards.Count);

                ScheduleDeferredPopularCardsRender(deferredPopularCards, expectedVersion, immediatePopularCards.Count);

            }


            ScheduleDeferredLatestCardsRender(deferredLatestCards, expectedVersion);


            BeginDashboardLabelAccumulation(expectedVersion);
            AccumulateDashboardLabelCards(immediateLatestCards, expectedVersion);
            if (!plan.SkipHeroPopularRender)
            {
                AccumulateDashboardLabelCards(immediatePopularCards, expectedVersion);
            }

            TrackDashboardLabelStreams(expectedVersion);

            EnsureHeroAutoScrollRunning();

            EnsureDashboardChromeVisible();


            SyncDashboardChromeForCurrentSection();

        }

        catch (OperationCanceledException)

        {


        }

        catch (Exception ex)

        {

            if (expectedVersion != _loadVersion)

            {

                return;

            }


            FlushAccumulatedDashboardLabelsIfSettled(expectedVersion);


            _lastDashboardRenderSignature = null;

            AppLogger.Error("mainwindow", "PopulateDashboardAsync failed.", ex);

            StatusTextBlock.Text = UiCopy.CouldNotLoad("feed", ex.Message);


            ShowDashboardEmptyState(UiCopy.HomeFeedErrorTitle, UiCopy.HomeFeedErrorDetail, isError: true,
                action: ("Retry", () => { if (CanTouchUi()) _ = LoadHomeAsync(showSkeleton: true); }));

        }

    }


    private bool TryReuseExistingDashboard(DashboardRenderPlan plan)

    {

        if (_isSearchModeActive || _isBookmarksDashboardActive || _lastDashboardRenderSignature is null)

        {

            return false;

        }


        var layoutFingerprint = DashboardRenderer.BuildLayoutFingerprint(_isSearchModeActive);

        if (!string.Equals(_lastDashboardLayoutFingerprint, layoutFingerprint, StringComparison.Ordinal))

        {

            return false;

        }


        var signature = DashboardRenderer.BuildRenderSignature(

            plan.HeroCards,

            plan.LatestCards,

            plan.PopularCards,

            _isSearchModeActive);

        if (!string.Equals(_lastDashboardRenderSignature, signature, StringComparison.Ordinal))

        {

            return false;

        }


        if (HeroRailHasSkeletons()

            || IsLatestPanelShowingSkeletonRows()

            || IsPopularPanelShowingSkeletons())

        {

            return false;

        }


        return CountHeroRailCards() == plan.HeroCards.Count

               && CountLatestPanelCards() == plan.LatestCards.Count

               && CountPopularPanelCards() == plan.PopularCards.Count;

    }


    private bool HeroRailHasSkeletons()

    {

        foreach (var child in HeroRailPanel.Children)

        {

            if (child is FrameworkElement { Tag: DashboardCardFactory.HeroSkeletonTag })

            {

                return true;

            }

        }


        return false;

    }


    private int CountHeroRailCards()

    {

        var count = 0;

        foreach (var child in HeroRailPanel.Children)

        {

            if (child is FrameworkElement { Tag: MangaCard })

            {

                count++;

            }

        }


        return count;

    }


    private int CountLatestPanelCards()

    {

        var count = 0;

        foreach (var item in _latestItems)

        {

            if (item is not Grid row)

            {

                continue;

            }


            foreach (var child in row.Children)

            {

                if (child is FrameworkElement { Tag: MangaCard })

                {

                    count++;

                }

            }

        }


        return count;

    }


    private int CountPopularPanelCards()

    {

        var count = 0;

        foreach (var item in _popularItems)

        {

            if (item is FrameworkElement { Tag: MangaCard })

            {

                count++;

            }

        }


        return count;

    }


    private void PurgeNonHomeLatestPanelContent()

    {


        var itemsToRemove = new List<object>();

        foreach (var item in _latestItems)

        {

            bool isHomeCardRow = false;

            if (item is Grid row)

            {

                foreach (var child in row.Children)

                {

                    if (child is FrameworkElement fe && fe.Tag is MangaCard)

                    {

                        isHomeCardRow = true;

                        break;

                    }

                }

            }

            if (!isHomeCardRow)

            {

                itemsToRemove.Add(item);

            }

        }

        foreach (var item in itemsToRemove)

        {

            if (item is UIElement uie) _latestItems.Remove(uie);

        }

    }


    private void BeginHeroRailPopulate()

    {

        _heroRailPopulateDepth++;

    }


    private void EndHeroRailPopulate()

    {

        if (_heroRailPopulateDepth > 0)

        {

            _heroRailPopulateDepth--;

        }


        if (_heroRailPopulateDepth != 0)

        {

            return;

        }


        Dispatcher.BeginInvoke(() =>

        {

            if (_heroRailPopulateDepth > 0 || _isWindowClosed)

            {

                return;

            }

            UpdateHeroBackdropForCenteredCard();
            EnsureHeroAutoScrollRunning();

        }, DispatcherPriority.ContextIdle);

    }


    private async Task PopulateDashboardLoadingSkeletonsPhasedAsync()

    {


        ScrollViewer.SetVerticalScrollBarVisibility(LatestPanel, ScrollBarVisibility.Disabled);

        ScrollViewer.SetVerticalScrollBarVisibility(PopularPanel, ScrollBarVisibility.Disabled);


        if (!IsHeroRailShowingSkeletons())

        {

            HeroRailPanel.Children.Clear();

            for (var i = 0; i < DashboardHeroSkeletonCount; i++)

            {

                HeroRailPanel.Children.Add(DashboardCardFactory.CreateHeroSkeleton());

            }

        }


        if (!IsLatestPanelShowingSkeletonRows())

        {

            _latestItems.Clear();

            PopulateLatestSkeletonRows();

        }


        if (!IsPopularPanelShowingSkeletons())

        {

            _popularItems.Clear();

            var popularSkeletonCount = ResolvePopularFillCount();
            for (var i = 0; i < popularSkeletonCount; i++)

            {

                _popularItems.Add(DashboardCardFactory.CreatePopularSkeleton());

            }

        }


        await Dispatcher.Yield(DispatcherPriority.Render);

    }


    private Task EnsureDashboardLoadingSkeletonSectionsPhasedAsync()

    {

        if (IsHeroRailShowingSkeletons()

            && IsLatestPanelShowingSkeletonRows()

            && IsPopularPanelShowingSkeletons())

        {

            return Task.CompletedTask;

        }


        return PopulateDashboardLoadingSkeletonsPhasedAsync();

    }


    private void PopulateDashboardLoadingSkeletons()

    {

        _ = PopulateDashboardLoadingSkeletonsPhasedAsync();

    }


    private void PopulateLatestSkeletonRows(int? columnsOverride = null)

    {

        var columns = columnsOverride ?? DashboardRenderer.GetLatestColumnCount(_isSearchModeActive);

        var skeletonCount = CalculateLatestSkeletonCount(columns);

        AddLatestSkeletonRows(skeletonCount, columns);

        ScheduleLatestSkeletonLayoutRetryIfNeeded(columns);

    }


    private int ResolvePopularFillCount()
    {
        var height = 0d;
        try
        {
            if (PopularPanel is { ActualHeight: > 1 } panel)
            {
                height = panel.ActualHeight;
            }
            else if (PopularSectionBorder is { ActualHeight: > 1 } border)
            {

                height = Math.Max(0, border.ActualHeight - 70);
            }
        }
        catch
        {

        }

        return Utilities.DashboardChromeLayout.GetPopularVisibleCount(height);
    }


    private int CalculateLatestSkeletonCount(int columns)

    {

        var viewportHeight = ResolveLatestPanelViewportHeight();

        if (viewportHeight > 0)

        {

            var rows = (int)Math.Ceiling(viewportHeight / LatestSkeletonRowHeight);

            return Math.Max(columns * 2, rows * columns);

        }


        var fallbackRows = (int)Math.Ceiling((double)InitialStartupLatestImmediateCount / columns);

        return Math.Max(columns * 2, fallbackRows * columns);

    }


    private double ResolveLatestPanelViewportHeight()

    {

        AttachLatestPanelScrollViewer();

        if (_latestPanelScrollViewer is { ViewportHeight: > 0 } scrollViewer)

        {

            return scrollViewer.ViewportHeight;

        }


        if (LatestPanel.ActualHeight > 0)

        {

            return LatestPanel.ActualHeight;

        }


        if (LatestSectionContainer is FrameworkElement { ActualHeight: > 0 } section)

        {

            return Math.Max(0, section.ActualHeight - LatestSectionChromeHeight);

        }


        return 0;

    }


    private void ScheduleLatestSkeletonLayoutRetryIfNeeded(int columns)

    {

        if (ResolveLatestPanelViewportHeight() > 0 || _latestSkeletonLayoutRetryScheduled)

        {

            return;

        }


        _latestSkeletonLayoutRetryScheduled = true;

        var versionAtSchedule = _loadVersion;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>

        {

            _latestSkeletonLayoutRetryScheduled = false;

            if (versionAtSchedule != _loadVersion || !IsLatestPanelShowingSkeletonRows())

            {

                return;

            }


            var refreshedCount = CalculateLatestSkeletonCount(columns);

            var currentCount = _latestItems.OfType<Grid>().Sum(row => row.Children.Count);

            if (refreshedCount <= currentCount)

            {

                return;

            }


            var additionalCount = refreshedCount - currentCount;

            AddLatestSkeletonRows(additionalCount, columns);

        });

    }


    private bool IsLatestPanelShowingSkeletonRows()

    {

        if (_latestItems.Count == 0)

        {

            return false;

        }


        foreach (var item in _latestItems)

        {

            if (item is not Grid row || row.Children.Count == 0)

            {

                return false;

            }


            if (row.Children[0] is not FrameworkElement { Tag: DashboardCardFactory.LatestSkeletonTag })

            {

                return false;

            }

        }


        return true;

    }


    private bool IsPopularPanelShowingSkeletons()

    {

        if (_popularItems.Count == 0)

        {

            return false;

        }


        return _popularItems

            .OfType<FrameworkElement>()

            .All(item => DashboardCardFactory.PopularSkeletonTag.Equals(item.Tag as string));

    }


    private bool IsHeroRailShowingSkeletons()

    {

        if (HeroRailPanel.Children.Count == 0)

        {

            return false;

        }


        return HeroRailPanel.Children

            .OfType<FrameworkElement>()

            .All(item => DashboardCardFactory.HeroSkeletonTag.Equals(item.Tag as string));

    }


    private bool IsDashboardShowingLoadingSkeletons()

    {

        return IsHeroRailShowingSkeletons()

               && IsLatestPanelShowingSkeletonRows()

               && IsPopularPanelShowingSkeletons();

    }


    private void AddLatestSkeletonRows(int skeletonCount, int columns = 2)

    {

        var rows = (skeletonCount + columns - 1) / columns;

        for (var rowIndex = 0; rowIndex < rows; rowIndex++)

        {

            var row = new Grid
            {
                Tag = LatestSkeletonRowTag,
                Margin = new Thickness(0, 0, 0, 8),
                MinHeight = 104,
            };

            for (var c = 0; c < columns; c++)

            {

                if (c > 0)

                {

                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });

                }


                row.ColumnDefinitions.Add(new ColumnDefinition());

            }


            for (var c = 0; c < columns; c++)

            {

                var skeletonIndex = (rowIndex * columns) + c;

                if (skeletonIndex >= skeletonCount)

                {

                    break;

                }


                var skeleton = DashboardCardFactory.CreateLatestSkeleton();

                Grid.SetColumn(skeleton, c * 2);

                row.Children.Add(skeleton);

            }


            _latestItems.Add(row);

        }

    }


    private void ShowSearchSkeletons()

    {

        _latestItems.Clear();

        PopulateLatestSkeletonRows(columnsOverride: DashboardRenderer.GetLatestColumnCount(isSearchModeActive: true));

    }


    private void ScheduleSearchSkeletonsAfterLayout(int expectedVersion)

    {

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>

        {

            if (expectedVersion != _loadVersion || !_isSearchModeActive || !_searchInProgress || _searchHasRenderedResults)

            {

                return;

            }


            if (_latestItems.Count > 0 && !IsLatestPanelShowingSkeletonRows())

            {

                return;

            }


            ShowSearchSkeletons();

        });

    }


    private void ShowSearchResultsEmptyState(string title, string detail)
    {
        _latestItems.Clear();
        TopLoadingBar.Visibility = Visibility.Collapsed;
        ScrollViewer.SetVerticalScrollBarVisibility(LatestPanel, ScrollBarVisibility.Auto);
        _latestItems.Add(BuildSearchEmptyStateCard(title, detail));
    }

    private FrameworkElement BuildSearchEmptyStateCard(string title, string detail)
    {
        var root = new Border
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(36, 32, 36, 32),
            Margin = new Thickness(0, 12, 0, 24),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        root.SetResourceReference(Border.BackgroundProperty, "ThemeSurface0D0D0DBrush");
        root.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");
        root.BorderThickness = new Thickness(1);

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var iconBadge = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(14),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 16),
        };
        iconBadge.SetResourceReference(Border.BackgroundProperty, "ThemeSurface141414Brush");
        iconBadge.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder282828Brush");
        iconBadge.BorderThickness = new Thickness(1);

        var path = new System.Windows.Shapes.Path
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M15.5 14h-.79l-.28-.27A6.471 6.471 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0C7.01 14 5 11.99 5 9.5S7.01 5 9.5 5 14 7.01 14 9.5 11.99 14 9.5 14z"),
        };
        path.SetResourceReference(System.Windows.Shapes.Path.FillProperty, "ThemeTextF2F2F2Brush");

        iconBadge.Child = path;
        stack.Children.Add(iconBadge);

        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(title) ? "No search results" : title.Trim(),
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 8),
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");
        stack.Children.Add(titleBlock);

        if (!string.IsNullOrWhiteSpace(detail))
        {
            var detailBlock = new TextBlock
            {
                Text = detail.Trim(),
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 460,
                Margin = new Thickness(0, 0, 0, 20),
            };
            detailBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");
            stack.Children.Add(detailBlock);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var clearBtn = new Button
        {
            Content = "Clear Search",
            Padding = new Thickness(20, 8, 20, 8),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 10, 0),
            Cursor = Cursors.Hand,
        };
        clearBtn.SetResourceReference(Button.StyleProperty, "BookmarkToolbarButtonStyle");
        clearBtn.Click += (s, e) =>
        {
            try
            {
                if (SearchTextBox is not null) SearchTextBox.Text = string.Empty;
                _searchSourceFilter = "all";
                OnHomeClick(s, e);
            }
            catch { }
        };
        actions.Children.Add(clearBtn);

        var homeBtn = new Button
        {
            Content = "Back to Home",
            Padding = new Thickness(20, 8, 20, 8),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
        };
        homeBtn.SetResourceReference(Button.StyleProperty, "BookmarkToolbarButtonStyle");
        homeBtn.Click += (s, e) => OnHomeClick(s, e);
        actions.Children.Add(homeBtn);

        stack.Children.Add(actions);

        root.Child = stack;
        return root;
    }


    private void AppendHeroTailSkeletons(int count)

    {

        for (var i = 0; i < count; i++)

        {

            HeroRailPanel.Children.Add(DashboardCardFactory.CreateHeroSkeleton());

        }

    }


    private void RemoveHeroTailSkeletons(int count)

    {

        var removed = 0;

        for (var i = HeroRailPanel.Children.Count - 1; i >= 0 && removed < count; i--)

        {

            if (HeroRailPanel.Children[i] is FrameworkElement { Tag: DashboardCardFactory.HeroSkeletonTag })

            {

                HeroRailPanel.Children.RemoveAt(i);

                removed++;

            }

        }

    }


    private int _dashboardLabelAccumulationVersion = -1;
    private readonly Dictionary<string, MangaCard> _dashboardLabelAccumulation = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<CancellationTokenSource> _dashboardLabelPendingStreams = new();

    private void BeginDashboardLabelAccumulation(int expectedVersion)
    {
        _dashboardLabelAccumulationVersion = expectedVersion;
        _dashboardLabelAccumulation.Clear();
        _dashboardLabelPendingStreams.Clear();
    }

    private void TrackDashboardLabelStreams(int expectedVersion)
    {
        if (expectedVersion != _dashboardLabelAccumulationVersion)
        {
            return;
        }

        if (_dashboardDeferredLatestCts is not null)
        {
            _dashboardLabelPendingStreams.Add(_dashboardDeferredLatestCts);
        }

        if (_dashboardDeferredPopularCts is not null)
        {
            _dashboardLabelPendingStreams.Add(_dashboardDeferredPopularCts);
        }

        if (_dashboardLabelPendingStreams.Count == 0)
        {
            FlushAccumulatedDashboardLabels(expectedVersion);
        }
    }

    private void AccumulateDashboardLabelCards(IEnumerable<MangaCard> cards, int expectedVersion)
    {
        if (expectedVersion != _dashboardLabelAccumulationVersion)
        {
            return;
        }

        foreach (var card in cards)
        {
            if (card is null)
            {
                continue;
            }

            _dashboardLabelAccumulation[BuildCardKey(card)] = card;
        }
    }

    private bool TryAccumulateDashboardLabelCards(IReadOnlyList<MangaCard> cards, int expectedVersion)
    {
        if (expectedVersion != _dashboardLabelAccumulationVersion)
        {
            return false;
        }

        AccumulateDashboardLabelCards(cards, expectedVersion);
        return true;
    }

    private void CompleteDashboardLabelStream(int expectedVersion, CancellationTokenSource stream)
    {
        if (expectedVersion != _dashboardLabelAccumulationVersion)
        {
            return;
        }

        _dashboardLabelPendingStreams.Remove(stream);
        if (_dashboardLabelPendingStreams.Count == 0)
        {
            FlushAccumulatedDashboardLabels(expectedVersion);
        }
    }

    private void FlushAccumulatedDashboardLabels(int expectedVersion)
    {
        if (expectedVersion != _dashboardLabelAccumulationVersion)
        {
            return;
        }

        _dashboardLabelAccumulationVersion = -1;
        var cards = _dashboardLabelAccumulation.Values.ToList();
        _dashboardLabelAccumulation.Clear();
        _dashboardLabelPendingStreams.Clear();
        EnforceLatestChapterLabelCacheLimits();
        if (cards.Count == 0)
        {
            return;
        }

        PopulateDashboardLabelsForced(cards, expectedVersion);
    }

    private void FlushAccumulatedDashboardLabelsIfSettled(int expectedVersion)
    {


        if (expectedVersion != _dashboardLabelAccumulationVersion
            || _dashboardLabelPendingStreams.Count > 0)
        {
            return;
        }

        FlushAccumulatedDashboardLabels(expectedVersion);
    }

    private void PopulateDashboardLabelsForced(IReadOnlyList<MangaCard> cards, int expectedVersion)
    {
        if (cards.Count == 0)
        {
            return;
        }


        _lastLabelPopUtc = DateTime.MinValue;
        _ = PopulateLatestChapterLabelsAsync(cards, expectedVersion);
    }


    private Dictionary<string, string>? _dashboardContinueMapCache;
    private int _dashboardContinueMapVersion = -1;

    private void CacheDashboardContinueMap(IReadOnlyList<MangaCard> cards, int expectedVersion)
    {
        _dashboardContinueMapCache = _isSearchModeActive ? null : BuildDashboardContinueMap(cards);
        _dashboardContinueMapVersion = expectedVersion;
    }

    private Dictionary<string, string> GetDashboardContinueMapForRender(IReadOnlyList<MangaCard> cards, int expectedVersion)
    {
        if (!_isSearchModeActive
            && _dashboardContinueMapVersion == expectedVersion
            && _dashboardContinueMapCache is { } cached)
        {
            var missing = false;
            foreach (var card in cards)
            {
                if (!cached.ContainsKey(BuildCardKey(card)))
                {
                    missing = true;
                    break;
                }
            }

            if (!missing)
            {
                return cached;
            }

            var extra = BuildDashboardContinueMap(cards);
            foreach (var (key, label) in extra)
            {
                cached[key] = label;
            }

            return cached;
        }

        var fresh = _isSearchModeActive ? [] : BuildDashboardContinueMap(cards);
        if (!_isSearchModeActive)
        {
            _dashboardContinueMapCache = fresh;
            _dashboardContinueMapVersion = expectedVersion;
        }

        return fresh;
    }


    private const int MaxLatestChapterLabelsPerSite = 400;
    private const int MaxLatestChapterLabelsTotal = 1500;

    private void EnforceLatestChapterLabelCacheLimits()
    {
        if (_latestChapterByCardKey.IsEmpty)
        {
            return;
        }

        var currentPrefix = $"{NormalizeSiteTag(_currentSite)}|";
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _latestChapterByCardKey.Keys)
        {
            var sitePrefix = SitePrefixOfLabelKey(key);
            counts[sitePrefix] = counts.TryGetValue(sitePrefix, out var count) ? count + 1 : 1;
        }

        var total = 0;
        var anySiteOverCap = false;
        foreach (var count in counts.Values)
        {
            total += count;
            anySiteOverCap |= count > MaxLatestChapterLabelsPerSite;
        }

        if (total <= MaxLatestChapterLabelsTotal && !anySiteOverCap)
        {
            return;
        }

        foreach (var key in _latestChapterByCardKey.Keys.ToList())
        {
            if (total <= MaxLatestChapterLabelsTotal && !anySiteOverCap)
            {
                break;
            }

            var sitePrefix = SitePrefixOfLabelKey(key);
            if (!counts.TryGetValue(sitePrefix, out var siteCount))
            {
                continue;
            }

            var siteOverCap = siteCount > MaxLatestChapterLabelsPerSite;
            if (total <= MaxLatestChapterLabelsTotal && !siteOverCap)
            {
                continue;
            }


            if (sitePrefix.Equals(currentPrefix, StringComparison.OrdinalIgnoreCase) && !siteOverCap)
            {
                continue;
            }

            if (_latestChapterByCardKey.TryRemove(key, out _))
            {
                counts[sitePrefix] = siteCount - 1;
                total--;
                if (siteCount - 1 <= MaxLatestChapterLabelsPerSite)
                {
                    anySiteOverCap = counts.Values.Any(count => count > MaxLatestChapterLabelsPerSite);
                }

                _latestChapterTextBlocks.Remove("latest|" + key);
                _latestChapterTextBlocks.Remove("popular|" + key);
            }
        }
    }

    private static string SitePrefixOfLabelKey(string key)
    {
        var separator = key.IndexOf('|');
        return separator > 0 ? key[..(separator + 1)] : string.Empty;
    }


    private DateTime _lastSourceCatalogRefreshUtc = DateTime.MinValue;
    private string? _lastSourceCatalogRefreshKey;

    private static string BuildSourceCatalogRefreshKey()
    {
        var prefs = UserPreferencesService.Instance;
        return $"{prefs.AppMediaMode}|{prefs.EnableAdultSources}";
    }

    private bool TrySkipAdapterRefreshForFreshWarmupSet()
    {
        if (_catalogSources.Count == 0)
        {
            return false;
        }

        if (!string.Equals(_lastSourceCatalogRefreshKey, BuildSourceCatalogRefreshKey(), StringComparison.Ordinal))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if (now - _lastSourceCatalogRefreshUtc > TimeSpan.FromMinutes(5))
        {
            return false;
        }


        foreach (var state in _sourceHomePayloadCache.Values)
        {
            if (now - state.CachedAtUtc <= SourceHomeReuseTtl)
            {
                return true;
            }
        }

        return false;
    }


    private static void ObserveDeferredRenderWorker(Task worker, string workerName)
    {
        worker.ContinueWith(
            static (task, state) =>
            {
                try
                {
                    var name = (string)state!;
                    var error = task.Exception?.GetBaseException();
                    AppLogger.Error(
                        "dashboard.render",
                        $"{name} failed.",
                        error ?? new InvalidOperationException($"{name} faulted."));
                }
                catch
                {
                }
            },
            workerName,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ScheduleDeferredHeroCardsRender(

        IReadOnlyList<MangaCard> deferredCards,

        int expectedVersion,

        int visualIndexStart)

    {

        if (deferredCards.Count == 0)

        {

            return;

        }


        var cts = CreateDashboardDeferredRenderCts();

        UiCts.CancelAndReplace(ref _dashboardDeferredRenderCts, cts);


        var tailSkeletons = Math.Min(DeferredHeroSkeletonTailCount, deferredCards.Count);

        AppendHeroTailSkeletons(tailSkeletons);

        ObserveDeferredRenderWorker(RenderDeferredHeroCardsAsync(deferredCards, expectedVersion, visualIndexStart, tailSkeletons, cts), nameof(RenderDeferredHeroCardsAsync));

    }


    private async Task RenderDeferredHeroCardsAsync(

        IReadOnlyList<MangaCard> deferredCards,

        int expectedVersion,

        int visualIndexStart,

        int tailSkeletonCount,

        CancellationTokenSource cts)

    {

        var tailSkeletonsRemoved = false;

        try

        {

            await Task.Delay(DeferredRenderInitialDelayMs, cts.Token);

            if (cts.IsCancellationRequested || expectedVersion != _loadVersion)

            {

                return;

            }


            RemoveHeroTailSkeletons(tailSkeletonCount);

            tailSkeletonsRemoved = true;

            var heroChunks = DashboardRenderer.ChunkCards(deferredCards, DeferredHeroChunkSize);
            var renderedHeroCount = 0;
            for (var chunkIndex = 0; chunkIndex < heroChunks.Count; chunkIndex++)
            {
                if (cts.IsCancellationRequested || expectedVersion != _loadVersion)
                {
                    return;
                }

                if (chunkIndex > 0)
                {
                    await Task.Delay(DeferredRenderChunkDelayMs, cts.Token);
                    if (cts.IsCancellationRequested || expectedVersion != _loadVersion)
                    {
                        return;
                    }
                }

                var chunk = heroChunks[chunkIndex];
                await RenderHeroCardsAsync(
                    chunk,
                    expectedVersion,
                    visualIndexStart + renderedHeroCount,
                    animate: false,
                    cancellationToken: cts.Token,
                    clearExisting: false);
                renderedHeroCount += chunk.Count;
            }

            EnsureHeroAutoScrollRunning();

        }

        catch (OperationCanceledException)

        {


        }

        finally

        {

            if (!tailSkeletonsRemoved)

            {

                RemoveHeroTailSkeletons(tailSkeletonCount);

            }


            if (ReferenceEquals(_dashboardDeferredRenderCts, cts))

            {

                _dashboardDeferredRenderCts = null;

            }


            cts.Dispose();

        }

    }


    private void ScheduleDeferredLatestCardsRender(

        IReadOnlyList<MangaCard> deferredCards,

        int expectedVersion)

    {

        if (deferredCards.Count == 0)

        {

            return;

        }


        var cts = CreateDashboardDeferredRenderCts();

        UiCts.CancelAndReplace(ref _dashboardDeferredLatestCts, cts);


        var tailRows = Math.Min(

            DeferredLatestSkeletonTailRowCount,

            DashboardRenderer.GetLatestRowCount(deferredCards.Count, _isSearchModeActive));

        AppendLatestTailSkeletonRows(tailRows);

        ObserveDeferredRenderWorker(RenderDeferredLatestCardsAsync(deferredCards, expectedVersion, tailRows, cts), nameof(RenderDeferredLatestCardsAsync));

    }


    private async Task RenderDeferredLatestCardsAsync(

        IReadOnlyList<MangaCard> deferredCards,

        int expectedVersion,

        int tailSkeletonRowCount,

        CancellationTokenSource cts)

    {

        var tailSkeletonsRemoved = false;

        try

        {

            await Task.Delay(DeferredRenderInitialDelayMs + DeferredRenderChunkDelayMs, cts.Token);

            if (cts.IsCancellationRequested || expectedVersion != _loadVersion)

            {

                return;

            }


            RemoveLatestTailSkeletonRows(tailSkeletonRowCount);

            tailSkeletonsRemoved = true;

            var latestChunks = DashboardRenderer.ChunkCards(deferredCards, DeferredLatestChunkSize);
            for (var chunkIndex = 0; chunkIndex < latestChunks.Count; chunkIndex++)
            {
                if (cts.IsCancellationRequested || expectedVersion != _loadVersion)
                {
                    return;
                }

                if (chunkIndex > 0)
                {
                    await Task.Delay(DeferredRenderChunkDelayMs, cts.Token);
                    if (cts.IsCancellationRequested || expectedVersion != _loadVersion)
                    {
                        return;
                    }
                }

                var chunk = latestChunks[chunkIndex];


                await RenderLatestCardsAsync(
                    chunk,
                    expectedVersion,
                    append: true,
                    animateRows: false,
                    hydrateLatestLabels: false,
                    cancellationToken: cts.Token);
                AccumulateDashboardLabelCards(chunk, expectedVersion);
            }

            if (expectedVersion == _loadVersion && !cts.IsCancellationRequested)

            {

                RefreshLatestLoadMoreButton();

            }

        }

        catch (OperationCanceledException)

        {


        }

        finally

        {

            CompleteDashboardLabelStream(expectedVersion, cts);

            if (!tailSkeletonsRemoved)

            {

                RemoveLatestTailSkeletonRows(tailSkeletonRowCount);

            }


            if (ReferenceEquals(_dashboardDeferredLatestCts, cts))

            {

                _dashboardDeferredLatestCts = null;

            }


            cts.Dispose();

        }

    }


    private void ScheduleDeferredPopularCardsRender(

        IReadOnlyList<MangaCard> deferredCards,

        int expectedVersion,

        int visualIndexStart)

    {

        if (deferredCards.Count == 0)

        {

            return;

        }


        var cts = CreateDashboardDeferredRenderCts();

        UiCts.CancelAndReplace(ref _dashboardDeferredPopularCts, cts);


        var tailSkeletons = Math.Min(
            Math.Max(DeferredPopularSkeletonTailCount, ResolvePopularFillCount() / 2),
            deferredCards.Count);

        AppendPopularTailSkeletons(tailSkeletons);

        ObserveDeferredRenderWorker(RenderDeferredPopularCardsAsync(deferredCards, expectedVersion, visualIndexStart, tailSkeletons, cts), nameof(RenderDeferredPopularCardsAsync));

    }


    private async Task RenderDeferredPopularCardsAsync(

        IReadOnlyList<MangaCard> deferredCards,

        int expectedVersion,

        int visualIndexStart,

        int tailSkeletonCount,

        CancellationTokenSource cts)

    {

        var tailSkeletonsRemoved = false;

        try

        {

            await Task.Delay(DeferredRenderInitialDelayMs + (DeferredRenderChunkDelayMs * 2), cts.Token);

            if (cts.IsCancellationRequested || expectedVersion != _loadVersion)

            {

                return;

            }


            RemovePopularTailSkeletons(tailSkeletonCount);

            tailSkeletonsRemoved = true;

            var popularChunks = DashboardRenderer.ChunkCards(deferredCards, DeferredPopularChunkSize);
            var renderedPopularCount = 0;
            for (var chunkIndex = 0; chunkIndex < popularChunks.Count; chunkIndex++)
            {
                if (cts.IsCancellationRequested || expectedVersion != _loadVersion)
                {
                    return;
                }

                if (chunkIndex > 0)
                {
                    await Task.Delay(DeferredRenderChunkDelayMs, cts.Token);
                    if (cts.IsCancellationRequested || expectedVersion != _loadVersion)
                    {
                        return;
                    }
                }

                var chunk = popularChunks[chunkIndex];


                await RenderPopularCardsAsync(
                    chunk,
                    expectedVersion,
                    startingRank: visualIndexStart + renderedPopularCount + 1,
                    visualIndexStart: visualIndexStart + renderedPopularCount,
                    animate: false,
                    cancellationToken: cts.Token,
                    clearExisting: false,
                    hydrateLatestLabels: false);
                AccumulateDashboardLabelCards(chunk, expectedVersion);
                renderedPopularCount += chunk.Count;
            }

        }

        catch (OperationCanceledException)

        {


        }

        finally

        {

            CompleteDashboardLabelStream(expectedVersion, cts);

            if (!tailSkeletonsRemoved)

            {

                RemovePopularTailSkeletons(tailSkeletonCount);

            }


            if (ReferenceEquals(_dashboardDeferredPopularCts, cts))

            {

                _dashboardDeferredPopularCts = null;

            }


            cts.Dispose();

        }

    }


    private void AppendLatestTailSkeletonRows(int rowCount)
    {
        if (rowCount <= 0 || !CanTouchUi())
        {
            return;
        }

        var columns = DashboardRenderer.GetLatestColumnCount(_isSearchModeActive);


        if (_isSearchModeActive)
        {
            TryFillTrailingLatestRowWithSkeletons(columns);
        }

        for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
        {
            var row = DashboardCardFactory.CreateLatestRowGrid(columns);
            row.Tag = LatestSkeletonRowTag;

            for (var c = 0; c < columns; c++)
            {
                var skeleton = DashboardCardFactory.CreateLatestSkeleton();
                Grid.SetColumn(skeleton, c * 2);
                row.Children.Add(skeleton);
            }

            _latestItems.Add(row);
        }
    }


    private void TryFillTrailingLatestRowWithSkeletons(int columns)
    {
        if (columns <= 1 || _latestItems.Count == 0)
        {
            return;
        }

        Grid? lastContentRow = null;
        for (var i = _latestItems.Count - 1; i >= 0; i--)
        {
            if (_latestItems[i] is not FrameworkElement fe)
            {
                continue;
            }


            if (fe.Tag is string tag
                && string.Equals(tag, LatestSkeletonRowTag, StringComparison.Ordinal))
            {
                continue;
            }

            if (fe is Grid grid)
            {
                lastContentRow = grid;
            }

            break;
        }

        if (lastContentRow is null)
        {
            return;
        }

        var occupiedSlots = 0;
        foreach (UIElement child in lastContentRow.Children)
        {

            if (Grid.GetColumn(child) % 2 == 0)
            {
                occupiedSlots++;
            }
        }

        for (var c = occupiedSlots; c < columns; c++)
        {
            var skeleton = DashboardCardFactory.CreateLatestSkeleton();
            Grid.SetColumn(skeleton, c * 2);
            lastContentRow.Children.Add(skeleton);
        }
    }


    private void RemoveLatestTailSkeletonRows(int rowCount)

    {

        var removed = 0;

        for (var i = _latestItems.Count - 1; i >= 0 && removed < rowCount; i--)

        {

            if (_latestItems[i] is FrameworkElement { Tag: LatestSkeletonRowTag })

            {

                _latestItems.RemoveAt(i);

                removed++;

            }

        }

    }


    private void AppendPopularTailSkeletons(int count)

    {

        for (var i = 0; i < count; i++)

        {

            var skeleton = DashboardCardFactory.CreatePopularSkeleton();

            if (skeleton is FrameworkElement element)

            {

                element.Tag = PopularSkeletonTag;

            }


            _popularItems.Add(skeleton);

        }

    }


    private void RemovePopularTailSkeletons(int count)

    {

        var removed = 0;

        for (var i = _popularItems.Count - 1; i >= 0 && removed < count; i--)

        {

            if (_popularItems[i] is FrameworkElement { Tag: PopularSkeletonTag })

            {

                _popularItems.RemoveAt(i);

                removed++;

            }

        }

    }


private bool TryRestoreDashboardFromSeries()

    {

        CancelPendingDashboardDeferredRenders();


        switch (_dashboardSection)

        {

            case DashboardSectionMode.Bookmarks:

                if (!HasCachedBookmarkDashboardPanels())

                {

                    return false;

                }


                ShowDashboardMode(animate: ShouldAnimateViewTransition(true));

                SetDashboardBookmarkMode(true);

                UpdateTopNavActivePill(immediate: true);


                ScheduleLatestScrollUiRefresh();

                ScheduleCoverRehydrateAfterRestore();

                return true;

            case DashboardSectionMode.History:

                if (!HasCachedHistoryDashboardPanels())

                {

                    return false;

                }


                ShowDashboardMode(animate: ShouldAnimateViewTransition(true));

                SetDashboardBookmarkMode(false);
                SyncDashboardChromeForCurrentSection();

                UpdateTopNavActivePill(immediate: true);

                SetLoadingState(false);


                ScheduleLatestScrollUiRefresh();

                ScheduleCoverRehydrateAfterRestore();

                return true;

            case DashboardSectionMode.Downloaded:

                if (!HasCachedDownloadedDashboardPanels())

                {

                    return false;

                }


                ShowDashboardMode(animate: ShouldAnimateViewTransition(true));

                SetDashboardBookmarkMode(false);
                SyncDashboardChromeForCurrentSection();

                UpdateTopNavActivePill(immediate: true);


                ScheduleLatestScrollUiRefresh();

                ScheduleCoverRehydrateAfterRestore();

                return true;

            case DashboardSectionMode.Insights:

                PopulateInsightsView();

                ShowInsightsMode(animate: false);

                UpdateTopNavActivePill(immediate: true);

                return true;

            default:


                if (_isSearchModeActive && HasValidCachedSearchDashboardPanels())
                {
                    ShowDashboardMode(animate: ShouldAnimateViewTransition(true));
                    SetDashboardBookmarkMode(false);
                    UpdateTopNavActivePill(immediate: true);
                    ApplySearchLayoutForDashboardRestore();
                    HideHeroRailInstant();
                    StopHeroAutoScroll();
                    ScheduleLatestScrollUiRefresh();
                    ScheduleCoverRehydrateAfterRestore();
                    return true;
                }


                if (_isSearchModeActive)
                {
                    _isSearchModeActive = false;
                    SetSearchModeLayout(active: false, animate: false);
                }

                if (HasRenderedHomeDashboardCards())
                {
                    ShowDashboardMode(animate: ShouldAnimateViewTransition(true));
                    SetDashboardBookmarkMode(false);
                    RestorePopularSection();
                    UpdateTopNavActivePill(immediate: true);

                    if (HeroRailPanel is not null &&
                        HeroRailPanel.Children.Count == 0 &&
                        _homePayload is not null &&
                        (_homePayload.Updated.Count > 0 || _homePayload.Popular.Count > 0))
                    {
                        _ = SoftRefillHeroFromHomePayloadAsync();
                    }

                    SyncDashboardChromeForCurrentSection();
                    EnsureHeroAutoScrollRunning();
                    SetLoadingState(false);
                    TopLoadingBar.Visibility = Visibility.Collapsed;
                    ScheduleLatestScrollUiRefresh();
                    ScheduleCoverRehydrateAfterRestore();
                    return true;
                }

                return false;

        }

    }


    private void CancelPendingDashboardPopulation()

    {

        UiCts.CancelAndClear(ref _dashboardDeferredRenderCts);

        UiCts.CancelAndClear(ref _dashboardDeferredLatestCts);

        UiCts.CancelAndClear(ref _dashboardDeferredPopularCts);

        UiCts.CancelAndClear(ref _sourceRefreshCts);

        try

        {

            SetLoadingState(false);

            TopLoadingBar.Visibility = Visibility.Collapsed;

        }

        catch

        {


        }

    }


    private static void AnimateTranslateY(TranslateTransform transform, double from, double to, int durationMs = UiMotionViewMs)

    {

        transform.BeginAnimation(TranslateTransform.YProperty, null);

        transform.Y = from;

        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs))

        {

            EasingFunction = Application.Current?.FindResource("EaseOutCubic") as CubicEase ?? new CubicEase { EasingMode = EasingMode.EaseOut },

        });

    }


    private static (ScaleTransform, TranslateTransform) EnsureScaleAndTranslateTransform(UIElement element)

    {

        if (element is null) throw new ArgumentNullException(nameof(element));


        ScaleTransform? scale = null;

        TranslateTransform? translate = null;


        if (element.RenderTransform is TransformGroup group)

        {

            foreach (var child in group.Children)

            {

                if (child is ScaleTransform s) scale = s;

                if (child is TranslateTransform t) translate = t;

            }


            if (scale is null)

            {

                scale = new ScaleTransform(1, 1);

                group.Children.Insert(0, scale);

            }


            if (translate is null)

            {

                translate = new TranslateTransform(0, 0);

                group.Children.Add(translate);

            }


            return (scale, translate);

        }


        if (element.RenderTransform is ScaleTransform sOnly)

        {

            scale = sOnly;

            translate = new TranslateTransform(0, 0);

            var newGroup = new TransformGroup();

            newGroup.Children.Add(scale);

            newGroup.Children.Add(translate);

            element.RenderTransform = newGroup;

            return (scale, translate);

        }


        var newScale = new ScaleTransform(1, 1);

        var newTranslate = new TranslateTransform(0, 0);

        var tg = new TransformGroup();

        tg.Children.Add(newScale);

        tg.Children.Add(newTranslate);

        element.RenderTransform = tg;

        return (newScale, newTranslate);

    }


    private void AnimateLatestBackToTopButtonClick()

    {

        if (LatestBackToTopButton is null) return;

        var (scale, _) = EnsureScaleAndTranslateTransform(LatestBackToTopButton);

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var pop = new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(280))

        {

            EasingFunction = new BackEase { Amplitude = 0.6, EasingMode = EasingMode.EaseOut }

        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop.Clone());

    }


    private void OnTopCommandBarSizeChanged(object sender, SizeChangedEventArgs e)

    {

        ApplyTopCommandBarResponsiveLayout(e.NewSize.Width);

    }


    private void OnSearchHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSearchScopeToggleTooltip();


        if (SearchActionColumn is not null)
        {
            SearchActionColumn.Width = GridLength.Auto;
        }
    }


    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)

    {

        UpdateSearchFocusVisual(SearchTextBox?.IsKeyboardFocusWithin == true);

    }


    private void OnSearchAllSourcesToggleChanged(object sender, RoutedEventArgs e)

    {

        UpdateSearchScopeToggleTooltip();

        if (!IsSearchAllSourcesEnabled() &&

            string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))

        {

            StatusTextBlock.Text = "Select a specific source, or enable the globe icon to search all sources.";

        }

    }


    private void PopulateSourceAdapterOptionsFromLocal()

    {

        var catalogSources = BuildSourceCatalog(

            SiteNameHelper.GetBrowsableSitesForMode(
                UserPreferencesService.Instance.AppMediaMode,
                UserPreferencesService.Instance.EnableAdultSources));


        ApplySourceCatalog(catalogSources);

    }


    private async Task PopulateSourceAdapterOptionsAsync()

    {


        if (TrySkipAdapterRefreshForFreshWarmupSet())
        {
            return;
        }

        IReadOnlyList<string> sources = [];

        try

        {

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));

            sources = await _scraperService.GetAvailableSourcesAsync(cts.Token);

        }

        catch

        {

            sources = SiteNameHelper.GetBrowsableSitesForMode(
                UserPreferencesService.Instance.AppMediaMode,
                UserPreferencesService.Instance.EnableAdultSources);

        }


        var mode = UserPreferencesService.Instance.AppMediaMode;
        var normalizedSources = sources

            .Select(NormalizeSiteTag)

            .Where(s => mode == Nf10.Core.Models.AppMediaMode.LightNovel
                ? SiteNameHelper.IsLightNovelSite(s)
                : SiteNameHelper.IsBrowsableSite(s, UserPreferencesService.Instance.EnableAdultSources)
                    && SiteNameHelper.SiteBelongsToMode(s, mode))

            .Distinct(StringComparer.OrdinalIgnoreCase)

            .OrderBy(GetSourceOrder)

            .ThenBy(s => s, StringComparer.OrdinalIgnoreCase)

            .ToList();


        if (normalizedSources.Count == 0)

        {

            normalizedSources = BuildSourceCatalog(

                SiteNameHelper.GetBrowsableSitesForMode(
                    mode,
                    UserPreferencesService.Instance.EnableAdultSources));

        }

        else

        {

            normalizedSources = BuildSourceCatalog(normalizedSources);

        }


        ApplySourceCatalog(normalizedSources);

    }


    private static List<string> BuildSourceCatalog(IEnumerable<string> sites)

    {

        return sites

            .Select(SiteNameHelper.NormalizeLooseTag)

            .Where(s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s, "all", StringComparison.OrdinalIgnoreCase))

            .Distinct(StringComparer.OrdinalIgnoreCase)

            .OrderBy(GetSourceOrder)

            .ThenBy(s => s, StringComparer.OrdinalIgnoreCase)

            .ToList();

    }


    private static List<string> FilterEnabledSources(IReadOnlyList<string> catalogSources)

    {

        var prefs = UserPreferencesService.Instance;

        return catalogSources

            .Where(prefs.IsSourceEnabled)

            .Distinct(StringComparer.OrdinalIgnoreCase)

            .ToList();

    }


    private void ApplySourceCatalog(IReadOnlyList<string> catalogSources)

    {

        _catalogSources.Clear();

        _catalogSources.AddRange(catalogSources);
        _lastSourceCatalogRefreshKey = BuildSourceCatalogRefreshKey();
        _lastSourceCatalogRefreshUtc = DateTime.UtcNow;

        UserPreferencesService.Instance.PruneDisabledSources(catalogSources);

        ApplySourceAdapterOptions(FilterEnabledSources(catalogSources));

    }


    private void ApplySourceAdapterOptions(IReadOnlyList<string> normalizedSources)

    {

        if (normalizedSources.Count == 0

            && !string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase))

        {

            _currentSite = "all";

        }


        if (normalizedSources.Count > 0

            && !string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase)

            && !normalizedSources.Contains(_currentSite, StringComparer.OrdinalIgnoreCase))

        {

            _currentSite = normalizedSources[0];

        }


        _adapterSources.Clear();

        _adapterSources.AddRange(normalizedSources);

        UpdateSearchScopeToggleTooltip();

        UpdateSourcePickerButtonUi();

    }


    private void SyncSourceSelectionUi(string site)

    {

        site = NormalizeSiteTag(site);

        if (string.IsNullOrWhiteSpace(site))

        {

            return;

        }


        _currentSite = site;

        UpdateSourcePickerButtonUi();

        UpdateSearchScopeToggleTooltip();

    }


    private void UpdateSourcePickerButtonUi()

    {

        SourcePickerLabel.Text = SiteNameHelper.FormatDisplayName(_currentSite);

        SourcePickerIcon.Source = SourceIconService.GetIcon(

            _currentSite,

            UserPreferencesService.Instance.EnableAdultSources);

    }


    private async void OnSourcePickerButtonClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_catalogSources.Count == 0)
            {
                return;
            }

            var picker = new SourcePickerWindow(
                this,
                _currentSite,
                _catalogSources,
                UserPreferencesService.Instance.EnableAdultSources,
                reloadSourcesAsync: async () =>
                {
                    await RebuildSourcesAfterCatalogPreferenceChangeAsync();
                    return _catalogSources;
                });

            var accepted = picker.ShowDialog() == true;
            if (!accepted && !picker.SourcesChanged)
            {
                return;
            }

            if (picker.SourcesChanged)
            {
                await RebuildSourcesAfterCatalogPreferenceChangeAsync();
            }

            if (!string.IsNullOrWhiteSpace(picker.SelectedSiteTag))
            {
                var site = NormalizeSiteTag(picker.SelectedSiteTag);
                if (_isInitialized)
                {
                    await ApplySourceSelectionAsync(site);
                }
                else
                {
                    SyncSourceSelectionUi(site);
                }
            }
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.source_picker", "Unhandled exception in OnSourcePickerButtonClick", ex);
        }
    }


    private async Task RebuildSourcesAfterCatalogPreferenceChangeAsync()

    {

        var enabled = FilterEnabledSources(_catalogSources);

        if (!string.Equals(_currentSite, "all", StringComparison.OrdinalIgnoreCase)

            && !UserPreferencesService.Instance.IsSourceEnabled(_currentSite))

        {

            var fallback = enabled.Count > 0 ? enabled[0] : "all";

            ApplySourceAdapterOptions(enabled);

            if (_isInitialized)

            {

                await ApplySourceSelectionAsync(fallback, forceReload: true);

            }

            else

            {

                SyncSourceSelectionUi(fallback);

            }


            return;

        }


        ApplySourceAdapterOptions(enabled);

    }


    private void SeedPreloadedHomePayloadCache(Dictionary<string, HomePayload> preloaded)

    {

        foreach (var pair in preloaded)

        {

            if ((pair.Value.Updated.Count + pair.Value.Popular.Count) == 0)

            {

                continue;

            }


            RememberSourcePayload(pair.Key, pair.Value);

        }

    }


    private bool HasPreloadedHomePayload(string site) => HasWarmSourcePayload(site);


    private bool HasWarmSourcePayload(string site)

    {

        return TryResolveWarmSourcePayload(site, out _);

    }


    private bool TryResolveWarmSourcePayload(string site, out HomePayload payload)

    {

        if (TryGetWarmSourcePayload(site, out payload))

        {

            return true;

        }


        if (PythonScraperService.TryGetWarmHomePayload(site, out var scraperPayload) && scraperPayload is not null)

        {

            RememberSourcePayload(site, scraperPayload);

            payload = scraperPayload;

            return true;

        }


        payload = new HomePayload();

        return false;

    }


    private bool ShouldRefreshSourceHomeInBackground(string site)

    {

        if (!_sourceHomePayloadCache.TryGetValue(site, out var state))

        {

            return true;

        }


        return DateTime.UtcNow - state.CachedAtUtc > SourceBackgroundRefreshMinAge;

    }


    private void SeedLatestFeedStatesFromPreloaded(Dictionary<string, HomePayload> preloaded)

    {

        foreach (var pair in preloaded)

        {

            if (pair.Value.Updated.Count == 0)

            {

                continue;

            }


            var state = new LatestFeedState();

            state.TryAddCards(pair.Value.Updated);


            state.NextOffset = 0;

            state.HasMore = false;

            state.PaginationInitialized = false;

            state.LastUpdatedUtc = DateTime.UtcNow;

            _latestFeedStates[pair.Key] = state;

        }


        PruneExpiredLatestFeedStates();

    }


    private void UpdateSourceHeader(bool announce = false)
        => UpdateSourceHeaderForSource(_currentSite, announce);


    private void UpdateSourceHeaderForSource(string? source, bool announce)
    {
        var label = $"Now showing {SiteNameHelper.FormatDisplayName(source)}";
        SourcePillText.Text = label;
        SourcePillText.ToolTip = label;
        SourcePillBorder.ToolTip = label;


        if (!announce || !ShouldRunDecorativeAnimations)
        {
            _sourcePillLifetimeVersion++;
            SourcePillBorder.BeginAnimation(OpacityProperty, null);
            SourcePillBorder.Opacity = 0;
            return;
        }

        var lifetimeVersion = ++_sourcePillLifetimeVersion;

        SourcePillBorder.BeginAnimation(OpacityProperty, null);
        SourcePillBorder.Opacity = 0;

        var fade = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(1840),
        };
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1660))));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1840)), new CubicEase { EasingMode = EasingMode.EaseOut }));

        fade.Completed += (_, _) =>
        {
            if (lifetimeVersion == _sourcePillLifetimeVersion)
            {
                SourcePillBorder.Opacity = 0;
            }
        };
        SourcePillBorder.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }


    private void UpdateTopNavActivePill(bool immediate = false)

    {

        if (_isWindowClosed ||
            !IsLoaded ||
            Dispatcher.HasShutdownStarted ||
            Dispatcher.HasShutdownFinished)

        {

            return;

        }


        var target = _dashboardSection switch

        {

            DashboardSectionMode.History => HistoryButton,

            DashboardSectionMode.Bookmarks => BookmarksButton,

            DashboardSectionMode.Downloaded => DownloadedButton,

            DashboardSectionMode.Insights => InsightsButton,

            _ => HomeButton,

        };


        var priority = immediate ? DispatcherPriority.Input : DispatcherPriority.Render;

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isWindowClosed)
            {
                MoveTopNavActivePillTo(target, immediate);
            }
        }), priority);

    }


    private void MoveTopNavActivePillTo(Button targetButton, bool immediate)

    {

        if (TopNavHost is null || targetButton is null ||

            TopNavHost.ActualWidth <= 0 || targetButton.ActualWidth <= 0)

        {

            return;

        }


        var offset = targetButton.TransformToAncestor(TopNavHost).Transform(new Point(0, 0)).X;

        var targetWidth = targetButton.ActualWidth;

        var transform = TopNavActivePillTransform;


        if (immediate)

        {

            TopNavActivePill.BeginAnimation(FrameworkElement.WidthProperty, null);

            transform.BeginAnimation(TranslateTransform.XProperty, null);

            TopNavActivePill.BeginAnimation(OpacityProperty, null);

            TopNavActivePill.Width = targetWidth;

            transform.X = offset;

            TopNavActivePill.Opacity = 0.56;

            return;

        }


        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };


        TopNavActivePill.BeginAnimation(FrameworkElement.WidthProperty, null);
        TopNavActivePill.Width = targetWidth;


        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(transform.X, offset, TimeSpan.FromMilliseconds(250))

        {

            EasingFunction = ease,

        });


        var presentedOpacity = TopNavActivePill.Opacity;

        TopNavActivePill.BeginAnimation(OpacityProperty, null);

        TopNavActivePill.Opacity = 0.56;

        var opacityPulse = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(160),
            FillBehavior = FillBehavior.Stop,
        };

        opacityPulse.KeyFrames.Add(new DiscreteDoubleKeyFrame(presentedOpacity, KeyTime.FromTimeSpan(TimeSpan.Zero)));

        opacityPulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.62, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80)), ease));

        opacityPulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.56, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), ease));

        TopNavActivePill.BeginAnimation(OpacityProperty, opacityPulse, HandoffBehavior.SnapshotAndReplace);

    }


    private async void OnSearchClick(object sender, RoutedEventArgs e)

    {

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

            AppLogger.Error("mainwindow", "OnSearchClick failed.", ex);

        }

    }


    private async void OnRefreshClick(object sender, RoutedEventArgs e)

    {

        if (ProfileGrid.Visibility == Visibility.Visible)

        {

            return;

        }


        StartRefreshIconSpin();

        try
        {
            await RefreshCurrentViewAsync();
        }
        catch (OperationCanceledException)
        {

            if (CanTouchUi())
            {
                StatusTextBlock.Text = "Refresh canceled or timed out. Check your connection and try again.";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnRefreshClick failed.", ex);
            if (CanTouchUi())
            {
                StatusTextBlock.Text = UiCopy.CouldNotLoad("refresh", ex.Message);
            }
        }
        finally
        {
            StopRefreshIconSpin();
        }

    }


    internal void ClearDashboardCaches()

    {

        _sourceHomePayloadCache.Clear();

        _latestFeedStates.Clear();

        _latestChapterByCardKey.Clear();

        _latestChapterTextBlocks.Clear();

    }


    internal void PruneDashboardMemoryCaches(string? retainSite = null)

    {

        PruneExpiredSourceHomePayloadCache(retainSite);

        PruneExpiredLatestFeedStates(retainSite);


        retainSite = string.IsNullOrWhiteSpace(retainSite) ? null : NormalizeSiteTag(retainSite);

        var sites = _latestChapterByCardKey.Keys

            .Select(key => key.Split('|', 2)[0])

            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))

            .Distinct(StringComparer.OrdinalIgnoreCase)

            .ToList();


        foreach (var site in sites)

        {

            if (retainSite is not null &&

                string.Equals(site, retainSite, StringComparison.OrdinalIgnoreCase))

            {

                continue;

            }


            PruneChapterLabelCachesForSite(site);

        }

    }


    private void PruneExpiredSourceHomePayloadCache(string? retainSite = null)

    {

        var now = DateTime.UtcNow;

        var expired = _sourceHomePayloadCache

            .Where(pair => !string.Equals(pair.Key, retainSite, StringComparison.OrdinalIgnoreCase)

                && now - pair.Value.CachedAtUtc > SourceHomeReuseTtl)

            .Select(pair => pair.Key)

            .ToList();


        foreach (var site in expired)

        {

            _sourceHomePayloadCache.Remove(site);

        }


        EnforceSourceHomePayloadCacheLimit(retainSite);

    }


    private void PruneExpiredLatestFeedStates(string? retainSite = null)

    {

        var now = DateTime.UtcNow;

        var expired = _latestFeedStates

            .Where(pair => !string.Equals(pair.Key, retainSite, StringComparison.OrdinalIgnoreCase)

                && now - pair.Value.LastUpdatedUtc > LatestFeedReuseTtl)

            .Select(pair => pair.Key)

            .ToList();


        foreach (var site in expired)

        {

            _latestFeedStates.Remove(site);

        }


        EnforceLatestFeedStateLimit(retainSite);

    }


    private void EnforceSourceHomePayloadCacheLimit(string? retainSite = null)

    {

        if (_sourceHomePayloadCache.Count <= MaxSourceHomePayloadCacheEntries)

        {

            return;

        }


        var overflow = _sourceHomePayloadCache.Count - MaxSourceHomePayloadCacheEntries;

        var toEvict = _sourceHomePayloadCache

            .Where(pair => !string.Equals(pair.Key, retainSite, StringComparison.OrdinalIgnoreCase))

            .OrderBy(pair => pair.Value.CachedAtUtc)

            .Take(overflow)

            .Select(pair => pair.Key)

            .ToList();


        foreach (var site in toEvict)

        {

            _sourceHomePayloadCache.Remove(site);

        }

    }


    private void EnforceLatestFeedStateLimit(string? retainSite = null)

    {

        if (_latestFeedStates.Count <= MaxLatestFeedStateEntries)

        {

            return;

        }


        var overflow = _latestFeedStates.Count - MaxLatestFeedStateEntries;

        var toEvict = _latestFeedStates

            .Where(pair => !string.Equals(pair.Key, retainSite, StringComparison.OrdinalIgnoreCase))

            .OrderBy(pair => pair.Value.LastUpdatedUtc)

            .Take(overflow)

            .Select(pair => pair.Key)

            .ToList();


        foreach (var site in toEvict)

        {

            _latestFeedStates.Remove(site);

        }

    }


    internal void PruneChapterLabelCachesForSite(string site)

    {

        if (string.IsNullOrWhiteSpace(site) || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))

        {

            return;

        }


        var prefix = $"{NormalizeSiteTag(site)}|";

        var toRemove = _latestChapterByCardKey.Keys

            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

            .ToList();

        foreach (var key in toRemove)

        {

            _latestChapterByCardKey.TryRemove(key, out _);

            _latestChapterTextBlocks.Remove("latest|" + key);
            _latestChapterTextBlocks.Remove("popular|" + key);

        }

    }


    internal void ClearSiteDashboardCaches(string site)

    {

        if (string.IsNullOrWhiteSpace(site) || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))

        {

            return;

        }


        site = NormalizeSiteTag(site);

        _sourceHomePayloadCache.Remove(site);

        _latestFeedStates.Remove(site);

        PruneChapterLabelCachesForSite(site);

    }


    internal static void ClearSharedCaches()

    {

        Interlocked.Increment(ref _coverCacheEpoch);

        lock (_coverBitmapCacheLock)

        {

            _coverBitmapCache.Clear();

            _coverBitmapStrongCache.Clear();
            _coverBitmapStrongCacheBytes.Clear();
            _coverBitmapStrongBytes = 0;

            _coverBitmapCacheNodes.Clear();

            _coverBitmapStrongNodes.Clear();

            _coverBitmapLru.Clear();

            _coverBitmapStrongLru.Clear();

        }


        _coverBitmapInFlight.Clear();
        _coverBitmapCreationLocks.Clear();

    }


    private void ClearApplicationRefreshCaches()

    {

        ApplicationCacheCoordinator.ClearAllCaches(includeUiCaches: true);

    }


    private async Task RefreshCurrentViewAsync()

    {

        ClearApplicationRefreshCaches();

        StatusTextBlock.Text = "Refreshing...";


        if (SeriesScrollViewer.Visibility == Visibility.Visible && _activeSeriesDetails is not null)

        {

            var card = new MangaCard

            {

                Id = _activeSeriesDetails.Id,

                Title = _activeSeriesDetails.Title,

                ImageUrl = _activeSeriesDetails.ImageUrl,

                Source = string.IsNullOrWhiteSpace(_activeSeriesDetails.Source) ? _activeSeriesSite : _activeSeriesDetails.Source,

            };


            if (!string.IsNullOrWhiteSpace(card.ImageUrl))

            {

                ImageCacheService.Instance.InvalidateUrl(card.ImageUrl);

            }


            await OpenSeriesAsync(card);

            return;

        }


        if (_isBookmarksDashboardActive)

        {

            PrepareLeavingSeriesForDashboardNavigation();


            foreach (var row in _bookmarkRows)

            {

                var key = BuildBookmarkKey(row);

                _latestChapterByCardKey.TryRemove(key, out _);

                if (!string.IsNullOrWhiteSpace(row.Image))

                {

                    ImageCacheService.Instance.InvalidateUrl(row.Image);

                }

            }


            await LoadBookmarksDashboardAsync(forceReload: true);

            if (_bookmarkRows.Count > 0)

            {

                await RefreshBookmarkMetadataIfNeededAsync(force: true);

            }


            return;

        }


        if (_isSearchModeActive)

        {

            if (_searchInProgress)

            {

                _pendingSearchRestart = true;

                CancelActiveSearch("Refreshing search...");

                return;

            }


            await SearchAsync();

            return;

        }


        if (_dashboardSection == DashboardSectionMode.History)

        {

            await LoadHistoryDashboardAsync(forceRefresh: true);

            return;

        }


        if (_dashboardSection == DashboardSectionMode.Downloaded)

        {

            await PopulateDownloadedMode();

            return;

        }


        await LoadHomeAsync(showSkeleton: false, forceLatestRefresh: true);

    }


    internal void InvalidateSeriesNavigationOnTabLeave()

    {

        ++_seriesCoverGlowVersion;
        try { _seriesCoverGlowCts?.Cancel(); _seriesCoverGlowCts?.Dispose(); } catch { }
        _seriesCoverGlowCts = null;

        StopSeriesBackdrop();

        try

        {

            _bulkDownloadCts?.Cancel();

            _chapterDownloadCts?.Cancel();

        }

        catch

        {


        }

        finally

        {

            _bulkDownloadCts?.Dispose();

            _bulkDownloadCts = null;

        }


        InvalidateActiveSeriesLoad();

    }


    private void PrepareLeavingSeriesForDashboardNavigation()

    {

        InvalidateSeriesNavigationOnTabLeave();

    }


    private void InvalidateActiveSeriesLoad(bool markUserCancelled = false, bool clearChapterUiState = true)

    {

        if (markUserCancelled)

        {

            _seriesLoadCancelledByUser = true;

        }


        ++_seriesLoadVersion;


        if (clearChapterUiState)

        {

            ++_seriesChapterRenderVersion;
            ClearSeriesChapterListUi();
            ResetSeriesEpisodeVariantSelector();

        }


        HideSeriesLoadingOverlay(instant: true);


        var cts = _seriesLoadCts;

        if (cts is null || cts.IsCancellationRequested)

        {

            return;

        }


        try

        {

            cts.Cancel();

        }

        catch
        {
        }
    }

    private async Task ApplySourceSelectionAsync(string site, bool forceReload = false)
    {
        try
        {
            site = NormalizeSiteTag(site);
            var sourceChanged = !string.IsNullOrWhiteSpace(site)
                && !string.Equals(site, _currentSite, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(site)
                && !forceReload
                && !sourceChanged)
            {
                SyncSourceSelectionUi(site);
                return;
            }

            InvalidateSeriesNavigationOnTabLeave();
            CancelActiveSearch();
            SetSearchModeLayout(active: false, animate: false);
            _bookmarkRenderVersion++;
            SetDashboardBookmarkMode(false);
            LatestSectionTitle.Text = "Latest Updates";
            InvalidatePendingHomeFeedLoads();
            ShowDashboardMode(animate: false);

            if (!string.IsNullOrWhiteSpace(site))
            {
                var siteAtSwitch = site;
                var previousSite = _currentSite;
                SyncSourceSelectionUi(site);

                using var sourceSwitchMetric = sourceChanged
                    ? PerfTelemetry.Track("source.switch.ms")
                    : null;
                Task headerTransitionTask = Task.CompletedTask;
                if (sourceChanged)
                {
                    ApplicationCacheCoordinator.OnSourceSwitched(previousSite);
                    var direction = Math.Sign(GetSourceOrder(site) - GetSourceOrder(previousSite));
                    if (direction == 0)
                    {
                        direction = 1;
                    }

                    var sourceTransitionVersion = BeginSourceTransition();
                    CancelSourceTransitionAnimations();
                    headerTransitionTask = AnimateSourceHeaderTransitionAsync(direction, sourceTransitionVersion);
                }

                UpdateCloudflareStateUi();
                UpdateSourceHealthPanel();

                if (TryResolveWarmSourcePayload(_currentSite, out var warmPayload))
                {
                    BumpCoverCacheEpoch();
                    _latestItems.Clear();
                    _popularItems.Clear();
                    HeroRailPanel.Children.Clear();

                    using var warmHydrateCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    warmPayload = FilterHomePayloadForEnabledSources(
                        await ApplyLatestFeedStateAsync(warmPayload, forceRefresh: false, warmHydrateCts.Token),
                        _currentSite);

                    if (!string.Equals(siteAtSwitch, _currentSite, StringComparison.OrdinalIgnoreCase)
                        || warmHydrateCts.IsCancellationRequested)
                    {
                        ResetSourceContentVisualState();
                        return;
                    }

                    var warmVersion = ++_loadVersion;
                    ResetSourceContentVisualState();
                    _currentPayload = warmPayload;
                    _homePayload = warmPayload;
                    await PopulateDashboardAsync(warmPayload, warmVersion, DashboardPopulateMode.Content, showLoadingSkeletons: false);
                    EnsureHeroAutoScrollRunning();
                    _ = headerTransitionTask;
                    StatusTextBlock.Text = $"Showing {SiteNameHelper.FormatDisplayName(_currentSite)} (cached).";

                    PerfTelemetry.SnapshotInline("source.switch.ms", "dashboard.render.ms", "image.decode.ms");

                    if (ShouldRefreshSourceHomeInBackground(_currentSite))
                    {
                        StatusTextBlock.Text = $"Showing {SiteNameHelper.FormatDisplayName(_currentSite)} (cached) while refreshing...";
                        _ = RefreshCurrentSourceInBackgroundAsync(_currentSite);
                    }

                    return;
                }

                var loadTask = LoadHomeAsync(showSkeleton: true, forceLatestRefresh: false);
                await loadTask;
                ResetSourceContentVisualState();
                await headerTransitionTask;

                PerfTelemetry.SnapshotInline("source.switch.ms", "dashboard.render.ms", "image.decode.ms");
            }
        }
        catch (OperationCanceledException)
        {
            ResetSourceContentVisualState();
        }
        catch (Exception ex)
        {
            AppLogger.Error("ui.source_selection", "Error applying source selection", ex);
            ResetSourceContentVisualState();
        }
    }


    private bool TryGetWarmSourcePayload(string site, out HomePayload payload)

    {

        payload = new HomePayload();

        if (string.IsNullOrWhiteSpace(site) || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))

        {

            return false;

        }


        if (!_sourceHomePayloadCache.TryGetValue(site, out var state))

        {

            return false;

        }


        if (DateTime.UtcNow - state.CachedAtUtc > SourceHomeReuseTtl)

        {

            _sourceHomePayloadCache.Remove(site);

            return false;

        }


        payload = state.Payload;

        return (payload.Updated.Count + payload.Popular.Count) > 0;

    }


    private void RememberCurrentSourcePayload(HomePayload payload)

    {

        RememberSourcePayload(_currentSite, payload);

    }


    private void RememberSourcePayload(string site, HomePayload payload)

    {

        if (string.IsNullOrWhiteSpace(site) || string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))

        {

            return;

        }


        if (payload.Updated.Count + payload.Popular.Count == 0)

        {

            _sourceHomePayloadCache.Remove(site);

            return;

        }


        PruneExpiredSourceHomePayloadCache(site);


        _sourceHomePayloadCache[site] = new SourceHomeCacheState

        {

            Payload = payload,

            CachedAtUtc = DateTime.UtcNow,

        };


        EnforceSourceHomePayloadCacheLimit(site);

    }


    private async Task RefreshCurrentSourceInBackgroundAsync(string site)

    {

        if (!ShouldRefreshSourceHomeInBackground(site))

        {

            return;

        }


        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        UiCts.CancelAndReplace(ref _sourceRefreshCts, cts);


        try

        {

            if (!string.Equals(_currentSite, site, StringComparison.OrdinalIgnoreCase))

            {

                return;

            }


            await LoadHomeAsync(

                showSkeleton: false,

                forceLatestRefresh: false,

                cancellationToken: cts.Token,

                claimLoadVersion: false,

                isBackgroundRefresh: true);

        }

        catch (OperationCanceledException)

        {


        }

        finally

        {

            if (ReferenceEquals(_sourceRefreshCts, cts))

            {

                cts.Dispose();

                _sourceRefreshCts = null;

            }

            else

            {

                cts.Dispose();

            }

        }

    }


    private async void OnHomeClick(object sender, RoutedEventArgs e)
    {
        try
        {

            if (OfflineSessionPolicy.IsOffline || !OfflineSessionPolicy.CanScrapeOnline)
            {
                InvalidateSeriesNavigationOnTabLeave();
                await PopulateDownloadedMode();
                return;
            }

            var previousSection = _dashboardSection;

            InvalidateSeriesNavigationOnTabLeave();

            PrepareViewTransitionDirection(DashboardSectionMode.Home);
            _dashboardSection = DashboardSectionMode.Home;

            UpdateTopNavActivePill(immediate: true);

            _historyLoadVersion++;

            _bookmarkRenderVersion++;

            LatestSectionTitle.Text = "Latest Updates";

            SetDashboardBookmarkMode(false);

            CancelActiveSearch();

            SetSearchModeLayout(active: false, animate: false);

            RestorePopularSection();

            ShowDashboardMode(animate: ShouldAnimateViewTransition(true));

            var canReuseHomePanels = previousSection == DashboardSectionMode.Home
                && HasValidCachedHomeDashboardPanels();

            if (canReuseHomePanels
                && _homePayload != null
                && (_homePayload.Updated.Count > 0 || _homePayload.Popular.Count > 0))
            {
                _currentPayload = _homePayload;
                CancelPendingDashboardDeferredRenders();
                PurgeNonHomeLatestPanelContent();
                RefreshHomeHeroBackdropFromPayload();
                EnsureHeroAutoScrollRunning();
                SyncDashboardChromeForCurrentSection();
                StatusTextBlock.Text = $"Showing home feed for {SiteNameHelper.FormatDisplayName(_currentSite)}.";
                return;
            }

            _latestItems.Clear();
            _popularItems.Clear();
            HeroRailPanel.Children.Clear();
            _lastDashboardRenderSignature = null;
            _lastDashboardLayoutFingerprint = null;
            BumpCoverCacheEpoch();

            if (_homePayload != null && (_homePayload.Updated.Count > 0 || _homePayload.Popular.Count > 0))
            {
                _currentPayload = _homePayload;
                var homeVersion = ++_loadVersion;
                await PopulateDashboardAsync(_currentPayload, homeVersion, DashboardPopulateMode.Content, showLoadingSkeletons: false);
                EnsureHeroAutoScrollRunning();
                SyncDashboardChromeForCurrentSection();
                StatusTextBlock.Text = $"Showing home feed for {SiteNameHelper.FormatDisplayName(_currentSite)}.";
                return;
            }

            await LoadHomeAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnHomeClick failed.", ex);

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Navigation Error", $"Failed to return home:\n{ex.Message}", "OK");
        }
    }


private async Task PopulateSeriesViewAsync(MangaDetails details, IReadOnlyList<ChapterItem> chapters, bool renderChapterList = true)

    {

        SeriesTitleText.Text = details.Title;

        var unitsTitle = UnitLabelTitle(plural: true);
        var mediaModeLabel = SeriesMediaModeLabel(details.Source);


        var visibleChapters = IsAnimeMediaMode() && _activeSeriesChapters.Count > 0
            ? _activeSeriesChapters
            : chapters;
        var activeVariantLabel = IsAnimeMediaMode()
            && _activeSeriesEpisodeVariants.TryGetValue(_activeSeriesEpisodeVariantId, out var activeVariant)
            ? $" · {FormatEpisodeVariantLabel(activeVariant)}"
            : string.Empty;
        SeriesMetaText.Text = $"{mediaModeLabel} | Source: {SiteNameHelper.FormatDisplayName(details.Source)} | {unitsTitle}: {visibleChapters.Count}{activeVariantLabel}";

        var synopsis = GetSynopsisOnly(details.Description);

        UpdateSeriesDescriptionText(synopsis, resetExpanded: true);

        PopulateSeriesGenres(details.Description);

        SeriesQuickStatsText.Text = $"{mediaModeLabel} | Source: {SiteNameHelper.FormatDisplayName(details.Source)} | Total {unitsTitle}: {visibleChapters.Count}{activeVariantLabel}";

        ChapterCountText.Text = $"{visibleChapters.Count} {unitsTitle}";


        UpdateSeriesReadFirstButtonLabel();
        SyncSeriesAnimeChrome();

        var coverUrl = UpgradeCoverUrl(ResolveSeriesCoverUrl(details));


        var coverDecode = IsAnimeMediaMode()
            ? Math.Max(DashboardCardFactory.SeriesCoverDecodePixelWidth ?? 1536, 1536)
            : DashboardCardFactory.SeriesCoverDecodePixelWidth;

        _currentSeriesCoverUrl = coverUrl;
        SeriesCoverContentHost.Content = CreatePosterImage(coverUrl, coverDecode);

        _ = UpdateSeriesCoverGlowAsync(coverUrl);


        if (renderChapterList)

        {

            _seriesSortNewest = UserPreferencesService.Instance.SeriesChapterSortNewest;

            UpdateChapterSortButtonLabel();

            await RenderSeriesChapterListAsync();

        }

        else

        {

            UpdateChapterSortButtonLabel();

        }


        ReadFirstButton.IsEnabled = _activeSeriesChapters.Count > 0;

        ReadLatestButton.IsEnabled = _activeSeriesChapters.Count > 0;

        UpdateSeriesReadFirstButtonLabel();

        UpdateSeriesBookmarkButtonState();

    }


    internal static string? UpgradeCoverUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        try
        {
            var u = url.Trim();
            if (u.Contains("image.tmdb.org", StringComparison.OrdinalIgnoreCase))
            {
                u = System.Text.RegularExpressions.Regex.Replace(u, @"/t/p/(?:w\d+|w\d+_and_h\d+_[a-z]+)/", "/t/p/w780/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            if (u.Contains("cdn.myanimelist.net", StringComparison.OrdinalIgnoreCase))
            {
                u = System.Text.RegularExpressions.Regex.Replace(u, @"/r/\d+x\d+/", "/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            if (u.Contains("9anime.me.uk", StringComparison.OrdinalIgnoreCase))
            {
                u = System.Text.RegularExpressions.Regex.Replace(u, @"^https?://i\d\.wp\.com/", "https://", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            u = System.Text.RegularExpressions.Regex.Replace(u, @"([?&])resize=\d+,\d+", "$1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            u = System.Text.RegularExpressions.Regex.Replace(u, @"([?&])w=\d+", "$1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            u = System.Text.RegularExpressions.Regex.Replace(u, @"([?&])h=\d+", "$1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            u = System.Text.RegularExpressions.Regex.Replace(u, @"([?&])fit=\d+,\d+", "$1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            u = System.Text.RegularExpressions.Regex.Replace(u, @"[?&](?:strip|ssl|quality)=[^&]+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            u = System.Text.RegularExpressions.Regex.Replace(u, @"\?&+", "?");
            u = System.Text.RegularExpressions.Regex.Replace(u, @"&&+", "&");
            u = System.Text.RegularExpressions.Regex.Replace(u, @"[?&]$", "");
            u = System.Text.RegularExpressions.Regex.Replace(u, @"-\d+x\d+(\.(?:jpe?g|png|webp))", "$1", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return u;
        }
        catch
        {
            return url;
        }
    }

    private void SyncSeriesAnimeChrome()
    {
        var anime = IsAnimeMediaMode();
        try
        {
            if (ReadLatestButton is not null)
            {
                ReadLatestButton.Content = anime ? "Latest Episode" : "Latest Chapter";
                ReadLatestButton.ToolTip = anime ? "Open the newest episode" : "Open the newest chapter";
            }

            if (DownloadAllButton is not null)
            {
                DownloadAllButton.Visibility = Visibility.Visible;
                DownloadAllButton.ToolTip = anime ? "Download all episodes (stream link / video when available)" : "Download All Chapters";
            }
        }
        catch { }
    }


    private void BeginSeriesEpisodeVariantLoad(string site, string seriesId, int expectedSeriesLoadVersion)
    {
        site = NormalizeSiteTag(site);
        seriesId = (seriesId ?? string.Empty).Trim();
        if (!SiteNameHelper.IsAnimeSite(site)
            || !IsAnimeMediaMode()
            || string.IsNullOrWhiteSpace(site)
            || string.IsNullOrWhiteSpace(seriesId)
            || !OfflineSessionPolicy.CanScrapeOnline)
        {
            return;
        }

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        UiCts.CancelAndReplace(ref _seriesEpisodeVariantCts, cts);
        var requestVersion = ++_seriesEpisodeVariantRequestVersion;
        _ = LoadSeriesEpisodeVariantsAsync(site, seriesId, expectedSeriesLoadVersion, requestVersion, cts);
    }

    private async Task LoadSeriesEpisodeVariantsAsync(
        string site,
        string seriesId,
        int expectedSeriesLoadVersion,
        int requestVersion,
        CancellationTokenSource cts)
    {
        try
        {
            var variantSet = await TrackSourceOperationAsync(
                site,
                token => _scraperService.GetEpisodeVariantsAsync(site, seriesId, token),
                cts.Token).ConfigureAwait(true);

            if (!IsSeriesEpisodeVariantRequestCurrent(
                    site,
                    seriesId,
                    expectedSeriesLoadVersion,
                    requestVersion,
                    cts))
            {
                return;
            }

            ApplySeriesEpisodeVariantSet(variantSet);
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {


            AppLogger.Warn("anime.variants", $"Audio variant lookup failed for site={site} series={seriesId}: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_seriesEpisodeVariantCts, cts))
            {
                UiCts.CancelAndClear(ref _seriesEpisodeVariantCts);
            }
        }
    }

    private bool IsSeriesEpisodeVariantRequestCurrent(
        string site,
        string seriesId,
        int expectedSeriesLoadVersion,
        int requestVersion,
        CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested
            || expectedSeriesLoadVersion != _seriesLoadVersion
            || requestVersion != _seriesEpisodeVariantRequestVersion
            || !ReferenceEquals(_seriesEpisodeVariantCts, cts)
            || _activeSeriesDetails is null
            || !IsAnimeMediaMode())
        {
            return false;
        }

        return string.Equals(NormalizeSiteTag(_activeSeriesSite), site, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_activeSeriesDetails.Id, seriesId, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplySeriesEpisodeVariantSet(EpisodeVariantSet? variantSet)
    {
        var available = (variantSet?.Variants ?? Array.Empty<EpisodeVariant>())
            .Where(variant => variant is not null
                && !string.IsNullOrWhiteSpace(variant.Id)
                && variant.Episodes is { Count: > 0 })
            .GroupBy(variant => variant.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        _activeSeriesEpisodeVariants.Clear();
        _activeSeriesEpisodePlayerServers = (variantSet?.Servers ?? Array.Empty<EpisodePlayerServer>())
            .Where(server => server is not null
                && !string.IsNullOrWhiteSpace(server.Id)
                && !string.IsNullOrWhiteSpace(server.Label)
                && AnimePlayerWindow.IsTrustedEmbedPlayerUrl($"https://{server.Host}/"))
            .GroupBy(server => server.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(8)
            .ToArray();
        foreach (var variant in available)
        {
            _activeSeriesEpisodeVariants[variant.Id.Trim()] = variant;
        }

        ConfigureSeriesEpisodePlayerSelector(_activeSeriesSite, _activeSeriesEpisodePlayerServers);


        if (available.Count < 2 || SeriesEpisodeVariantComboBox is null)
        {
            _activeSeriesEpisodeVariantId = available.FirstOrDefault()?.Id?.Trim() ?? string.Empty;
            HideSeriesEpisodeVariantSelector();
            return;
        }

        var selectedId = _activeSeriesEpisodeVariantId;
        if (string.IsNullOrWhiteSpace(selectedId)
            || !_activeSeriesEpisodeVariants.ContainsKey(selectedId))
        {
            var preferredAudio = UserPreferencesService.Instance.PreferredAnimeAudio;
            if (!string.IsNullOrWhiteSpace(preferredAudio)
                && _activeSeriesEpisodeVariants.ContainsKey(preferredAudio))
            {
                selectedId = preferredAudio;
            }
            else
            {
                selectedId = variantSet?.ResolveDefault()?.Id?.Trim() ?? string.Empty;
            }
        }

        if (string.IsNullOrWhiteSpace(selectedId)
            || !_activeSeriesEpisodeVariants.ContainsKey(selectedId))
        {
            selectedId = available[0].Id.Trim();
        }

        _suppressSeriesEpisodeVariantSelection = true;
        try
        {
            SeriesEpisodeVariantComboBox.Items.Clear();
            foreach (var variant in available)
            {
                var label = FormatEpisodeVariantLabel(variant);
                SeriesEpisodeVariantComboBox.Items.Add(new ComboBoxItem
                {
                    Content = label,
                    Tag = variant.Id.Trim(),
                    ToolTip = $"{label} · {variant.Episodes.Count} available episode{(variant.Episodes.Count == 1 ? string.Empty : "s")}",
                });
            }

            var selectedItem = SeriesEpisodeVariantComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, selectedId, StringComparison.OrdinalIgnoreCase));
            SeriesEpisodeVariantComboBox.SelectedItem = selectedItem ?? SeriesEpisodeVariantComboBox.Items[0];
            SeriesEpisodeVariantComboBox.IsEnabled = true;
            SeriesEpisodeVariantComboBox.Visibility = Visibility.Visible;
            _activeSeriesEpisodeVariantId = selectedId;
        }
        finally
        {
            _suppressSeriesEpisodeVariantSelection = false;
        }
    }

    private static string FormatEpisodeVariantLabel(EpisodeVariant variant)
    {
        var label = (variant.Label ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(label))
        {
            label = string.Equals(variant.Id, "dub", StringComparison.OrdinalIgnoreCase) ? "Dub" : "Sub";
        }

        return label.Length <= 16 ? label : label[..15] + "…";
    }

    private void HideSeriesEpisodeVariantSelector()
    {
        if (SeriesEpisodeVariantComboBox is null)
        {
            return;
        }

        _suppressSeriesEpisodeVariantSelection = true;
        try
        {
            SeriesEpisodeVariantComboBox.Items.Clear();
            SeriesEpisodeVariantComboBox.SelectedItem = null;
            SeriesEpisodeVariantComboBox.IsEnabled = false;
            SeriesEpisodeVariantComboBox.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _suppressSeriesEpisodeVariantSelection = false;
        }
    }

    private void ResetSeriesEpisodeVariantSelector()
    {
        ++_seriesEpisodeVariantRequestVersion;
        ++_seriesEpisodeVariantSwitchVersion;
        UiCts.CancelAndClear(ref _seriesEpisodeVariantCts);
        _activeSeriesEpisodeVariants.Clear();
        _activeSeriesEpisodePlayerServers = Array.Empty<EpisodePlayerServer>();
        _activeSeriesEpisodeVariantId = string.Empty;
        _activeSeriesEpisodePlayerId = "auto";
        _lastOpenedSeriesEpisodeId = null;
        _lastOpenedSeriesEpisodeName = null;
        HideSeriesEpisodeVariantSelector();
        HideSeriesEpisodePlayerSelector();
    }

    private void ConfigureSeriesEpisodePlayerSelector(string site, IReadOnlyList<EpisodePlayerServer>? servers = null)
    {
        if (SeriesEpisodePlayerComboBox is null)
        {
            return;
        }


        if (!SiteNameHelper.IsAnimeSite(NormalizeSiteTag(site))
            || servers is not { Count: > 0 })
        {
            _activeSeriesEpisodePlayerId = "auto";
            HideSeriesEpisodePlayerSelector();
            return;
        }

        var choices = new List<(string Id, string Label, string Hint)>
        {
            ("auto", "Player: Auto", "Use the first verified server available for the episode"),
        };
        choices.AddRange(servers
            .Where(server => AnimePlayerWindow.IsTrustedEmbedPlayerUrl($"https://{server.Host}/"))
            .Select(server => (server.Id, $"Player: {server.Label}", $"Use {server.Label} ({server.Host}) when available for this episode")));

        if (choices.Count < 2)
        {
            _activeSeriesEpisodePlayerId = "auto";
            HideSeriesEpisodePlayerSelector();
            return;
        }

        if (!choices.Any(choice => string.Equals(choice.Id, _activeSeriesEpisodePlayerId, StringComparison.OrdinalIgnoreCase)))
        {
            _activeSeriesEpisodePlayerId = "auto";
        }

        _suppressSeriesEpisodePlayerSelection = true;
        try
        {
            SeriesEpisodePlayerComboBox.Items.Clear();
            foreach (var choice in choices)
            {
                SeriesEpisodePlayerComboBox.Items.Add(new ComboBoxItem
                {
                    Content = choice.Label,
                    Tag = choice.Id,
                    ToolTip = choice.Hint,
                });
            }

            SeriesEpisodePlayerComboBox.SelectedItem = SeriesEpisodePlayerComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _activeSeriesEpisodePlayerId, StringComparison.OrdinalIgnoreCase))
                ?? SeriesEpisodePlayerComboBox.Items[0];
            SeriesEpisodePlayerComboBox.IsEnabled = true;
            SeriesEpisodePlayerComboBox.Visibility = Visibility.Visible;
        }
        finally
        {
            _suppressSeriesEpisodePlayerSelection = false;
        }
    }

    private void HideSeriesEpisodePlayerSelector()
    {
        if (SeriesEpisodePlayerComboBox is null)
        {
            return;
        }

        _suppressSeriesEpisodePlayerSelection = true;
        try
        {
            SeriesEpisodePlayerComboBox.Items.Clear();
            SeriesEpisodePlayerComboBox.SelectedItem = null;
            SeriesEpisodePlayerComboBox.IsEnabled = false;
            SeriesEpisodePlayerComboBox.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _suppressSeriesEpisodePlayerSelection = false;
        }
    }

    private void OnSeriesEpisodePlayerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSeriesEpisodePlayerSelection
            || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string playerId } }
            || string.IsNullOrWhiteSpace(playerId))
        {
            return;
        }

        _activeSeriesEpisodePlayerId = playerId.Trim().ToLowerInvariant();
        if (CanTouchUi())
        {
            var selectedLabel = (SeriesEpisodePlayerComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? string.Empty;
            StatusTextBlock.Text = string.Equals(_activeSeriesEpisodePlayerId, "auto", StringComparison.Ordinal)
                ? "Video server set to Auto."
                : $"Video server set to {selectedLabel.Replace("Player:", string.Empty, StringComparison.OrdinalIgnoreCase).Trim()}.";
        }
    }

    private async void OnSeriesEpisodeVariantSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSeriesEpisodeVariantSelection
            || sender is not ComboBox combo
            || combo.SelectedItem is not ComboBoxItem { Tag: string variantId }
            || string.IsNullOrWhiteSpace(variantId)
            || string.Equals(_activeSeriesEpisodeVariantId, variantId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await SwitchSeriesEpisodeVariantAsync(variantId);
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.variants", $"Could not switch episode audio variant: {ex.Message}");
            RestoreSeriesEpisodeVariantSelection();
            if (CanTouchUi())
            {
                StatusTextBlock.Text = "Could not switch the episode list. The previous list is still available.";
            }
        }
    }

    private async Task SwitchSeriesEpisodeVariantAsync(string variantId)
    {
        if (_activeSeriesDetails is null
            || string.IsNullOrWhiteSpace(_activeSeriesSite)
            || !_activeSeriesEpisodeVariants.TryGetValue(variantId, out var targetVariant)
            || targetVariant.Episodes.Count == 0
            || string.Equals(_activeSeriesEpisodeVariantId, variantId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var switchVersion = ++_seriesEpisodeVariantSwitchVersion;
        var previousVariantId = _activeSeriesEpisodeVariantId;
        var anchor = CaptureSeriesEpisodeVariantAnchor();

        if (SeriesEpisodeVariantComboBox is not null)
        {
            SeriesEpisodeVariantComboBox.IsEnabled = false;
        }

        _activeSeriesChapters = targetVariant.Episodes;
        _activeSeriesEpisodeVariantId = targetVariant.Id.Trim();

        await RenderSeriesChapterListAsync();
        if (switchVersion != _seriesEpisodeVariantSwitchVersion
            || _activeSeriesDetails is null
            || !string.Equals(_activeSeriesEpisodeVariantId, targetVariant.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var preservedEpisode = FindEpisodeForVariantAnchor(targetVariant.Episodes, anchor);
        if (preservedEpisode is not null)
        {
            _lastOpenedSeriesEpisodeId = preservedEpisode.Id;
            _lastOpenedSeriesEpisodeName = preservedEpisode.Name;
        }

        UpdateSeriesEpisodeVariantSummary(targetVariant);
        UpdateSeriesReadFirstButtonLabel();
        ReadFirstButton.IsEnabled = _activeSeriesChapters.Count > 0;
        ReadLatestButton.IsEnabled = _activeSeriesChapters.Count > 0;

        if (SeriesEpisodeVariantComboBox is not null)
        {
            SeriesEpisodeVariantComboBox.IsEnabled = true;
        }

        if (CanTouchUi())
        {
            var label = FormatEpisodeVariantLabel(targetVariant);
            StatusTextBlock.Text = preservedEpisode is null
                ? $"Showing {label} episodes."
                : $"Showing {label} episodes · {BuildEpisodeBadge(preservedEpisode)} kept.";
        }

        AppLogger.Info(
            "anime.variants",
            $"Switched series={_activeSeriesDetails.Id} site={_activeSeriesSite} from={previousVariantId} to={targetVariant.Id} episodes={targetVariant.Episodes.Count}");
    }

    private void RestoreSeriesEpisodeVariantSelection()
    {
        if (SeriesEpisodeVariantComboBox is null || string.IsNullOrWhiteSpace(_activeSeriesEpisodeVariantId))
        {
            return;
        }

        _suppressSeriesEpisodeVariantSelection = true;
        try
        {
            SeriesEpisodeVariantComboBox.SelectedItem = SeriesEpisodeVariantComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _activeSeriesEpisodeVariantId, StringComparison.OrdinalIgnoreCase));
            SeriesEpisodeVariantComboBox.IsEnabled = true;
        }
        finally
        {
            _suppressSeriesEpisodeVariantSelection = false;
        }
    }

    private void UpdateSeriesEpisodeVariantSummary(EpisodeVariant variant)
    {
        if (_activeSeriesDetails is null)
        {
            return;
        }

        var count = variant.Episodes.Count;
        var label = FormatEpisodeVariantLabel(variant);
        var source = SiteNameHelper.FormatDisplayName(_activeSeriesDetails.Source);
        SeriesMetaText.Text = $"Source: {source} | Episodes: {count} · {label}";
        SeriesQuickStatsText.Text = $"Source: {source} | Total Episodes: {count} · {label}";
        ChapterCountText.Text = $"{count} Episodes";
    }

    private EpisodeVariantAnchor? CaptureSeriesEpisodeVariantAnchor()
    {
        if (_activeSeriesChapters.Count == 0)
        {
            return null;
        }

        var candidateId = _lastOpenedSeriesEpisodeId;
        var candidateName = _lastOpenedSeriesEpisodeName;
        if (_activeSeriesDetails is not null
            && (string.IsNullOrWhiteSpace(candidateId) || string.IsNullOrWhiteSpace(candidateName)))
        {
            var watching = WatchingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id);
            candidateId ??= watching?.EpisodeId;
            candidateName ??= watching?.EpisodeTitle;
        }

        var current = !string.IsNullOrWhiteSpace(candidateId)
            ? _activeSeriesChapters.FirstOrDefault(chapter =>
                string.Equals(chapter.Id, candidateId, StringComparison.OrdinalIgnoreCase))
            : null;
        if (current is not null)
        {
            return new EpisodeVariantAnchor(
                current.Id ?? string.Empty,
                current.Name ?? string.Empty,
                GetEpisodeVariantSortValue(current));
        }

        if (string.IsNullOrWhiteSpace(candidateId))
        {
            return null;
        }

        return new EpisodeVariantAnchor(
            candidateId,
            candidateName ?? string.Empty,
            GetEpisodeVariantSortValue(new ChapterItem { Id = candidateId, Name = candidateName ?? string.Empty }));
    }

    private static ChapterItem? FindEpisodeForVariantAnchor(
        IReadOnlyList<ChapterItem> episodes,
        EpisodeVariantAnchor? anchor)
    {
        if (anchor is null || episodes is null || episodes.Count == 0)
        {
            return null;
        }

        var direct = episodes.FirstOrDefault(chapter =>
            string.Equals(chapter.Id, anchor.Id, StringComparison.OrdinalIgnoreCase));
        if (direct is not null)
        {
            return direct;
        }

        if (!string.IsNullOrWhiteSpace(anchor.Name))
        {
            var sameName = episodes.FirstOrDefault(chapter =>
                string.Equals(chapter.Name?.Trim(), anchor.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (sameName is not null)
            {
                return sameName;
            }
        }

        if (anchor.SortValue < 0)
        {
            return null;
        }

        return episodes.FirstOrDefault(chapter =>
            Math.Abs(GetEpisodeVariantSortValue(chapter) - anchor.SortValue) < 0.0001);
    }

    private static double GetEpisodeVariantSortValue(ChapterItem episode)
    {
        var fromName = ReadingResumeHelper.ParseChapterSortValue(episode.Name);
        return fromName >= 0 ? fromName : ReadingResumeHelper.ParseChapterSortValue(episode.Id);
    }

    private sealed record EpisodeVariantAnchor(string Id, string Name, double SortValue);

    private static string BuildEpisodeBadge(ChapterItem chapter)
    {
        var src = $"{chapter.Name} {chapter.Id}";
        var m = System.Text.RegularExpressions.Regex.Match(src, @"[Ee]pisode\s*(\d+)|[Ee]p\.?\s*(\d+)|-(\d+)-");
        if (m.Success)
        {
            for (var i = 1; i < m.Groups.Count; i++)
            {
                if (m.Groups[i].Success && int.TryParse(m.Groups[i].Value, out var n))
                {
                    return $"EP {n}";
                }
            }
        }

        return "EP";
    }

    private void UpdateSeriesReadFirstButtonLabel()
    {
        try
        {
            if (ReadFirstButton is null)
            {
                return;
            }

            var anime = IsAnimeMediaMode();
            var unit = UnitLabel();
            var unitPlural = UnitLabel(plural: true);
            var firstLabel = anime ? "First Episode" : "First Chapter";

            if (_activeSeriesDetails is null
                || string.IsNullOrWhiteSpace(_activeSeriesSite)
                || _activeSeriesChapters.Count == 0)
            {
                ReadFirstButton.Content = firstLabel;
                ReadFirstButton.ToolTip = anime ? "Open the first episode" : "Open the first chapter";
                if (SeriesHintText is not null)
                {
                    SeriesHintText.Text = anime ? "No episodes available yet." : "No chapters available yet.";
                }

                SyncSeriesAnimeChrome();
                return;
            }

            var progress = ReadingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id);
            var watching = anime
                ? WatchingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id)
                : null;


            if (watching is not null && _activeSeriesEpisodeVariants.Count > 1)
            {
                var mappedEpisode = FindEpisodeForVariantAnchor(
                    _activeSeriesChapters,
                    new EpisodeVariantAnchor(
                        watching.EpisodeId ?? string.Empty,
                        watching.EpisodeTitle ?? string.Empty,
                        GetEpisodeVariantSortValue(new ChapterItem
                        {
                            Id = watching.EpisodeId ?? string.Empty,
                            Name = watching.EpisodeTitle ?? string.Empty,
                        })));
                if (mappedEpisode is null)
                {
                    watching = null;
                }
                else
                {
                    _lastOpenedSeriesEpisodeId = mappedEpisode.Id;
                    _lastOpenedSeriesEpisodeName = mappedEpisode.Name;
                }
            }
            var history = GetBookmarkReadHistorySnapshot();
            TryGetReadHistorySet(history, _activeSeriesSite, _activeSeriesDetails.Id, out var readSet);

            var hasProgress = (progress is not null && !string.IsNullOrWhiteSpace(progress.ChapterId))
                || watching is not null
                || readSet is { Count: > 0 };

            ReadFirstButton.Content = hasProgress
                ? "Continue"
                : firstLabel;

            if (watching is not null && !string.IsNullOrWhiteSpace(watching.EpisodeTitle))
            {
                ReadFirstButton.ToolTip = $"Continue watching {watching.EpisodeTitle}";
                if (SeriesHintText is not null)
                {
                    SeriesHintText.Text = $"Continue from {watching.EpisodeTitle}, or pick any {unit} below.";
                }

                SyncSeriesAnimeChrome();
                return;
            }

            if (progress is not null && !string.IsNullOrWhiteSpace(progress.ChapterId))
            {
                var dest = ReadingResumeHelper.FormatContinueDestination(
                    progress.ChapterId,
                    progress.PageIndex,
                    progress.PageFraction,
                    progress.PageCount);
                ReadFirstButton.ToolTip = $"Continue from {dest}";
                if (SeriesHintText is not null)
                {
                    SeriesHintText.Text = $"Continue from {dest}, or pick any {unit} below.";
                }

                SyncSeriesAnimeChrome();
                return;
            }

            if (readSet is { Count: > 0 })
            {
                var lastId = ReadingResumeHelper.ResolveHistoryLabelChapterId(null, readSet);
                var dest = ReadingResumeHelper.FormatContinueDestination(lastId, 0, 0, 0);
                ReadFirstButton.ToolTip = $"Continue from {dest}";
                if (SeriesHintText is not null)
                {
                    SeriesHintText.Text = $"Continue from {dest}, or pick any {unit} below.";
                }

                SyncSeriesAnimeChrome();
                return;
            }

            ReadFirstButton.ToolTip = anime ? "Open the first episode" : "Open the first chapter";
            if (SeriesHintText is not null)
            {
                SeriesHintText.Text = anime
                    ? "Select an episode to open the player."
                    : "Select a chapter to launch the reader.";
            }

            SyncSeriesAnimeChrome();
        }
        catch
        {
            try
            {
                var anime = IsAnimeMediaMode();
                ReadFirstButton.Content = anime ? "First Episode" : "First Chapter";
                ReadFirstButton.ToolTip = anime ? "Open the first episode" : "Open the first chapter";
            }
            catch { }
        }
    }


    private void OnSeriesDescriptionToggleClick(object sender, RoutedEventArgs e)

    {

        _seriesDescriptionExpanded = !_seriesDescriptionExpanded;

        UpdateSeriesDescriptionText(_seriesFullDescription, resetExpanded: false);

    }


    private void UpdateSeriesDescriptionText(string? description, bool resetExpanded)
    {
        var isLoadingPlaceholder = IsSeriesSynopsisLoadingPlaceholder(description);
        if (isLoadingPlaceholder)
        {
            ShowSeriesSynopsisSkeleton();
            _seriesFullDescription = string.Empty;
            if (resetExpanded)
            {
                _seriesDescriptionExpanded = false;
            }

            if (SeriesDescriptionToggleButton is not null)
            {
                SeriesDescriptionToggleButton.Visibility = Visibility.Collapsed;
            }

            return;
        }

        HideSeriesSynopsisSkeleton();

        var normalized = string.IsNullOrWhiteSpace(description)
            ? "No synopsis available."
            : description.Trim();

        _seriesFullDescription = normalized;

        if (resetExpanded)
        {
            _seriesDescriptionExpanded = false;
        }

        SeriesDescriptionText.Text = _seriesDescriptionExpanded
            ? normalized
            : BuildSeriesDescriptionPreview(normalized);

        if (SeriesDescriptionText is not null)
        {
            SeriesDescriptionText.MaxHeight = _seriesDescriptionExpanded ? 280 : 120;
        }

        if (SeriesDescriptionToggleButton is null)
        {
            return;
        }

        var canExpand = normalized.Length > SeriesDescriptionPreviewLimit;
        SeriesDescriptionToggleButton.Visibility = canExpand ? Visibility.Visible : Visibility.Collapsed;
        SeriesDescriptionToggleButton.Content = _seriesDescriptionExpanded ? "Show less" : "Show more";
    }

    private static bool IsSeriesSynopsisLoadingPlaceholder(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        var text = description.Trim();
        return text.Equals("Loading synopsis...", StringComparison.OrdinalIgnoreCase)
               || text.Equals("Loading synopsis and metadata...", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("Loading synopsis", StringComparison.OrdinalIgnoreCase);
    }

    private void ShowSeriesSynopsisSkeleton()
    {
        if (SeriesDescriptionText is not null)
        {
            SeriesDescriptionText.Visibility = Visibility.Collapsed;
            SeriesDescriptionText.Text = string.Empty;
        }

        if (SeriesDescriptionSkeletonHost is null)
        {
            return;
        }

        if (SeriesDescriptionSkeletonHost.Content is null)
        {

            var synopsisWidth = SeriesDescriptionSkeletonHost.ActualWidth > 40
                ? SeriesDescriptionSkeletonHost.ActualWidth
                : (SeriesDescriptionText?.ActualWidth > 40 ? SeriesDescriptionText.ActualWidth : 640);
            SeriesDescriptionSkeletonHost.Content = DashboardCardFactory.CreateSynopsisSkeleton(synopsisWidth);
        }

        SeriesDescriptionSkeletonHost.Visibility = Visibility.Visible;
    }

    private void HideSeriesSynopsisSkeleton()
    {
        if (SeriesDescriptionSkeletonHost is not null)
        {
            SeriesDescriptionSkeletonHost.Visibility = Visibility.Collapsed;
            SeriesDescriptionSkeletonHost.Content = null;
        }

        if (SeriesDescriptionText is not null)
        {
            SeriesDescriptionText.Visibility = Visibility.Visible;
        }
    }

    private void ShowSeriesGenreSkeletons()
    {
        if (SeriesGenresPanel is null)
        {
            return;
        }

        SeriesGenresPanel.Children.Clear();
        double[] widths = [72, 96, 64, 84];
        foreach (var w in widths)
        {
            var chip = new Border
            {
                Width = w,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 8, 8),
                ClipToBounds = true,
                BorderThickness = new Thickness(1),
                Opacity = 0.7,
            };
            chip.SetResourceReference(Border.BackgroundProperty, "ThemeSurface161616Brush");
            chip.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");

            var host = new Grid { ClipToBounds = true };
            var bone = new Border { Opacity = 0.45 };
            bone.SetResourceReference(Border.BackgroundProperty, "ThemeBorder282828Brush");
            host.Children.Add(bone);
            host.Children.Add(
                SkeletonShimmerAnimator.CreateSlidingOverlay(
                    new CornerRadius(6),
                    estimatedWidth: Math.Max(80, w),
                    opacity: 0.48));
            chip.Child = host;
            SeriesGenresPanel.Children.Add(chip);
        }
    }


    private static string BuildSeriesDescriptionPreview(string normalized)

    {

        if (string.IsNullOrWhiteSpace(normalized))

        {

            return "No synopsis available.";

        }


        if (normalized.Length <= SeriesDescriptionPreviewLimit)

        {

            return normalized;

        }


        return normalized[..SeriesDescriptionPreviewLimit] + "...";

    }


    private static MangaDetails PreserveSeriesCoverFromCard(MangaDetails details, MangaCard card)
    {
        var cardRaw = card.ImageUrl;
        var detailsRaw = details.ImageUrl;
        var cardUrl = NormalizeCoverUrl(cardRaw);
        var detailsUrl = NormalizeCoverUrl(detailsRaw);

        var cardBad = string.IsNullOrWhiteSpace(cardUrl) || LooksLikeBadSeriesCoverUrl(cardRaw);
        var detailsBad = string.IsNullOrWhiteSpace(detailsUrl) || LooksLikeBadSeriesCoverUrl(detailsRaw);

        string? chosenRaw;
        if (!detailsBad && cardBad)
        {
            chosenRaw = detailsRaw;
        }
        else if (detailsBad && !cardBad)
        {

            chosenRaw = cardRaw;
        }
        else if (!detailsBad && !cardBad)
        {

            var detailsScore = ScoreCoverUrlQuality(detailsRaw);
            var cardScore = ScoreCoverUrlQuality(cardRaw);
            chosenRaw = detailsScore >= cardScore ? detailsRaw : cardRaw;
        }
        else
        {
            chosenRaw = detailsRaw ?? cardRaw;
        }

        var upgraded = UpgradeCoverUrl(chosenRaw) ?? chosenRaw;
        if (string.IsNullOrWhiteSpace(upgraded)
            || string.Equals(upgraded, details.ImageUrl, StringComparison.Ordinal))
        {

            if (!string.IsNullOrWhiteSpace(details.ImageUrl))
            {
                var upgradedDetails = UpgradeCoverUrl(details.ImageUrl);
                if (!string.IsNullOrWhiteSpace(upgradedDetails)
                    && !string.Equals(upgradedDetails, details.ImageUrl, StringComparison.Ordinal))
                {
                    return CloneDetailsWithCover(details, upgradedDetails);
                }
            }

            return details;
        }

        return CloneDetailsWithCover(details, upgraded);
    }

    private static MangaDetails PreserveSeriesTitleFromCard(MangaDetails details, MangaCard card)
    {
        var cardTitle = card.Title?.Trim();
        if (string.IsNullOrWhiteSpace(cardTitle)
            || string.Equals(details.Title?.Trim(), cardTitle, StringComparison.Ordinal))
        {
            return details;
        }

        return new MangaDetails
        {
            Id = details.Id,
            Title = cardTitle,
            Description = details.Description,
            ImageUrl = details.ImageUrl,
            Source = details.Source,
        };
    }

    private static MangaDetails CloneDetailsWithCover(MangaDetails details, string imageUrl) =>
        new()
        {
            Id = details.Id,
            Title = details.Title,
            Description = details.Description,
            ImageUrl = imageUrl,
            Source = details.Source,
        };


    private static int ScoreCoverUrlQuality(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || LooksLikeBadSeriesCoverUrl(url))
        {
            return -100;
        }

        var u = url.Trim().ToLowerInvariant();
        var score = 10;


        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"resize=\d+,\d+"))
        {
            var m = System.Text.RegularExpressions.Regex.Match(u, @"resize=(\d+),(\d+)");
            if (m.Success
                && int.TryParse(m.Groups[1].Value, out var w)
                && int.TryParse(m.Groups[2].Value, out var h))
            {
                score += Math.Min(w, h) >= 400 ? 20 : -40;
            }
            else
            {
                score -= 30;
            }
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"[?&]w=(\d+)"))
        {
            var m = System.Text.RegularExpressions.Regex.Match(u, @"[?&]w=(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var w))
            {
                score += w >= 600 ? 15 : -25;
            }
        }


        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"-\d{2,4}x\d{2,4}\.(?:jpe?g|png|webp)"))
        {
            score -= 20;
        }

        if (u.Contains("og:image", StringComparison.Ordinal)
            || u.Contains("/uploads/", StringComparison.Ordinal)
            || u.Contains("wp-content/uploads", StringComparison.Ordinal))
        {
            score += 15;
        }

        if (u.Contains("i0.wp.com", StringComparison.Ordinal)
            || u.Contains("i1.wp.com", StringComparison.Ordinal)
            || u.Contains("i2.wp.com", StringComparison.Ordinal)
            || u.Contains("i3.wp.com", StringComparison.Ordinal))
        {

            score += 2;
        }

        return score;
    }

    private static bool LooksLikeBadSeriesCoverUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        var u = url.Trim().ToLowerInvariant();
        if (u.Contains("logo", StringComparison.Ordinal)
            || u.Contains("favicon", StringComparison.Ordinal)
            || u.Contains("/icon", StringComparison.Ordinal)
            || u.Contains("sprite", StringComparison.Ordinal)
            || u.Contains("gravatar", StringComparison.Ordinal)
            || u.Contains("wp-includes", StringComparison.Ordinal)
            || u.Contains("/themes/", StringComparison.Ordinal))
        {
            return true;
        }

        if (u.Contains("resize=16", StringComparison.Ordinal)
            || u.Contains("resize=32", StringComparison.Ordinal)
            || u.Contains("16x16", StringComparison.Ordinal)
            || u.Contains("32x32", StringComparison.Ordinal)
            || u.Contains("resize=65", StringComparison.Ordinal)
            || u.Contains("resize=85", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private bool IsAnimeMediaMode() =>
        UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime
        || SiteNameHelper.IsAnimeSite(_activeSeriesSite)
        || SiteNameHelper.IsAnimeSite(_currentSite);

    private string UnitLabel(bool plural = false) =>
        IsAnimeMediaMode() ? (plural ? "episodes" : "episode") : (plural ? "chapters" : "chapter");

    private string UnitLabelTitle(bool plural = false) =>
        IsAnimeMediaMode() ? (plural ? "Episodes" : "Episode") : (plural ? "Chapters" : "Chapter");

    private string SeriesMediaModeLabel(string? site)
    {
        if (SiteNameHelper.IsAnimeSite(site)
            || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime)
        {
            return "Anime";
        }

        if (SiteNameHelper.IsLightNovelSite(site)
            || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.LightNovel)
        {
            return "Light novel";
        }

        return "Manga";
    }


    private static MangaDetails EnsureSeriesDetailsSource(MangaDetails details, string site)
    {
        if (details is null)
        {
            return details!;
        }

        var normalizedSite = NormalizeSiteTag(site);
        if (string.IsNullOrWhiteSpace(normalizedSite))
        {
            return details;
        }

        if (string.Equals(NormalizeSiteTag(details.Source), normalizedSite, StringComparison.OrdinalIgnoreCase))
        {
            return details;
        }

        return new MangaDetails
        {
            Id = details.Id,
            Title = details.Title,
            Description = details.Description,
            ImageUrl = details.ImageUrl,
            Source = normalizedSite,
        };
    }


    private string? ResolveSeriesCoverUrl(MangaDetails details)

    {

        var fromDetails = NormalizeCoverUrl(details.ImageUrl);

        if (!string.IsNullOrWhiteSpace(fromDetails))

        {

            return fromDetails;

        }


        try
        {
            var site = string.IsNullOrWhiteSpace(details.Source) ? _activeSeriesSite : details.Source;
            var offlineCover = OfflineChapterService.Instance.ResolveSeriesCoverDisplayUrl(
                site,
                details.Id,
                fallbackRemoteUrl: null);
            if (!string.IsNullOrWhiteSpace(offlineCover))
            {
                return offlineCover;
            }
        }
        catch
        {

        }

        if (_activeSeriesDetails is not null &&

            string.Equals(_activeSeriesDetails.Id, details.Id, StringComparison.OrdinalIgnoreCase))

        {

            var fromActive = NormalizeCoverUrl(_activeSeriesDetails.ImageUrl);

            if (!string.IsNullOrWhiteSpace(fromActive))

            {

                return fromActive;

            }

        }


        return null;

    }


    private void PrepareSeriesLoadingState(MangaCard card, string seriesSite, MangaDetails? warmDetails = null)

{

    ResetSeriesEpisodeVariantSelector();
    ConfigureSeriesEpisodePlayerSelector(seriesSite);

    _activeSeriesSite = seriesSite;

    _activeSeriesDetails = new MangaDetails

    {

        Id = card.Id,

        Title = card.Title,

        Description = warmDetails is not null && !string.IsNullOrWhiteSpace(warmDetails.Description)

            ? warmDetails.Description

            : "Loading synopsis...",

        ImageUrl = !string.IsNullOrWhiteSpace(card.ImageUrl) && !LooksLikeBadSeriesCoverUrl(card.ImageUrl)
            ? card.ImageUrl
            : (!string.IsNullOrWhiteSpace(warmDetails?.ImageUrl) && !LooksLikeBadSeriesCoverUrl(warmDetails!.ImageUrl)
                ? warmDetails!.ImageUrl
                : card.ImageUrl),

        Source = seriesSite,

    };

    _activeSeriesChapters = [];

    ++_seriesChapterRenderVersion;
    ShowSeriesChapterSkeletons();

    SeriesTitleText.Text = card.Title;

    var animeLoad = SiteNameHelper.IsAnimeSite(seriesSite)
        || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
    var unitsTitle = animeLoad ? "Episodes" : "Chapters";
    var mediaModeLabel = SeriesMediaModeLabel(seriesSite);
    SeriesMetaText.Text = $"{mediaModeLabel} | Source: {SiteNameHelper.FormatDisplayName(seriesSite)} | {unitsTitle}: ...";

    SeriesGenresPanel?.Children.Clear();

    var warmSynopsis = warmDetails is not null ? GetSynopsisOnly(warmDetails.Description) : string.Empty;

    UpdateSeriesDescriptionText(
        string.IsNullOrWhiteSpace(warmSynopsis) ? "Loading synopsis and metadata..." : warmSynopsis,
        resetExpanded: true);

    if (warmDetails is not null)
    {
        PopulateSeriesGenres(warmDetails.Description);
    }
    else
    {
        ShowSeriesGenreSkeletons();
    }

    SeriesHintText.Text = animeLoad ? "Preparing episode list..." : "Preparing chapter list...";

    SeriesQuickStatsText.Text = $"{mediaModeLabel} | Source: {SiteNameHelper.FormatDisplayName(seriesSite)} | Total {unitsTitle}: ...";

    ChapterCountText.Text = animeLoad ? "Loading episodes..." : "Loading chapters...";

    _seriesSortNewest = UserPreferencesService.Instance.SeriesChapterSortNewest;

    UpdateChapterSortButtonLabel();


    ReadFirstButton.IsEnabled = false;

    ReadLatestButton.IsEnabled = false;
    SyncSeriesAnimeChrome();


    string? rawCover;
    if (!string.IsNullOrWhiteSpace(warmDetails?.ImageUrl) && !LooksLikeBadSeriesCoverUrl(warmDetails!.ImageUrl))
        rawCover = warmDetails.ImageUrl;
    else if (!string.IsNullOrWhiteSpace(card.ImageUrl) && !LooksLikeBadSeriesCoverUrl(card.ImageUrl))
        rawCover = card.ImageUrl;
    else
        rawCover = warmDetails?.ImageUrl ?? card.ImageUrl;

    var coverUrl = UpgradeCoverUrl(rawCover);
    var warmAnime = SiteNameHelper.IsAnimeSite(seriesSite)
        || UserPreferencesService.Instance.AppMediaMode == Nf10.Core.Models.AppMediaMode.Anime;
    var warmDecode = warmAnime
        ? Math.Max(DashboardCardFactory.SeriesCoverDecodePixelWidth ?? 1536, 1536)
        : DashboardCardFactory.SeriesCoverDecodePixelWidth;
    _currentSeriesCoverUrl = coverUrl;
    SeriesCoverContentHost.Content = CreatePosterImage(coverUrl, warmDecode);

    _ = UpdateSeriesCoverGlowAsync(coverUrl);


    ShowSeriesMode(animate: false);

}


    private static (string Title, string ReleaseText) SplitChapterTitleAndRelease(string chapterName)

    {

        var name = (chapterName ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(name))

        {

            return ("Untitled chapter", "Release time unavailable");

        }


        var suffixMatch = Regex.Match(name, @"\[(?<label>[^\]]+)\]\s*$", RegexOptions.IgnoreCase);

        if (suffixMatch.Success)

        {

            var label = suffixMatch.Groups["label"].Value.Trim();

            var cleaned = name[..suffixMatch.Index].Trim();

            if (string.IsNullOrWhiteSpace(cleaned))

            {

                cleaned = name;

            }


            return (cleaned, string.IsNullOrWhiteSpace(label) ? "Release time unavailable" : label);

        }


        var isoDateMatch = Regex.Match(name, @"\b(?<date>\d{4}-\d{2}-\d{2})\b");

        if (isoDateMatch.Success)

        {

            return (name, isoDateMatch.Groups["date"].Value);

        }


        return (name, "Release time unavailable");

    }


    private void ShowSeriesLoadingOverlay(string seriesTitle, string subtitle)
    {
        ++_seriesLoadingOverlayTransitionVersion;


        var title = string.IsNullOrWhiteSpace(seriesTitle)
            ? "Loading series"
            : $"Loading {seriesTitle.Trim()}";

        if (title.Length > 48)
        {
            title = title[..45] + "…";
        }

        SeriesLoadingTitleText.Text = title;
        SeriesLoadingSubText.Text = string.IsNullOrWhiteSpace(subtitle)
            ? "Preparing details and chapters…"
            : subtitle;

        SeriesLoadingCancelButton.IsEnabled = true;
        StartSeriesLoadingSpinner();

        SeriesLoadingOverlay.Visibility = Visibility.Visible;

        SeriesLoadingOverlay.BeginAnimation(OpacityProperty, null);

        SeriesLoadingCard.BeginAnimation(OpacityProperty, null);

        SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);

        SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        SeriesLoadingTranslate.BeginAnimation(TranslateTransform.YProperty, null);


        SeriesLoadingOverlay.Opacity = 0;

        SeriesLoadingCard.Opacity = 0;

        SeriesLoadingScale.ScaleX = 0.96;

        SeriesLoadingScale.ScaleY = 0.96;

        SeriesLoadingTranslate.Y = 8;


        var overlayFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))

        {

            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }

        };

        SeriesLoadingOverlay.BeginAnimation(OpacityProperty, overlayFade, HandoffBehavior.SnapshotAndReplace);


        var cardFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))

        {

            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }

        };

        SeriesLoadingCard.BeginAnimation(OpacityProperty, cardFade, HandoffBehavior.SnapshotAndReplace);


        var scaleIn = new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(220))

        {

            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },

        };

        SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleIn, HandoffBehavior.SnapshotAndReplace);

        SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleIn, HandoffBehavior.SnapshotAndReplace);


        var slideIn = new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(220))

        {

            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },

        };

        SeriesLoadingTranslate.BeginAnimation(TranslateTransform.YProperty, slideIn, HandoffBehavior.SnapshotAndReplace);

    }


    private void StartSeriesLoadingSpinner()
    {
        try
        {
            if (SeriesLoadingSpinnerRotate is null)
            {
                return;
            }

            SeriesLoadingSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            if (UserPreferencesService.Instance.ReduceMotion || !ShouldRunDecorativeAnimations)
            {
                SeriesLoadingSpinnerRotate.Angle = 0;
                return;
            }

            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            SeriesLoadingSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series.ui", $"StartSeriesLoadingSpinner failed: {ex.Message}");
        }
    }

    private void StopSeriesLoadingSpinner()
    {
        try
        {
            SeriesLoadingSpinnerRotate?.BeginAnimation(RotateTransform.AngleProperty, null);
            if (SeriesLoadingSpinnerRotate is not null)
            {
                SeriesLoadingSpinnerRotate.Angle = 0;
            }
        }
        catch
        {

        }
    }

    private void HideSeriesLoadingOverlay(bool instant = false)
    {
        if (SeriesLoadingOverlay is null)
        {
            return;
        }

        SeriesLoadingCancelButton.IsEnabled = false;
        StopSeriesLoadingSpinner();

        try
        {
            SeriesLoadingOverlay.BeginAnimation(OpacityProperty, null);
            SeriesLoadingCard.BeginAnimation(OpacityProperty, null);
            SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            SeriesLoadingTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        }
        catch
        {

        }


        if (instant || SeriesLoadingOverlay.Visibility != Visibility.Visible)
        {
            ++_seriesLoadingOverlayTransitionVersion;
            SeriesLoadingOverlay.Opacity = 0;
            SeriesLoadingCard.Opacity = 0;
            SeriesLoadingOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        var hideVersion = ++_seriesLoadingOverlayTransitionVersion;

        var fadeOut = new DoubleAnimation(SeriesLoadingOverlay.Opacity, 0, TimeSpan.FromMilliseconds(140))

        {

            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,

        };

        fadeOut.Completed += (_, _) =>

        {

            if (!IsLoaded || hideVersion != _seriesLoadingOverlayTransitionVersion)

            {

                return;

            }

            try { SeriesLoadingOverlay.BeginAnimation(OpacityProperty, null); } catch { }

            SeriesLoadingOverlay.Opacity = 0;
            SeriesLoadingOverlay.Visibility = Visibility.Collapsed;

        };

        SeriesLoadingOverlay.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);


        var cardFade = new DoubleAnimation(SeriesLoadingCard.Opacity, 0, TimeSpan.FromMilliseconds(140))

        {

            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }

        };

        SeriesLoadingCard.BeginAnimation(OpacityProperty, cardFade, HandoffBehavior.SnapshotAndReplace);


        var scaleOut = new DoubleAnimation(SeriesLoadingScale.ScaleX, 0.98, TimeSpan.FromMilliseconds(140))

        {

            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },

        };

        SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleOut, HandoffBehavior.SnapshotAndReplace);

        SeriesLoadingScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleOut, HandoffBehavior.SnapshotAndReplace);


        var slideOut = new DoubleAnimation(SeriesLoadingTranslate.Y, 6, TimeSpan.FromMilliseconds(140))

        {

            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },

        };

        SeriesLoadingTranslate.BeginAnimation(TranslateTransform.YProperty, slideOut, HandoffBehavior.SnapshotAndReplace);

    }


    private void UpdateSeriesBookmarkButtonState()

    {

        if (_activeSeriesDetails is null)

        {

            return;

        }


        if (!string.Equals(SeriesBookmarkButton.Tag as string, "ripple-attached", StringComparison.Ordinal))

        {

            try

            {

                AttachButtonRipple(SeriesBookmarkButton);

                SeriesBookmarkButton.Tag = "ripple-attached";

            }

            catch

            {


            }

        }


        var site = NormalizeSiteTag(_activeSeriesSite);

        var rows = LoadBookmarkRows();

        _isCurrentSeriesBookmarked = rows.Any(r =>

            string.Equals(r.Id, _activeSeriesDetails.Id, StringComparison.OrdinalIgnoreCase) &&

            string.Equals(NormalizeSiteTag(r.Site), site, StringComparison.OrdinalIgnoreCase));


        SeriesBookmarkButton.Content = _isCurrentSeriesBookmarked ? "★ Bookmarked" : "+ Add Bookmark";


        var bgResourceKey = _isCurrentSeriesBookmarked ? "ThemeSurface181818Brush" : "ThemeSurface161616Brush";
        var targetBgColor = (Application.Current?.TryFindResource(bgResourceKey) as SolidColorBrush)?.Color ?? (Color?)Application.Current?.TryFindResource("ThemeSurface181818Color") ?? Colors.Transparent;

        var borderResourceKey = _isCurrentSeriesBookmarked ? "ThemeBorder3A3A3ABrush" : "ThemeBorder282828Brush";
        var targetBorderColor = (Application.Current?.TryFindResource(borderResourceKey) as SolidColorBrush)?.Color ?? (Color?)Application.Current?.TryFindResource("ThemeBorder282828Color") ?? Colors.Transparent;


        if (!ShouldRunDecorativeAnimations)
        {
            SeriesBookmarkButton.SetResourceReference(Button.BackgroundProperty, bgResourceKey);
            SeriesBookmarkButton.SetResourceReference(Button.BorderBrushProperty, borderResourceKey);
            return;
        }

        // theme-audit: Writable copy of the theme brush so the bookmark colour can animate.
        var currentBg = SeriesBookmarkButton.Background as SolidColorBrush ?? new SolidColorBrush(targetBgColor);

        var currentBorder = SeriesBookmarkButton.BorderBrush as SolidColorBrush ?? new SolidColorBrush(targetBorderColor);


        if (currentBg.IsFrozen || currentBg.IsSealed) currentBg = currentBg.Clone();

        if (currentBorder.IsFrozen || currentBorder.IsSealed) currentBorder = currentBorder.Clone();


        SeriesBookmarkButton.Background = currentBg;

        SeriesBookmarkButton.BorderBrush = currentBorder;


        var bgAnim = new ColorAnimation(targetBgColor, TimeSpan.FromMilliseconds(250)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };

        var borderAnim = new ColorAnimation(targetBorderColor, TimeSpan.FromMilliseconds(250)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };


        currentBg.BeginAnimation(SolidColorBrush.ColorProperty, bgAnim);

        currentBorder.BeginAnimation(SolidColorBrush.ColorProperty, borderAnim);

    }


    private async void OnSeriesMigrateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await StartSeriesMigrationAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("series.migrate", "OnSeriesMigrateClick failed.", ex);
            if (CanTouchUi())
            {
                StatusTextBlock.Text = "Could not start migration. Try again.";
            }
        }
    }

    private async Task StartSeriesMigrationAsync()
    {
        if (!CanTouchUi() || _activeSeriesDetails is null || string.IsNullOrWhiteSpace(_activeSeriesDetails.Id))
        {
            StatusTextBlock.Text = "Open a series first, then use Migrate.";
            return;
        }

        if (OfflineSessionPolicy.IsOffline || !OfflineSessionPolicy.CanScrapeOnline)
        {
            StatusTextBlock.Text = "Migration needs a network connection to search other sources.";
            return;
        }

        var fromSite = NormalizeSiteTag(_activeSeriesSite);
        if (string.IsNullOrWhiteSpace(fromSite))
        {
            fromSite = NormalizeSiteTag(_activeSeriesDetails.Source);
        }

        var fromId = _activeSeriesDetails.Id.Trim();
        var fromTitle = string.IsNullOrWhiteSpace(_activeSeriesDetails.Title)
            ? fromId
            : _activeSeriesDetails.Title.Trim();

        var confirm = Controls.DarkMessageBox.Show(
            this,
            "Migrate series",
            $"Search other sources for \"{fromTitle}\" and move your bookmark + reading progress to the match you open.\n\n"
            + "Offline downloaded files stay on the old source (they are not moved).",
            "Continue",
            "Cancel");
        if (!string.Equals(confirm, "Continue", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? bookmarkSection = null;
        var hadBookmark = false;
        try
        {
            var rows = LoadBookmarkRows();
            var existing = rows.FirstOrDefault(r =>
                string.Equals(r.Id, fromId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeSiteTag(r.Site), fromSite, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                hadBookmark = true;
                bookmarkSection = GetBookmarkSection(existing);
            }
        }
        catch { }

        var readIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var history = GetBookmarkReadHistorySnapshot(forceReload: true);
            if (TryGetReadHistorySet(history, fromSite, fromId, out var set) && set is not null)
            {
                foreach (var id in set)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        readIds.Add(id.Trim());
                    }
                }
            }
        }
        catch { }

        string? progressChapterId = null;
        var progressPageIndex = 0;
        var progressPageFraction = 0d;
        var progressPageCount = 0;
        var progressScroll = 0d;
        try
        {
            var progress = ReadingProgressService.Instance.TryGet(fromSite, fromId);
            if (progress is not null)
            {
                progressChapterId = progress.ChapterId;
                progressPageIndex = progress.PageIndex;
                progressPageFraction = progress.PageFraction;
                progressPageCount = progress.PageCount;
                progressScroll = progress.ChapterScrollFraction;
            }
        }
        catch { }

        _pendingSeriesMigration = new PendingSeriesMigration
        {
            FromSite = fromSite,
            FromMangaId = fromId,
            FromTitle = fromTitle,
            BookmarkSection = bookmarkSection,
            HadBookmark = hadBookmark,
            FromChapters = _activeSeriesChapters?.ToList() ?? [],
            ReadChapterIds = readIds,
            ProgressChapterId = progressChapterId,
            ProgressPageIndex = progressPageIndex,
            ProgressPageFraction = progressPageFraction,
            ProgressPageCount = progressPageCount,
            ProgressScrollFraction = progressScroll,
        };

        try
        {
            if (SearchTextBox is not null)
            {
                SearchTextBox.Text = fromTitle;
                SearchWatermark.Visibility = Visibility.Collapsed;
            }

            if (SearchAllSourcesToggle is not null)
            {
                SearchAllSourcesToggle.IsChecked = true;
            }

            _searchSourceFilter = "all";
            UpdateSearchScopeToggleTooltip();
        }
        catch { }

        ShowDashboardMode(animate: true);
        UpdateTopNavActivePill(immediate: true);
        StatusTextBlock.Text =
            $"Migration: searching for \"{fromTitle}\". Open a result on another source to finish.";

        await SearchAsync();
    }

    private async Task TryCompletePendingSeriesMigrationAsync(
        string newSite,
        MangaDetails details,
        IReadOnlyList<ChapterItem> newChapters)
    {
        var pending = _pendingSeriesMigration;
        if (pending is null || !CanTouchUi() || details is null || string.IsNullOrWhiteSpace(details.Id))
        {
            return;
        }

        newSite = NormalizeSiteTag(newSite);
        var newId = details.Id.Trim();
        if (string.IsNullOrWhiteSpace(newSite) || string.IsNullOrWhiteSpace(newId))
        {
            return;
        }


        if (string.Equals(pending.FromSite, newSite, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pending.FromMangaId, newId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var newTitle = string.IsNullOrWhiteSpace(details.Title) ? newId : details.Title.Trim();
        var confirm = Controls.DarkMessageBox.Show(
            this,
            "Finish migration?",
            $"Move library data from:\n  {pending.FromTitle}\n  ({SiteNameHelper.FormatDisplayName(pending.FromSite)})\n\n"
            + $"To:\n  {newTitle}\n  ({SiteNameHelper.FormatDisplayName(newSite)})\n\n"
            + "Transfers bookmark (if any), read chapters (matched by number/name), and resume progress.\n"
            + "Offline files on the old source are not moved.",
            "Migrate",
            "Keep searching");
        if (!string.Equals(confirm, "Migrate", StringComparison.OrdinalIgnoreCase))
        {
            StatusTextBlock.Text = "Migration still active — open another series when ready, or cancel from status.";
            return;
        }

        try
        {
            var mappedRead = MapReadChaptersForMigration(pending, newChapters);
            var mappedProgressChapter = MapChapterIdForMigration(
                pending.ProgressChapterId,
                pending.FromChapters,
                newChapters);


            var rows = LoadBookmarkRows().ToList();
            var oldBm = rows.FirstOrDefault(r =>
                string.Equals(r.Id, pending.FromMangaId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeSiteTag(r.Site), pending.FromSite, StringComparison.OrdinalIgnoreCase));
            if (oldBm is not null)
            {
                rows.Remove(oldBm);
            }

            var section = !string.IsNullOrWhiteSpace(pending.BookmarkSection)
                ? pending.BookmarkSection!.Trim()
                : (oldBm is not null ? GetBookmarkSection(oldBm) : "hidden");
            if (string.IsNullOrWhiteSpace(section))
            {
                section = "hidden";
            }

            if (pending.HadBookmark || oldBm is not null)
            {
                rows.RemoveAll(r =>
                    string.Equals(r.Id, newId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(NormalizeSiteTag(r.Site), newSite, StringComparison.OrdinalIgnoreCase));

                if (!_bookmarkCustomSections.Any(s => string.Equals(s, section, StringComparison.OrdinalIgnoreCase)))
                {
                    _bookmarkCustomSections.Add(section);
                    try { SaveBookmarkCollections(); } catch { }
                }

                rows.Add(new BookmarkRow
                {
                    Id = newId,
                    Title = newTitle,
                    Site = newSite,
                    Image = details.ImageUrl,
                    Collection = section,
                    Section = section,
                    ChapterCount = Math.Max(0, newChapters.Count),
                });
            }

            if (!TrySaveBookmarkRows(rows, out var bmError))
            {
                StatusTextBlock.Text = $"Migration bookmark save failed: {UiCopy.SanitizeDetail(bmError)}";
                return;
            }

            SyncInMemoryBookmarkRows(rows);


            if (mappedRead.Count > 0)
            {
                MergeReadHistoryChapterIds(newSite, newId, mappedRead);
            }


            if (!string.IsNullOrWhiteSpace(mappedProgressChapter))
            {
                ReadingProgressService.Instance.Save(
                    newSite,
                    newId,
                    mappedProgressChapter!,
                    pending.ProgressPageIndex,
                    pending.ProgressPageFraction,
                    pending.ProgressPageCount,
                    pending.ProgressScrollFraction);
            }


            try { ReadingProgressService.Instance.Clear(pending.FromSite, pending.FromMangaId); } catch { }

            var migratedFromSite = pending.FromSite;
            _pendingSeriesMigration = null;
            InvalidateBookmarkReadHistoryCache();
            _isCurrentSeriesBookmarked = rows.Any(r =>
                string.Equals(r.Id, newId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(NormalizeSiteTag(r.Site), newSite, StringComparison.OrdinalIgnoreCase));
            UpdateSeriesBookmarkButtonState();

            StatusTextBlock.Text =
                $"Migrated to {SiteNameHelper.FormatDisplayName(newSite)} · "
                + $"{mappedRead.Count} read chapter(s) matched"
                + (string.IsNullOrWhiteSpace(mappedProgressChapter) ? "" : " · resume kept");
            ActivityTrackingService.Instance.Record(
                ActivityTrackingService.BucketForSite(newSite),
                ActivityTrackingService.EventSourceSwitch,
                site: newSite,
                seriesId: newId,
                itemName: newTitle,
                detail: migratedFromSite + ">" + newSite);
            AppLogger.Info(
                "series.migrate",
                $"Migrated {pending.FromSite}|{pending.FromMangaId} → {newSite}|{newId} reads={mappedRead.Count}.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("series.migrate", "TryCompletePendingSeriesMigrationAsync failed.", ex);
            StatusTextBlock.Text = "Migration failed. You can try again from the old series.";
        }

        await Task.CompletedTask;
    }

    private static HashSet<string> MapReadChaptersForMigration(
        PendingSeriesMigration pending,
        IReadOnlyList<ChapterItem> newChapters)
    {
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (pending.ReadChapterIds.Count == 0 || newChapters.Count == 0)
        {
            return mapped;
        }

        var oldById = pending.FromChapters
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .ToDictionary(c => c.Id.Trim(), c => c, StringComparer.OrdinalIgnoreCase);

        foreach (var oldId in pending.ReadChapterIds)
        {
            if (string.IsNullOrWhiteSpace(oldId))
            {
                continue;
            }


            var direct = newChapters.FirstOrDefault(c =>
                string.Equals(c.Id, oldId, StringComparison.OrdinalIgnoreCase));
            if (direct is not null && !string.IsNullOrWhiteSpace(direct.Id))
            {
                mapped.Add(direct.Id.Trim());
                continue;
            }

            if (!oldById.TryGetValue(oldId.Trim(), out var oldChapter))
            {

                var sort = ReadingResumeHelper.ParseChapterSortValue(oldId);
                if (sort >= 0)
                {
                    var bySort = newChapters.FirstOrDefault(c =>
                        Math.Abs(ReadingResumeHelper.ParseChapterSortValue(c.Id) - sort) < 0.0001
                        || Math.Abs(ReadingResumeHelper.ParseChapterSortValue(c.Name) - sort) < 0.0001);
                    if (bySort is not null && !string.IsNullOrWhiteSpace(bySort.Id))
                    {
                        mapped.Add(bySort.Id.Trim());
                    }
                }

                continue;
            }

            var mappedId = MapChapterIdForMigration(oldChapter.Id, pending.FromChapters, newChapters);
            if (!string.IsNullOrWhiteSpace(mappedId))
            {
                mapped.Add(mappedId!);
            }
        }

        return mapped;
    }

    private static string? MapChapterIdForMigration(
        string? oldChapterId,
        IReadOnlyList<ChapterItem> oldChapters,
        IReadOnlyList<ChapterItem> newChapters)
    {
        if (string.IsNullOrWhiteSpace(oldChapterId) || newChapters.Count == 0)
        {
            return null;
        }

        var direct = newChapters.FirstOrDefault(c =>
            string.Equals(c.Id, oldChapterId, StringComparison.OrdinalIgnoreCase));
        if (direct is not null)
        {
            return direct.Id?.Trim();
        }

        var old = oldChapters.FirstOrDefault(c =>
            string.Equals(c.Id, oldChapterId, StringComparison.OrdinalIgnoreCase));
        var sort = ReadingResumeHelper.ParseChapterSortValue(old?.Id ?? oldChapterId);
        if (sort < 0 && old is not null)
        {
            sort = ReadingResumeHelper.ParseChapterSortValue(old.Name);
        }

        if (sort >= 0)
        {
            var bySort = newChapters.FirstOrDefault(c =>
                Math.Abs(ReadingResumeHelper.ParseChapterSortValue(c.Id) - sort) < 0.0001
                || Math.Abs(ReadingResumeHelper.ParseChapterSortValue(c.Name) - sort) < 0.0001);
            if (bySort is not null)
            {
                return bySort.Id?.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(old?.Name))
        {
            var byName = newChapters.FirstOrDefault(c =>
                string.Equals(c.Name?.Trim(), old.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName.Id?.Trim();
            }
        }

        return null;
    }

    private int MergeReadHistoryChapterIds(string site, string mangaId, IReadOnlyCollection<string> chapterIds)
        => MergeReadHistoryChapterIdsStatic(site, mangaId, chapterIds);

    private void PersistReadHistoryDictionary(Dictionary<string, HashSet<string>> history)
    {
        var root = ResolveRepoRoot();
        ProjectPaths.EnsureDataLayout(root);
        var path = ProjectPaths.ReadHistoryPath(root);
        var dictToSave = ReadHistoryStorage.ToSerializable(history.Select(static pair =>
            new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value)));

        lock (ReadHistoryFileGate)
        {
            AtomicFileWriter.WriteJsonAtomic(
                path,
                dictToSave,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true },
                createBackup: true);
        }
    }

    private void OnToggleSeriesBookmarkClick(object sender, RoutedEventArgs e)
    {
        if (_activeSeriesDetails is null || string.IsNullOrWhiteSpace(_activeSeriesDetails.Id))
        {
            StatusTextBlock.Text = "Cannot bookmark: series data is missing.";
            return;
        }


        var site = NormalizeSiteTag(_activeSeriesSite);
        if (string.IsNullOrWhiteSpace(site) || !SiteNameHelper.IsSupportedSite(site))
        {
            site = NormalizeSiteTag(_activeSeriesDetails.Source);
        }

        if (string.IsNullOrWhiteSpace(site) || !SiteNameHelper.IsSupportedSite(site))
        {
            StatusTextBlock.Text = "Cannot bookmark: unknown or unsupported source.";
            AppLogger.Warn("bookmarks", $"Add bookmark rejected unsupported site active={_activeSeriesSite} details={_activeSeriesDetails.Source}.");
            return;
        }

        var title = string.IsNullOrWhiteSpace(_activeSeriesDetails.Title)
            ? _activeSeriesDetails.Id.Trim()
            : _activeSeriesDetails.Title.Trim();

        var rows = LoadBookmarkRows().ToList();
        var added = false;
        var existing = rows.FirstOrDefault(r =>
            string.Equals(r.Id, _activeSeriesDetails.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizeSiteTag(r.Site), site, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            rows.Remove(existing);
            if (!TrySaveBookmarkRows(rows, out var removeError))
            {
                StatusTextBlock.Text = $"Failed to remove bookmark: {UiCopy.SanitizeDetail(removeError)}";
                return;
            }

            _isCurrentSeriesBookmarked = false;
            SyncInMemoryBookmarkRows(rows);
            StatusTextBlock.Text = $"Removed {title} from bookmarks.";
        }
        else
        {
            var targetSection = ShowBookmarkSectionPickerDialog();
            if (string.IsNullOrWhiteSpace(targetSection))
            {
                StatusTextBlock.Text = "Bookmark add canceled.";
                return;
            }

            targetSection = targetSection.Trim();


            rows = LoadBookmarkRows().ToList();
            existing = rows.FirstOrDefault(r =>
                string.Equals(r.Id, _activeSeriesDetails.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NormalizeSiteTag(r.Site), site, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                _isCurrentSeriesBookmarked = true;
                SyncInMemoryBookmarkRows(rows);
                StatusTextBlock.Text = $"{title} is already bookmarked.";
                UpdateSeriesBookmarkButtonState();
                return;
            }

            if (!_bookmarkCustomSections.Any(s => string.Equals(s, targetSection, StringComparison.OrdinalIgnoreCase)))
            {
                _bookmarkCustomSections.Add(targetSection);
                try { SaveBookmarkCollections(); } catch { }
            }

            rows.Add(new BookmarkRow
            {
                Id = _activeSeriesDetails.Id.Trim(),
                Title = title,
                Site = site,
                Image = _activeSeriesDetails.ImageUrl,
                Collection = targetSection,
                Section = targetSection,
                ChapterCount = Math.Max(0, _activeSeriesChapters?.Count ?? 0),
            });

            if (!TrySaveBookmarkRows(rows, out var addError))
            {
                StatusTextBlock.Text = $"Failed to save bookmark: {UiCopy.SanitizeDetail(addError)}";
                AppLogger.Error("bookmarks", $"Save bookmark failed for {site}|{_activeSeriesDetails.Id}: {addError}");
                return;
            }


            var verified = LoadBookmarkRows().Any(r =>
                string.Equals(r.Id, _activeSeriesDetails.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NormalizeSiteTag(r.Site), site, StringComparison.OrdinalIgnoreCase));
            if (!verified)
            {
                StatusTextBlock.Text = "Bookmark did not save. Try again or check the series title/source.";
                AppLogger.Warn("bookmarks", $"Bookmark missing after save site={site} id={_activeSeriesDetails.Id}.");
                _isCurrentSeriesBookmarked = false;
                UpdateSeriesBookmarkButtonState();
                return;
            }

            _isCurrentSeriesBookmarked = true;
            SyncInMemoryBookmarkRows(rows);
            StatusTextBlock.Text = $"Added {title} to {targetSection}.";
            added = true;
        }

        ActivityTrackingService.Instance.Record(
            ActivityTrackingService.BucketForSite(site),
            ActivityTrackingService.EventBookmark,
            site: site,
            seriesId: _activeSeriesDetails.Id,
            itemName: title,
            detail: added ? "add" : "remove");
        UpdateSeriesBookmarkButtonState();
        if (added)
        {
            AnimateSeriesBookmarkSavePulse();
        }


        if (IsBookmarksSectionActive() && !_isWindowClosed)
        {
            _ = PopulateBookmarksDashboardSafeAsync(
                GetBookmarkRowsForDashboard(forceReload: true),
                "bookmark toggle sync");
        }
    }


    private void SyncInMemoryBookmarkRows(IReadOnlyList<BookmarkRow> rows)
    {
        _bookmarkRows = rows
            .Select(NormalizeBookmarkRow)
            .Where(r => r is not null)
            .Select(r => r!)
            .ToList();
    }


    private void AnimateSeriesBookmarkSavePulse()

    {

        if (!ShouldRunDecorativeAnimations)
        {
            return;
        }

        if (SeriesBookmarkButton.RenderTransform is not ScaleTransform scale)

        {

            scale = new ScaleTransform(1, 1);

            SeriesBookmarkButton.RenderTransformOrigin = new Point(0.5, 0.5);

            SeriesBookmarkButton.RenderTransform = scale;

        }


        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);


        var pulse = new DoubleAnimation(1, 1.035, TimeSpan.FromMilliseconds(120))
        {
            AutoReverse = true,
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse, HandoffBehavior.SnapshotAndReplace);

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse.Clone(), HandoffBehavior.SnapshotAndReplace);

    }


    private string? ShowBookmarkSectionPickerDialog()

    {

        var sections = GetBookmarkSections()

            .Where(s => !string.Equals(s, "All", StringComparison.OrdinalIgnoreCase))

            .ToList();


        if (!sections.Any(s => string.Equals(s, "Ongoing", StringComparison.OrdinalIgnoreCase)))

        {

            sections.Insert(0, "Ongoing");

        }


        var selected = sections.FirstOrDefault(s => string.Equals(s, "Ongoing", StringComparison.OrdinalIgnoreCase)) ?? sections.FirstOrDefault();


        var dialog = new Window

        {

            Title = "Add Bookmark",

            Owner = this,

            WindowStartupLocation = WindowStartupLocation.CenterOwner,

            ResizeMode = ResizeMode.NoResize,

            SizeToContent = SizeToContent.WidthAndHeight,

            WindowStyle = WindowStyle.None,

            AllowsTransparency = true,

            Background = Brushes.Transparent,

            ShowInTaskbar = false,

            MinWidth = 360,

        };


        var border = new Border

        {

            CornerRadius = new CornerRadius(10),

            BorderThickness = new Thickness(1),
        };
        border.SetResourceReference(Border.BackgroundProperty, "ThemeSurface101010Brush");
        border.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder2A2A2ABrush");

        var root = new Grid { Margin = new Thickness(18) };

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });


        var titleBar = new Grid { Margin = new Thickness(0, -6, 0, 12) };

        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        
        var titleText = new TextBlock

        {

            Text = "Add Bookmark",

            FontSize = 16,

            FontWeight = FontWeights.Bold,

            VerticalAlignment = VerticalAlignment.Center

        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextF2F2F2Brush");

        titleBar.Children.Add(titleText);

        
        var closeBtn = new Button

        {

            Content = "✕",

            Width = 28,

            Height = 28,

            Background = Brushes.Transparent,

            BorderThickness = new Thickness(0),

            FontSize = 14,

            Cursor = Cursors.Hand,

            Padding = new Thickness(0, 0, 0, 2),

            HorizontalAlignment = HorizontalAlignment.Right

        };

        closeBtn.SetResourceReference(Button.ForegroundProperty, "ThemeTextA9A9A9Brush");
        closeBtn.Click += (_, _) => dialog.Close();

        Grid.SetColumn(closeBtn, 1);

        titleBar.Children.Add(closeBtn);

        
        var dragRect = new Border { Background = Brushes.Transparent };

        dragRect.MouseLeftButtonDown += (_, e) => dialog.DragMove();

        Grid.SetColumn(dragRect, 0);

        titleBar.Children.Add(dragRect);


        Grid.SetRow(titleBar, 0);

        root.Children.Add(titleBar);


        var instructionText = new TextBlock

        {

            Text = "Choose a section for this bookmark",

            FontSize = 13,

            Margin = new Thickness(0, 0, 0, 10),

        };
        instructionText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextA9A9A9Brush");

        Grid.SetRow(instructionText, 1);

        root.Children.Add(instructionText);


        var combo = new ComboBox

        {

            Margin = new Thickness(0, 0, 0, 10),

            MinWidth = 300,

            Style = (Style)FindResource("BookmarkToolbarComboStyle"),

            ItemContainerStyle = (Style)FindResource("BookmarkToolbarComboItemStyle"),

            ToolTip = "Pick an existing bookmark section.",

        };

        if (TryFindResource("ThemeSurface101010Brush") is Brush windowBrush)
        {
            combo.Resources[SystemColors.WindowBrushKey] = windowBrush;
            combo.Resources[SystemColors.ControlBrushKey] = windowBrush;
        }

        if (TryFindResource("ThemeSurface181818Brush") is Brush highlightBrush)
        {
            combo.Resources[SystemColors.HighlightBrushKey] = highlightBrush;
        }

        if (TryFindResource("ThemeTextF2F2F2Brush") is Brush highlightTextBrush)
        {
            combo.Resources[SystemColors.HighlightTextBrushKey] = highlightTextBrush;
        }

        foreach (var section in sections)

        {

            combo.Items.Add(section);

        }

        combo.SelectedItem = selected;

        Grid.SetRow(combo, 2);

        root.Children.Add(combo);


        var newLabel = new TextBlock

        {

            Text = "Or create a new section",

            FontSize = 11,

            Margin = new Thickness(2, 0, 0, 6),

        };
        newLabel.SetResourceReference(TextBlock.ForegroundProperty, "ThemeText7A7A7ABrush");

        Grid.SetRow(newLabel, 3);

        root.Children.Add(newLabel);


        var customName = new TextBox

        {

            Margin = new Thickness(0, 0, 0, 16),

            Style = (Style)FindResource("BookmarkToolbarTextBoxStyle"),

            Tag = "New section name (optional)",

            ToolTip = "Optional: type a new section name.",

        };

        Grid.SetRow(customName, 4);

        root.Children.Add(customName);


        var buttons = new StackPanel

        {

            Orientation = Orientation.Horizontal,

            HorizontalAlignment = HorizontalAlignment.Right,

            Margin = new Thickness(0, 4, 0, 0),

        };


        var cancel = new Button

        {

            Content = "Cancel",

            Width = 92,

            Height = 34,

            Margin = new Thickness(0, 0, 8, 0),

            Style = (Style)FindResource("BookmarkToolbarButtonStyle"),
            IsCancel = true,

            Cursor = Cursors.Hand,

        };

        cancel.Click += (_, _) =>

        {

            dialog.DialogResult = false;

            dialog.Close();

        };

        buttons.Children.Add(cancel);


        var add = new Button

        {

            Content = "Add",

            Width = 92,

            Height = 34,

            Style = (Style)FindResource("BookmarkToolbarPrimaryButtonStyle"),
            IsDefault = true,

            Cursor = Cursors.Hand,

        };


        var confirmed = false;
        add.Click += (_, _) =>
        {
            var custom = (customName.Text ?? string.Empty).Trim();
            selected = string.IsNullOrWhiteSpace(custom)
                ? combo.SelectedItem?.ToString()
                : custom;

            if (string.IsNullOrWhiteSpace(selected))
            {
                return;
            }

            confirmed = true;
            try
            {
                dialog.DialogResult = true;
            }
            catch
            {

            }

            try { dialog.Close(); } catch { }
        };

        buttons.Children.Add(add);


        Grid.SetRow(buttons, 5);

        root.Children.Add(buttons);


        border.Child = root;

        dialog.Content = border;

        bool? result = null;
        try
        {
            result = dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("bookmarks", $"Bookmark section dialog failed: {ex.Message}");
            return null;
        }

        if (confirmed || result == true)
        {
            return string.IsNullOrWhiteSpace(selected) ? null : selected.Trim();
        }

        return null;
    }


    private static IReadOnlyList<ChapterItem> OrderSeriesChaptersForDisplay(
        IReadOnlyList<ChapterItem> chapters,
        bool newestFirst)
    {
        if (chapters is null || chapters.Count <= 1)
        {
            return chapters ?? Array.Empty<ChapterItem>();
        }

        IEnumerable<ChapterItem> ordered = newestFirst
            ? chapters
                .OrderByDescending(ChapterSortValue)
                .ThenByDescending(ch => ch.Id, StringComparer.OrdinalIgnoreCase)
            : chapters
                .OrderBy(ChapterSortValue)
                .ThenBy(ch => ch.Id, StringComparer.OrdinalIgnoreCase);

        return ordered.ToList();
    }


    private async Task RenderSeriesChapterListAsync()
    {
        var renderVersion = ++_seriesChapterRenderVersion;
        EnsureSeriesChapterListBound();
        AttachSeriesChapterScrollViewer();
        ClearSeriesChapterListUi();

        var chapters = OrderSeriesChaptersForDisplay(_activeSeriesChapters, newestFirst: _seriesSortNewest);

        if (chapters.Count == 0)
        {
            return;
        }

        using var listRenderMetric = PerfTelemetry.Track("series.chapter_list.render.ms");

        var seriesSite = _activeSeriesSite;
        var seriesId = _activeSeriesDetails?.Id ?? string.Empty;
        var animeChapters = IsAnimeMediaMode();
        HashSet<string> downloadedChapterIds = new(StringComparer.OrdinalIgnoreCase);
        if (_activeSeriesDetails is not null && !string.IsNullOrWhiteSpace(seriesSite))
        {
            downloadedChapterIds = await Task.Run(() => animeChapters
                ? OfflineAnimeService.Instance.GetDownloadedEpisodeIdSet(seriesSite, seriesId)
                : OfflineChapterService.Instance.GetDownloadedChapterIdSet(seriesSite, seriesId)).ConfigureAwait(true);
        }

        if (renderVersion != _seriesChapterRenderVersion || _isWindowClosed)
        {
            return;
        }

        HashSet<string>? activeDownloadIds = null;
        if (_activeSeriesDetails is not null && !string.IsNullOrWhiteSpace(_activeSeriesSite))
        {
            var site = _activeSeriesSite;
            var mangaId = _activeSeriesDetails.Id;
            activeDownloadIds = OfflineDownloadQueue.Instance.Snapshot()
                .Where(j =>
                    j.IsActive &&
                    string.Equals(j.Site, site, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(j.MangaId, mangaId, StringComparison.OrdinalIgnoreCase))
                .Select(j => j.ChapterId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        ReadingProgressService.ProgressEntry? seriesProgress = null;
        HashSet<string>? readSet = null;
        Dictionary<string, WatchingProgressEntry>? watchMap = null;
        string? resumeEpisodeId = null;
        var showEpisodeWatchState = IsAnimeMediaMode();
        if (_activeSeriesDetails is not null && !string.IsNullOrWhiteSpace(_activeSeriesSite))
        {
            seriesProgress = ReadingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id);
            var history = await EnsureReadHistorySnapshotAsync(forceReload: false);
            TryGetReadHistorySet(history, _activeSeriesSite, _activeSeriesDetails.Id, out readSet);
            if (showEpisodeWatchState)
            {
                watchMap = SnapshotWatchingProgressForSeries(_activeSeriesSite, _activeSeriesDetails.Id);
                resumeEpisodeId = WatchingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id)?.EpisodeId;
            }
        }

        if (renderVersion != _seriesChapterRenderVersion)
        {
            return;
        }

        foreach (var chapter in chapters)
        {
            var (chapterTitle, chapterReleaseText) = SplitChapterTitleAndRelease(chapter.Name);
            var badge = IsAnimeMediaMode()
                ? BuildEpisodeBadge(chapter)
                : SiteNameHelper.IsLightNovelSite(seriesSite)
                    ? ReadingResumeHelper.FormatLightNovelChapterBadge(chapter.Name, chapter.Id)
                    : $"CH {chapter.Id}";
            var row = new Models.SeriesChapterRowVm(
                chapter,
                chapterTitle,
                chapterReleaseText,
                badge);

            var isDownloaded = downloadedChapterIds.Contains(chapter.Id);
            var isDownloading = !isDownloaded && activeDownloadIds?.Contains(chapter.Id) == true;
            row.IsDownloaded = isDownloaded;
            row.IsDownloading = isDownloading;
            row.HideDownloadAction = false;
            if (isDownloading)
            {
                row.ProgressText = "…";
            }

            if (showEpisodeWatchState)
            {
                ApplyEpisodeWatchProgressToRow(
                    row,
                    chapter.Id,
                    watchMap,
                    resumeEpisodeId,
                    isMarkedWatched: !string.IsNullOrWhiteSpace(chapter.Id) && readSet?.Contains(chapter.Id) == true);
            }
            else
            {
                ApplyChapterReadProgressToRow(row, chapter.Id, seriesProgress, readSet);
            }

            _seriesChapterRows.Add(row);
            if (!string.IsNullOrWhiteSpace(chapter.Id))
            {
                _seriesChapterRowById[chapter.Id] = row;
            }
        }
    }

    private static void ApplyChapterReadProgressToRow(
        Models.SeriesChapterRowVm row,
        string? chapterId,
        ReadingProgressService.ProgressEntry? seriesProgress,
        HashSet<string>? readSet)
    {
        var badge = BuildChapterReadProgressBadge(chapterId, seriesProgress, readSet, out var isResumeChapter);
        row.ReadProgressText = badge;
        row.ReadProgressToolTip = ReadingResumeHelper.FormatChapterReadBadgeToolTip(badge, isResumeChapter);
        var isRead = (!string.IsNullOrWhiteSpace(chapterId) && readSet is not null && readSet.Contains(chapterId))
            || string.Equals(badge, "Read", StringComparison.OrdinalIgnoreCase);
        row.IsRead = isRead;
    }


    private Dictionary<string, WatchingProgressEntry> SnapshotWatchingProgressForSeries(string site, string seriesId)
    {
        try
        {


            return WatchingProgressService.Instance.GetRecent(512)
                .Where(e => string.Equals(e.Site, site, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(e.EpisodeId))
                .GroupBy(e => e.EpisodeId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.First(),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, WatchingProgressEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void ApplyEpisodeWatchProgressToRow(
        Models.SeriesChapterRowVm row,
        string? episodeId,
        Dictionary<string, WatchingProgressEntry>? watchMap,
        string? resumeEpisodeId,
        bool isMarkedWatched)
    {
        if (string.IsNullOrWhiteSpace(episodeId))
        {
            row.ReadProgressText = string.Empty;
            row.ReadProgressToolTip = string.Empty;
            row.IsRead = false;
            return;
        }

        WatchingProgressEntry? entry = null;
        watchMap?.TryGetValue(episodeId, out entry);

        if (isMarkedWatched)
        {
            row.ReadProgressText = "Watched";
            row.ReadProgressToolTip = "You've finished this episode";
            row.IsRead = true;
            return;
        }

        if (entry?.PositionSec is double position && position > 1)
        {
            var stamp = FormatWatchPosition(position);
            row.ReadProgressText = $"Resume {stamp}";
            row.ReadProgressToolTip = $"Resume here · {stamp} in";
            row.IsRead = false;
            return;
        }

        if (entry is not null)
        {


            var isResumeEpisode = string.Equals(resumeEpisodeId, episodeId, StringComparison.OrdinalIgnoreCase);
            if (isResumeEpisode)
            {
                row.ReadProgressText = "Resume";
                row.ReadProgressToolTip = "Resume here · in progress";
                row.IsRead = false;
            }
            else
            {
                row.ReadProgressText = "Watched";
                row.ReadProgressToolTip = "Watched";
                row.IsRead = true;
            }

            return;
        }

        row.ReadProgressText = string.Empty;
        row.ReadProgressToolTip = string.Empty;
        row.IsRead = false;
    }

    private static string FormatWatchPosition(double positionSec)
    {
        var stamp = TimeSpan.FromSeconds(Math.Max(0, positionSec));
        return stamp.TotalHours >= 1
            ? $"{(int)stamp.TotalHours}:{stamp.Minutes:00}:{stamp.Seconds:00}"
            : $"{stamp.Minutes}:{stamp.Seconds:00}";
    }

    private static string BuildChapterReadProgressBadge(
        string? chapterId,
        ReadingProgressService.ProgressEntry? seriesProgress,
        HashSet<string>? readSet)
        => BuildChapterReadProgressBadge(chapterId, seriesProgress, readSet, out _);

    private static string BuildChapterReadProgressBadge(
        string? chapterId,
        ReadingProgressService.ProgressEntry? seriesProgress,
        HashSet<string>? readSet,
        out bool isResumeChapter)
    {
        isResumeChapter = false;
        if (string.IsNullOrWhiteSpace(chapterId))
        {
            return string.Empty;
        }

        isResumeChapter = seriesProgress is not null
            && string.Equals(seriesProgress.ChapterId, chapterId, StringComparison.OrdinalIgnoreCase);
        var isFullyRead = readSet is not null
            && readSet.Contains(chapterId)
            && !isResumeChapter;


        if (isResumeChapter && seriesProgress is not null)
        {
            var nearEnd = seriesProgress.PageCount > 0
                && (seriesProgress.PageIndex + seriesProgress.PageFraction) >= seriesProgress.PageCount - 0.15;
            isFullyRead = nearEnd && readSet is not null && readSet.Contains(chapterId);
        }
        else if (readSet is not null && readSet.Contains(chapterId))
        {
            isFullyRead = true;
        }

        var percent = ReadingResumeHelper.ComputeChapterReadPercent(
            isFullyRead,
            isResumeChapter,
            seriesProgress?.PageIndex ?? 0,
            seriesProgress?.PageFraction ?? 0,
            seriesProgress?.PageCount ?? 0);

        return ReadingResumeHelper.FormatChapterReadBadge(percent, isFullyRead, isResumeChapter);
    }


    private void UpdateChapterSortButtonLabel()

    {

        ChapterSortButton.Content = _seriesSortNewest ? "Newest" : "Oldest";

    }


    private async void OnSeriesChapterRowMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try
        {
            if (e.Handled || e.ChangedButton != System.Windows.Input.MouseButton.Left)
            {
                return;
            }

            if (e.OriginalSource is DependencyObject origin)
            {
                for (var d = origin; d is not null; d = VisualTreeHelper.GetParent(d))
                {
                    if (ReferenceEquals(d, sender))
                    {
                        break;
                    }

                    if (d is Button)
                    {
                        return;
                    }
                }
            }

            if (sender is not FrameworkElement fe || fe.DataContext is not Models.SeriesChapterRowVm row || row.IsSkeleton)
            {
                return;
            }

            e.Handled = true;
            await OpenSeriesChapterFromRowAsync(row.Chapter);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.series", "OnSeriesChapterRowMouseUp failed.", ex);
        }
    }

    private async void OnSeriesChapterRowKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (e.Key is not (Key.Enter or Key.Space))
            {
                return;
            }

            if (e.OriginalSource is DependencyObject origin)
            {
                for (var d = origin; d is not null; d = VisualTreeHelper.GetParent(d))
                {
                    if (ReferenceEquals(d, sender))
                    {
                        break;
                    }

                    if (d is Button)
                    {
                        return;
                    }
                }
            }

            if (sender is not FrameworkElement fe || fe.DataContext is not Models.SeriesChapterRowVm row || row.IsSkeleton)
            {
                return;
            }

            e.Handled = true;
            await OpenSeriesChapterFromRowAsync(row.Chapter);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.series", "OnSeriesChapterRowKeyDown failed.", ex);
        }
    }

    private void OnMarkSeriesChapterReadClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (TryGetSeriesChapterContextRow(sender, out var row))
        {
            MarkSeriesChaptersAsRead(row.Chapter, includeChaptersBelow: false);
        }
    }

    private void OnMarkSeriesChapterAndBelowReadClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (TryGetSeriesChapterContextRow(sender, out var row))
        {
            MarkSeriesChaptersAsRead(row.Chapter, includeChaptersBelow: true);
        }
    }

    private void OnMarkSeriesChapterUnreadClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (TryGetSeriesChapterContextRow(sender, out var row))
        {
            MarkSeriesChaptersAsUnread(row.Chapter, includeChaptersBelow: false);
        }
    }

    private void OnMarkSeriesChapterAndBelowUnreadClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (TryGetSeriesChapterContextRow(sender, out var row))
        {
            MarkSeriesChaptersAsUnread(row.Chapter, includeChaptersBelow: true);
        }
    }

    private static bool TryGetSeriesChapterContextRow(object sender, out Models.SeriesChapterRowVm row)
    {
        row = null!;
        if (sender is not MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement placementTarget } })
        {
            return false;
        }

        if (placementTarget.DataContext is not Models.SeriesChapterRowVm candidate || candidate.IsSkeleton)
        {
            return false;
        }

        row = candidate;
        return true;
    }

    private void MarkSeriesChaptersAsRead(ChapterItem selectedChapter, bool includeChaptersBelow)
    {
        if (_activeSeriesDetails is null
            || string.IsNullOrWhiteSpace(_activeSeriesDetails.Id)
            || string.IsNullOrWhiteSpace(_activeSeriesSite)
            || string.IsNullOrWhiteSpace(selectedChapter?.Id))
        {
            return;
        }

        IReadOnlyList<ChapterItem> chaptersToMark;
        if (includeChaptersBelow)
        {
            var displayed = OrderSeriesChaptersForDisplay(_activeSeriesChapters, newestFirst: _seriesSortNewest).ToList();
            var selectedIndex = displayed.FindIndex(chapter =>
                ReferenceEquals(chapter, selectedChapter)
                || string.Equals(chapter.Id, selectedChapter.Id, StringComparison.OrdinalIgnoreCase));
            chaptersToMark = selectedIndex >= 0 ? displayed.Skip(selectedIndex).ToList() : [selectedChapter];
        }
        else
        {
            chaptersToMark = [selectedChapter];
        }

        var ids = chaptersToMark
            .Select(chapter => chapter.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var added = MergeReadHistoryChapterIds(_activeSeriesSite, _activeSeriesDetails.Id, ids);
        if (added == 0)
        {
            StatusTextBlock.Text = includeChaptersBelow
                ? "Those chapters are already marked as read."
                : "This chapter is already marked as read.";
            return;
        }

        try
        {
            ReadingProgressService.Instance.Save(
                _activeSeriesSite,
                _activeSeriesDetails.Id,
                selectedChapter.Id,
                pageIndex: 0,
                pageFraction: 1.0,
                pageCount: 1,
                chapterScrollFraction: 1.0);

            if (SiteNameHelper.IsAnimeSite(_activeSeriesSite)
                || string.Equals(_activeSeriesDetails.Source, "anime", StringComparison.OrdinalIgnoreCase))
            {
                WatchingProgressService.Instance.Save(new WatchingProgressEntry
                {
                    Site = _activeSeriesSite,
                    SeriesId = _activeSeriesDetails.Id,
                    SeriesTitle = _activeSeriesDetails.Title ?? string.Empty,
                    EpisodeId = selectedChapter.Id,
                    EpisodeTitle = selectedChapter.Name ?? string.Empty,
                    CoverUrl = _activeSeriesDetails.ImageUrl,
                    PositionSec = 0,
                    UpdatedUtc = DateTime.UtcNow,
                }, persistImmediately: true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series", $"Failed to save reading progress on mark as read: {ex.Message}");
        }

        try
        {
            var bookmarkKey = $"{NormalizeSiteTag(_activeSeriesSite)}|{_activeSeriesDetails.Id.Trim()}";
            var bookmarkRow = _bookmarkRows.FirstOrDefault(r => string.Equals(BuildBookmarkKey(r), bookmarkKey, StringComparison.OrdinalIgnoreCase));
            if (bookmarkRow is not null)
            {
                var chapterCount = Math.Max(bookmarkRow.ChapterCount, _activeSeriesChapters.Count);
                var history = LoadReadHistory();
                TryGetReadHistorySet(history, _activeSeriesSite, _activeSeriesDetails.Id, out var readSet);
                var readCount = readSet?.Count ?? 0;
                var unread = Math.Max(0, chapterCount - readCount);

                bookmarkRow.ChapterCount = chapterCount;
                bookmarkRow.UnreadCount = unread;
                _bookmarkChapterCounts[bookmarkKey] = chapterCount;
                _bookmarkUnreadCounts[bookmarkKey] = unread;

                PersistBookmarkMetadataFromCaches(forceSave: true);
                UpdateBookmarkUnreadBadgeVisual(bookmarkKey, unread);
                UpdateBookmarkNavBadge();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series", $"Failed to sync bookmark metadata on mark as read: {ex.Message}");
        }

        var cloudOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
        if (cloudOwner is not null)
        {
            var site = _activeSeriesSite;
            var seriesId = _activeSeriesDetails.Id;
            var historyRows = chaptersToMark
                .Select(chapter => (ChapterId: chapter.Id?.Trim() ?? string.Empty, ChapterName: chapter.Name?.Trim() ?? chapter.Id?.Trim() ?? string.Empty))
                .Where(row => !string.IsNullOrWhiteSpace(row.ChapterId))
                .ToArray();
            _ = Task.Run(async () =>
            {
                try
                {
                    await OfflineSyncQueue.Instance.EnqueueReadHistoryBatchAsync(
                        site, seriesId, historyRows, cloudOwner.Value, readPercent: 100).ConfigureAwait(false);
                    OfflineSyncQueue.Instance.RequestSyncIfReady();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("series.cloud", $"Failed to queue read history for sync: {ex.Message}");
                }
            });
        }

        RefreshSeriesChapterReadProgressUi(forceReloadHistory: true);
        StatusTextBlock.Text = added == 1
            ? "Marked 1 chapter as read."
            : $"Marked {added} chapters as read.";
    }

    private void MarkSeriesChaptersAsUnread(ChapterItem selectedChapter, bool includeChaptersBelow)
    {
        if (_activeSeriesDetails is null
            || string.IsNullOrWhiteSpace(_activeSeriesDetails.Id)
            || string.IsNullOrWhiteSpace(_activeSeriesSite)
            || string.IsNullOrWhiteSpace(selectedChapter?.Id))
        {
            return;
        }

        IReadOnlyList<ChapterItem> chaptersToMark;
        if (includeChaptersBelow)
        {
            var displayed = OrderSeriesChaptersForDisplay(_activeSeriesChapters, newestFirst: _seriesSortNewest).ToList();
            var selectedIndex = displayed.FindIndex(chapter =>
                ReferenceEquals(chapter, selectedChapter)
                || string.Equals(chapter.Id, selectedChapter.Id, StringComparison.OrdinalIgnoreCase));
            chaptersToMark = selectedIndex >= 0 ? displayed.Skip(selectedIndex).ToList() : [selectedChapter];
        }
        else
        {
            chaptersToMark = [selectedChapter];
        }

        var ids = chaptersToMark
            .Select(chapter => chapter.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var cloudOwner = SupabaseApiService.Instance.CaptureReadHistoryWorkOwner();
        var clearedAtUtc = DateTime.UtcNow;
        var site = _activeSeriesSite;
        var seriesId = _activeSeriesDetails.Id;
        var chapterIds = ids.ToArray();
        var deleteDurablyQueued = cloudOwner is { } capturedOwner
            && !OfflineSessionPolicy.IsLocalOnlyMode
            && ReadHistoryDeleteOutbox.RecordChapterDeletes(site, seriesId, chapterIds, clearedAtUtc, capturedOwner.UserId);
        var removed = RemoveReadHistoryChapterIds(_activeSeriesSite, _activeSeriesDetails.Id, ids);
        InvalidateBookmarkReadHistoryCache();
        try
        {
            var bookmarkKey = $"{NormalizeSiteTag(_activeSeriesSite)}|{_activeSeriesDetails.Id.Trim()}";
            var bookmarkRow = _bookmarkRows.FirstOrDefault(r => string.Equals(BuildBookmarkKey(r), bookmarkKey, StringComparison.OrdinalIgnoreCase));
            if (bookmarkRow is not null)
            {
                var chapterCount = Math.Max(bookmarkRow.ChapterCount, _activeSeriesChapters.Count);
                var history = LoadReadHistory();
                TryGetReadHistorySet(history, _activeSeriesSite, _activeSeriesDetails.Id, out var readSet);
                var unread = Math.Max(0, chapterCount - (readSet?.Count ?? 0));
                bookmarkRow.ChapterCount = chapterCount;
                bookmarkRow.UnreadCount = unread;
                _bookmarkChapterCounts[bookmarkKey] = chapterCount;
                _bookmarkUnreadCounts[bookmarkKey] = unread;
                PersistBookmarkMetadataFromCaches(forceSave: true);
                UpdateBookmarkUnreadBadgeVisual(bookmarkKey, unread);
                UpdateBookmarkNavBadge();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series", $"Failed to sync bookmark metadata on mark as unread: {ex.Message}");
        }

        RefreshSeriesChapterReadProgressUi(forceReloadHistory: true);
        StatusTextBlock.Text = removed switch
        {
            0 => includeChaptersBelow
                ? "Already unread locally; checking Supabase for stale history."
                : "Already unread locally; checking Supabase for stale history.",
            1 => "Marked 1 chapter as unread.",
            _ => $"Marked {removed} chapters as unread.",
        };

        if (cloudOwner is { } owner && !OfflineSessionPolicy.IsLocalOnlyMode)
        {
            _ = Task.Run(async () =>
            {
                var deleted = await OfflineSyncQueue.Instance.RemoveQueuedAndDeleteReadHistoryAsync(
                    site, seriesId, chapterIds, owner, clearedAtUtc).ConfigureAwait(false);
                if (deleted) return;

                AppLogger.Warn("series.cloud", $"Could not remove {chapterIds.Length} chapter read-history record(s) from Supabase.");
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
                await dispatcher.InvokeAsync(() =>
                {
                    if (SupabaseApiService.Instance.IsReadHistoryWorkOwnerCurrent(owner)
                        && string.Equals(_activeSeriesSite, site, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(_activeSeriesDetails?.Id, seriesId, StringComparison.OrdinalIgnoreCase))
                    {
                    StatusTextBlock.Text = deleteDurablyQueued
                        ? "Marked unread locally; Supabase will retry the history removal."
                        : "Marked unread locally, but the Supabase removal could not be saved for retry.";
                    }
                });
            });
        }
    }

    private async void OnSeriesChapterClick(object sender, RoutedEventArgs e)
    {
        try
        {
            ChapterItem? ch = null;
            if (sender is Button btn)
            {
                ch = btn.Tag as ChapterItem
                    ?? (btn.Tag as Models.SeriesChapterRowVm)?.Chapter
                    ?? (btn.DataContext as Models.SeriesChapterRowVm)?.Chapter;
            }

            if (_activeSeriesDetails is null || ch is null)
            {
                return;
            }

            await OpenSeriesChapterFromRowAsync(ch);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.series", "OnSeriesChapterClick failed.", ex);
        }
    }

    private async Task OpenSeriesChapterFromRowAsync(ChapterItem ch)
    {
        if (_activeSeriesDetails is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_activeSeriesSite) || _activeSeriesChapters.Count == 0)
        {
            return;
        }

        try
        {


            int? resumePage = null;
            double resumeFraction = 0;
            double resumeChapterFraction = 0;
            var progress = ReadingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id);
            if (progress is not null
                && string.Equals(progress.ChapterId, ch.Id, StringComparison.OrdinalIgnoreCase))
            {
                resumePage = progress.PageIndex;
                resumeFraction = progress.PageFraction;
                resumeChapterFraction = progress.ChapterScrollFraction;
            }

            await OpenChapterInReaderAsync(
                _activeSeriesSite,
                _activeSeriesDetails,
                ch,
                resumePage,
                resumeFraction,
                resumeChapterFraction);
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnSeriesChapterClick failed.", ex);
            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", $"Failed to open chapter:\n{ex.Message}", "OK");
        }
    }


    private void RefreshSeriesChapterReadProgressUi(bool forceReloadHistory = true)
    {
        try
        {
            UpdateSeriesReadFirstButtonLabel();

            if (_activeSeriesDetails is null || string.IsNullOrWhiteSpace(_activeSeriesSite))
            {
                return;
            }

            if (_seriesChapterRowById.Count == 0)
            {
                return;
            }

            var seriesProgress = ReadingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id);
            var history = GetBookmarkReadHistorySnapshot(forceReload: forceReloadHistory);
            TryGetReadHistorySet(history, _activeSeriesSite, _activeSeriesDetails.Id, out var readSet);
            var showEpisodeWatchState = IsAnimeMediaMode();
            Dictionary<string, WatchingProgressEntry>? watchMap = null;
            string? resumeEpisodeId = null;
            if (showEpisodeWatchState)
            {
                watchMap = SnapshotWatchingProgressForSeries(_activeSeriesSite, _activeSeriesDetails.Id);
                resumeEpisodeId = WatchingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id)?.EpisodeId;
            }

            foreach (var (chapterId, row) in _seriesChapterRowById)
            {
                if (row is null || row.IsSkeleton)
                {
                    continue;
                }

                if (showEpisodeWatchState)
                {
                    ApplyEpisodeWatchProgressToRow(
                        row,
                        chapterId,
                        watchMap,
                        resumeEpisodeId,
                        isMarkedWatched: !string.IsNullOrWhiteSpace(chapterId) && readSet?.Contains(chapterId) == true);
                }
                else
                {
                    ApplyChapterReadProgressToRow(row, chapterId, seriesProgress, readSet);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("series.progress", $"RefreshSeriesChapterReadProgressUi failed: {ex.Message}");
        }
    }


    private void OnDownloadChapterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        ChapterItem? ch = btn.Tag as ChapterItem
            ?? (btn.Tag as Models.SeriesChapterRowVm)?.Chapter
            ?? (btn.DataContext as Models.SeriesChapterRowVm)?.Chapter;
        if (ch is null) return;

        var details = _activeSeriesDetails;
        var site = _activeSeriesSite;
        if (details is null || string.IsNullOrWhiteSpace(site)) return;
        e.Handled = true;

        if (IsUnitDownloaded(site, details.Id, ch.Id)) return;

        var active = OfflineDownloadQueue.Instance.Snapshot()
            .FirstOrDefault(j =>
                j.IsActive &&
                string.Equals(j.Site, site, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.MangaId, details.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.ChapterId, ch.Id, StringComparison.OrdinalIgnoreCase));
        if (active is not null)
        {
            OfflineDownloadQueue.Instance.Cancel(active.JobId);
            UpdateSeriesChapterRowDownloadState(ch.Id, isDownloaded: false, isDownloading: false);
            return;
        }

        OfflineDownloadQueue.Instance.Configure(_scraperService);
        var added = OfflineDownloadQueue.Instance.EnqueueChapter(site, details, ch);
        if (added > 0)
        {
            UpdateSeriesChapterRowDownloadState(ch.Id, isDownloaded: false, isDownloading: true, progressText: "…");
            ShowDownloadQueueFlyout();
            if (StatusTextBlock is not null)
                StatusTextBlock.Text = SiteNameHelper.IsAnimeSite(site)
                    ? $"Queued {ch.Name} for offline anime download."
                    : SiteNameHelper.IsLightNovelSite(site)
                        ? $"Queued {ch.Name} for offline light-novel download."
                        : $"Queued {ch.Name} for offline download.";
        }
    }

    private static bool IsUnitDownloaded(string site, string seriesId, string unitId)
    {
        if (SiteNameHelper.IsLightNovelSite(site))
        {
            return OfflineLightNovelService.Instance.HasChapter(site, seriesId, unitId);
        }

        if (SiteNameHelper.IsAnimeSite(site))
        {
            return OfflineAnimeService.Instance.HasEpisode(site, seriesId, unitId);
        }

        return OfflineChapterService.Instance.HasChapter(site, seriesId, unitId);
    }

    private void OnDownloadAllChaptersClick(object sender, RoutedEventArgs e)
    {
        try
        {
            e.Handled = true;
            var details = _activeSeriesDetails;
            var site = _activeSeriesSite;
            if (details is null || string.IsNullOrWhiteSpace(site) || _activeSeriesChapters.Count == 0) return;

            var seriesActive = OfflineDownloadQueue.Instance.Snapshot()
                .Count(j =>
                    j.IsActive &&
                    string.Equals(j.Site, site, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(j.MangaId, details.Id, StringComparison.OrdinalIgnoreCase));
            if (seriesActive > 0)
            {
                var stop = Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this, "Downloads in progress",
                    $"{seriesActive} download(s) for this series are queued or running. Cancel them?",
                    "Cancel downloads", "Keep going");
                if (stop == "Cancel downloads")
                {
                    OfflineDownloadQueue.Instance.CancelSeries(site, details.Id);
                    if (StatusTextBlock is not null) StatusTextBlock.Text = "Canceled series downloads.";
                }
                return;
            }

            var missing = _activeSeriesChapters
                .Where(ch => !IsUnitDownloaded(site, details.Id, ch.Id))
                .ToList();
            if (missing.Count == 0)
            {
                if (StatusTextBlock is not null) StatusTextBlock.Text = "All chapters are already downloaded.";
                return;
            }

            var confirm = Nf10.Desktop.Controls.DarkMessageBox.Show(
                this, "Bulk Download",
                $"Queue {missing.Count} chapter(s) of \"{details.Title}\" for offline download?",
                "Yes", "No");
            if (confirm != "Yes") return;

            if (OfflineStorageService.Instance.HasLowFreeSpace())
            {
                var cont = Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this, "Low disk space",
                    "Less than 1 GB free on the offline drive. Queue downloads anyway?",
                    "Yes", "No");
                if (cont != "Yes") return;
            }

            OfflineDownloadQueue.Instance.Configure(_scraperService);
            var added = OfflineDownloadQueue.Instance.EnqueueMany(site, details, missing);
            foreach (var ch in missing)
            {
                UpdateSeriesChapterRowDownloadState(ch.Id, isDownloaded: false, isDownloading: true, progressText: "…");
            }
            ShowDownloadQueueFlyout();
            if (StatusTextBlock is not null)
                StatusTextBlock.Text = added > 0 ? $"Queued {added} chapter(s)." : "No new chapters queued.";
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnDownloadAllChaptersClick failed.", ex);
            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Error", $"Bulk download failed: {ex.Message}", "OK");
        }
    }

    private void RefreshActiveSeriesDownloadButtonStates()
    {
        if (_activeSeriesDetails is null)
        {
            return;
        }

        foreach (var (chapterId, row) in _seriesChapterRowById)
        {
            var isDownloaded = IsUnitDownloaded(
                _activeSeriesSite,
                _activeSeriesDetails.Id,
                chapterId);
            UpdateSeriesChapterRowDownloadState(chapterId, isDownloaded, isDownloading: false);
        }
    }


    private async void OnReadFirstChapterClick(object sender, RoutedEventArgs e)
    {
        if (_activeSeriesDetails is null || string.IsNullOrWhiteSpace(_activeSeriesSite) || _activeSeriesChapters.Count == 0)
        {
            return;
        }

        try
        {
            var orderedOldestFirst = OrderSeriesChaptersForDisplay(_activeSeriesChapters, newestFirst: false).ToList();
            if (orderedOldestFirst.Count == 0)
            {
                return;
            }

            var progress = ReadingProgressService.Instance.TryGet(_activeSeriesSite, _activeSeriesDetails.Id);
            var history = GetBookmarkReadHistorySnapshot();
            TryGetReadHistorySet(history, _activeSeriesSite, _activeSeriesDetails.Id, out var readSet);

            var continueId = ReadingResumeHelper.ResolveContinueChapterId(
                orderedOldestFirst.Select(c => c.Id).ToList(),
                progress?.ChapterId,
                readSet);

            var target = orderedOldestFirst.FirstOrDefault(c =>
                             string.Equals(c.Id, continueId, StringComparison.OrdinalIgnoreCase))
                         ?? orderedOldestFirst[0];


            if (IsAnimeMediaMode())
            {
                var variantTarget = FindEpisodeForVariantAnchor(
                    orderedOldestFirst,
                    CaptureSeriesEpisodeVariantAnchor());
                if (variantTarget is not null)
                {
                    target = variantTarget;
                }
            }

            int? resumePage = null;
            double resumeFraction = 0;
            double resumeChapterFraction = 0;
            if (progress is not null
                && string.Equals(progress.ChapterId, target.Id, StringComparison.OrdinalIgnoreCase))
            {
                resumePage = progress.PageIndex;
                resumeFraction = progress.PageFraction;
                resumeChapterFraction = progress.ChapterScrollFraction;
            }

            AppLogger.Info(
                "reader.resume",
                $"Resume click manga={_activeSeriesDetails.Id} chapter={target.Id} page={resumePage} panelFraction={resumeFraction:0.###} chapterFraction={resumeChapterFraction:0.###}");

            await OpenChapterInReaderAsync(
                _activeSeriesSite,
                _activeSeriesDetails,
                target,
                resumePage,
                resumeFraction,
                resumeChapterFraction);
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnReadFirstChapterClick failed.", ex);
            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", $"Failed to open chapter:\n{ex.Message}", "OK");
        }
    }


    private async void OnReadLatestChapterClick(object sender, RoutedEventArgs e)

    {

        if (_activeSeriesDetails is null || string.IsNullOrWhiteSpace(_activeSeriesSite) || _activeSeriesChapters.Count == 0)

        {

            return;

        }


        var latest = FindLatestChapter(_activeSeriesChapters);

        if (latest is null)

        {

            return;

        }


        try

        {

            await OpenChapterInReaderAsync(_activeSeriesSite, _activeSeriesDetails, latest);

        }

        catch (Exception ex)

        {

            AppLogger.Error("mainwindow", "OnReadLatestChapterClick failed.", ex);

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", $"Failed to open chapter:\n{ex.Message}", "OK");

        }

    }


    private async void OnToggleChapterSortClick(object sender, RoutedEventArgs e)

    {

        try {
            _seriesSortNewest = !_seriesSortNewest;
            UserPreferencesService.Instance.SeriesChapterSortNewest = _seriesSortNewest;

        UpdateChapterSortButtonLabel();

        await RenderSeriesChapterListAsync(); }

        catch (Exception ex) { AppLogger.Error("mainwindow", "OnToggleChapterSortClick failed.", ex); }

    }


    private void AnimateSeriesCoverSharedTransition()

    {

        if (SeriesCoverContentHost.Content is not UIElement coverElement)

        {

            return;

        }


        var scale = new ScaleTransform(0.86, 0.86);

        var translate = new TranslateTransform(0, 14);

        var transformGroup = new TransformGroup();

        transformGroup.Children.Add(scale);

        transformGroup.Children.Add(translate);


        coverElement.RenderTransformOrigin = new Point(0.5, 0.5);

        coverElement.RenderTransform = transformGroup;

        coverElement.Opacity = 0;


        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var duration = SeriesCoverSharedTransitionDuration;


        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, duration) { EasingFunction = ease });

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, duration) { EasingFunction = ease });

        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = ease });

        coverElement.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });

    }


    private DispatcherTimer? _seriesBackdropTimer;

    private readonly List<(System.Windows.Shapes.Ellipse blob, TranslateTransform translate, double angle, double radius, double speed)> _seriesBackdropBlobs = new();


    private bool IsSeriesBackdropContextReady() =>
        !_isWindowClosed &&
        UserPreferencesService.Instance.EnableArtworkBackdrop &&
        UserPreferencesService.Instance.EnableDynamicAmbientMotion &&
        ShouldRunDecorativeAnimations &&
        IsVisible &&
        WindowState != WindowState.Minimized &&
        IsActive &&
        SeriesBackdropCanvas.IsVisible;


    private void OnSeriesBackdropWindowPresentationChanged()
    {
        if (_isWindowClosed)
        {
            return;
        }

        if (!UserPreferencesService.Instance.EnableArtworkBackdrop ||
            !UserPreferencesService.Instance.EnableDynamicAmbientMotion ||
            !ShouldRunDecorativeAnimations)
        {
            StopSeriesBackdrop();
            return;
        }

        if (!IsSeriesBackdropContextReady())
        {
            PauseSeriesBackdropForPresentation();
            return;
        }

        EnsureSeriesBackdropTimerRunning();
    }


    private void PauseSeriesBackdropForPresentation() => _seriesBackdropTimer?.Stop();


    private void EnsureSeriesBackdropTimerRunning()
    {
        if (_seriesBackdropBlobs.Count == 0 || !IsSeriesBackdropContextReady())
        {
            return;
        }

        if (_seriesBackdropTimer is null)
        {
            var tier = GraphicsAccelerationService.LastApplyResult.RenderingTier;
            var intervalMs = tier <= 1 ? 50 : 33;
            _seriesBackdropTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            _seriesBackdropTimer.Tick += OnSeriesBackdropTick;
        }

        if (!_seriesBackdropTimer.IsEnabled)
        {
            _seriesBackdropTimer.Start();
        }
    }


    private async Task UpdateSeriesCoverGlowAsync(string? imageUrl)

    {

        if (string.IsNullOrWhiteSpace(imageUrl)) return;

        if (!UserPreferencesService.Instance.EnableArtworkBackdrop ||
            !UserPreferencesService.Instance.EnableDynamicAmbientMotion ||
            !ShouldRunDecorativeAnimations)

        {

            StopSeriesBackdrop();

            return;

        }


        var glowVersion = ++_seriesCoverGlowVersion;
        var glowCts = new CancellationTokenSource();
        var previousGlowCts = Interlocked.Exchange(ref _seriesCoverGlowCts, glowCts);
        previousGlowCts?.Cancel();
        previousGlowCts?.Dispose();
        var glowToken = glowCts.Token;


        try { await Task.Delay(1000, glowToken); }
        catch (OperationCanceledException) { return; }

        if (glowToken.IsCancellationRequested || glowVersion != _seriesCoverGlowVersion)

        {

            return;

        }


        BitmapSource? frozenSample = null;

        var sampleCw = 0;

        var sampleCh = 0;

        await Dispatcher.InvokeAsync(() =>

        {

            if (glowToken.IsCancellationRequested || glowVersion != _seriesCoverGlowVersion ||
                !UserPreferencesService.Instance.EnableArtworkBackdrop ||
                !UserPreferencesService.Instance.EnableDynamicAmbientMotion ||
                !ShouldRunDecorativeAnimations)

            {

                return;

            }

            Image? img = null;

            if (SeriesCoverContentHost.Content is Grid coverGrid)

            {

                foreach (var child in coverGrid.Children)

                {

                    if (child is Image i && i.Source != null) { img = i; break; }

                }

            }

            else if (SeriesCoverContentHost.Content is Image directImg)

            {

                img = directImg;

            }


            if (img?.Source is not BitmapSource bs)

            {

                return;

            }


            try

            {

                int sw = bs.PixelWidth;

                int sh = bs.PixelHeight;

                sampleCw = Math.Min(120, sw);

                sampleCh = Math.Min(120, sh);

                if (sampleCw <= 0 || sampleCh <= 0)

                {

                    return;

                }


                var sampleCx = (sw - sampleCw) / 2;

                var sampleCy = (sh - sampleCh) / 2;

                var cropped = new CroppedBitmap(bs, new Int32Rect(sampleCx, sampleCy, sampleCw, sampleCh));

                var converted = new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0);

                converted.Freeze();

                frozenSample = converted;

            }

            catch { }

        });


        if (frozenSample is null || glowToken.IsCancellationRequested || glowVersion != _seriesCoverGlowVersion)

        {

            return;

        }


        byte[]? pixels;

        try

        {

            pixels = await Task.Run(() =>

            {

                var buffer = new byte[sampleCw * sampleCh * 4];

                frozenSample.CopyPixels(buffer, sampleCw * 4, 0);

                return buffer;

            });

        }

        catch

        {

            return;

        }


        if (pixels is null || glowToken.IsCancellationRequested || glowVersion != _seriesCoverGlowVersion)

        {

            return;

        }


        // theme-audit-begin: Cover glow is sampled from the artwork, then mixed into the theme surfaces.
        var paletteFallback = ThemeService.ResourceColor("ThemePrimaryBlackColor");
        var palette = await Task.Run(() =>

        {

            double totalR = 0, totalG = 0, totalB = 0, totalW = 0;

            for (int i = 0; i < pixels.Length - 3; i += 12)

            {

                byte pb = pixels[i], pg = pixels[i + 1], pr = pixels[i + 2];

                double max = Math.Max(pr, Math.Max(pg, pb));

                double min = Math.Min(pr, Math.Min(pg, pb));

                double brightness = max / 255.0;

                if (brightness > 0.93 || brightness < 0.04) continue;

                double sat = max == 0 ? 0 : (max - min) / max;

                double w = sat * sat + 0.005;

                totalR += pr * w; totalG += pg * w; totalB += pb * w; totalW += w;

            }


            if (totalW <= 0) return new[] { paletteFallback };


            byte avgR = (byte)Math.Clamp(totalR / totalW, 0, 255);

            byte avgG = (byte)Math.Clamp(totalG / totalW, 0, 255);

            byte avgB = (byte)Math.Clamp(totalB / totalW, 0, 255);


            return new[]

            {

                Color.FromRgb((byte)Math.Min(255, avgR * 0.6), (byte)Math.Min(255, avgG * 0.45), (byte)Math.Min(255, avgB * 0.35)),

                Color.FromRgb((byte)Math.Min(255, avgR * 0.35), (byte)Math.Min(255, avgG * 0.6), (byte)Math.Min(255, avgB * 0.55)),

                Color.FromRgb((byte)Math.Min(255, avgR * 0.5), (byte)Math.Min(255, avgG * 0.3), (byte)Math.Min(255, avgB * 0.65)),

                Color.FromRgb((byte)Math.Min(255, avgR * 0.55), (byte)Math.Min(255, avgG * 0.55), (byte)Math.Min(255, avgB * 0.3)),

            };

        });


        if (palette.Length < 4 || glowToken.IsCancellationRequested || glowVersion != _seriesCoverGlowVersion)

        {

            return;

        }


        await Dispatcher.InvokeAsync(() =>

        {

            if (glowToken.IsCancellationRequested || glowVersion != _seriesCoverGlowVersion)

            {

                return;

            }


            var duration = TimeSpan.FromMilliseconds(4000);

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };


            SeriesBackdropCanvas.BeginAnimation(OpacityProperty,

                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(2500)) { EasingFunction = ease });


            if (_seriesBackdropBlobs.Count == 0)

            {

                SeriesBackdropCanvas.CacheMode = new BitmapCache { RenderAtScale = 0.5 };


                double canvasW = SeriesBackdropCanvas.ActualWidth;

                double canvasH = SeriesBackdropCanvas.ActualHeight;

                double refSize = Math.Max(canvasW, canvasH);

                if (refSize < 200) refSize = 600;


                double[] sizes = { refSize * 0.92, refSize * 0.78, refSize * 0.85, refSize * 0.70, refSize * 0.95 };

                double[] speeds = { 0.06, -0.08, 0.10, -0.07, 0.05 };

                double[] radii = { 0.50, 0.60, 0.48, 0.65, 0.55 };

                double[] startAngles = { -42, 78, 162, 235, 305 };

                double[] opacities = { 0.72, 0.58, 0.64, 0.50, 0.68 };


                for (int i = 0; i < 5; i++)

                {

                    var gradientBrush = new RadialGradientBrush

                    {

                        GradientOrigin = new Point(0.5, 0.5),

                        Center = new Point(0.5, 0.5),

                        RadiusX = 0.5,

                        RadiusY = 0.5,

                    };

                    var initColor = (Color?)Application.Current?.TryFindResource("ThemePrimaryBlackColor") ?? Color.FromRgb(0x0A, 0x0A, 0x0A);

                    gradientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(180, initColor.R, initColor.G, initColor.B), 0.0));

                    gradientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(100, initColor.R, initColor.G, initColor.B), 0.25));

                    gradientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(40, initColor.R, initColor.G, initColor.B), 0.50));

                    gradientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, initColor.R, initColor.G, initColor.B), 0.80));


                    var blob = new System.Windows.Shapes.Ellipse

                    {

                        Width = sizes[i],

                        Height = sizes[i] * (0.85 + (i % 3) * 0.08),

                        Opacity = opacities[i],

                        IsHitTestVisible = false,

                        Fill = gradientBrush,

                    };


                    var scaleTransform = new ScaleTransform(1.0, 1.0, sizes[i] / 2, sizes[i] / 2);

                    var translateTransform = new TranslateTransform();

                    var transforms = new TransformGroup();

                    transforms.Children.Add(scaleTransform);

                    transforms.Children.Add(translateTransform);

                    blob.RenderTransform = transforms;


                    Canvas.SetLeft(blob, 0);

                    Canvas.SetTop(blob, 0);

                    double ampX = 0.06 + i * 0.015;

                    double ampY = 0.08 + (i % 3) * 0.012;

                    var scaleXAnim = new DoubleAnimation(1.0 - ampX, 1.0 + ampX, TimeSpan.FromSeconds(16 + i * 3))

                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };

                    var scaleYAnim = new DoubleAnimation(1.0 - ampY, 1.0 + ampY, TimeSpan.FromSeconds(20 + i * 4))

                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };

                    scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim);

                    scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim);


                    var opAnim = new DoubleAnimation(opacities[i] * 0.6, opacities[i], TimeSpan.FromSeconds(10 + i * 2))

                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };

                    blob.BeginAnimation(OpacityProperty, opAnim);


                    SeriesBackdropCanvas.Children.Add(blob);

                    _seriesBackdropBlobs.Add((blob, translateTransform, startAngles[i] * Math.PI / 180.0, radii[i], speeds[i]));

                }

            }


            for (int i = 0; i < _seriesBackdropBlobs.Count && i < palette.Length; i++)

            {

                var blob = _seriesBackdropBlobs[i].blob;

                if (blob.Fill is RadialGradientBrush rgb && rgb.GradientStops.Count >= 4)

                {

                    var c = palette[i];

                    rgb.GradientStops[0].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(180, c.R, c.G, c.B), duration) { EasingFunction = ease });

                    rgb.GradientStops[1].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(100, c.R, c.G, c.B), duration) { EasingFunction = ease });

                    rgb.GradientStops[2].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(40, c.R, c.G, c.B), duration) { EasingFunction = ease });

                    rgb.GradientStops[3].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(0, c.R, c.G, c.B), duration) { EasingFunction = ease });

                }

                else if (blob.Fill is SolidColorBrush)

                {

                    blob.Fill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(palette[i], duration) { EasingFunction = ease });

                }

            }


            EnsureSeriesBackdropTimerRunning();

        });

    }


    // theme-audit-end
    private void OnSeriesBackdropTick(object? sender, EventArgs e)

    {

        if (!IsSeriesBackdropContextReady() ||
            SeriesBackdropCanvas.ActualWidth < 1 ||
            SeriesBackdropCanvas.ActualHeight < 1)
        {
            PauseSeriesBackdropForPresentation();
            return;
        }


        double cx = SeriesBackdropCanvas.ActualWidth / 2.0;

        double cy = SeriesBackdropCanvas.ActualHeight / 2.0;

        double baseRadius = Math.Max(cx, cy);


        for (int i = 0; i < _seriesBackdropBlobs.Count; i++)

        {

            var (blob, translate, angle, radius, speed) = _seriesBackdropBlobs[i];

            angle += speed * 0.012;

            _seriesBackdropBlobs[i] = (blob, translate, angle, radius, speed);


            double orbitR = baseRadius * radius;

            double bx = cx + Math.Cos(angle) * orbitR - blob.Width / 2.0;

            double by = cy + Math.Sin(angle) * orbitR - blob.Height / 2.0;


            if (i == 0) bx -= 110;

            if (i == _seriesBackdropBlobs.Count - 1) bx += 105;


            translate.X = bx;

            translate.Y = by;

        }

    }


    private void PauseMainWindowWorkloadForReader()
    {
        StopSeriesBackdrop();
        StopHeroAutoScroll();
        StopHeroManualScrollAnimation();
        _populateLatestChapterLabelsCts?.Cancel();
        _animeSeasonLabelEnrichmentCts?.Cancel();
    }

    private void ResumeMainWindowWorkloadAfterReader(bool returnToSeries)
    {
        if (returnToSeries && _activeSeriesDetails is not null)
        {
            var coverUrl = ResolveSeriesCoverUrl(_activeSeriesDetails);
            if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                _ = UpdateSeriesCoverGlowAsync(coverUrl);
            }

            return;
        }


        try
        {
            SyncDashboardChromeForCurrentSection();
            if (ShouldShowHomeDashboardChrome() && HeroRailPanel.Children.Count > 0)
            {
                ShowHeroRailInstant();
                EnsureHeroAutoScrollRunning();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "ResumeMainWindowWorkloadAfterReader chrome restore failed.", ex);
        }
    }

    private void StopSeriesBackdrop()

    {

        if (_seriesBackdropTimer != null)

        {

            _seriesBackdropTimer.Stop();

            _seriesBackdropTimer.Tick -= OnSeriesBackdropTick;

            _seriesBackdropTimer = null;

        }

        _seriesBackdropBlobs.Clear();

        SeriesBackdropCanvas.Children.Clear();

        SeriesBackdropCanvas.CacheMode = null;

        SeriesBackdropCanvas.Opacity = 0;

    }


    private async Task OpenChapterInReaderAsync(
        string site,
        MangaDetails details,
        ChapterItem chapter,
        int? resumePageIndex = null,
        double resumePageFraction = 0,
        double resumeChapterScrollFraction = 0)

    {

        if (_readerDialogOpen)

        {

            return;

        }


        if (details is null || chapter is null || string.IsNullOrWhiteSpace(chapter.Id))

        {

            AppLogger.Warn("reader.open", "OpenChapterInReaderAsync called with invalid arguments.");

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", "Cannot open chapter: series data is missing or incomplete.", "OK");

            return;

        }


        site = NormalizeSiteTag(site);

        if (!SiteNameHelper.IsSupportedSite(site))

        {

            AppLogger.Warn("reader.open", $"OpenChapterInReaderAsync rejected unsupported site '{site}'.");

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", "Cannot open chapter: the selected source is not supported.", "OK");

            return;

        }


        if (SiteNameHelper.IsAnimeSite(site))
        {
            await OpenEpisodeInPlayerAsync(site, details, chapter);
            return;
        }

        if (SiteNameHelper.IsLightNovelSite(site))
        {
            await OpenLightNovelChapterAsync(
                site,
                details,
                chapter,
                resumeChapterScrollFraction);
            return;
        }


        var activeSite = NormalizeSiteTag(_activeSeriesSite);
        var detailsSource = NormalizeSiteTag(details.Source);

        if (_activeSeriesDetails is null ||
            !string.Equals(activeSite, site, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_activeSeriesDetails.Id, details.Id, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(detailsSource) &&
             !string.Equals(detailsSource, site, StringComparison.OrdinalIgnoreCase)))
        {
            AppLogger.Warn(
                "reader.open",
                $"OpenChapterInReaderAsync rejected mismatched series context site={site} manga={details.Id} detailsSource={details.Source} activeSite={_activeSeriesSite}.");

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", "Cannot open chapter: series context does not match the active series.", "OK");

            return;
        }


        if (string.IsNullOrWhiteSpace(detailsSource))
        {
            details = EnsureSeriesDetailsSource(details, site);
            if (_activeSeriesDetails is not null
                && string.Equals(_activeSeriesDetails.Id, details.Id, StringComparison.OrdinalIgnoreCase))
            {
                _activeSeriesDetails = details;
            }
        }


        InvalidateActiveSeriesLoad(clearChapterUiState: false);

        var chapters = (_activeSeriesChapters ?? Array.Empty<ChapterItem>()).ToList();

        if (chapters.Count == 0)

        {

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", "No chapters are available to open.", "OK");

            return;

        }


        var resolvedChapter = chapters.FirstOrDefault(c =>

            string.Equals(c.Id, chapter.Id, StringComparison.OrdinalIgnoreCase));

        if (resolvedChapter is null)

        {

            AppLogger.Warn(

                "reader.open",

                $"OpenChapterInReaderAsync rejected chapter id={chapter.Id} not present in active chapter list manga={details.Id}.");

            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", "Cannot open chapter: the selected chapter is not in this series.", "OK");

            return;

        }


        chapter = resolvedChapter;


        AppLogger.Info(

            "reader.open",

            $"Opening chapter id={chapter.Id} manga={details.Id} site={site} chapterCount={chapters.Count}");


        _readerDialogOpen = true;

        try

        {

            ReaderWindow readerWindow;

            try

            {

                readerWindow = new ReaderWindow(
                    _scraperService,
                    site,
                    details,
                    chapters,
                    chapter,
                    resumePageIndex,
                    resumePageFraction,
                    resumeChapterScrollFraction)

                {

                    Owner = this,

                    WindowStartupLocation = WindowStartupLocation.CenterOwner,

                    ShowInTaskbar = true,

                    ShowActivated = true,

                };

            }

            catch (Exception ex)

            {

                AppLogger.Error("mainwindow", "ReaderWindow construction failed.", ex);

                Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Reader Error", $"Failed to open reader:\n{ex.Message}", "OK");

                return;

            }


            readerWindow.Closed += async (_, _) =>
            {
                if (!CanTouchMainWindowUi()) return;
                InvalidateBookmarkReadHistoryCache();

                try
                {
                    if (readerWindow.ReturnToDashboardRequested)
                    {
                        _dashboardSection = DashboardSectionMode.Home;
                        UpdateTopNavActivePill(immediate: true);
                        await ReturnToDashboardFromSeriesAsync(forceRefresh: false);
                        return;
                    }

                    if (_activeSeriesDetails is null
                        || !string.Equals(_activeSeriesSite, site, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(_activeSeriesDetails.Id, details.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    if (_seriesChapterRowById.Count > 0)
                    {
                        RefreshSeriesChapterReadProgressUi(forceReloadHistory: true);
                    }
                    else
                    {
                        await PopulateSeriesViewAsync(
                            _activeSeriesDetails,
                            _activeSeriesChapters ?? Array.Empty<ChapterItem>());
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("reader.open", $"Could not refresh the main window after reader close: {ex.Message}");
                    UpdateSeriesReadFirstButtonLabel();
                    try { await RenderSeriesChapterListAsync(); } catch { }
                }
            };

            AppLogger.Info("reader.open", $"Showing modeless reader for chapter id={chapter.Id}.");
            readerWindow.Show();

        }

        finally

        {

            _readerDialogOpen = false;

        }

    }

    private async Task<string?> LoadLightNovelProseAsync(
        string site,
        MangaDetails details,
        ChapterItem chapter,
        CancellationToken cancellationToken = default)
    {
        if (OfflineLightNovelService.Instance.TryReadChapter(site, details.Id, chapter.Id, out var localText)
            && !string.IsNullOrWhiteSpace(localText))
        {
            return localText.Trim();
        }

        if (!OfflineSessionPolicy.CanScrapeOnline)
        {
            return null;
        }

        var content = await _scraperService.GetChapterContentAsync(
            site, details.Id, chapter.Id, cancellationToken: cancellationToken);
        var prose = content.Text?.Trim();
        return string.IsNullOrWhiteSpace(prose) ? null : prose;
    }

    private async Task OpenLightNovelChapterAsync(
        string site,
        MangaDetails details,
        ChapterItem chapter,
        double resumeChapterScrollFraction)
    {
        if (_readerDialogOpen || details is null || chapter is null)
        {
            return;
        }

        site = NormalizeSiteTag(site);
        _readerDialogOpen = true;
        try
        {
            string prose = string.Empty;
            if (OfflineLightNovelService.Instance.TryReadChapter(site, details.Id, chapter.Id, out var localText))
            {
                prose = localText;
            }
            else if (OfflineSessionPolicy.CanScrapeOnline)
            {
                try { StatusTextBlock.Text = "Loading chapter…"; } catch { }
                var content = await _scraperService.GetChapterContentAsync(site, details.Id, chapter.Id);
                prose = content.Text ?? string.Empty;
            }

            prose = prose.Trim();
            if (string.IsNullOrWhiteSpace(prose))
            {
                Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this,
                    "Reader",
                    "This chapter has no saved text yet.",
                    "OK");
                return;
            }

            var prefs = UserPreferencesService.Instance;
            var seriesChapters = _activeSeriesChapters?.ToList() ?? new List<ChapterItem>();
            var reader = new Nf10.Desktop.Windows.LightNovelReaderWindow(
                site,
                details,
                chapter,
                prose,
                resumeChapterScrollFraction,
                prefs.LightNovelFontSize,
                prefs.LightNovelLineWidth,
                seriesChapters,
                (item, cancellationToken) => LoadLightNovelProseAsync(site, details, item, cancellationToken))
            {
                Owner = this,
            };
            reader.Closed += (_, _) =>
            {
                if (CanTouchMainWindowUi())
                {
                    InvalidateBookmarkReadHistoryCache();
                }
            };
            reader.Show();
        }
        catch (Exception ex)
        {
            AppLogger.Error("ln.reader", "OpenLightNovelChapterAsync failed.", ex);
            if (CanTouchUi())
            {
                Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this,
                    "Reader",
                    UiCopy.CouldNotLoad("chapter"),
                    "OK");
            }
        }
        finally
        {
            _readerDialogOpen = false;
        }
    }

    private async void OnMediaModeMangaClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await SwitchAppMediaModeAsync(Nf10.Core.Models.AppMediaMode.Manga);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.media_mode", "Error switching media mode to Manga", ex);
        }
    }

    private async void OnMediaModeAnimeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await SwitchAppMediaModeAsync(Nf10.Core.Models.AppMediaMode.Anime);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.media_mode", "Error switching media mode to Anime", ex);
        }
    }

    private async void OnMediaModeLightNovelClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await SwitchAppMediaModeAsync(Nf10.Core.Models.AppMediaMode.LightNovel);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("ui.media_mode", "Error switching media mode to Light Novel", ex);
        }
    }

    private void SyncMediaModeToggleUi()
    {
        var mode = UserPreferencesService.Instance.AppMediaMode;
        try
        {
            ApplyMediaModeSegmentVisual(MediaModeMangaButton, selected: mode == Nf10.Core.Models.AppMediaMode.Manga);
            ApplyMediaModeSegmentVisual(MediaModeLightNovelButton, selected: mode == Nf10.Core.Models.AppMediaMode.LightNovel);
            ApplyMediaModeSegmentVisual(MediaModeAnimeButton, selected: mode == Nf10.Core.Models.AppMediaMode.Anime);

        }
        catch { }
    }

    private static void ApplyMediaModeSegmentVisual(System.Windows.Controls.Button? button, bool selected)
    {
        if (button is null)
        {
            return;
        }


        if (selected)
        {
            button.SetResourceReference(Button.BackgroundProperty, "ThemeSurface222222Brush");
            button.SetResourceReference(Button.ForegroundProperty, "ThemeTextF2F2F2Brush");
        }
        else
        {
            button.Background = System.Windows.Media.Brushes.Transparent;
            button.SetResourceReference(Button.ForegroundProperty, "ThemeText7A7A7ABrush");
        }
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium;
        button.Opacity = 1.0;
    }

    private async Task SwitchAppMediaModeAsync(Nf10.Core.Models.AppMediaMode mode)
    {
        if (!CanTouchUi())
        {
            return;
        }

        var prefs = UserPreferencesService.Instance;
        if (prefs.AppMediaMode == mode)
        {
            SyncMediaModeToggleUi();
            return;
        }

        prefs.AppMediaMode = mode;
        SyncMediaModeToggleUi();
        ClearSiteDashboardCaches("community_pulse");
        PythonScraperService.InvalidateSiteHomeCaches("community_pulse", includeDisk: false);

        try
        {
            InvalidateSeriesNavigationOnTabLeave();
            CancelActiveSearch();
            SetSearchModeLayout(active: false, animate: false);
            SetDashboardBookmarkMode(false);


            try
            {
                _bookmarkRowsCache = null;
                _bookmarkRowsCachedAtUtc = DateTime.MinValue;
                _bookmarkRows.Clear();
                SyncInMemoryBookmarkRows(LoadBookmarkRows());
                InvalidateHistoryRowsCache();
            }
            catch (Exception bmEx)
            {
                AppLogger.Warn("bookmarks", $"Mode switch bookmark reload failed: {bmEx.Message}");
            }

            PopulateSourceAdapterOptionsFromLocal();
            await PopulateSourceAdapterOptionsAsync();

            var defaultSite = SiteNameHelper.GetDefaultSiteForMode(mode);
            var allowed = SiteNameHelper.GetBrowsableSitesForMode(mode, prefs.EnableAdultSources);
            var target = allowed.FirstOrDefault(s =>
                    string.Equals(s, defaultSite, StringComparison.OrdinalIgnoreCase))
                ?? allowed.FirstOrDefault()
                ?? defaultSite;

            await ApplySourceSelectionAsync(target, forceReload: true);
            if (mode == Nf10.Core.Models.AppMediaMode.LightNovel)
            {
                await LightNovelNarratorPrompts.OfferOnFirstLightNovelOpenAsync(this);
            }
            try
            {
                StatusTextBlock.Text = mode switch
                {
                    Nf10.Core.Models.AppMediaMode.Anime => "Anime mode — separate anime bookmarks · English-subbed preferred.",
                    Nf10.Core.Models.AppMediaMode.LightNovel => "Light novel mode — separate light-novel bookmarks.",
                    _ => "Manga mode — manga bookmarks restored.",
                };
            }
            catch { }


            try
            {
                if (_dashboardSection == DashboardSectionMode.History)
                {
                    _ = LoadHistoryDashboardAsync(forceRefresh: true);
                }

                if (_dashboardSection == DashboardSectionMode.Insights)
                {
                    PopulateInsightsView();
                }

                if (ProfileGrid is not null && ProfileGrid.Visibility == Visibility.Visible)
                {
                    _ = UpdateProfileUi();
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", $"SwitchAppMediaMode failed mode={mode}", ex);
        }
    }

    private async Task OpenEpisodeInPlayerAsync(string site, MangaDetails details, ChapterItem episode)
    {
        if (_readerDialogOpen || details is null || episode is null)
        {
            return;
        }

        site = NormalizeSiteTag(site);
        _lastOpenedSeriesEpisodeId = episode.Id;
        _lastOpenedSeriesEpisodeName = episode.Name;
        _readerDialogOpen = true;
        try
        {
            try { StatusTextBlock.Text = "Resolving stream…"; } catch { }
            EpisodePlayInfo play;


            var offlineMeta = OfflineAnimeService.Instance.TryGet(site, details.Id, episode.Id);
            var localVideo = OfflineAnimeService.Instance.TryGetLocalVideoPath(site, details.Id, episode.Id);
            if (!string.IsNullOrWhiteSpace(localVideo) && File.Exists(localVideo))
            {
                play = new EpisodePlayInfo
                {
                    Site = site,
                    SeriesId = details.Id ?? "",
                    EpisodeId = episode.Id ?? "",
                    Title = episode.Name ?? offlineMeta?.EpisodeName ?? "Episode",
                    PageUrl = offlineMeta?.StreamPageUrl ?? "",
                    EmbedUrl = offlineMeta?.EmbedUrl,
                    StreamUrl = new Uri(localVideo).AbsoluteUri,
                    HasSubtitles = offlineMeta?.HasSubtitles ?? true,
                    SubtitleLanguage = "en",
                };
                AppLogger.Info("anime.player", $"Playing offline file: {localVideo}");
            }
            else if (!OfflineSessionPolicy.CanScrapeOnline)
            {
                Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this,
                    "Offline",
                    "This episode is not downloaded. Connect to the internet or download it first.",
                    "OK");
                return;
            }
            else
            {
                var episodeOverlayShown = false;
                using var resolveCts = new CancellationTokenSource(TimeSpan.FromSeconds(50));
                try
                {
                    var playbackEpisodeId = BuildEpisodePlayerSelectionId(site, episode.Id);
                    var resolveTask = _scraperService.GetEpisodePlayInfoAsync(
                        site,
                        details.Id,
                        playbackEpisodeId,
                        episode.Name,
                        resolveCts.Token);

                    if (await Task.WhenAny(resolveTask, Task.Delay(350, resolveCts.Token)) != resolveTask)
                    {
                        ShowSeriesLoadingOverlay(
                            episode.Name ?? "episode",
                            $"Resolving stream from {site}…");
                        SeriesLoadingCancelButton.IsEnabled = false;
                        episodeOverlayShown = true;
                    }

                    play = await resolveTask.WaitAsync(resolveCts.Token);
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                {
                    AppLogger.Warn("anime.player", $"GetEpisodePlayInfo timed out site={site}");
                    Nf10.Desktop.Controls.DarkMessageBox.Show(
                        this,
                        "Player Error",
                        "This episode took too long to load. The provider may be unavailable.",
                        "OK");
                    return;
                }
                catch (Exception ex)
                {


                    AppLogger.Warn("anime.player", $"GetEpisodePlayInfo failed site={site} reason={ex.GetType().Name}");
                    Nf10.Desktop.Controls.DarkMessageBox.Show(
                        this,
                        "Player Error",
                        "Could not resolve this episode. The provider may be unavailable or require another player.",
                        "OK");
                    return;
                }
                finally
                {
                    if (episodeOverlayShown)
                    {
                        HideSeriesLoadingOverlay(instant: true);
                    }
                }

                if (!play.HasPlayableMedia)
                {
                    Nf10.Desktop.Controls.DarkMessageBox.Show(
                        this,
                        "Player Error",
                        "No stream URL was found for this episode.",
                        "OK");
                    return;
                }
            }

            if (!play.HasSubtitles)
            {
                var selectedDub = string.Equals(_activeSeriesEpisodeVariantId, "dub", StringComparison.OrdinalIgnoreCase)
                    || episode.Id?.Contains("#dub", StringComparison.OrdinalIgnoreCase) == true;
                var choice = Nf10.Desktop.Controls.DarkMessageBox.Show(
                    this,
                    selectedDub ? "Dub selected" : "Subtitles unavailable",
                    selectedDub
                        ? "You selected the Dub version. This track does not include subtitles.\n\nPlay anyway?"
                        : "This listing does not include English subtitles. Japanese dialogue can be hard to follow.\n\nPlay anyway?",
                    "Play",
                    "Cancel");
                if (!string.Equals(choice, "Play", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            var playlist = (_activeSeriesChapters ?? Array.Empty<ChapterItem>()).ToList();
            var playlistIndex = playlist.FindIndex(c =>
                string.Equals(c.Id, episode.Id, StringComparison.OrdinalIgnoreCase));

            var player = new AnimePlayerWindow(
                play,
                details.Title,
                details.ImageUrl,
                scraper: _scraperService,
                playlist: playlist,
                playlistIndex: playlistIndex,
                preferredPlayerId: _activeSeriesEpisodePlayerId)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = true,
            };

            player.Closed += (_, _) =>
            {
                if (!CanTouchMainWindowUi()) return;
                InvalidateBookmarkReadHistoryCache();
                try
                {
                    if (_activeSeriesDetails is not null
                        && string.Equals(_activeSeriesSite, site, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(_activeSeriesDetails.Id, details.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        RefreshSeriesChapterReadProgressUi(forceReloadHistory: false);
                    }
                }
                catch { }
            };
            AppLogger.Info("anime.player", $"Showing modeless player for episode id={episode.Id}.");
            player.Show();
        }
        finally
        {
            _readerDialogOpen = false;
            try { StatusTextBlock.Text = string.Empty; } catch { }
        }
    }

    private string BuildEpisodePlayerSelectionId(string site, string? episodeId)
    {
        var id = (episodeId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            return id;
        }

        if (string.Equals(_activeSeriesEpisodePlayerId, "auto", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(_activeSeriesEpisodePlayerId))
        {
            return id;
        }

        var serverId = _activeSeriesEpisodePlayerId;

        var normalizedSite = NormalizeSiteTag(site);
        if (string.Equals(normalizedSite, "aniwaves", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedSite, "aniwatch", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedSite, "kaa", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedSite, "animeheaven", StringComparison.OrdinalIgnoreCase))
        {
            return id.Contains('|') ? id : id + "|" + serverId;
        }

        if (string.Equals(normalizedSite, "nineanimeme", StringComparison.OrdinalIgnoreCase))
        {
            var cleanId = id.Split('#', 2)[0];
            return $"{cleanId}#server={serverId}";
        }

        return id;
    }


    private void OnBackToSeriesClick(object sender, RoutedEventArgs e)

    {

        ShowSeriesMode(animate: false);

    }


    private async void OnBackToHomeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isBookmarksDashboardActive && _dashboardSection != DashboardSectionMode.Bookmarks)
            {
                _bookmarkRenderVersion++;
                SetDashboardBookmarkMode(false);
            }

            UpdateTopNavActivePill();
            ApplySearchLayoutForDashboardRestore();
            await ReturnToDashboardFromSeriesAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("mainwindow", "OnBackToHomeClick failed.", ex);
            Nf10.Desktop.Controls.DarkMessageBox.Show(this, "Navigation Error", $"Failed to return:\n{ex.Message}", "OK");
        }
    }


    private async Task ReturnToDashboardFromSeriesAsync(bool forceRefresh = false)

    {

        if (SeriesScrollViewer.Visibility == Visibility.Visible)
        {
            MarkSeriesBackTransition();
        }

        PrepareLeavingSeriesForDashboardNavigation();

        ApplySearchLayoutForDashboardRestore();


        if (TryRestoreDashboardFromSeries())
        {
            if (forceRefresh)
            {

                _ = SoftRefreshHomeFeedAfterReaderAsync();
            }

            return;
        }

        if (forceRefresh)
        {
            _lastDashboardRenderSignature = null;
        }


        switch (_dashboardSection)

        {

            case DashboardSectionMode.Bookmarks:

                await LoadBookmarksDashboardAsync(forceReload: forceRefresh);

                return;

            case DashboardSectionMode.History:

                await LoadHistoryDashboardAsync(forceRefresh: forceRefresh);

                return;

            case DashboardSectionMode.Downloaded:

                await PopulateDownloadedMode();

                return;

            case DashboardSectionMode.Insights:

                PopulateInsightsView();

                ShowInsightsMode(animate: false);

                return;

        }


        if (_isSearchModeActive && HasValidCachedSearchDashboardPanels())
        {
            ShowDashboardMode(animate: ShouldAnimateViewTransition(true));
            SetDashboardBookmarkMode(false);
                SyncDashboardChromeForCurrentSection();
            UpdateTopNavActivePill(immediate: true);
            ApplySearchLayoutForDashboardRestore();
            HideHeroRailInstant();
            StopHeroAutoScroll();
            ScheduleLatestScrollUiRefresh();
            return;
        }

        if (_isSearchModeActive)
        {
            _isSearchModeActive = false;
            SetSearchModeLayout(active: false, animate: false);
        }

        _dashboardSection = DashboardSectionMode.Home;

        UpdateTopNavActivePill(immediate: true);

        LatestSectionTitle.Text = "Latest Updates";

        SetDashboardBookmarkMode(false);

        RestorePopularSection();

        ShowDashboardMode(animate: ShouldAnimateViewTransition(true));


        if (_homePayload != null && (_homePayload.Updated.Count > 0 || _homePayload.Popular.Count > 0))

        {

            _currentPayload = _homePayload;

            var homeVersion = ++_loadVersion;

            await PopulateDashboardAsync(_currentPayload, homeVersion, DashboardPopulateMode.Content, showLoadingSkeletons: false);


            EnsureHeroAutoScrollRunning();


            StatusTextBlock.Text = $"Showing home feed for {SiteNameHelper.FormatDisplayName(_currentSite)}.";

        }

        else

        {

            await LoadHomeAsync(showSkeleton: false);

        }


        RefreshHomeHeroBackdropFromPayload();

    }


    private async Task SoftRefillHeroFromHomePayloadAsync()
    {
        try
        {
            if (!CanTouchUi() || _homePayload is null || HeroRailPanel is null)
            {
                return;
            }

            if (HeroRailPanel.Children.Count > 0)
            {
                return;
            }

            var heroSource = _homePayload.Popular.Count > 0
                ? _homePayload.Popular
                : _homePayload.Updated;
            if (heroSource.Count == 0)
            {
                return;
            }

            var (heroCards, deferredHeroCards) = DashboardRenderer.PartitionHeroCards(
                heroSource.Take(DashboardRenderer.MaxHeroCards).ToList(),
                InitialStartupHeroImmediateCount);
            if (heroCards.Count == 0)
            {
                return;
            }

            var version = _loadVersion;
            await RenderHeroCardsAsync(heroCards, version, 0, animate: false);


            if (version == _loadVersion && deferredHeroCards.Count > 0)
            {
                ScheduleDeferredHeroCardsRender(deferredHeroCards, version, heroCards.Count);
            }

            if (heroCards.Count > 0)
            {
                try { SetHeroBackdrop(heroCards[0].ImageUrl); } catch { }
            }

            SyncDashboardChromeForCurrentSection();
            EnsureHeroAutoScrollRunning();
        }
        catch (Exception ex)
        {
            AppLogger.Error("dashboard.series", "SoftRefillHeroFromHomePayloadAsync failed.", ex);
        }
    }


    private async Task SoftRefreshHomeFeedAfterReaderAsync()
    {
        try
        {
            if (!CanTouchUi() || _dashboardSection != DashboardSectionMode.Home)
            {
                return;
            }

            var site = _currentSite;


            var loadVersionAtStart = _loadVersion;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var payload = await TrackSourceOperationAsync(
                site,
                token => _scraperService.GetHomeAsync(site, token, forceRefresh: false),
                cts.Token).ConfigureAwait(true);


            if (!CanTouchUi()
                || loadVersionAtStart != _loadVersion
                || _dashboardSection != DashboardSectionMode.Home
                || !string.Equals(site, _currentSite, StringComparison.OrdinalIgnoreCase)
                || !IsHomeDashboardFeedContext()
                || payload is null)
            {
                return;
            }

            payload = FilterHomePayloadForEnabledSources(payload, site);


            if ((payload.Updated.Count + payload.Popular.Count) == 0
                && _homePayload is not null
                && (_homePayload.Updated.Count + _homePayload.Popular.Count) > 0)
            {
                return;
            }

            _homePayload = payload;
            _currentPayload = payload;

            await PopulateDashboardAsync(payload, loadVersionAtStart, DashboardPopulateMode.Content, showLoadingSkeletons: false);
        }
        catch (OperationCanceledException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Warn("mainwindow", $"SoftRefreshHomeFeedAfterReaderAsync failed: {ex.Message}");
        }
    }

    private static string GetSynopsisOnly(string? description)

    {

        if (string.IsNullOrWhiteSpace(description))

        {

            return string.Empty;

        }


        var index = description.IndexOf("\nGenres:", StringComparison.OrdinalIgnoreCase);

        if (index < 0)

        {

            index = description.IndexOf("\n\nGenres:", StringComparison.OrdinalIgnoreCase);

        }


        if (index >= 0)

        {

            return description[..index].Trim();

        }


        return description.Trim();

    }


    private void PopulateSeriesGenres(string? description)

    {

        if (SeriesGenresPanel == null)

        {

            return;

        }


        SeriesGenresPanel.Children.Clear();


        if (string.IsNullOrWhiteSpace(description))

        {

            return;

        }


        var index = description.IndexOf("\nGenres:", StringComparison.OrdinalIgnoreCase);

        if (index < 0)

        {

            index = description.IndexOf("\n\nGenres:", StringComparison.OrdinalIgnoreCase);

        }


        if (index >= 0)

        {

            var genresPart = description[index..].Replace("\r", "");

            var colonIndex = genresPart.IndexOf(':');

            if (colonIndex >= 0)

            {

                var genresStr = genresPart[(colonIndex + 1)..].Trim();

                var genresList = genresStr.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

                foreach (var rawGenre in genresList)

                {

                    var genre = rawGenre.Trim();

                    if (string.IsNullOrWhiteSpace(genre))

                    {

                        continue;

                    }


                    var border = new Border

                    {

                        BorderThickness = new Thickness(1),

                        CornerRadius = new CornerRadius(6),

                        Padding = new Thickness(10, 5, 10, 5),

                        Margin = new Thickness(0, 0, 8, 8)

                    };

                    border.SetResourceReference(Border.BackgroundProperty, "ThemeSurface161616Brush");

                    border.SetResourceReference(Border.BorderBrushProperty, "ThemeBorder232323Brush");


                    var textBlock = new TextBlock

                    {

                        Text = genre,

                        FontSize = 12,

                        FontWeight = FontWeights.Medium

                    };

                    textBlock.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextCFCFCFBrush");


                    border.Child = textBlock;

                    SeriesGenresPanel.Children.Add(border);

                }

            }

        }

    }

}
