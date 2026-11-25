namespace Nf10.Desktop.Utilities;


public static class DashboardChromeLayout
{
    public readonly record struct ColumnPlan(
        double MainStar,
        double GapPixels,
        double PopularStar,
        int LatestColumnSpan,
        bool ShowPopular,
        bool ShowHeroWhenHasItems);


    public static bool ShouldShowHomeDashboardChrome(
        bool isHomeSection,
        bool isSearchModeActive,
        bool isBookmarksDashboardActive,
        bool isSeriesViewActive,
        bool isInsightsViewActive,
        bool isProfileViewActive)
        => isHomeSection
           && !isSearchModeActive
           && !isBookmarksDashboardActive
           && !isSeriesViewActive
           && !isInsightsViewActive
           && !isProfileViewActive;


    public static ColumnPlan PlanFor(
        bool isHomeSection,
        bool isSearchModeActive,
        bool isBookmarksDashboardActive,
        bool isSeriesViewActive,
        bool isInsightsViewActive,
        bool isProfileViewActive)
    {


        if (isSeriesViewActive || isInsightsViewActive || isProfileViewActive || isSearchModeActive)
        {

            return new ColumnPlan(
                MainStar: 1,
                GapPixels: 0,
                PopularStar: 0,
                LatestColumnSpan: 1,
                ShowPopular: false,
                ShowHeroWhenHasItems: false);
        }

        if (ShouldShowHomeDashboardChrome(
                isHomeSection,
                isSearchModeActive,
                isBookmarksDashboardActive,
                isSeriesViewActive,
                isInsightsViewActive,
                isProfileViewActive))
        {
            return new ColumnPlan(
                MainStar: 2.2,
                GapPixels: 10,
                PopularStar: 1,
                LatestColumnSpan: 1,
                ShowPopular: true,
                ShowHeroWhenHasItems: true);
        }

        return new ColumnPlan(
            MainStar: 1,
            GapPixels: 0,
            PopularStar: 0,
            LatestColumnSpan: 3,
            ShowPopular: false,
            ShowHeroWhenHasItems: false);
    }


    public static bool ShouldForceHeroVisibleAfterSourceReset(
        bool shouldShowHomeChrome,
        int heroChildCount)
        => shouldShowHomeChrome && heroChildCount > 0;


    public static string? ResolveSeriesSite(string? cardSource, string? dashboardSite)
    {
        return TryNormalizeConcreteScraperSite(cardSource)
            ?? TryNormalizeConcreteScraperSite(dashboardSite);
    }

    public static bool CanOpenSeriesWithSite(string? resolvedSite)
        => TryNormalizeConcreteScraperSite(resolvedSite) is not null;

    private static string? TryNormalizeConcreteScraperSite(string? raw)
    {
        if (!SiteNameHelper.TryNormalizeSite(raw, out var normalized)
            || string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "community_pulse", StringComparison.OrdinalIgnoreCase)
            || !SiteNameHelper.IsSupportedSite(normalized))
        {
            return null;
        }

        return normalized;
    }


    public const double StripCardGap = 12;

    // DarkScrollBarStyle lays out at 8. Reserving the system bar width dropped a whole column.
    public const double StripScrollBarSlot = 8;

    public const double HistoryCardSlotWidth = 240;


    public const double HistoryCardSlotHeight = 400;


    public const double PopularRowHeight = 100;


    public static int CountStripColumns(double listWidth, double paddingWidth, double borderWidth, double stride)
    {
        if (listWidth <= 0 || double.IsNaN(listWidth) || double.IsInfinity(listWidth) || stride <= StripCardGap)
        {
            return 1;
        }

        var content = listWidth - paddingWidth - borderWidth - StripScrollBarSlot;
        if (content <= 0 || double.IsNaN(content))
        {
            return 1;
        }

        // The gap after the last card does not need to fit inside the row.
        var columns = (int)Math.Floor((content + StripCardGap) / stride);
        return Math.Max(1, columns);
    }

    public static int GetHistoryColumnCount(double availableWidthPx)
    {
        if (availableWidthPx <= 0 || double.IsNaN(availableWidthPx) || double.IsInfinity(availableWidthPx))
        {
            return 3;
        }

        var cols = (int)Math.Floor(availableWidthPx / HistoryCardSlotWidth);
        return Math.Clamp(cols, 2, 6);
    }


    public static int GetHistorySkeletonCount(double availableWidthPx, int minRows = 2)
    {
        var cols = GetHistoryColumnCount(availableWidthPx);
        var rows = Math.Clamp(minRows, 1, 4);
        return cols * rows;
    }


    public static int GetPopularVisibleCount(double viewportHeightPx, int minCount = 8, int maxCount = 24)
    {
        if (viewportHeightPx <= 0 || double.IsNaN(viewportHeightPx) || double.IsInfinity(viewportHeightPx))
        {
            return Math.Clamp(minCount, 4, maxCount);
        }

        var fromViewport = (int)Math.Ceiling(viewportHeightPx / PopularRowHeight) + 1;
        return Math.Clamp(Math.Max(minCount, fromViewport), 4, maxCount);
    }
}
