using System;

namespace Nf10.Desktop.Services;


public static class OfflineSessionPolicy
{


    public static bool IsLocalOnlyMode => LocalOnlyModePolicy.IsEnabled;


    public static event Action<bool>? LocalOnlyModeChanged
    {
        add => LocalOnlyModePolicy.Changed += value;
        remove => LocalOnlyModePolicy.Changed -= value;
    }


    public static bool IsOffline => !ConnectivityService.Instance.LastKnownIsOnline;


    public static bool CanUseRemoteServices =>
        ConnectivityService.Instance.LastKnownIsOnline;


    public static bool CanScrapeOnline => ConnectivityService.Instance.LastKnownIsOnline;


    public static bool CanSyncCloud =>
        !IsLocalOnlyMode
        && ConnectivityService.Instance.LastKnownIsOnline
        && SupabaseApiService.Instance.HasRefreshableSession();


    public static bool ShouldPreferOfflineCatalog(string site, string mangaId)
    {
        if (CanScrapeOnline)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(mangaId))
        {
            return false;
        }

        return HasOfflineContent(site, mangaId);
    }


    public static bool HasOfflineContent(string site, string seriesId)
    {
        if (string.IsNullOrWhiteSpace(site) || string.IsNullOrWhiteSpace(seriesId))
        {
            return false;
        }

        if (OfflineChapterService.Instance.GetDownloadedChapterCount(site, seriesId) > 0)
        {
            return true;
        }

        if (OfflineLightNovelService.Instance.GetDownloadedChapterCount(site, seriesId) > 0)
        {
            return true;
        }

        return OfflineAnimeService.Instance.GetDownloadedEpisodeCount(site, seriesId) > 0;
    }
}
