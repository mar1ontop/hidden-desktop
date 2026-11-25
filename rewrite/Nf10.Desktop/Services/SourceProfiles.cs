using System;

namespace Nf10.Desktop.Services;

internal enum SourceClassTier
{
    Fast,
    Standard,
    Heavy,
    Aggregated,
}

internal sealed record SourceSearchProfile(
    SourceClassTier Tier,
    string TierLabel,
    TimeSpan Timeout,
    TimeSpan SuggestCancelAfter,
    bool CloudflareProne);

internal static class SourceProfiles
{
    private static readonly SourceSearchProfile FastProfile = new(
        SourceClassTier.Fast,
        "fast",
        TimeSpan.FromSeconds(18),
        TimeSpan.FromSeconds(7),
        false);

    private static readonly SourceSearchProfile StandardProfile = new(
        SourceClassTier.Standard,
        "standard",
        TimeSpan.FromSeconds(25),
        TimeSpan.FromSeconds(9),
        true);

    private static readonly SourceSearchProfile HeavyProfile = new(
        SourceClassTier.Heavy,
        "heavy",
        TimeSpan.FromSeconds(32),
        TimeSpan.FromSeconds(12),
        true);

    private static readonly SourceSearchProfile AggregatedProfile = new(
        SourceClassTier.Aggregated,
        "aggregate",
        TimeSpan.FromSeconds(38),
        TimeSpan.FromSeconds(14),
        true);

    internal static SourceSearchProfile GetSearchProfile(string? site)
    {
        var normalized = SiteNameHelper.TryNormalizeSite(site, out var canonical)
            ? canonical
            : SiteNameHelper.NormalizeLooseTag(site);
        if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
        {
            return AggregatedProfile;
        }

        if (!SiteNameHelper.IsSupportedSite(normalized))
        {
            return StandardProfile;
        }

        return normalized switch
        {
            "weebcentral" or "mangalib" or "mangabuddy" or "dragontea" => HeavyProfile,
            "qimanhwa" or "manhuafast" or "manhwatop" or "manhwahub" or "omegascans" or "manhwaraw" or "manhuaus" or "mgeko" or "coffeemanga" or "mangafox" or "mangahere" or "boxmanhwa" or "truemanga" or "dynastyscans" => StandardProfile,
            "mangadex" or "hivetoons" or "asurascans" or "flamecomics" or "bbato" => FastProfile,
            _ => FastProfile,
        };
    }

    internal static bool IsCloudflareProne(string? site)
    {
        var normalized = SiteNameHelper.TryNormalizeSite(site, out var canonical)
            ? canonical
            : SiteNameHelper.NormalizeLooseTag(site);
        if (string.Equals(normalized, "aquamanga", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return GetSearchProfile(site).CloudflareProne;
    }
}
