using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Nf10.Desktop;

namespace Nf10.Desktop.Services;

internal static class ApplicationCacheCoordinator
{
    internal static void ClearAllCaches(bool includeUiCaches)
    {
        PythonScraperService.InvalidateAllCaches(includeDisk: true);
        ImageCacheService.Instance.ClearCache();
        MainWindow.ClearSharedCaches();

        if (!includeUiCaches)
        {
            return;
        }

        RunOnMainWindow(static mainWindow => mainWindow.ClearDashboardCaches());
    }

    internal static void InvalidateSiteCaches(string site, bool includeDisk = true)
    {
        if (string.Equals(site, "all", StringComparison.OrdinalIgnoreCase))
        {
            ClearAllCaches(includeUiCaches: true);
            return;
        }

        PythonScraperService.InvalidateSiteCaches(site, includeDisk);

        if (Application.Current?.MainWindow is MainWindow)
        {
            MainWindow.ClearSharedCaches();
        }

        RunOnMainWindow(mainWindow => mainWindow.ClearSiteDashboardCaches(site));
    }

    internal static void OnSourceSwitched(string previousSite)
    {
        RunOnMainWindow(mainWindow => mainWindow.PruneChapterLabelCachesForSite(previousSite));
    }


    internal static void PruneStaleMemoryCaches(string? retainSite = null)
    {
        var pressure = ImageCacheService.GetMemoryPressureLevel();
        ImageCacheService.Instance.PruneOrphanedMetadata();

        if (pressure >= MemoryPressureLevel.Moderate)
        {
            ImageCacheService.Instance.RespondToMemoryPressure();
            MainWindow.TrimCoverBitmapCacheUnderPressure(pressure);
        }
        else
        {
            ImageCacheService.Instance.QueueEvictionCheck();
        }

        RunOnMainWindow(mainWindow => mainWindow.PruneDashboardMemoryCaches(retainSite));
    }

    private static void RunOnMainWindow(Action<MainWindow> action)
    {
        if (Application.Current?.MainWindow is not MainWindow mainWindow)
        {
            AppLogger.Warn("cache", "MainWindow unavailable; skipped UI cache coordination.");
            return;
        }

        var dispatcher = mainWindow.Dispatcher;
        if (dispatcher.HasShutdownStarted)
        {
            AppLogger.Warn("cache", "MainWindow dispatcher shutting down; skipped UI cache coordination.");
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action(mainWindow);
            return;
        }

        try
        {


            _ = dispatcher.BeginInvoke(() =>
            {
                try
                {
                    action(mainWindow);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("cache", $"UI cache coordination action failed: {ex.GetType().Name}");
                }
            }, DispatcherPriority.Background);
        }
        catch (InvalidOperationException ex)
        {
            AppLogger.Warn("cache", $"UI cache coordination failed during shutdown: {ex.GetType().Name}");
        }
        catch (TaskCanceledException ex)
        {
            AppLogger.Warn("cache", $"UI cache coordination canceled during shutdown: {ex.GetType().Name}");
        }
        catch (OperationCanceledException ex)
        {
            AppLogger.Warn("cache", $"UI cache coordination canceled during shutdown: {ex.GetType().Name}");
        }
    }
}
