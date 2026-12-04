using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace Nf10.Desktop;

internal static class SiteNameHelper
{


    internal static readonly string[] BuiltInSupportedSites =
    [
        "community_pulse",
        "asurascans",
        "allmanga",
        "apcomics",
        "aquamanga",
        "arabmanhwa",
        "barmanga",
        "bbato",
        "boxmanhwa",
        "coffeemanga",
        "dragontea",
        "dynastyscans",
        "flamecomics",
        "hivetoons",
        "honeytoon",
        "jinmangas",
        "kunmanga",
        "laviniafansub",
        "likemanga",
        "likemangain",
        "lunascans",
        "mangaball",
        "mangabat",
        "mangabuddy",
        "mangacrazy",
        "mangadass",
        "mangadex",
        "mangadistrict",
        "mangafox",
        "mangafreak",
        "mangafree",
        "mangago",
        "mangahere",
        "mangakakalot",
        "mangakatana",
        "mangalc",
        "mangalivreto",
        "mangamaniacs",
        "manganato",
        "mangapill",
        "mangaread",
        "mangawow",
        "mangazure",
        "manhuafast",
        "manhuahot",
        "manhuanext",
        "manhuaplus",
        "manhuarm",
        "manhuascans",
        "manhuaus",
        "manhwabuddy",
        "manhwaclan",
        "manhwaclub",
        "manhwaden",
        "manhwahub",
        "manhwanex",
        "manhwaraw",
        "manhwareads",
        "manhwatop",
        "mgeko",
        "omegascans",
        "portalyaoi",
        "qimanhwa",
        "rawdex",
        "reapertrans",
        "rizzcomic",
        "s2manga",
        "tapas",
        "toonfr",
        "toonily",
        "topmanhuanet",
        "truemanga",
        "vermanhwas",
        "vyvymanga",
        "webtoons",
        "weebcentral",
        "yaoiflix",
        "yuriverso",
        "zazamanga",
        "zinmanga",
        "comick",
        "mangahub",
        "mangaowl",
        "mangatown",
        "elftoon",
        "gdscans",
        "kingofshojo",
        "kuramanga",
        "manga18fx",
        "mangakakalove",
        "manhuaplusorg",
        "vortexscans",
        "comizy",
        "novelcool",
        "novelfull",
        "readnovelfull",
        "novelbuddyme",
        "freewebnovel",
        "fanmtl",
        "gravitytales",
        "novelfire",
        // Anime (video) sources ΓÇö filtered by AppMediaMode.Anime
        "nineanimeme",
        "animegg",
        "aniwaves",
        "aniwatch",
        "kaa",
        "animekai",
        "animeheaven",
        "anikoto",
        "justanime",
        "anivault",
    ];

    /// <summary>Sites that serve video episodes (anime mode), not manga pages.</summary>
    internal static readonly string[] AnimeSites =
    [
        "nineanimeme",
        "animegg",
        "aniwaves",
        "aniwatch",
        "kaa",
        "animekai",
        "animeheaven",
        "anikoto",
        "justanime",
        "anivault",
    ];

    private static readonly HashSet<string> BuiltInSupportedSiteSet = new(BuiltInSupportedSites, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AnimeSiteSet = new(AnimeSites, StringComparer.OrdinalIgnoreCase);

    internal static readonly string[] LightNovelSites =
    [
        "novelfull",
        "readnovelfull",
        "novelbuddyme",
        "freewebnovel",
        "fanmtl",
        "gravitytales",
        "novelfire",
    ];

    private static readonly HashSet<string> LightNovelSiteSet = new(LightNovelSites, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> CustomSiteSet = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> RejectedBridgeSites = new(StringComparer.OrdinalIgnoreCase)
    {
        "gogoanime",
        "tioanime",
        "animeworld",
        "animeunity",
        "animesdigital",
        "anilist",
        "kitsu",
        "vizmedia",
    };
    private static readonly object SiteRegistrationLock = new();

    private static bool ContainsCustomSite(string? tag)
    {
        lock (SiteRegistrationLock)
        {
            return tag is not null && CustomSiteSet.Contains(tag);
        }
    }

    private static volatile string[] DynamicSupportedSites = BuiltInSupportedSites;
    private static volatile string[] DynamicBrowsableSitesIncludingAdult = [];
    private static volatile string[] DynamicBrowsableSitesExcludingAdult = [];

    static SiteNameHelper()
    {
        // Populate derived arrays after all static lookup tables and memo caches initialize.
        RebuildSiteCachesLocked();
    }

    internal static string[] SupportedSites => DynamicSupportedSites;

    internal static void SyncAvailableSites(IEnumerable<string>? bridgeTags)
    {
        if (bridgeTags is null) return;
        lock (SiteRegistrationLock)
        {
            var newCustom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in bridgeTags)
            {
                var tag = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(tag) || string.Equals(tag, "all", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (RejectedBridgeSites.Contains(tag) || BuiltInSupportedSiteSet.Contains(tag))
                    continue;
                newCustom.Add(tag);
            }

            if (!CustomSiteSet.SetEquals(newCustom))
            {
                CustomSiteSet.Clear();
                foreach (var tag in newCustom)
                {
                    CustomSiteSet.Add(tag);
                }
                RebuildSiteCachesLocked();
            }
        }
    }

    internal static void RegisterCustomSites(IEnumerable<string>? tags)
    {
        if (tags is null) return;
        lock (SiteRegistrationLock)
        {
            var changed = false;
            foreach (var raw in tags)
            {
                var tag = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(tag) || string.Equals(tag, "all", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (RejectedBridgeSites.Contains(tag) || BuiltInSupportedSiteSet.Contains(tag))
                    continue;
                if (CustomSiteSet.Add(tag))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                RebuildSiteCachesLocked();
            }
        }
    }

    private static readonly ConcurrentDictionary<string, string> LooseTagMemoCache = new(StringComparer.Ordinal);
    private const int MaxLooseTagMemoEntries = 1024;

    private static void RebuildSiteCachesLocked()
    {
        LooseTagMemoCache.Clear();
        var all = BuiltInSupportedSites.Concat(CustomSiteSet).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        DynamicSupportedSites = all;
        DynamicBrowsableSitesIncludingAdult = BuildBrowsableSitesLocked(includeAdult: true);
        DynamicBrowsableSitesExcludingAdult = BuildBrowsableSitesLocked(includeAdult: false);
    }

    private static string[] BuildBrowsableSitesLocked(bool includeAdult) =>
        DynamicSupportedSites
            .Where(site => IsBrowsableSite(site, includeAdult))
            .ToArray();

    private static readonly Dictionary<string, string> SiteAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["community"] = "community_pulse",
        ["community pulse"] = "community_pulse",
        ["pulse"] = "community_pulse",
        ["hidden community"] = "community_pulse",
        ["hidden_community"] = "community_pulse",
        ["pill"] = "mangapill",
        ["geko"] = "mgeko",
        ["mangageko"] = "mgeko",
        ["bato"] = "bbato",
        ["mdex"] = "mangadex",
        ["fanfox"] = "mangafox",
        ["manga fox"] = "mangafox",
        ["manga here"] = "mangahere",
        ["box manhwa"] = "boxmanhwa",
        ["kun manga"] = "kunmanga",
        ["kunmanga.co.uk"] = "kunmanga",
        ["true manga"] = "truemanga",
        ["hive toons"] = "hivetoons",
        ["hive scans"] = "hivetoons",
        ["manga district"] = "mangadistrict",
        ["kakalot"] = "mangakakalot",
        ["natomanga"] = "manganato",
        ["manhua plus"] = "manhuaplus",
        ["goda"] = "manhuascans",
        ["reaper trans"] = "reapertrans",
        ["vymanga"] = "vyvymanga",
        ["webtoon"] = "webtoons",
        ["qiscans"] = "qimanhwa",
        ["all sources"] = "all",
        ["all-sources"] = "all",
        ["9anime"] = "nineanimeme",
        ["9anime.me.uk"] = "nineanimeme",
        ["nineanime"] = "nineanimeme",
        ["animegg"] = "animegg",
        ["animegg.org"] = "animegg",
        ["aniwaves.ru"] = "aniwaves",
        ["miruro.ro"] = "miruro",
        ["aniwatchtv.com.ro"] = "aniwatch",
        ["aniwatchtv"] = "aniwatch",
        ["animekai.beer"] = "animekai",
        ["kaa.lt"] = "kaa",
        ["kickassanime"] = "kaa",
        ["animenosub"] = "animekai",
        ["animenosub.to"] = "animekai",
        ["anime nosub"] = "animekai",
        ["animeheaven.me"] = "animeheaven",
        ["anime heaven"] = "animeheaven",
        ["anikototv.bz"] = "anikoto",
        ["anikoto.site"] = "anikoto",
        ["justanime.to"] = "justanime",
        ["anivault.bz"] = "anivault",
        ["anivault.tv"] = "anivault",
        ["novelfire.net"] = "novelfire",
    };

    internal static bool IsSupportedSite(string? site)
    {
        var normalized = NormalizeLooseTag(site);
        return !string.IsNullOrWhiteSpace(normalized)
               && !string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase)
               && (BuiltInSupportedSiteSet.Contains(normalized) || ContainsCustomSite(normalized));
    }

    internal static bool IsBrowsableSite(string? site, bool includeAdult = true)
    {
        if (!IsSupportedSite(site))
        {
            return false;
        }

        var normalized = NormalizeLooseTag(site);
        return includeAdult || !IsAdultSource(normalized);
    }

    internal static string[] GetBrowsableSites(bool includeAdult = true) =>
        includeAdult ? DynamicBrowsableSitesIncludingAdult : DynamicBrowsableSitesExcludingAdult;

    internal static bool IsAnimeSite(string? site)
    {
        var normalized = NormalizeLooseTag(site);
        return !string.IsNullOrWhiteSpace(normalized) && AnimeSiteSet.Contains(normalized);
    }

    internal static bool IsLightNovelSite(string? site)
    {
        var normalized = NormalizeLooseTag(site);
        return !string.IsNullOrWhiteSpace(normalized) && LightNovelSiteSet.Contains(normalized);
    }

    internal static bool SiteBelongsToMode(string? site, Nf10.Core.Models.AppMediaMode mode)
    {
        var lightNovel = IsLightNovelSite(site);
        var anime = IsAnimeSite(site);
        return mode switch
        {
            Nf10.Core.Models.AppMediaMode.Anime => anime,
            Nf10.Core.Models.AppMediaMode.LightNovel => lightNovel,
            _ => !anime && !lightNovel,
        };
    }

    /// <summary>Manga catalog sites (everything supported that is not anime-only or a light novel).</summary>
    internal static string[] GetMangaBrowsableSites(bool includeAdult = true) =>
        GetBrowsableSites(includeAdult)
            .Where(site => !IsAnimeSite(site) && !IsLightNovelSite(site))
            .ToArray();

    internal static string[] GetAnimeBrowsableSites() =>
        AnimeSites
            .Where(IsSupportedSite)
            .ToArray();

    internal static string[] GetLightNovelBrowsableSites() =>
        LightNovelSites
            .Where(IsSupportedSite)
            .ToArray();

    internal static string[] GetBrowsableSitesForMode(Nf10.Core.Models.AppMediaMode mode, bool includeAdult = true) =>
        mode switch
        {
            Nf10.Core.Models.AppMediaMode.Anime => GetAnimeBrowsableSites(),
            Nf10.Core.Models.AppMediaMode.LightNovel => GetLightNovelBrowsableSites(),
            _ => GetMangaBrowsableSites(includeAdult),
        };

    internal static string GetDefaultSite() => "asurascans";

    internal static string GetDefaultSiteForMode(Nf10.Core.Models.AppMediaMode mode) =>
        mode switch
        {
            Nf10.Core.Models.AppMediaMode.Anime => AnimeSites.Length > 0 ? AnimeSites[0] : "nineanimeme",
            Nf10.Core.Models.AppMediaMode.LightNovel => LightNovelSites.Length > 0 ? LightNovelSites[0] : "novelfull",
            _ => GetDefaultSite(),
        };

    private static readonly FrozenSet<string> AdultSources = new[]
    {
        "allmanga", "bbato", "manhwahub", "omegascans", "manhwaraw", "coffeemanga",
        "mangafox", "mangahere", "boxmanhwa", "truemanga", "dynastyscans",
        "mangabat", "mangadistrict", "mangago", "mangakakalot", "manganato",
        "mangaread", "reapertrans", "tapas", "toonily", "vyvymanga",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsAdultSource(string? site)
    {
        var normalized = NormalizeLooseTag(site);
        return !string.IsNullOrEmpty(normalized) && AdultSources.Contains(normalized);
    }

    internal static bool TryNormalizeSite(string? site, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(site))
        {
            return false;
        }

        if (IsAllSourcesTag(site))
        {
            normalized = "all";
            return true;
        }

        var resolved = NormalizeLooseTag(site);
        if (BuiltInSupportedSiteSet.Contains(resolved) || ContainsCustomSite(resolved))
        {
            normalized = resolved;
            return true;
        }

        return false;
    }

    internal static bool IsCustomSite(string? site)
    {
        var normalized = NormalizeLooseTag(site);
        return !string.IsNullOrWhiteSpace(normalized) && ContainsCustomSite(normalized);
    }

    private static readonly (string Canonical, string[] Needles)[] LooseTagContainsRules =
    [
        ("asurascans", ["asura"]),
        ("flamecomics", ["flame"]),
        ("weebcentral", ["weeb"]),
        ("mangapill", ["mangapill"]),
        ("mgeko", ["mgeko", "mangageko"]),
        ("manhuaus", ["manhuaus"]),
        ("qimanhwa", ["qimanhwa", "qiscans"]),
        ("manhwaraw", ["manhwaraw"]),
        ("manhwahub", ["manhwahub"]),
        ("omegascans", ["omega"]),
        ("manhuafast", ["manhuafast"]),
        ("manhwatop", ["manhwatop"]),
        ("mangadex", ["mangadex", "mdex"]),
        ("mangafreak", ["mangafreak", "freak"]),
        ("coffeemanga", ["coffeemanga", "coffee"]),
        ("mangakatana", ["mangakatana", "katana"]),
        ("mangafox", ["mangafox", "fanfox", "manga fox"]),
        ("mangahere", ["mangahere", "manga here"]),
        ("boxmanhwa", ["boxmanhwa", "box manhwa"]),
        ("kunmanga", ["kunmanga", "kun manga"]),
        ("truemanga", ["truemanga", "true manga"]),
        ("dynastyscans", ["dynasty"]),
        ("allmanga", ["allmanga"]),
        ("bbato", ["bbato"]),
        ("hivetoons", ["hivetoons", "hive toons", "hive scans"]),
        ("mangabat", ["mangabat"]),
        ("mangadistrict", ["mangadistrict", "manga district"]),
        ("mangago", ["mangago"]),
        ("mangakakalot", ["mangakakalot", "kakalot"]),
        ("manganato", ["manganato", "natomanga"]),
        ("manhuaplus", ["manhuaplus", "manhua plus"]),
        ("manhuascans", ["manhuascans", "goda"]),
        ("reapertrans", ["reapertrans", "reaper trans"]),
        ("tapas", ["tapas"]),
        ("toonily", ["toonily"]),
        ("vyvymanga", ["vyvymanga", "vymanga"]),
        ("webtoons", ["webtoons", "webtoon"]),
        ("elftoon", ["elftoon"]),
        ("gdscans", ["gdscans"]),
        ("kingofshojo", ["kingofshojo"]),
        ("kuramanga", ["kuramanga"]),
        ("manga18fx", ["manga18fx"]),
        ("mangakakalove", ["mangakakalove"]),
        ("manhuaplusorg", ["manhuaplusorg"]),
        ("vortexscans", ["vortexscans"]),
        ("comizy", ["comizy"]),
        ("kitsu", ["kitsu"]),
        ("novelcool", ["novelcool"]),
        ("vizmedia", ["vizmedia"]),
        ("anilist", ["anilist"]),
        ("comick", ["comick"]),
        ("mangahub", ["mangahub"]),
        ("mangaowl", ["mangaowl"]),
        ("mangatown", ["mangatown"]),
        ("mangaread", ["mangaread"]),
        ("aniwaves", ["aniwaves"]),
        ("miruro", ["miruro"]),
        ("aniwatch", ["aniwatch"]),
        ("animekai", ["animekai", "animenosub"]),
        ("animegg", ["animegg"]),
        ("kaa", ["kickassanime", "kaa.lt"]),
        ("animeheaven", ["animeheaven"]),
        ("anikoto", ["anikoto"]),
        ("justanime", ["justanime"]),
        ("anivault", ["anivault"]),
    ];

    internal static string NormalizeLooseTag(string? site)
    {
        if (site is null)
        {
            return string.Empty;
        }

        if (LooseTagMemoCache.TryGetValue(site, out var memoized))
        {
            return memoized;
        }

        var resolved = ComputeNormalizedLooseTag(site);
        if (site.Length <= 96 && LooseTagMemoCache.Count < MaxLooseTagMemoEntries)
        {
            LooseTagMemoCache.TryAdd(site, resolved);
        }

        return resolved;
    }

    private static string ComputeNormalizedLooseTag(string site)
    {
        var value = site.Trim().ToLowerInvariant();
        if (IsAllSourcesTag(value))
        {
            return "all";
        }

        if (BuiltInSupportedSiteSet.Contains(value) || ContainsCustomSite(value))
        {
            return value;
        }

        if (SiteAliases.TryGetValue(value, out var alias))
        {
            return alias;
        }

        if (value.StartsWith("bato.", StringComparison.Ordinal))
        {
            return "bbato";
        }

        foreach (var (canonical, needles) in LooseTagContainsRules)
        {
            foreach (var needle in needles)
            {
                if (value.Contains(needle, StringComparison.Ordinal))
                {
                    return canonical;
                }
            }
        }

        if (value.Contains("qi", StringComparison.Ordinal) && value.Contains("manhwa", StringComparison.Ordinal)) return "qimanhwa";
        if (value.Contains("manhwa", StringComparison.Ordinal) && value.Contains("raw", StringComparison.Ordinal)) return "manhwaraw";
        if (value.Contains("manhwa", StringComparison.Ordinal) && value.Contains("hub", StringComparison.Ordinal)) return "manhwahub";
        if (value.Contains("manhwa", StringComparison.Ordinal) && value.Contains("top", StringComparison.Ordinal)) return "manhwatop";
        if (value == "pill") return "mangapill";
        if (value == "geko") return "mgeko";
        if (value == "kaa") return "kaa";
        return value;
    }


    internal static string NormalizeSupportedSite(string? site)
    {
        if (TryNormalizeSite(site, out var normalized))
        {
            return normalized;
        }

        return GetDefaultSite();
    }

    private static bool IsAllSourcesTag(string? site)
    {
        var value = (site ?? string.Empty).Trim();
        return string.Equals(value, "all", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "all sources", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "all-sources", StringComparison.OrdinalIgnoreCase);
    }


    internal static string GetBaseUrl(string? site)
    {
        var normalized = NormalizeLooseTag(site);
        return SiteBaseUrls.Map.TryGetValue(normalized, out var url) ? url : string.Empty;
    }

    private static readonly FrozenDictionary<string, string> DisplayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["community_pulse"] = "Community Pulse",
        ["asurascans"] = "AsuraScans",
        ["flamecomics"] = "FlameComics",
        ["manhuafast"] = "ManhuaFast",
        ["manhwatop"] = "ManhwaTop",
        ["mangapill"] = "MangaPill",
        ["mgeko"] = "Mgeko",
        ["manhuaus"] = "ManhuaUS",
        ["qimanhwa"] = "QiManhwa",
        ["weebcentral"] = "WeebCentral",
        ["manhwahub"] = "ManhwaHub",
        ["omegascans"] = "OmegaScans",
        ["manhwaraw"] = "ManhwaRaw",
        ["mangadex"] = "MangaDex",
        ["mangafreak"] = "MangaFreak",
        ["coffeemanga"] = "CoffeeManga",
        ["mangakatana"] = "MangaKatana",
        ["mangafox"] = "MangaFox",
        ["mangahere"] = "MangaHere",
        ["boxmanhwa"] = "BoxManhwa",
        ["kunmanga"] = "KunManga",
        ["truemanga"] = "TrueManga",
        ["dynastyscans"] = "DynastyScans",
        ["allmanga"] = "AllManga",
        ["bbato"] = "Bbato",
        ["hivetoons"] = "HiveToons",
        ["mangabat"] = "MangaBat",
        ["mangadistrict"] = "MangaDistrict",
        ["mangago"] = "MangaGo",
        ["mangakakalot"] = "MangaKakalot",
        ["manganato"] = "MangaNato",
        ["elftoon"] = "ElfToon",
        ["gdscans"] = "GDScans",
        ["kingofshojo"] = "KingOfShojo",
        ["kuramanga"] = "KuraManga",
        ["manga18fx"] = "Manga18FX",
        ["mangakakalove"] = "MangaKakaLove",
        ["manhuaplusorg"] = "ManhuaPlusOrg",
        ["vortexscans"] = "VortexScans",
        ["comizy"] = "Comizy",
        ["kitsu"] = "Kitsu",
        ["novelcool"] = "NovelCool",
        ["vizmedia"] = "VIZ Media",
        ["anilist"] = "AniList",
        ["comick"] = "ComicK",
        ["mangahub"] = "MangaHub",
        ["mangaowl"] = "MangaOwl",
        ["mangatown"] = "MangaTown",
        ["manhuaplus"] = "ManhuaPlus",
        ["manhuascans"] = "ManhuaScans",
        ["reapertrans"] = "ReaperTrans",
        ["tapas"] = "Tapas",
        ["toonily"] = "Toonily",
        ["vyvymanga"] = "VyvyManga",
        ["webtoons"] = "Webtoons",
        ["mangaread"] = "MangaRead",
        ["nineanimeme"] = "9anime",
        ["animegg"] = "AnimeGG",
        ["aniwaves"] = "AniWaves",
        ["miruro"] = "Miruro",
        ["aniwatch"] = "AniWatch",
        ["animekai"] = "AnimeKai",
        ["kaa"] = "KickAssAnime",
        ["animenosub"] = "AnimeNoSub",
        ["animeheaven"] = "AnimeHeaven",
        ["anikoto"] = "Anikoto",
        ["justanime"] = "JustAnime",
        ["anivault"] = "AniVault",
        ["novelfire"] = "NovelFire",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static string FormatDisplayName(string? site)
    {
        if (IsAllSourcesTag(site))
        {
            return "All Sources";
        }

        var normalized = NormalizeLooseTag(site);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "Unknown";
        }

        return DisplayNames.TryGetValue(normalized, out var display)
            ? display
            : HumanizeSiteTag(normalized);
    }

    private static string HumanizeSiteTag(string site)
    {
        var value = (site ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Unknown";
        }

        var text = value.Replace('-', ' ').Replace('_', ' ');
        return string.Join(' ', text
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Length == 1
                ? token.ToUpperInvariant()
                : char.ToUpperInvariant(token[0]) + token[1..].ToLowerInvariant()));
    }
}
