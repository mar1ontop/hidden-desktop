using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Nf10.Core.Models;
using Nf10.Core.Services;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;


public partial class AnimePlayerWindow : Window
{
    private readonly IScraperService? _scraper;
    private readonly string _site;
    private readonly string _seriesId;
    private readonly IReadOnlyList<ChapterItem> _playlist;
    private EpisodePlayInfo _play;
    private readonly string _seriesTitle;
    private readonly string? _coverUrl;
    private int _playlistIndex;

    private CoreWebView2? _core;
    private bool _closed;
    private bool _adFilterAttached;
    private bool _isFullscreen;
    private bool _virtualHostMapped;
    private string? _offlineStageDir;
    private string? _mediaReferer;
    private const string OfflineVirtualHost = "nf10-offline.local";


    internal const string CleanPlayerContentSecurityPolicy =
        "default-src 'none'; base-uri 'none'; form-action 'none'; frame-src 'none'; object-src 'none'; " +
        "style-src 'unsafe-inline'; script-src 'unsafe-inline' https://cdnjs.cloudflare.com; worker-src blob:; " +
        "media-src http: https: blob:; connect-src http: https:;";

    internal static bool ShouldHideCleanPlayerLoading(bool awaitingPlayback) => !awaitingPlayback;

    internal static string BuildCleanPlayerStartupWatchdogScript(int loadGeneration)
    {
        var generation = JsonSerializer.Serialize(loadGeneration);
        return """
<script>
(function(){
  var v=document.getElementById('v');
  if(!v)return;
  var completed=false;
  var timer=setTimeout(function(){
    if(completed)return;
    completed=true;
    try{if(window.chrome&&chrome.webview&&chrome.webview.postMessage){chrome.webview.postMessage(JSON.stringify({type:'media-error',g:__GENERATION__,code:-6,stage:'startup-timeout'}));}}catch(_){}
  },__TIMEOUT__);
  v.addEventListener('playing',function(){if(completed)return;completed=true;clearTimeout(timer);},{once:true});
})();
</script>
""".Replace("__GENERATION__", generation, StringComparison.Ordinal)
            .Replace("__TIMEOUT__", CleanPlayerStartupTimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private WindowStyle _preFsStyle;
    private WindowState _preFsState;
    private ResizeMode _preFsResize;
    private bool _preFsTopmost;
    private double _preFsLeft;
    private double _preFsTop;
    private double _preFsWidth;
    private double _preFsHeight;
    private DispatcherTimer? _hintTimer;
    private int _mediaErrorFallbackInFlight;
    private int _streamRefreshAttempted;


    private int _unsafeEmbedFallbackInFlight;


    private int _loadGeneration;
    private int _embedObservedMedia;
    private CancellationTokenSource? _embedPlaybackWatchCts;
    private readonly HashSet<string> _embedMediaRequestUris = new(StringComparer.Ordinal);
    private readonly object _embedMediaRequestGate = new();


    private int _pendingAppDocumentNavigation;
    private ulong _acceptedNavigationId;
    private bool _isEpisodeTransitioning;
    private Guid _analyticsSessionToken = Guid.Empty;
    private bool _isEmbedMode;
    private bool _awaitingCleanPlayerPlayback;
    private double? _lastPlaybackPositionSec;
    private bool _watchSessionOpen;
    private bool _watchEnded;
    private string _watchSite = string.Empty;
    private string _watchSeriesId = string.Empty;
    private string _watchEpisodeId = string.Empty;
    private string _watchTitle = string.Empty;
    private int? _watchPercent;
    private double? _watchRate;
    private string _watchSubtitle = string.Empty;
    private readonly CancellationTokenSource _playerLifetimeCts = new();
    private CancellationTokenSource? _episodeResolveCts;
    private readonly object _resolveCtsGate = new();
    private int _playerRetryEpisodeIndex = -1;
    private readonly SemaphoreSlim _webViewInitializationGate = new(1, 1);
    private readonly HashSet<string> _embedTopLevelAllowedHosts = new(StringComparer.OrdinalIgnoreCase);
    private string? _embeddedAutoSkipScriptId;
    private int _embeddedAutoSkipConfigurationGeneration;

    private static readonly HashSet<string> TrustedPlayerMessageTypes = new(StringComparer.Ordinal)
    {
        "f11", "esc", "next", "prev", "playing", "progress", "intro-skipped", "media-error", "ended",
    };

    private const int MaxPlayerMessageChars = 4 * 1024;
    internal const int CleanPlayerStartupTimeoutMs = 30_000;

    private static readonly HashSet<string> StreamAllowHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "9anime.me.uk", "www.9anime.me.uk",
        "1anime.site", "www.1anime.site", "my.1anime.site",
        "megaplay.buzz", "megaplay.to", "megaplay.site", "megaplay-1.buzz", "megaplay-2.buzz", "megaplay.one", "megaf.cc",
        "vidwish.live", "www.vidwish.live",
        "kwik.cx", "kwik.si", "kwik.top",
        "watching.onl", "www.watching.onl",
        "vidcloud.fun", "vidcloud.co", "vidcloud-anime.cfd",
        "kisskh.co", "kisskh.me", "kisskh.ovh", "kisskh.net", "kisskh.in", "kisskh.megaplay.su", "kissasian.li",
        "filemoon.sx", "filemoon.to", "filemoon.in", "kerapoxy.cc",
        "mp4upload.com", "www.mp4upload.com",
        "streamtape.com", "streamtape.net", "streamtape.to",
        "dood.watch", "doodstream.com", "ds2play.com", "dood.to", "dood.so",
        "vidstream.pro", "mcloud.to", "vidplay.site",
        "gogoanime.me.uk", "blogger.com", "googleusercontent.com",
        "i0.wp.com", "i1.wp.com", "i2.wp.com", "i3.wp.com",
        "fonts.googleapis.com", "fonts.gstatic.com",
        "cdnjs.cloudflare.com", "ajax.googleapis.com", "code.jquery.com",

        "miruro.ro", "www.miruro.ro",
        "aniwatchtv.ro", "www.aniwatchtv.ro", "aniwatch.to", "aniwatchtv.to",
        "animekai.beer", "www.animekai.beer", "animekai.to",
        "animegg.org", "www.animegg.org",
        "streamzone1.site",
        "megaplay.su", "megavid.buzz", "www.megavid.buzz",
        "echovideo.ru", "play.echovideo.ru",
        "vhscdn.to",
        "savedly.net",
        "eclipseharbor.world", "emeralddrift.world",
        "gn1r5n.org", "myvidplay.com", "vidplay.online",
        "cdn.jwplayer.com",
        "1embed.buzz", "hls.1embed.buzz",

        "velvetcomet.top", "frozenecho.top", "nexabloom.top", "silentforge.top",
        "neonsummit.top",
        "silverorbit.top", "quavex.top", "qeltrix.top", "cloudatacdn.com", "vidcache.net", "statlytic.net",
        "kaa.lt", "krussdomi.com", "hls.krussdomi.com", "subst.krussdomi.com", "bl.krussdomi.com",
        "animenosub.to", "bysesayeveum.com", "r66nv9ed.com", "nova.upn.one", "vidmoly.net",
        "animeheaven.me", "cc.animeheaven.me", "ct.animeheaven.me", "ck.animeheaven.me", "rk.animeheaven.me",
        "anikototv.bz", "www.anikototv.bz",
        "vidtube.site", "www.vidtube.site",
        "justanime.to", "www.justanime.to", "core.justanime.to",
        "px.roburnt10.store",
        "anivault.bz", "www.anivault.bz", "lite.anivault.bz", "anivault.tv",
        "strm.cx",
        "lightmisthazel.top",
        "brightlight40.top",
        "windsummercomet.top",
        "owlwindcove92.top",
        "ferncove.top",
        OfflineVirtualHost,
    };

    private static readonly string[] StreamAllowHostSuffixes =
        StreamAllowHosts.Select(static allowed => "." + allowed).ToArray();


    private static readonly string[] TrustedEmbedPlayerHosts =
    [
        "9anime.me.uk",
        "1anime.site",
        "megaplay.buzz", "megaplay.to", "megaplay.site", "megaplay.su", "megaplay-1.buzz", "megaplay-2.buzz", "megaf.cc", "megaplay.one",
        "megavid.buzz",
        "vidwish.live",
        "kwik.cx", "kwik.si", "kwik.top",
        "watching.onl",
        "vidcloud.fun", "vidcloud.co", "vidcloud-anime.cfd",
        "kisskh.co", "kisskh.me", "kisskh.ovh", "kisskh.net", "kisskh.in", "kissasian.li", "kissasian.lu", "kissasian.cam",
        "filemoon.sx", "filemoon.to", "filemoon.in", "filemoon.link", "filemoon.wf", "filemoon.art", "kerapoxy.cc",
        "mp4upload.com", "mp4upload.net", "mp4upload.org",
        "streamtape.com", "streamtape.net", "streamtape.to", "streamtape.cc",
        "dood.watch", "doodstream.com", "doodstream.co", "ds2play.com", "dood.to", "dood.so", "dood.ws", "dood.pm",
        "vidstream.pro", "mcloud.to", "vidplay.site", "vidplay.online",
        "myvidplay.com",
        "megacloud.tv", "megacloud.club", "megacloud.cc",
        "rabbitstream.net", "rapid-cloud.co", "rapid-cloud.ru",
        "streamwish.to", "streamwish.com", "awish.pro", "dwish.pro", "mwish.pro", "wishembed.pro", "flaswish.com",
        "vidhide.com", "vidhidepro.com", "vidhidepre.com", "vidhidevip.com", "filelions.to", "filelions.online",
        "gogohd.net", "anihdplay.com", "playgo1.cc", "gogo-play.net", "embtaku.pro", "anitaku.to", "anitaku.so",
        "gogoanime.me.uk",
        "miruro.ro", "aniwatchtv.ro", "aniwatch.to", "aniwatchtv.to", "hianime.to", "kaido.to",
        "animekai.beer", "animekai.to", "anifast.co", "anifastcdn.info",
        "animegg.org",
        "streamzone1.site",
        "1embed.buzz",
        "vidmoly.to", "vidmoly.me", "vidmoly.net",
        "voe.sx", "voe-network.net",
        "mixdrop.co", "mixdrop.to", "mixdrop.sx", "mixdrop.bz",
        "luluvdo.com", "lulustream.com",
        "asianload.io", "asianload.net",
        "vizcloud.online", "vizcloud.co", "vizcloud.info",
        "vidsrc.me", "vidsrc.to", "vidsrc.net", "vidsrc.xyz",
        "echovideo.ru", "vhscdn.to", "gn1r5n.org",
        "kaa.lt", "krussdomi.com",
        "animenosub.to", "bysesayeveum.com", "nova.upn.one",
        "animeheaven.me", "cc.animeheaven.me", "ct.animeheaven.me", "ck.animeheaven.me", "rk.animeheaven.me",
        "anikototv.bz",
        "vidtube.site",
        "justanime.to", "core.justanime.to",
        "px.roburnt10.store",
        "anivault.bz", "anivault.tv", "strm.cx",
        "lightmisthazel.top",
        "brightlight40.top",
        "windsummercomet.top",
        "owlwindcove92.top",
        "ferncove.top",
    ];


    private static readonly string[] TrustedEmbedVerificationDocumentHosts =
    [
        "challenges.cloudflare.com",
    ];

    private static readonly string[] BlockHostFragments =
    [
        "doubleclick", "googlesyndication", "googleadservices", "adservice.google",
        "pagead2", "pagead", "adsystem", "adnxs", "adsrvr", "adform",
        "advertising.com", "adserver", "adserv", "adskeeper", "adsafeprotected",
        "popads", "popcash", "propellerads", "propellerclick", "exoclick", "exosrv",
        "juicyads", "trafficjunky", "tsyndicate", "outbrain", "taboola", "mgid",
        "histats", "scorecardresearch", "quantserve", "hotjar", "clarity.ms",
        "facebook.net", "connect.facebook", "analytics.google", "googletagmanager",
        "google-analytics", "segment.io", "mixpanel", "amplitude",
        "adsco", "adsterra", "hilltopads", "clickadu", "ad-maven", "admaven",
        "pushground", "pushalert", "onesignal", "pushwoosh",
        "notif", "popunder", "onclicka", "adex", "adcolony", "pubmatic",
        "openx", "rubiconproject", "criteo", "moatads", "amazon-adsystem",
        "zedo", "revcontent", "adblade", "bidvertiser", "smartadserver",
        "adcash", "acscdn.com", "clicksor", "infolinks", "media.net", "yandex.ru/ads",
        "yandexadexchange", "betweendigital", "adkernel", "adthrive",
        "browser-update", "fingerprint", "fraud", "clickaine", "trafficstars",
        "richads", "galaksion", "evadav",
        "monetag", "propush", "richpush", "pushok", "bidgear", "e-captcha",
        "topcreativeformat", "onclickprediction", "highcpmgate", "delivery-engine",
        "syndication", "sprout-ad", "ad-delivery", "adserverplus",
        "track.", "tracker.", "pixel.", "beacon.",
        "dvwztnx4ab3fl.cloudfront.net",
    ];


    private static readonly string[] KnownUnsafeEmbedRedirectHosts =
    [
        "llvpn.com",
        "nekostream.site",
        "bodegashunlike.com",
        "linkmansclate.com",
        "playmqoq.com",
    ];


    private static readonly string[] KnownUnsafeEmbedRedirectHostSuffixes =
        KnownUnsafeEmbedRedirectHosts.Select(static known => "." + known).ToArray();

    private static readonly string KnownIntrusiveEmbedOverlayGuardScript =
        BuildKnownIntrusiveEmbedOverlayGuardScript();

    // theme-audit-begin: WebView page chrome. Black keeps the player from flashing, and the text matches the app text tokens.
    private const string UnsafeEmbedFallbackHtml = """
<!DOCTYPE html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<style>html,body{margin:0;width:100%;height:100%;background:#000;color:#e8e8e8;font-family:Segoe UI,sans-serif}main{box-sizing:border-box;min-height:100%;display:grid;place-content:center;text-align:center;padding:28px}h1{font-size:19px;margin:0 0 10px}p{margin:0;color:#a9a9a9;font-size:13px;line-height:1.5;max-width:440px}</style>
</head><body><main><h1>Unsafe video provider blocked</h1><p>This provider redirected outside the verified player chain. Try another source.</p></main></body></html>
""";

    private const string PlaybackUnavailableHtml = """
<!DOCTYPE html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<style>html,body{margin:0;width:100%;height:100%;background:#000;color:#e8e8e8;font-family:Segoe UI,sans-serif}main{box-sizing:border-box;min-height:100%;display:grid;place-content:center;text-align:center;padding:28px}h1{font-size:19px;margin:0 0 10px}p{margin:0;color:#a9a9a9;font-size:13px;line-height:1.5;max-width:440px}</style>
</head><body><main><h1>Video unavailable</h1><p>This source did not provide a playable video for this episode. Try another source.</p></main></body></html>
""";
    // theme-audit-end

    [GeneratedRegex(@"/(ads?(erver|serv|vert|ystem)?|banner|popunder|popads|popcash|click|cpm|cpc|prebid|vast|vmap)([/\.?]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AdPathRegex();


    public AnimePlayerWindow(
        EpisodePlayInfo play,
        string? seriesTitle = null,
        string? coverUrl = null,
        IScraperService? scraper = null,
        IReadOnlyList<ChapterItem>? playlist = null,
        int playlistIndex = -1,
        string? preferredPlayerId = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        _play = play ?? throw new ArgumentNullException(nameof(play));
        _scraper = scraper;
        _site = play.Site;
        _seriesId = play.SeriesId;
        _playlist = playlist ?? Array.Empty<ChapterItem>();
        _playlistIndex = playlistIndex >= 0
            ? playlistIndex
            : FindPlaylistIndex(play.EpisodeId);
        _seriesTitle = string.IsNullOrWhiteSpace(seriesTitle) ? play.Title : seriesTitle.Trim();
        _coverUrl = coverUrl;
        _preferredPlayerId = NormalizePreferredPlayerId(preferredPlayerId);


        var savedProgress = WatchingProgressService.Instance.TryGetEpisode(_site, _seriesId, _play.EpisodeId);
        if (savedProgress is not null
            && savedProgress.PositionSec is double position
            && double.IsFinite(position)
            && position > 0)
        {
            _lastPlaybackPositionSec = Math.Clamp(position, 0, 86_400);
        }

        ApplyPlayTitle();
        UpdateNavButtons();
        Loaded += OnLoaded;
        ThemeService.ThemeChanged += OnThemeChanged;
        ApplyWebViewBackground();
    }

    private readonly string _preferredPlayerId = "auto";

    private static string NormalizePreferredPlayerId(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return Regex.IsMatch(normalized, @"^[a-z][a-z0-9_-]{0,23}$") ? normalized : "auto";
    }

    internal static bool UsesPipeServerSelection(string? site)
    {
        var tag = (site ?? string.Empty).Trim();
        return tag.Equals("aniwatch", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("kaa", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("animeheaven", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("anikoto", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("justanime", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("anivault", StringComparison.OrdinalIgnoreCase);
    }

    private string BuildPreferredPlayerEpisodeId(string? episodeId)
    {
        var id = (episodeId ?? string.Empty).Trim();
        var usesPipeServer = UsesPipeServerSelection(_site);

        if (string.Equals(_preferredPlayerId, "auto", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(id)
            || (usesPipeServer && id.Contains('|')))
        {
            return id;
        }

        if (usesPipeServer)
        {
            return id + "|" + _preferredPlayerId;
        }

        if (string.Equals(_site, "nineanimeme", StringComparison.OrdinalIgnoreCase))
        {
            return id.Split('#', 2)[0] + "#server=" + _preferredPlayerId;
        }

        return id;
    }

    private int FindPlaylistIndex(string episodeId)
    {
        if (_playlist.Count == 0 || string.IsNullOrWhiteSpace(episodeId))
        {
            return -1;
        }

        for (var i = 0; i < _playlist.Count; i++)
        {
            if (string.Equals(_playlist[i].Id, episodeId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private void ApplyPlayTitle()
    {
        var cleanSeries = CleanEmDashes(_seriesTitle);
        var cleanEpisode = CleanEmDashes(_play.Title);
        Title = string.IsNullOrWhiteSpace(cleanSeries)
            ? cleanEpisode
            : $"{cleanSeries} - {cleanEpisode}";
        TitleText.Text = Title;
    }

    private static string CleanEmDashes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return text.Replace("—", "-").Replace("–", "-").Trim();
    }


    private static void SetPlaybackStatus(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            AppLogger.Info("anime.player.status", message);
        }
    }

    private void RunOnPlayerUiThread(Action action)
    {
        if (_closed || action is null)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            try
            {
                action();
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        try
        {
            Dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void ShowPlayerLoading(string status)
    {
        RunOnPlayerUiThread(() =>
        {
            if (_closed)
            {
                return;
            }

            PlayerLoadingText.Text = string.IsNullOrWhiteSpace(status) ? "Loading episode…" : status;
            PlayerErrorOverlay.Visibility = Visibility.Collapsed;
            PlayerLoadingOverlay.Visibility = Visibility.Visible;
            Browser.Visibility = Visibility.Collapsed;
        });
    }

    private void HidePlayerLoading()
    {
        RunOnPlayerUiThread(() =>
        {
            if (_closed)
            {
                return;
            }

            PlayerLoadingOverlay.Visibility = Visibility.Collapsed;
            if (PlayerErrorOverlay.Visibility != Visibility.Visible)
            {
                Browser.Visibility = Visibility.Visible;
            }
        });
    }

    private void ShowPlayerError(string detail, int retryEpisodeIndex = -1)
    {
        RunOnPlayerUiThread(() =>
        {
            if (_closed)
            {
                return;
            }

            _playerRetryEpisodeIndex = retryEpisodeIndex;
            PlayerErrorDetailText.Text = string.IsNullOrWhiteSpace(detail)
                ? "Video failed to load. Try again."
                : detail;
            PlayerLoadingOverlay.Visibility = Visibility.Collapsed;
            Browser.Visibility = Visibility.Collapsed;
            PlayerErrorOverlay.Visibility = Visibility.Visible;
        });
    }

    private void HidePlayerError()
    {
        RunOnPlayerUiThread(() =>
        {
            if (_closed)
            {
                return;
            }

            PlayerErrorOverlay.Visibility = Visibility.Collapsed;
        });
    }

    private void UpdateNavButtons()
    {
        var hasList = _playlist.Count > 0 && _playlistIndex >= 0;
        var canResolveEpisodes = _scraper is not null;
        PrevEpisodeButton.IsEnabled = hasList && _playlistIndex < _playlist.Count - 1 && canResolveEpisodes;
        NextEpisodeButton.IsEnabled = hasList && _playlistIndex > 0 && canResolveEpisodes;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (_closed || _playerLifetimeCts.IsCancellationRequested) return;
        ShowPlayerLoading("Loading episode…");
        try
        {


            await NavigateToCurrentPlayAsync();
        }
        catch (Exception ex)
        {
            ReportWebViewStartupFailure(ex, "the anime player");
        }
    }

    private void BeginWatchingAnalyticsSession()
    {
        try
        {
            EndWatchingAnalyticsSession();
            _watchSite = _play.Site ?? string.Empty;
            _watchSeriesId = _play.SeriesId ?? string.Empty;
            _watchEpisodeId = _play.EpisodeId ?? string.Empty;
            _watchTitle = _play.Title ?? string.Empty;
            _watchPercent = null;
            _watchRate = null;
            _watchSubtitle = string.Empty;
            _watchEnded = false;
            _watchSessionOpen = !string.IsNullOrWhiteSpace(_watchSeriesId)
                && !string.IsNullOrWhiteSpace(_watchEpisodeId);
            _analyticsSessionToken = ReadingAnalyticsService.Instance.BeginChapterSession(
                _watchSite,
                _watchSeriesId,
                _watchEpisodeId,
                _watchTitle,
                _seriesTitle,
                _coverUrl ?? "");
        }
        catch { }
    }

    private void FinishWatchingActivity()
    {
        if (!_watchSessionOpen)
        {
            return;
        }

        _watchSessionOpen = false;
        var percent = _watchEnded ? 100 : _watchPercent;
        var completed = _watchEnded || percent >= 90;
        ActivityTrackingService.Instance.Record(
            ActivityTrackingService.BucketWatching,
            completed ? ActivityTrackingService.EventCompletion : ActivityTrackingService.EventDropoff,
            site: _watchSite,
            seriesId: _watchSeriesId,
            itemId: _watchEpisodeId,
            itemName: _watchTitle,
            progressPercent: percent,
            playbackSpeed: _watchRate,
            subtitleLanguage: _watchSubtitle);
        ActivityTrackingService.Instance.Record(
            ActivityTrackingService.BucketWatching,
            ActivityTrackingService.EventPlayback,
            site: _watchSite,
            seriesId: _watchSeriesId,
            itemId: _watchEpisodeId,
            itemName: _watchTitle,
            progressPercent: percent,
            playbackSpeed: _watchRate,
            subtitleLanguage: _watchSubtitle);
    }

    private void EndWatchingAnalyticsSession()
    {
        try
        {
            FinishWatchingActivity();
            if (_analyticsSessionToken != Guid.Empty)
            {
                ReadingAnalyticsService.Instance.EndChapterSession(_analyticsSessionToken);
                _analyticsSessionToken = Guid.Empty;
            }
        }
        catch { }
    }

    private void PublishWatchingPresence()
    {
        try
        {
            DiscordRichPresenceService.Instance.PublishWatchingPresence(
                _seriesTitle,
                _play.Title,
                _site,
                _coverUrl);
        }
        catch { }
    }

    private async Task NavigateToCurrentPlayAsync(bool resetUnsafeProviderRecovery = true)
    {
        if (_closed || _playerLifetimeCts.IsCancellationRequested) return;
        CancelEmbedPlaybackWatch();
        var gen = ++_loadGeneration;
        Volatile.Write(ref _mediaErrorFallbackInFlight, 0);
        Volatile.Write(ref _unsafeEmbedFallbackInFlight, 0);
        if (resetUnsafeProviderRecovery)
        {
            Volatile.Write(ref _streamRefreshAttempted, 0);
        }
        ApplyPlayTitle();
        UpdateNavButtons();
        ShowPlayerLoading("Loading episode…");
        SaveProgress(persistImmediately: true);
        PublishWatchingPresence();
        BeginWatchingAnalyticsSession();

        string? localPath = null;
        try
        {
            localPath = OfflineAnimeService.Instance.TryGetLocalVideoPath(
                _play.Site, _play.SeriesId, _play.EpisodeId);
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
        {
            if (gen != _loadGeneration) return;
            SetPlaybackStatus("Playing offline (HTML5)…");
            AppLogger.Info("anime.player", "Offline HTML5 media selected.");
            var offlineIntroIntervals = await ResolveAutomaticIntroIntervalsAsync();
            if (gen != _loadGeneration) return;
            await StartCleanHtml5PlayerAsync(
                localPath,
                isLocalFile: true,
                automaticIntroIntervals: offlineIntroIntervals,
                expectedGenerationOverride: gen);
            return;
        }


        if (!string.IsNullOrWhiteSpace(_play.StreamUrl))
        {
            if (gen != _loadGeneration) return;
            var stream = _play.StreamUrl!;

            if (IsLocalMediaPath(stream))
            {
                var path = ToLocalFilesystemPath(stream);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    SetPlaybackStatus("Playing offline (HTML5)…");
                    var localFileIntroIntervals = await ResolveAutomaticIntroIntervalsAsync();
                    if (gen != _loadGeneration) return;
                    await StartCleanHtml5PlayerAsync(
                        path,
                        isLocalFile: true,
                        automaticIntroIntervals: localFileIntroIntervals,
                        expectedGenerationOverride: gen);
                    return;
                }
            }

            _mediaReferer = SelectPlaybackReferer(
                _play.StreamReferer, _play.EmbedUrl, _play.PageUrl, stream);
            AppLogger.Info(
                "anime.player",
                $"Online stream site={_play.Site} ep={_play.EpisodeId} target={DescribeExternalUrl(stream)} referer={DescribeExternalUrl(_mediaReferer)}");

            SetPlaybackStatus(IsLikelyHlsStreamUrl(stream)
                ? "Playing HLS (HTML5 + hls.js)…"
                : "Playing (HTML5 controls) · popup protection…");
            var automaticIntroIntervals = await ResolveAutomaticIntroIntervalsAsync();
            if (gen != _loadGeneration) return;
            await StartCleanHtml5PlayerAsync(
                stream,
                isLocalFile: false,
                automaticIntroIntervals: automaticIntroIntervals,
                expectedGenerationOverride: gen);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_play.EmbedUrl))
        {


            if (IsTrustedEmbedPlayerUrl(_play.EmbedUrl))
            {
                if (gen != _loadGeneration) return;
                SetPlaybackStatus("Playing episode (HTML5 embed)…");
                AppLogger.Info("anime.player", $"Loading dedicated embed target={DescribeExternalUrl(_play.EmbedUrl)}");
                await StartEmbedPlayerAsync(_play.EmbedUrl);
                return;
            }

            AppLogger.Warn("anime.player", $"Rejected unverified embed target={DescribeExternalUrl(_play.EmbedUrl)}");
            ShowPlaybackUnavailable("This video server is not verified and was blocked. Choose another server.");
            return;
        }

        if (gen != _loadGeneration) return;
        AppLogger.Warn(
            "anime.player",
            $"No direct HTML5 stream site={_play.Site} ep={_play.EpisodeId}");
        ShowPlaybackUnavailable("This source has no playable video for this episode.");
    }

    private void ShowPlaybackUnavailable(string status)
    {
        CancelEmbedPlaybackWatch();
        _awaitingCleanPlayerPlayback = false;
        if (_isFullscreen)
        {
            ExitFullscreen();
        }
        SetPlaybackStatus(status);
        _isEmbedMode = false;
        _mediaReferer = null;
        ShowPlayerError(status);
        if (_core is null || _closed)
        {
            return;
        }

        try
        {
            NavigateToAppDocument(PlaybackUnavailableHtml);
        }
        catch { }
    }

    private static string? GetHostOrigin(string? urlOrPath)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath)) return null;
        try
        {
            if (urlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = new Uri(urlOrPath);
                return $"{uri.Scheme}://{uri.Host}/";
            }
        }
        catch { }
        return null;
    }

    private static bool IsLocalMediaPath(string urlOrPath)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath)) return false;
        if (urlOrPath.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            if (Path.IsPathRooted(urlOrPath) && File.Exists(urlOrPath)) return true;
        }
        catch { }

        return false;
    }

    private static string? ToLocalFilesystemPath(string urlOrPath)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath)) return null;
        if (urlOrPath.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            try { return new Uri(urlOrPath).LocalPath; } catch { return null; }
        }

        return urlOrPath;
    }


    private const string SpriteCaptionGuardScript = """
<script>
(function(){
  var v=document.getElementById('v');
  if(!v||!v.textTracks)return;
  function isSpriteCue(text){
    var s=String(text||'');
    return /#xywh=/i.test(s)||/(?:^|[\s\/])sprite\.(?:jpe?g|png|webp)\b/i.test(s)||/thumbnails?\.(?:vtt|jpe?g|png|webp)\b/i.test(s);
  }
  function suppress(){
    var list=v.textTracks;
    for(var i=0;i<list.length;i++){
      var track=list[i];
      var meta=((track.label||'')+' '+(track.language||'')).toLowerCase();
      if(meta.indexOf('thumb')>=0||meta.indexOf('sprite')>=0||meta.indexOf('preview')>=0){
        track.mode='disabled';
        continue;
      }
      var cues=track.cues;
      if(!cues||!cues.length)continue;
      var drop=[];
      for(var c=0;c<cues.length;c++){if(isSpriteCue(cues[c].text))drop.push(cues[c]);}
      if(!drop.length)continue;
      if(drop.length===cues.length){track.mode='disabled';continue;}
      for(var d=0;d<drop.length;d++){try{track.removeCue(drop[d]);}catch(_){}}
    }
  }
  function watch(track){
    if(!track||track.__spriteWatch)return;
    track.__spriteWatch=true;
    track.addEventListener('cuechange',suppress);
  }
  v.textTracks.addEventListener('addtrack',function(e){watch(e.track);suppress();});
  for(var i=0;i<v.textTracks.length;i++)watch(v.textTracks[i]);
  v.addEventListener('loadedmetadata',suppress);
  suppress();
})();
</script>
""";

    // Providers such as KickAssAnime serve SubRip (.srt) caption files, which
    // Chromium silently ignores in <track> elements. Convert those to WebVTT
    // via blob URLs so they render; failures keep the original URL untouched.
    private const string SrtToVttCaptionScript = """
<script>
(function(){
  var v=document.getElementById('v');
  if(!v)return;
  function needsConversion(src){
    if(/^blob:/i.test(src))return false;
    var path=String(src||'').split('?',1)[0].split('#',1)[0].toLowerCase();
    return path.slice(-4)==='.srt';
  }
  function srtToVtt(text){
    var body=String(text||'').replace(/^\uFEFF/,'').replace(/\r\n?/g,'\n');
    if(/^\s*<!doctype/i.test(body)||/<\s*html[\s>]/i.test(body))return '';
    if(/^\s*WEBVTT/i.test(body))return body;
    if(body.indexOf('-->')<0)return '';
    body=body.replace(/(\d{2}:\d{2}:\d{2}),(\d{3})/g,'$1.$2');
    body=body.replace(/<\/?font[^>]*>/gi,'');
    return 'WEBVTT\n\n'+body;
  }
  function convert(track){
    if(!track||track.__vttConverted)return;
    var src=track.getAttribute('src')||'';
    if(!needsConversion(src))return;
    track.__vttConverted=true;
    fetch(src,{mode:'cors',credentials:'omit'}).then(function(resp){
      if(!resp||!resp.ok)throw new Error('track-fetch');
      return resp.text();
    }).then(function(text){
      var vtt=srtToVtt(text);
      if(!vtt)return;
      var url=URL.createObjectURL(new Blob([vtt],{type:'text/vtt'}));
      var fresh=document.createElement('track');
      fresh.kind=track.kind||'subtitles';
      if(track.srclang)fresh.srclang=track.srclang;
      if(track.label)fresh.label=track.label;
      if(track.hasAttribute('default'))fresh.setAttribute('default','');
      fresh.src=url;
      track.parentNode.insertBefore(fresh,track.nextSibling);
      track.remove();
    }).catch(function(){});
  }
  function convertAll(){
    var list=v.querySelectorAll('track[src]');
    for(var i=0;i<list.length;i++)convert(list[i]);
  }
  if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',convertAll);
  else convertAll();
})();
</script>
""";

    private async Task StartCleanHtml5PlayerAsync(
        string mediaUrlOrPath,
        bool isLocalFile = false,
        IReadOnlyList<AnimeSkipInterval>? automaticIntroIntervals = null,
        int? expectedGenerationOverride = null)
    {
        var expectedLoadGeneration = expectedGenerationOverride ?? Volatile.Read(ref _loadGeneration);
        var isLocalMedia = isLocalFile || IsLocalMediaPath(mediaUrlOrPath);

        _isEmbedMode = false;
        Browser.Visibility = Visibility.Visible;

        try
        {
            await EnsureWebViewReadyAsync();
            if (!IsCurrentLoad(expectedLoadGeneration) || _core is null) return;

            ClearEmbeddedAutoSkipScript();

            string playUrl;
            if (isLocalMedia)
            {
                var path = ToLocalFilesystemPath(mediaUrlOrPath) ?? mediaUrlOrPath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    ShowPlaybackUnavailable("Offline video file missing.");
                    return;
                }

                var mapped = MapLocalFileToVirtualHostUrl(path);
                if (string.IsNullOrWhiteSpace(mapped))
                {
                    ShowPlaybackUnavailable("Could not map offline video for player.");
                    return;
                }

                playUrl = mapped;
            }
            else
            {
                var isSafeMediaTarget = IsSafeExternalNavigationUrl(mediaUrlOrPath)
                    && !IsKnownUnsafeEmbedRedirectUrl(mediaUrlOrPath);
                var hostLookup = ExternalNavigationHost.Blocked;
                if (isSafeMediaTarget)
                {
                    try
                    {
                        hostLookup = await ClassifyExternalNavigationHostAsync(
                            mediaUrlOrPath,
                            _playerLifetimeCts.Token).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (_closed || _playerLifetimeCts.IsCancellationRequested)
                    {
                        return;
                    }
                }

                if (!IsCurrentLoad(expectedLoadGeneration) || _core is null)
                {
                    return;
                }

                if (hostLookup != ExternalNavigationHost.Public)
                {
                    AppLogger.Warn("anime.player", $"Clean player rejected media target={DescribeExternalUrl(mediaUrlOrPath)} lookup={hostLookup}");
                    ShowPlaybackUnavailable(hostLookup == ExternalNavigationHost.TimedOut
                        ? "Video provider did not respond. Try another source."
                        : "Unsafe video provider blocked. Try another source.");
                    return;
                }


                ClearOfflineVirtualHostMapping();
                playUrl = mediaUrlOrPath;
            }

            var isHls = IsLikelyHlsStreamUrl(playUrl);


            var jsUrl = SerializePlayerSourceForScript(playUrl);
            var jsResumePosition = JsonSerializer.Serialize(_lastPlaybackPositionSec ?? 0d);
            var jsLoadGeneration = JsonSerializer.Serialize(expectedLoadGeneration);
            var jsPreferDubAudio = JsonSerializer.Serialize(
                (_play.EpisodeId ?? string.Empty).Contains("#dub", StringComparison.OrdinalIgnoreCase));
            var jsAutomaticIntroIntervals = JsonSerializer.Serialize((automaticIntroIntervals ?? [])
                .Select(interval => new { start = interval.StartSeconds, end = interval.EndSeconds, length = interval.ReferenceEpisodeLengthSeconds }));
            var captionTracksHtml = BuildCaptionTrackHtml(_play.SubtitleTracks);
            var crossOriginAttribute = ShouldUseAnonymousCrossOrigin(captionTracksHtml) ? " crossorigin=\"anonymous\"" : string.Empty;

            var hlsBoot = isHls
                ? """
<script src="https://cdnjs.cloudflare.com/ajax/libs/hls.js/1.5.17/hls.min.js"></script>
<script>
(function(){
  var v=document.getElementById('v');
  var src=__SRC__;
  var resumeAt=__RESUME__;
  var playerLoadGeneration=__LOAD_GENERATION__,preferDubAudio=__PREFER_DUB_AUDIO__,automaticIntroIntervals=__AUTO_SKIP_INTERVALS__,allowAutoSkip=resumeAt<=0,skippedIntervals={};
  function maybeAutoSkip(){if(!allowAutoSkip||!isFinite(v.duration)||v.duration<=1)return;for(var i=0;i<automaticIntroIntervals.length;i++){var item=automaticIntroIntervals[i]||{},offset=item.length>0?v.duration-item.length:0,start=Math.max(0,item.start+offset),end=Math.min(v.duration-1,item.end+offset);if(!skippedIntervals[i]&&end>start&&v.currentTime>=start&&v.currentTime<end){skippedIntervals[i]=true;v.currentTime=end;send('intro-skipped',{position:end});return;}}}
  function restorePosition(){if(resumeAt>0&&isFinite(v.duration)&&v.duration>0){allowAutoSkip=false;v.currentTime=Math.min(resumeAt,Math.max(0,v.duration-0.5));}resumeAt=0;maybeAutoSkip();}
  v.addEventListener('loadedmetadata',restorePosition,{once:true});
  function send(t,extra){try{if(window.chrome&&chrome.webview&&chrome.webview.postMessage){chrome.webview.postMessage(JSON.stringify(Object.assign({type:t,t:Date.now(),g:playerLoadGeneration},extra||{})));}}catch(e){}}
  
  function wireKeys(){
    document.addEventListener('keydown',function(e){
      if(e.ctrlKey||e.altKey||e.metaKey)return;
      if(e.key==='F11'||e.key==='f'||e.key==='F'){e.preventDefault();e.stopPropagation();send('f11');}
      else if(e.key==='Escape'){send('esc');}
      else if(e.key===' '||e.code==='Space'||e.key==='k'||e.key==='K'){e.preventDefault();if(v.paused)v.play();else v.pause();}
      else if(e.key==='ArrowLeft'){e.preventDefault();v.currentTime=Math.max(0,v.currentTime-(e.shiftKey?10:5));}
      else if(e.key==='ArrowRight'){e.preventDefault();v.currentTime=Math.min(v.duration||1e9,v.currentTime+(e.shiftKey?10:5));}
      else if(e.key==='j'||e.key==='J'){e.preventDefault();v.currentTime=Math.max(0,v.currentTime-10);}
      else if(e.key==='l'||e.key==='L'){e.preventDefault();v.currentTime=Math.min(v.duration||1e9,v.currentTime+10);}
      else if(e.key==='ArrowUp'){e.preventDefault();v.volume=Math.min(1,v.volume+0.05);v.muted=false;}
      else if(e.key==='ArrowDown'){e.preventDefault();v.volume=Math.max(0,v.volume-0.05);}
      else if(e.key==='m'||e.key==='M'){e.preventDefault();v.muted=!v.muted;}
      else if((e.key==='n'||e.key==='N')&&!e.ctrlKey)send('next');
      else if((e.key==='p'||e.key==='P')&&!e.ctrlKey)send('prev');
    },true);
  }
  v.addEventListener('playing',function(){send('playing');});
  var lastProgress=0;
  function reportProgress(){var now=Date.now();if(now-lastProgress<5000)return;lastProgress=now;var sub='';try{var tracks=v.textTracks;if(tracks){for(var i=0;i<tracks.length;i++){if(tracks[i]&&tracks[i].mode==='showing'){sub=tracks[i].language||tracks[i].label||'';break;}}}}catch(err){}send('progress',{position:isFinite(v.currentTime)?Math.max(0,v.currentTime):0,duration:isFinite(v.duration)?Math.max(0,v.duration):0,playbackRate:isFinite(v.playbackRate)?v.playbackRate:1,subtitleLanguage:String(sub||'').slice(0,32)});}
  v.addEventListener('timeupdate',reportProgress);
  v.addEventListener('timeupdate',maybeAutoSkip);
  v.addEventListener('pause',function(){lastProgress=0;reportProgress();});
  v.addEventListener('ended',function(){send('ended');});
  wireKeys();

  // hls.js reports fatal errors after its own retry. The video element also
  // fires error while that retry runs, and treating it as fatal aborts playback.
  if(window.Hls&&Hls.isSupported()){
    class KotocdnLoader extends Hls.DefaultConfig.loader {
      constructor(config) {
        super(config);
        var load = this.load.bind(this);
        this.load = function(context, cfg, callbacks) {
          var origSuccess = callbacks.onSuccess;
            callbacks.onSuccess = function(response, stats, ctx, networkDetails) {
            try {
              if (response && typeof response.data === 'string' && response.data.indexOf('#EXTM3U') !== -1) {
                var lines = response.data.split(/\r?\n/);
                var kept = [];
                for (var n = 0; n < lines.length; n++) {
                  var low = lines[n].toLowerCase();
                  var adLine = low.indexOf('doubleclick') >= 0 || low.indexOf('googlesyndication') >= 0
                    || low.indexOf('adservice.google') >= 0 || low.indexOf('/vast') >= 0
                    || low.indexOf('vmap') >= 0 || low.indexOf('adsystem') >= 0
                    || low.indexOf('/ads/') >= 0 || low.indexOf('popads') >= 0
                    || low.indexOf('exoclick') >= 0 || low.indexOf('popunder') >= 0;
                  if (adLine) {
                    if (kept.length && kept[kept.length - 1].toLowerCase().indexOf('#extinf') === 0) kept.pop();
                    continue;
                  }
                  kept.push(lines[n]);
                }
                response.data = kept.join('\n');
              }
              if (response && response.data instanceof ArrayBuffer) {
                var u8 = new Uint8Array(response.data);
                var isPng = u8.length > 252 && u8[0] === 0x89 && u8[1] === 0x50 && u8[2] === 0x4e && u8[3] === 0x47;
                if (isPng) {
                  var offset = 0;
                  for (var i = 0; i < Math.min(u8.length - 376, 2048); i++) {
                    if (u8[i] === 0x47 && u8[i + 188] === 0x47 && u8[i + 376] === 0x47) {
                      offset = i;
                      break;
                    }
                  }
                  if (offset > 0) {
                    response.data = response.data.slice(offset);
                  }
                }
              }
            } catch (_) {}
            origSuccess(response, stats, ctx, networkDetails);
          };
          load(context, cfg, callbacks);
        };
      }
    }
    var hls=new Hls({
      // Keep HLS transmuxing off the WebView UI thread. The clean player CSP
      // explicitly permits only its own blob worker, not arbitrary worker hosts.
      enableWorker:true,
      lowLatencyMode:false,
      loader:KotocdnLoader,
      fMP4Loader:KotocdnLoader,
      pLoader:KotocdnLoader
    });
    hls.loadSource(src);
    hls.attachMedia(v);
    function isSpriteHlsTrack(track){
      var blob = (((track && track.name) || '') + ' ' + ((track && track.url) || '') + ' ' + ((track && track.lang) || '')).toLowerCase();
      return blob.indexOf('thumb') >= 0 || blob.indexOf('sprite') >= 0 || blob.indexOf('/preview/') >= 0 || blob.indexOf('#xywh=') >= 0;
    }
    hls.on(Hls.Events.AUDIO_TRACKS_UPDATED,function(_event,data){
      var tracks = (data && data.audioTracks) || [];
      if (tracks.length < 2) return;
      var target = preferDubAudio ? ['eng','en','english'] : ['jpn','ja','japanese'];
      for (var i = 0; i < tracks.length; i++) {
        var lang = ((tracks[i] && tracks[i].lang) || '').toLowerCase();
        var name = ((tracks[i] && tracks[i].name) || '').toLowerCase();
        if (target.indexOf(lang) >= 0 || target.indexOf(name) >= 0) {
          if (hls.audioTrack !== i) hls.audioTrack = i;
          return;
        }
      }
    });
    hls.on(Hls.Events.SUBTITLE_TRACKS_UPDATED,function(_event,data){
      var tracks = (data && data.subtitleTracks) || [];
      var current = hls.subtitleTrack;
      if (current >= 0 && tracks[current] && isSpriteHlsTrack(tracks[current])) {
        var pick = -1;
        for (var i = 0; i < tracks.length; i++) {
          if (!isSpriteHlsTrack(tracks[i])) { pick = i; break; }
        }
        hls.subtitleTrack = pick;
      }
    });
    hls.on(Hls.Events.MANIFEST_PARSED,function(){
        v.play().catch(function(){
        v.muted=true;
        v.play().catch(function(){});
      });
    });
    var retriedNetwork=false;
    var retriedMedia=false;
    hls.on(Hls.Events.ERROR,function(_event,data){
      if(!data||!data.fatal)return;
      if(data.type===Hls.ErrorTypes.NETWORK_ERROR&&!retriedNetwork){
        retriedNetwork=true;
        hls.startLoad();
      }else if(data.type===Hls.ErrorTypes.MEDIA_ERROR&&!retriedMedia){
        retriedMedia=true;
        hls.recoverMediaError();
      }else{
        try{hls.destroy();}catch(_){}
        send('media-error',{code:-5});
      }
    });
  }else if(v.canPlayType('application/vnd.apple.mpegurl')){
    v.addEventListener('error',function(){send('media-error',{code:v.error?v.error.code:-1});});
    v.src=src;
    v.play().catch(function(){ v.muted=true; v.play().catch(function(){}); });
  }else{
    send('media-error',{code:-4});
  }
})();
</script>
""".Replace("__SRC__", jsUrl).Replace("__RESUME__", jsResumePosition).Replace("__LOAD_GENERATION__", jsLoadGeneration).Replace("__PREFER_DUB_AUDIO__", jsPreferDubAudio).Replace("__AUTO_SKIP_INTERVALS__", jsAutomaticIntroIntervals)
                : null;

            var progressiveBoot = !isHls
                ? """
<script>
(function(){
  var v=document.getElementById('v');
  var src=__SRC__;
  var resumeAt=__RESUME__;
  var playerLoadGeneration=__LOAD_GENERATION__,preferDubAudio=__PREFER_DUB_AUDIO__,automaticIntroIntervals=__AUTO_SKIP_INTERVALS__,allowAutoSkip=resumeAt<=0,skippedIntervals={};
  function maybeAutoSkip(){if(!allowAutoSkip||!isFinite(v.duration)||v.duration<=1)return;for(var i=0;i<automaticIntroIntervals.length;i++){var item=automaticIntroIntervals[i]||{},offset=item.length>0?v.duration-item.length:0,start=Math.max(0,item.start+offset),end=Math.min(v.duration-1,item.end+offset);if(!skippedIntervals[i]&&end>start&&v.currentTime>=start&&v.currentTime<end){skippedIntervals[i]=true;v.currentTime=end;send('intro-skipped',{position:end});return;}}}
  function restorePosition(){if(resumeAt>0&&isFinite(v.duration)&&v.duration>0){allowAutoSkip=false;v.currentTime=Math.min(resumeAt,Math.max(0,v.duration-0.5));}resumeAt=0;maybeAutoSkip();}
  v.addEventListener('loadedmetadata',restorePosition,{once:true});
  function send(t,extra){try{chrome.webview.postMessage(JSON.stringify(Object.assign({type:t,g:playerLoadGeneration},extra||{})));}catch(e){}}
  document.addEventListener('keydown',function(e){
    if(e.ctrlKey||e.altKey||e.metaKey)return;
    if(e.key==='F11'||e.key==='f'||e.key==='F'){e.preventDefault();e.stopPropagation();send('f11');}
    else if(e.key==='Escape'){send('esc');}
    else if(e.key===' '||e.code==='Space'||e.key==='k'||e.key==='K'){e.preventDefault();if(v.paused)v.play();else v.pause();}
    else if(e.key==='ArrowLeft'){e.preventDefault();v.currentTime=Math.max(0,v.currentTime-(e.shiftKey?10:5));}
    else if(e.key==='ArrowRight'){e.preventDefault();v.currentTime=Math.min(v.duration||1e9,v.currentTime+(e.shiftKey?10:5));}
    else if(e.key==='j'||e.key==='J'){e.preventDefault();v.currentTime=Math.max(0,v.currentTime-10);}
    else if(e.key==='l'||e.key==='L'){e.preventDefault();v.currentTime=Math.min(v.duration||1e9,v.currentTime+10);}
    else if(e.key==='ArrowUp'){e.preventDefault();v.volume=Math.min(1,v.volume+0.05);v.muted=false;}
    else if(e.key==='ArrowDown'){e.preventDefault();v.volume=Math.max(0,v.volume-0.05);}
    else if(e.key==='m'||e.key==='M'){e.preventDefault();v.muted=!v.muted;}
    else if(e.key==='Home'){e.preventDefault();v.currentTime=0;}
    else if(e.key==='End'){e.preventDefault();if(isFinite(v.duration))v.currentTime=Math.max(0,v.duration-0.5);}
    else if(e.key>='0'&&e.key<='9'){e.preventDefault();if(isFinite(v.duration))v.currentTime=v.duration*(parseInt(e.key,10)/10);}
    else if((e.key==='n'||e.key==='N')&&!e.ctrlKey)send('next');
    else if((e.key==='p'||e.key==='P')&&!e.ctrlKey)send('prev');
  },true);
  v.addEventListener('error',function(){send('media-error',{code:v.error?v.error.code:-1});});
  v.addEventListener('playing',function(){send('playing');});
  v.addEventListener('ended',function(){send('ended');});
  var lastProgress=0;
  function reportProgress(){var now=Date.now();if(now-lastProgress<5000)return;lastProgress=now;var sub='';try{var tracks=v.textTracks;if(tracks){for(var i=0;i<tracks.length;i++){if(tracks[i]&&tracks[i].mode==='showing'){sub=tracks[i].language||tracks[i].label||'';break;}}}}catch(err){}send('progress',{position:isFinite(v.currentTime)?Math.max(0,v.currentTime):0,duration:isFinite(v.duration)?Math.max(0,v.duration):0,playbackRate:isFinite(v.playbackRate)?v.playbackRate:1,subtitleLanguage:String(sub||'').slice(0,32)});}
  v.addEventListener('timeupdate',reportProgress);
  v.addEventListener('timeupdate',maybeAutoSkip);
  v.addEventListener('pause',function(){lastProgress=0;reportProgress();});
  v.src=src;
  var p=v.play();
  if(p&&p.catch)p.catch(function(){ v.muted=true; v.play().catch(function(){}); });
})();
</script>
""".Replace("__SRC__", jsUrl).Replace("__RESUME__", jsResumePosition).Replace("__LOAD_GENERATION__", jsLoadGeneration).Replace("__PREFER_DUB_AUDIO__", jsPreferDubAudio).Replace("__AUTO_SKIP_INTERVALS__", jsAutomaticIntroIntervals)
                : null;

            // theme-audit-begin: WebView player page. The host background stays black so video letterboxing matches the chrome.
            var html =
                "<!DOCTYPE html><html><head><meta charset=\"utf-8\">" +
                "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
                "<meta http-equiv=\"Content-Security-Policy\" content=\"" + CleanPlayerContentSecurityPolicy + "\">" +
                "<style>" +
                "html,body{margin:0;padding:0;height:100%;background:#000;overflow:hidden}" +
                "video{width:100%;height:100%;object-fit:contain;background:#000;outline:none}" +
                "#msg{position:absolute;left:0;right:0;bottom:12%;text-align:center;color:#a9a9a9;" +
                "font:13px Segoe UI,sans-serif;display:none;padding:0 16px}" +
                "</style></head><body>" +
                "<video id=\"v\" controls autoplay playsinline preload=\"auto\"" + crossOriginAttribute + ">" + captionTracksHtml + "</video>" +
                "<div id=\"msg\"></div>" +
                BuildCleanPlayerStartupWatchdogScript(expectedLoadGeneration) +
                SpriteCaptionGuardScript +
                SrtToVttCaptionScript +
                (hlsBoot ?? progressiveBoot ?? "") +
                "</body></html>";
            // theme-audit-end

            if (!IsCurrentLoad(expectedLoadGeneration)) return;
            _awaitingCleanPlayerPlayback = true;
            NavigateToAppDocument(html);
            SetPlaybackStatus("HTML5 player ready");
            AppLogger.Info("anime.player", $"Clean HTML5 player started target={DescribeExternalUrl(playUrl)} hls={isHls}");
        }
        catch (OperationCanceledException) when (_closed || _playerLifetimeCts.IsCancellationRequested)
        {

        }
        catch (Exception ex)
        {
            if (!IsCurrentLoad(expectedLoadGeneration))
            {
                return;
            }
            ReportWebViewStartupFailure(ex, "HTML5 video playback");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private string? MapLocalFileToVirtualHostUrl(string absolutePath)
    {
        try
        {
            if (_core is null) return null;
            var dir = Path.GetDirectoryName(absolutePath);
            var name = Path.GetFileName(absolutePath);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(name)) return null;

            var mapDir = StageSingleOfflineFileOrFallback(absolutePath, dir, name);

            if (_virtualHostMapped)
            {
                try { _core.ClearVirtualHostNameToFolderMapping(OfflineVirtualHost); } catch { }
                _virtualHostMapped = false;
            }

            _core.SetVirtualHostNameToFolderMapping(
                OfflineVirtualHost,
                mapDir,
                CoreWebView2HostResourceAccessKind.Allow);
            _virtualHostMapped = true;

            var encoded = Uri.EscapeDataString(name).Replace("%2E", ".", StringComparison.Ordinal);
            return $"https://{OfflineVirtualHost}/{encoded}";
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"Virtual host map failed: {ex.Message}");
            return null;
        }
    }

    private string StageSingleOfflineFileOrFallback(string absolutePath, string dir, string name)
    {
        try
        {
            if (!name.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var stageDir = Path.Combine(Path.GetTempPath(), "nf10-offline-stage", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);
                if (CreateHardLink(Path.Combine(stageDir, name), absolutePath, IntPtr.Zero))
                {
                    DeleteOfflineStageDir(_offlineStageDir);
                    _offlineStageDir = stageDir;
                    return stageDir;
                }

                DeleteOfflineStageDir(stageDir);
                AppLogger.Warn("anime.player", "Single-file offline staging failed; mapping source directory.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"Single-file offline staging failed: {ex.Message}");
        }

            return dir;
    }

    private static void DeleteOfflineStageDir(string? stageDir)
    {
        if (string.IsNullOrWhiteSpace(stageDir))
        {
            return;
        }

        try { Directory.Delete(stageDir, recursive: true); } catch { }
    }

    private void ClearOfflineVirtualHostMapping()
    {
        if (!_virtualHostMapped || _core is null)
        {
            return;
        }

        try { _core.ClearVirtualHostNameToFolderMapping(OfflineVirtualHost); }
        catch { }
        finally
        {
            _virtualHostMapped = false;
            DeleteOfflineStageDir(_offlineStageDir);
            _offlineStageDir = null;
        }
    }

    private bool IsCurrentLoad(int expectedGeneration) => IsCurrentPlayerLoad(
        expectedGeneration,
        Volatile.Read(ref _loadGeneration),
        _closed);

    internal static bool IsCurrentPlayerLoad(int expectedGeneration, int activeGeneration, bool isClosed) =>
        !isClosed && expectedGeneration == activeGeneration;

    private void NavigateToAppDocument(string html)
    {
        if (_core is null)
        {
            return;
        }


        Interlocked.Exchange(ref _pendingAppDocumentNavigation, 1);
        try
        {
            _core.NavigateToString(html);
        }
        catch
        {
            Interlocked.Exchange(ref _pendingAppDocumentNavigation, 0);
            throw;
        }
    }

    private bool TryAllowPendingAppDocumentNavigation(string? candidate)
    {
        if (!IsAppGeneratedHtmlDocumentUrl(candidate))
        {
            return false;
        }

        return Interlocked.Exchange(ref _pendingAppDocumentNavigation, 0) == 1;
    }

    private void ConfigureEmbedTopLevelNavigationAllowlist(params string?[] candidates)
    {
        _embedTopLevelAllowedHosts.Clear();
        foreach (var candidate in candidates)
        {
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && IsTrustedEmbedPlayerUrl(uri.AbsoluteUri))
            {
                _embedTopLevelAllowedHosts.Add(uri.IdnHost);
            }
        }


        foreach (var host in TrustedEmbedPlayerHosts)
        {
            _embedTopLevelAllowedHosts.Add(host);
        }
    }

    private bool IsAllowedEmbedTopLevelNavigation(string? candidate)
    {
        if (string.Equals(candidate?.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IsSafeExternalNavigationUrl(candidate)
            || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return IsTrustedEmbedPlayerUrl(uri.AbsoluteUri)
            && IsAllowedHost(uri.IdnHost, _embedTopLevelAllowedHosts);
    }

    private static bool IsAllowedHost(string host, IEnumerable<string> allowedHosts)
    {
        foreach (var allowed in allowedHosts)
        {
            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }


    internal static bool IsTrustedEmbedPlayerUrl(string? candidate)
    {
        if (!IsSafeExternalNavigationUrl(candidate)
            || !Uri.TryCreate(candidate!.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return IsAllowedHost(uri.IdnHost, TrustedEmbedPlayerHosts);
    }


    internal static bool ShouldBlockUnverifiedEmbedDocumentUrl(string? candidate)
    {
        if (!IsSafeExternalNavigationUrl(candidate)
            || !Uri.TryCreate(candidate!.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return !IsAllowedHost(uri.IdnHost, TrustedEmbedPlayerHosts)
            && !IsAllowedHost(uri.IdnHost, TrustedEmbedVerificationDocumentHosts);
    }


    internal static bool ShouldUseNativeTopLevelEmbedNavigation(string? candidate)
    {
        if (!IsSafeExternalNavigationUrl(candidate)
            || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.IdnHost, "1anime.site", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".1anime.site", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SharesPlaybackStreamHost(string? candidate, string? streamUrl)
    {
        if (!Uri.TryCreate(candidate?.Trim(), UriKind.Absolute, out var request)
            || !Uri.TryCreate(streamUrl?.Trim(), UriKind.Absolute, out var stream))
        {
            return false;
        }

        return string.Equals(request.IdnHost, stream.IdnHost, StringComparison.OrdinalIgnoreCase)
            && request.Port == stream.Port;
    }

    internal static bool ShouldProxyStrmPlayback(bool isEmbedMode, string? requestUrl, string? streamUrl, string? mediaReferer)
    {
        if (isEmbedMode || !SharesPlaybackStreamHost(requestUrl, streamUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(mediaReferer?.Trim(), UriKind.Absolute, out var referer))
        {
            return false;
        }

        return string.Equals(referer.IdnHost, "strm.cx", StringComparison.OrdinalIgnoreCase)
            || referer.IdnHost.EndsWith(".strm.cx", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? SelectPlaybackReferer(
        string? streamReferer,
        string? embedUrl,
        string? pageUrl,
        string? streamUrl) =>
        FirstSafeHttpUrl(streamReferer, embedUrl, pageUrl, GetHostOrigin(streamUrl));

    private static string? FirstSafeHttpUrl(params string?[] values)
    {
        foreach (var value in values)
        {
            var normalized = NormalizeSafeHttpUrl(value);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return normalized;
            }
        }

        return null;
    }

    private async Task EnsureWebViewReadyAsync()
    {
        if (_core is not null || _closed) return;

        await _webViewInitializationGate.WaitAsync();
        try
        {
            if (_core is not null || _closed) return;

            var userDataDir = Path.Combine(
                AppDataPaths.LocalApplicationData,
                "NF10",
                "webview2-anime");
            Directory.CreateDirectory(userDataDir);
            var options = new CoreWebView2EnvironmentOptions(
                additionalBrowserArguments: "--disable-features=InterestFeedContentSuggestions");
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataDir,
                options: options);
            await Browser.EnsureCoreWebView2Async(env);
            if (_closed) return;

            _core = Browser.CoreWebView2;
            _core.Settings.AreDefaultContextMenusEnabled = true;
            _core.Settings.IsStatusBarEnabled = false;
            _core.Settings.AreDevToolsEnabled = false;
            _core.Settings.IsZoomControlEnabled = false;
            _core.Settings.IsGeneralAutofillEnabled = false;
            _core.Settings.IsPasswordAutosaveEnabled = false;
            try { _core.Settings.IsSwipeNavigationEnabled = false; } catch { }

            _core.NewWindowRequested += OnNewWindowRequested;
            _core.NavigationStarting += OnNavigationStarting;
            _core.FrameNavigationStarting += OnFrameNavigationStarting;
            _core.NavigationCompleted += OnNavigationCompleted;
            _core.WebMessageReceived += OnWebMessageReceived;
            _core.ContainsFullScreenElementChanged += OnContainsFullScreenElementChanged;
            _core.ScriptDialogOpening += OnScriptDialogOpening;
            _core.PermissionRequested += OnPermissionRequested;
            _core.DownloadStarting += OnDownloadStarting;
            _core.WebResourceResponseReceived += OnEmbedWebResourceResponseReceived;
            try
            {
                await _core.AddScriptToExecuteOnDocumentCreatedAsync(KnownIntrusiveEmbedOverlayGuardScript);
            }
            catch { }

            AttachAdBlocking(_core);


        }
        finally
        {
            _webViewInitializationGate.Release();
        }
    }

    private void OnContainsFullScreenElementChanged(object? sender, object e)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed || _core is null) return;
                if (_core.ContainsFullScreenElement)
                {
                    if (!_isFullscreen) EnterFullscreen();
                }
                else if (_isFullscreen)
                {
                    ExitFullscreen();
                }
            }));
        }
        catch { }
    }

    private void OnScriptDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        try
        {

            e.Accept();
        }
        catch { }
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        try
        {


            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
        }
        catch { }
    }

    private async Task StartEmbedPlayerAsync(string embedUrl, int? expectedGenerationOverride = null)
    {
        var expectedLoadGeneration = expectedGenerationOverride ?? Volatile.Read(ref _loadGeneration);
        if (!IsCurrentLoad(expectedLoadGeneration))
        {
            return;
        }

        if (!IsTrustedEmbedPlayerUrl(embedUrl))
        {
            var reason = IsKnownUnsafeEmbedRedirectUrl(embedUrl)
                ? "unsafe provider redirect"
                : "unverified embedded provider";
            AppLogger.Warn("anime.player.embed", $"Rejected {reason} target={DescribeExternalUrl(embedUrl)}");
            ShowPlaybackUnavailable(IsKnownUnsafeEmbedRedirectUrl(embedUrl)
                ? "This video server redirected to a blocked host. Choose another server."
                : "This video server is not verified and was blocked. Choose another server.");
            return;
        }


        ExternalNavigationHost embedLookup;
        try
        {
            embedLookup = await ClassifyExternalNavigationHostAsync(
                embedUrl,
                _playerLifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_closed || _playerLifetimeCts.IsCancellationRequested)
        {
            return;
        }
        if (!IsCurrentLoad(expectedLoadGeneration))
        {
            return;
        }

        if (embedLookup != ExternalNavigationHost.Public)
        {
            AppLogger.Warn("anime.player.embed", $"Rejected embed target={DescribeExternalUrl(embedUrl)} lookup={embedLookup}");
            ShowPlaybackUnavailable(embedLookup == ExternalNavigationHost.TimedOut
                ? "Video provider did not respond. Try another source."
                : "Video provider is unavailable or unsafe. Try another source.");
            return;
        }

        ClearPendingEmbedMediaRequests();
        Browser.Visibility = Visibility.Visible;
        try
        {
            await EnsureWebViewReadyAsync();
            if (!IsCurrentLoad(expectedLoadGeneration) || _core is null) return;

            var automaticIntroIntervals = ShouldAttachEmbeddedAutoSkip(_lastPlaybackPositionSec)
                ? await ResolveAutomaticIntroIntervalsAsync()
                : [];
            if (!IsCurrentLoad(expectedLoadGeneration) || _core is null) return;
            await ConfigureEmbeddedAutoSkipAsync(automaticIntroIntervals, expectedLoadGeneration);
            if (!IsCurrentLoad(expectedLoadGeneration) || _core is null) return;


            _awaitingCleanPlayerPlayback = false;
            _isEmbedMode = true;


            ClearOfflineVirtualHostMapping();
            ConfigureEmbedTopLevelNavigationAllowlist(embedUrl);

            _mediaReferer = FirstSafeHttpUrl(_play.StreamReferer, _play.EmbedUrl, _play.PageUrl) ?? embedUrl;
            AppLogger.Info("anime.player.embed", $"navigation-start target={DescribeExternalUrl(embedUrl)}");


            if (ShouldUseNativeTopLevelEmbedNavigation(embedUrl))
            {
                _core.Navigate(embedUrl);
                HidePlayerLoading();
                ArmEmbedPlaybackWatch(expectedLoadGeneration);
                return;
            }


            var encodedUrl = System.Net.WebUtility.HtmlEncode(embedUrl);
            // theme-audit-begin: Embedded player page. Black host chrome avoids a white flash behind the frame.
            var iframeHtml = $@"<!DOCTYPE html>
<html>
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1.0, maximum-scale=1.0, user-scalable=no"">
<style>
  html, body {{ margin:0; padding:0; width:100%; height:100%; background:#000; overflow:hidden; }}
  iframe {{ width:100%; height:100%; border:none; display:block; background:#000; }}
</style>
</head>
<body>
  <iframe src=""{encodedUrl}"" allowfullscreen allow=""autoplay; encrypted-media; picture-in-picture; fullscreen""></iframe>
</body>
</html>";
            // theme-audit-end

            if (!IsCurrentLoad(expectedLoadGeneration)) return;
            NavigateToAppDocument(iframeHtml);
            HidePlayerLoading();
            ArmEmbedPlaybackWatch(expectedLoadGeneration);
        }
        catch (OperationCanceledException) when (_closed || _playerLifetimeCts.IsCancellationRequested)
        {

        }
        catch (Exception ex)
        {
            if (!IsCurrentLoad(expectedLoadGeneration))
            {
                return;
            }
            ReportWebViewStartupFailure(ex, "embedded video playback");
        }
    }

    private void ReportWebViewStartupFailure(Exception exception, string capability)
    {
        if (_closed)
        {
            return;
        }


        AppLogger.Error("anime.player", $"{capability} failed to initialize ({exception.GetType().Name}).");
        var message = WebView2RuntimeSupport.DescribeFailure(exception, capability);
        if (!WebView2RuntimeSupport.IsRuntimeMissing(exception))
        {
            SetPlaybackStatus(message);
            ShowPlayerError(message);
            return;
        }

        SetPlaybackStatus("Microsoft Edge WebView2 Runtime is required. Install it, then retry.");
        ShowPlayerError("Microsoft Edge WebView2 Runtime is required. Install it, then retry.");
        var choice = DarkMessageBox.Show(
            this,
            "WebView2 Runtime required",
            message,
            "Open Microsoft download page", "Close");
        if (string.Equals(choice, "Open Microsoft download page", StringComparison.Ordinal))
        {
            if (!WebView2RuntimeSupport.TryOpenRuntimeDownloadPage())
            {
                SetPlaybackStatus("Could not open the Microsoft WebView2 download page.");
            }
        }
    }

    private void GoFullscreenOnPlay()
    {

    }

    private void SaveProgress(bool persistImmediately = false)
    {
        try
        {
            WatchingProgressService.Instance.Save(
                new WatchingProgressEntry
                {
                    Site = _play.Site,
                    SeriesId = _play.SeriesId,
                    EpisodeId = _play.EpisodeId,
                    SeriesTitle = _seriesTitle,
                    EpisodeTitle = _play.Title,
                    CoverUrl = _coverUrl,
                    PageUrl = _play.PageUrl,
                    HasSubtitles = _play.HasSubtitles,
                    PositionSec = _lastPlaybackPositionSec,
                    UpdatedUtc = DateTime.UtcNow,
                }, persistImmediately);
        }
        catch { }
    }

    private void AttachAdBlocking(CoreWebView2 core)
    {
        if (_adFilterAttached) return;
        try
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            _adFilterAttached = true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"Ad filter attach failed: {ex.Message}");
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = e.Request?.Uri;
            if (string.IsNullOrWhiteSpace(uri)) return;

            var ctx = e.ResourceContext;
            if (_isEmbedMode
                && (ctx == CoreWebView2WebResourceContext.Media || IsLikelyStreamUrl(uri)))
            {
                NotePendingEmbedMediaRequest(uri);
            }


            if (!_isEmbedMode
                && IsCleanPlayerGuardedSubresourceContext(ctx)
                && !IsAllowedCleanPlayerSubresourceUrl(uri))
            {
                AppLogger.Debug("anime.player", $"Blocked clean-player subresource target={DescribeExternalUrl(uri)}");
                e.Response = _core!.Environment.CreateWebResourceResponse(
                    null, 204, "Blocked", "Content-Type: text/plain\r\n");
                return;
            }


            if (_isEmbedMode
                && e.ResourceContext == CoreWebView2WebResourceContext.Document
                && ShouldBlockUnverifiedEmbedDocumentUrl(uri))
            {
                e.Response = _core!.Environment.CreateWebResourceResponse(
                    null, 204, "Blocked", "Content-Type: text/plain\r\n");
                if (IsKnownUnsafeEmbedRedirectUrl(uri))
                {
                    RejectUnsafeEmbeddedProvider(uri);
                }
                return;
            }


            if (ShouldBlockPlayerSubresource(ctx, uri))
            {
                AppLogger.Debug("anime.player.embed", $"Blocked embed subresource target={DescribeExternalUrl(uri)}");
                e.Response = _core!.Environment.CreateWebResourceResponse(
                    null, 204, "Blocked", "Content-Type: text/plain\r\n");
                return;
            }

            if (ShouldLetEmbedPlayerOwnMediaRequests(_isEmbedMode))
            {
                return;
            }

            if (ShouldProxyDirectMediaWithoutFetchMetadata(uri, ctx)
                || ShouldProxyStrmPlayback(_isEmbedMode, uri, _play.StreamUrl, _mediaReferer))
            {
                var deferral = e.GetDeferral();
                _ = ProxyDirectMediaRequestAsync(e, deferral, uri);
                return;
            }

            var isCleanPlayerMediaRequest = !_isEmbedMode
                && !string.IsNullOrWhiteSpace(_mediaReferer)
                && IsCleanPlayerMediaHeaderContext(ctx)
                && !IsTrustedHlsLibraryUrl(uri)
                && IsSafeExternalNavigationUrl(uri);

            if ((ShouldAttachMediaHeaders(uri, ctx)
                    || IsCurrentDirectMediaRequest(uri, ctx)
                    || isCleanPlayerMediaRequest
                    || (!_isEmbedMode && SharesPlaybackStreamHost(uri, _play.StreamUrl)))
                && e.Request is not null)
            {
                try
                {
                    var reqReferer = FirstSafeHttpUrl(_mediaReferer, GetHostOrigin(uri));
                    if (!string.IsNullOrWhiteSpace(reqReferer))
                    {
                        e.Request.Headers.SetHeader("Referer", reqReferer);
                        string? origin = null;
                        try
                        {
                            origin = new Uri(reqReferer).GetLeftPart(UriPartial.Authority);
                            e.Request.Headers.SetHeader("Origin", origin);
                        }
                        catch { }

                        e.Request.Headers.SetHeader(
                            "User-Agent",
                            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static readonly HttpClient MediaProxyHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private bool ShouldProxyDirectMediaWithoutFetchMetadata(string uri, CoreWebView2WebResourceContext ctx)
    {
        if (_isEmbedMode || ctx != CoreWebView2WebResourceContext.Media || !IsCurrentDirectMediaRequest(uri, ctx))
        {
            return false;
        }

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var requestUri))
        {
            return false;
        }

        var host = requestUri.IdnHost;
        return string.Equals(host, "animeheaven.me", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".animeheaven.me", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ProxyDirectMediaRequestAsync(
        CoreWebView2WebResourceRequestedEventArgs e,
        CoreWebView2Deferral deferral,
        string uri)
    {
        HttpResponseMessage? response = null;
        try
        {
            if (_closed || _core is null || !IsSafeExternalNavigationUrl(uri))
            {
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var reqReferer = FirstSafeHttpUrl(_mediaReferer, GetHostOrigin(uri));
            if (!string.IsNullOrWhiteSpace(reqReferer))
            {
                request.Headers.TryAddWithoutValidation("Referer", reqReferer);
                if (Uri.TryCreate(reqReferer, UriKind.Absolute, out var refererUri))
                {
                    request.Headers.TryAddWithoutValidation("Origin", refererUri.GetLeftPart(UriPartial.Authority));
                }
            }

            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

            foreach (var header in e.Request.Headers)
            {
                if (string.Equals(header.Key, "Range", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(header.Key, "If-Range", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            // Send outside Chromium's Fetch Metadata pipeline so Sec-Fetch-Site: cross-site
            // is not attached to direct MP4 edge requests from the app-owned player document.
            response = await MediaProxyHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _playerLifetimeCts.Token)
                .ConfigureAwait(true);

            if (_closed || _core is null)
            {
                response.Dispose();
                response = null;
                return;
            }

            var headerLines = new List<string> { "Access-Control-Allow-Origin: *" };
            var disguisedSegment = Uri.TryCreate(uri, UriKind.Absolute, out var mediaUri)
                && (mediaUri.AbsolutePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    || mediaUri.AbsolutePath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || mediaUri.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || mediaUri.AbsolutePath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase));
            if (disguisedSegment)
            {
                headerLines.Add("Content-Type: video/mp2t");
            }
            else if (response.Content.Headers.ContentType is { } contentType)
            {
                headerLines.Add($"Content-Type: {contentType}");
            }
            if (response.Content.Headers.ContentRange is { } contentRange)
            {
                headerLines.Add($"Content-Range: {contentRange}");
            }
            if (response.Content.Headers.ContentLength is long contentLength)
            {
                headerLines.Add($"Content-Length: {contentLength}");
            }
            if (response.Headers.TryGetValues("Accept-Ranges", out var acceptRanges))
            {
                headerLines.Add($"Accept-Ranges: {string.Join(", ", acceptRanges)}");
            }
            if (response.Headers.CacheControl is { } cacheControl)
            {
                headerLines.Add($"Cache-Control: {cacheControl}");
            }

            var bodyStream = await response.Content
                .ReadAsStreamAsync(_playerLifetimeCts.Token)
                .ConfigureAwait(true);

            if (_closed || _core is null)
            {
                await bodyStream.DisposeAsync().ConfigureAwait(true);
                response.Dispose();
                response = null;
                return;
            }

            var ownedStream = new OwnedHttpResponseStream(bodyStream, response);
            response = null;
            e.Response = _core.Environment.CreateWebResourceResponse(
                ownedStream,
                (int)ownedStream.StatusCode,
                ownedStream.ReasonPhrase,
                string.Join("\r\n", headerLines));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("anime.player", $"Media proxy request failed ({ex.GetType().Name}).");
        }
        finally
        {
            response?.Dispose();
            try { deferral.Complete(); } catch { }
        }
    }

    private sealed class OwnedHttpResponseStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public HttpStatusCode StatusCode { get; } = response.StatusCode;
        public string ReasonPhrase { get; } = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? "OK" : response.ReasonPhrase;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { inner.Dispose(); } catch { }
                try { response.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(e.Uri)) return;
            if (TryAllowPendingAppDocumentNavigation(e.Uri))
            {
                _acceptedNavigationId = e.NavigationId;
                AppLogger.Info("anime.player", "Accepted app-owned player document navigation.");
                return;
            }

            if (_isEmbedMode)
            {
                AppLogger.Info("anime.player.embed", $"navigation-start target={DescribeExternalUrl(e.Uri)}");
                if (!IsAllowedEmbedTopLevelNavigation(e.Uri))
                {
                    e.Cancel = true;
                    AppLogger.Warn("anime.player.embed", $"Blocked unexpected top-level navigation target={DescribeExternalUrl(e.Uri)}");
                    if (IsKnownUnsafeEmbedRedirectUrl(e.Uri))
                    {
                        RejectUnsafeEmbeddedProvider(e.Uri);
                    }
                    return;
                }
            }
            else if (!IsAllowedCleanPlayerTopLevelNavigation(e.Uri))
            {
                e.Cancel = true;
                AppLogger.Warn("anime.player", $"Blocked clean-player top-level navigation target={DescribeExternalUrl(e.Uri)}");
                return;
            }
            if (ShouldBlockUrl(e.Uri) && !IsLikelyStreamUrl(e.Uri))
            {
                e.Cancel = true;
                return;
            }

            _acceptedNavigationId = e.NavigationId;
        }
        catch { }
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(e.Uri))
            {
                return;
            }

            if (ShouldBlockUrl(e.Uri) || IsKnownUnsafeEmbedRedirectUrl(e.Uri))
            {
                e.Cancel = true;
                AppLogger.Debug("anime.player", $"Blocked frame navigation target={DescribeExternalUrl(e.Uri)}");
            }
        }
        catch { }
    }

    private void RejectUnsafeEmbeddedProvider(string? candidate)
    {
        var category = IsKnownUnsafeEmbedRedirectUrl(candidate)
            ? "known unsafe provider redirect"
            : "unverified provider document";
        AppLogger.Warn("anime.player.embed", $"Blocked {category} target={DescribeExternalUrl(candidate)}");


        if (Interlocked.CompareExchange(ref _unsafeEmbedFallbackInFlight, 1, 0) != 0)
        {
            return;
        }

        var expectedLoadGeneration = Volatile.Read(ref _loadGeneration);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsCurrentLoad(expectedLoadGeneration) || _core is null)
            {
                return;
            }

            _isEmbedMode = false;
            SetPlaybackStatus("Unsafe provider redirect blocked.");
            ShowPlayerError("Unsafe provider redirect blocked. Try another source.");
            NavigateToAppDocument(UnsafeEmbedFallbackHtml);
        }), DispatcherPriority.Normal);
    }

    private void ShowUnsafeProviderFallback(int expectedLoadGeneration)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_closed || expectedLoadGeneration != Volatile.Read(ref _loadGeneration) || _core is null)
            {
                return;
            }

            _isEmbedMode = false;
            SetPlaybackStatus("Unsafe provider redirect blocked.");
            ShowPlayerError("Unsafe provider redirect blocked. Try another source.");
            NavigateToAppDocument(UnsafeEmbedFallbackHtml);
        }, DispatcherPriority.Normal);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_closed) return;
        try
        {
            if (!e.IsSuccess)
            {
                if (ShouldReportPlaybackNavigationFailure(
                        false,
                        e.WebErrorStatus,
                        e.NavigationId,
                        _acceptedNavigationId)
                    && (_isEmbedMode || PlayerLoadingOverlay.Visibility == Visibility.Visible))
                {
                    SetPlaybackStatus("Navigation failed.");
                    ShowPlayerError("Navigation failed. Check your connection and retry.");
                }
            }
            else
            {
                if (ShouldHideCleanPlayerLoading(_awaitingCleanPlayerPlayback))
                {
                    HidePlayerLoading();
                }
            }
            if (e.IsSuccess)
            {
                if (_isEmbedMode)
                {
                    AppLogger.Info("anime.player.embed", "navigation-completed success=true");
                }
            }
            else if (_isEmbedMode)
            {
                AppLogger.Warn("anime.player.embed", $"navigation-completed success=false error={e.WebErrorStatus}");
            }
        }
        catch { }
    }

    private static bool IsStreamMediaUrl(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        var low = uri.ToLowerInvariant();
        if (IsOfflineVirtualHostUrl(uri) || IsTrustedHlsLibraryUrl(uri)) return false;

        return low.Contains(".m3u8") 
            || low.Contains(".mp4") 
            || low.Contains(".m4s")
            || low.Contains(".mpd")
            || low.Contains(".ts")
            || low.Contains("blob:")
            || low.Contains("/hls/") 
            || low.Contains("playlist") 
            || low.Contains("master.m3u8");
    }


    internal static bool IsLikelyHlsStreamUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var value = candidate.Trim();
        return value.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            || value.Contains("/hls/", StringComparison.OrdinalIgnoreCase)
            || value.Contains("/playlist", StringComparison.OrdinalIgnoreCase)
            || value.Contains("/master", StringComparison.OrdinalIgnoreCase);
    }


    internal static bool ShouldPreferTrustedEmbedForHlsPlayback(string? streamUrl, string? embedUrl) =>
        IsLikelyHlsStreamUrl(streamUrl) && IsTrustedEmbedPlayerUrl(embedUrl);

    private static bool IsLikelyStreamUrl(string uri)
    {
        if (IsStreamMediaUrl(uri)) return true;

        try
        {
            var host = new Uri(uri).Host;
            if (StreamAllowHosts.Contains(host)) return true;
            foreach (var suffix in StreamAllowHostSuffixes)
            {
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }

        return false;
    }

    internal static bool IsCleanPlayerMediaHeaderContext(CoreWebView2WebResourceContext context) =>
        context is CoreWebView2WebResourceContext.Media
            or CoreWebView2WebResourceContext.XmlHttpRequest
            or CoreWebView2WebResourceContext.Fetch;

    internal static bool IsCleanPlayerGuardedSubresourceContext(CoreWebView2WebResourceContext context) =>
        IsCleanPlayerMediaHeaderContext(context)
        || context == CoreWebView2WebResourceContext.TextTrack;

    internal static bool IsCaptionFetchContext(CoreWebView2WebResourceContext context) =>
        context is CoreWebView2WebResourceContext.TextTrack
            or CoreWebView2WebResourceContext.Fetch
            or CoreWebView2WebResourceContext.XmlHttpRequest;

    internal static bool IsCaptionTrackRequest(CoreWebView2WebResourceContext context, string? uri) =>
        IsCaptionFetchContext(context) && IsSafeCaptionTrackUrl(uri);

    internal static bool ShouldBlockPlayerSubresource(CoreWebView2WebResourceContext context, string uri) =>
        ShouldBlockUrl(uri) && !IsCaptionTrackRequest(context, uri);

    internal static bool ShouldAttachMediaHeaders(string uri, CoreWebView2WebResourceContext context)
    {
        return IsStreamMediaUrl(uri)
            || (IsCleanPlayerMediaHeaderContext(context) && IsLikelyStreamUrl(uri))
            || (IsCaptionFetchContext(context) && IsSafeCaptionTrackUrl(uri));
    }

    internal static bool HlsJsPathReportsOnlyFatalPlaybackErrors(string bootScript)
    {
        if (string.IsNullOrEmpty(bootScript))
        {
            return false;
        }

        var hlsAt = bootScript.IndexOf("Hls.isSupported()", StringComparison.Ordinal);
        var nativeAt = bootScript.IndexOf("canPlayType(", StringComparison.Ordinal);
        var fatalAt = bootScript.IndexOf("code:-5", StringComparison.Ordinal);
        var errorAt = bootScript.IndexOf("addEventListener('error'", StringComparison.Ordinal);
        return hlsAt >= 0
            && nativeAt > hlsAt
            && fatalAt > hlsAt
            && fatalAt < nativeAt
            && errorAt > nativeAt
            && bootScript.LastIndexOf("addEventListener('error'", StringComparison.Ordinal) == errorAt;
    }

    internal static bool ShouldReportPlaybackNavigationFailure(
        bool isSuccess,
        CoreWebView2WebErrorStatus errorStatus,
        ulong navigationId,
        ulong acceptedNavigationId)
    {
        if (isSuccess || navigationId == 0 || navigationId != acceptedNavigationId)
        {
            return false;
        }

        return errorStatus is not (
            CoreWebView2WebErrorStatus.OperationCanceled
            or CoreWebView2WebErrorStatus.ConnectionAborted);
    }


    private bool IsCurrentDirectMediaRequest(string? candidate, CoreWebView2WebResourceContext context)
    {
        if (context is not (CoreWebView2WebResourceContext.Media or CoreWebView2WebResourceContext.XmlHttpRequest)
            || string.IsNullOrWhiteSpace(_play.StreamUrl)
            || !Uri.TryCreate(candidate, UriKind.Absolute, out var requestUri)
            || !Uri.TryCreate(_play.StreamUrl, UriKind.Absolute, out var streamUri))
        {
            return false;
        }

        return string.Equals(requestUri.Scheme, streamUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(requestUri.IdnHost, streamUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            && requestUri.Port == streamUri.Port;
    }


    internal static bool IsSafeCaptionTrackUrl(string? candidate)
    {
        if (!IsSafeExternalNavigationUrl(candidate)
            || IsKnownUnsafeEmbedRedirectUrl(candidate)
            || !Uri.TryCreate(candidate!.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        return IsSupportedCaptionPath(uri.AbsolutePath)
            && !HostContainsBlockFragment(uri)
            && !IsSpriteCaptionTrack(uri.AbsoluteUri, null);
    }

    private static bool IsSupportedCaptionPath(string absolutePath) =>
        absolutePath.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)
        || absolutePath.EndsWith(".srt", StringComparison.OrdinalIgnoreCase);

    private static bool HostContainsBlockFragment(Uri uri)
    {
        var host = uri.IdnHost.ToLowerInvariant();
        foreach (var frag in BlockHostFragments)
        {
            if (host.Contains(frag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Thumbnail WebVTT cues are image fragments such as sprite.jpg#xywh=640,0,160,90.
    // Mounting that file as a subtitle prints the fragment over the picture.
    internal static bool IsSpriteCaptionTrack(string? url, string? label)
    {
        var value = $"{url}\n{label}";
        return value.Contains("/preview/", StringComparison.OrdinalIgnoreCase)
            || value.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)
            || value.Contains("/sprites/", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sprite.jpg", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sprite.jpeg", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sprite.png", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sprite.webp", StringComparison.OrdinalIgnoreCase)
            || value.Contains("#xywh=", StringComparison.OrdinalIgnoreCase);
    }


    internal static bool ShouldUseAnonymousCrossOrigin(string? captionTracksHtml)
    {
        if (string.IsNullOrEmpty(captionTracksHtml))
        {
            return false;
        }

        // Remote WebVTT needs a CORS media element. SubRip is converted to a
        // same-document blob, so it must not force the video request into CORS.
        return captionTracksHtml.Contains(".vtt\"", StringComparison.OrdinalIgnoreCase)
            || captionTracksHtml.Contains(".vtt?", StringComparison.OrdinalIgnoreCase);
    }

    internal static string BuildCaptionTrackHtml(IEnumerable<SubtitleTrack>? sourceTracks)
    {
        var tracks = GetSafeCaptionTracks(sourceTracks);
        if (tracks.Count == 0)
        {
            return string.Empty;
        }

        var defaultIndex = tracks
            .Select((track, index) => new { track, index })
            .Where(item => item.track.IsDefault)
            .Select(item => item.index)
            .DefaultIfEmpty(-1)
            .First();
        if (defaultIndex < 0)
        {
            for (var index = 0; index < tracks.Count; index++)
            {
                if (string.Equals(NormalizeCaptionLanguage(tracks[index]), "en", StringComparison.OrdinalIgnoreCase))
                {
                    defaultIndex = index;
                    break;
                }
            }
        }
        if (defaultIndex < 0)
        {
            defaultIndex = 0;
        }

        var html = new System.Text.StringBuilder(tracks.Count * 96);
        for (var index = 0; index < tracks.Count; index++)
        {
            var track = tracks[index];
            var language = NormalizeCaptionLanguage(track);
            var label = NormalizeCaptionLabel(track, language);
            html.Append("<track kind=\"subtitles\" src=\"")
                .Append(WebUtility.HtmlEncode(track.Url))
                .Append("\" srclang=\"")
                .Append(WebUtility.HtmlEncode(language))
                .Append("\" label=\"")
                .Append(WebUtility.HtmlEncode(label))
                .Append("\"");
            if (index == defaultIndex)
            {
                html.Append(" default");
            }
            html.Append(">\n");
        }

        return html.ToString();
    }

    internal static IReadOnlyList<SubtitleTrack> GetSafeCaptionTracks(IEnumerable<SubtitleTrack>? sourceTracks)
    {
        if (sourceTracks is null)
        {
            return Array.Empty<SubtitleTrack>();
        }

        var tracks = new List<SubtitleTrack>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in sourceTracks)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.Url))
            {
                continue;
            }

            var url = track.Url.Trim();
            if (!IsSafeCaptionTrackUrl(url)
                || IsSpriteCaptionTrack(url, track.Label)
                || IsSpriteCaptionTrack(url, track.Language)
                || !seenUrls.Add(url))
            {
                continue;
            }

            tracks.Add(new SubtitleTrack
            {
                Url = url,
                Language = track.Language?.Trim(),
                Label = track.Label?.Trim(),
                IsDefault = track.IsDefault,
            });


            if (tracks.Count == 12)
            {
                break;
            }
        }

        return tracks;
    }

    private static string NormalizeCaptionLanguage(SubtitleTrack track)
    {
        var raw = (track.Language ?? track.Label ?? string.Empty).Trim();
        if (raw.Equals("english", StringComparison.OrdinalIgnoreCase)) return "en";
        if (raw.Equals("spanish", StringComparison.OrdinalIgnoreCase)) return "es";
        if (raw.Equals("portuguese", StringComparison.OrdinalIgnoreCase)) return "pt";
        if (raw.Equals("french", StringComparison.OrdinalIgnoreCase)) return "fr";
        if (raw.Equals("german", StringComparison.OrdinalIgnoreCase)) return "de";
        if (raw.Equals("italian", StringComparison.OrdinalIgnoreCase)) return "it";
        if (raw.Equals("romanian", StringComparison.OrdinalIgnoreCase)) return "ro";

        return Regex.IsMatch(raw, "^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$")
            ? raw.ToLowerInvariant()
            : "und";
    }

    private static string NormalizeCaptionLabel(SubtitleTrack track, string language)
    {
        var label = (track.Label ?? string.Empty).Trim();
        if (label.Length == 0)
        {
            label = language.Equals("en", StringComparison.OrdinalIgnoreCase)
                ? "English"
                : language.Equals("und", StringComparison.OrdinalIgnoreCase)
                    ? "Subtitles"
                    : language.ToUpperInvariant();
        }

        return label.Length <= 80 ? label : label[..80];
    }


    internal static bool ShouldLetEmbedPlayerOwnMediaRequests(bool isEmbedMode) => isEmbedMode;

    private static bool IsOfflineVirtualHostUrl(string? candidate)
    {
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && string.Equals(uri.IdnHost, OfflineVirtualHost, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTrustedHlsLibraryUrl(string? candidate)
    {
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.IdnHost, "cdnjs.cloudflare.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return uri.AbsolutePath.StartsWith("/ajax/libs/hls.js/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBlobUrl(string uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
           && string.Equals(parsed.Scheme, "blob", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldBlockUrl(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return false;
        var low = uri.ToLowerInvariant();


        if (IsKnownUnsafeEmbedRedirectUrl(uri))
            return true;


        if (IsTrustedHlsLibraryUrl(uri))
            return false;

        if (IsBlobUrl(uri))
            return false;

        foreach (var frag in BlockHostFragments)
        {
            if (low.Contains(frag, StringComparison.Ordinal))
                return true;
        }

        if (low.Contains(".m3u8") || low.Contains(".mp4") || low.Contains(".m4s")
            || low.Contains(".ts?") || low.EndsWith(".ts")
            || IsOfflineVirtualHostUrl(uri))
        {
            if (low.Contains("vast") || low.Contains("vmap") || low.Contains("adsystem"))
                return true;
            return false;
        }

        if (IsLikelyStreamUrl(uri))
        {
            if (low.Contains("doubleclick") || low.Contains("googlesyndication")
                || low.Contains("pagead") || low.Contains("/ads/") || low.Contains("prebid"))
                return true;
            return false;
        }

        if (AdPathRegex().IsMatch(low)) return true;
        return false;
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        e.Handled = true;
        AppLogger.Debug("anime.player", "Blocked embed download.");
    }


    internal static bool IsKnownUnsafeEmbedRedirectUrl(string? candidate)
    {
        if (!Uri.TryCreate(candidate?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var host = uri.IdnHost;
        for (var i = 0; i < KnownUnsafeEmbedRedirectHosts.Length; i++)
        {
            if (string.Equals(host, KnownUnsafeEmbedRedirectHosts[i], StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(KnownUnsafeEmbedRedirectHostSuffixes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }


    internal static bool IsKnownIntrusiveEmbedAdUrl(string? candidate)
        => IsKnownUnsafeEmbedRedirectUrl(candidate);

    private static string BuildKnownIntrusiveEmbedOverlayGuardScript()
    {
        var hostsJson = JsonSerializer.Serialize(KnownUnsafeEmbedRedirectHosts);
        return $$"""
(() => {
  try {
    if (window.__hiddenKnownEmbedOverlayGuard) return;
    window.__hiddenKnownEmbedOverlayGuard = true;
    try {
      window.alert = function() {};
      window.confirm = function() { return false; };
      window.prompt = function() { return null; };
      window.open = function() { return null; };
    } catch (_) {}

    try {
      if (window.Notification) {
        window.Notification.requestPermission = function() { return Promise.resolve('denied'); };
        try {
          Object.defineProperty(window.Notification, 'permission', { get: function() { return 'denied'; } });
        } catch (_) {}
      }
    } catch (_) {}

    try {
      const style = document.createElement('style');
      style.textContent = `
        [class*="e-captcha"], [id*="e-captcha"], [class*="robot-captcha"], [id*="robot-captcha"],
        div[class*="captcha-modal"], div[id*="captcha-modal"], div[class*="push-notification"],
        div[class*="prompt-box"], div[class*="push-dialog"] {
          display: none !important;
          visibility: hidden !important;
          pointer-events: none !important;
        }
      `;
      (document.head || document.documentElement).appendChild(style);
    } catch (_) {}

    const knownHosts = {{hostsJson}};
    const hasKnownHost = (value) => {
      try {
        const host = new URL(String(value || ''), document.baseURI).hostname.toLowerCase();
        return knownHosts.some((known) => host === known || host.endsWith('.' + known));
      } catch (_) {
        return false;
      }
    };

    const isVideoAdSlot = (el) => {
      if (!el || !(el instanceof Element) || el.tagName === 'VIDEO') return false;
      if (el.querySelector && el.querySelector('video')) return false;
      const id = ((el.id || '') + ' ' + (el.getAttribute('class') || '')).toLowerCase();
      return id.includes('ad-container') || id.includes('video-ad') || id.includes('overlay-ad')
        || id.includes('ad-overlay') || id.includes('preroll') || id.includes('popup-ad')
        || id.includes('pop-ad') || id.includes('adsbox');
    };

    const isFakeCaptchaOrPushAd = (el) => {
      if (!el || !(el instanceof Element)) return false;
      const tag = (el.tagName || '').toLowerCase();
      if (tag === 'video' || tag === 'html' || tag === 'body') return false;
      const text = (el.innerText || el.textContent || '').toLowerCase();
      if (!text) return false;
      return text.includes('click allow') || text.includes('not a robot') || text.includes('e-captcha') || text.includes('robot is sad');
    };

    const purgeFakeCaptcha = (node) => {
      if (!(node instanceof Element)) return;
      if (isFakeCaptchaOrPushAd(node)) {
        let container = node;
        while (container.parentElement && container.parentElement !== document.body && container.parentElement !== document.documentElement) {
          const style = window.getComputedStyle ? window.getComputedStyle(container.parentElement) : null;
          if (style && (style.position === 'fixed' || style.position === 'absolute')) {
            container = container.parentElement;
          } else {
            break;
          }
        }
        try {
          container.style.setProperty('display', 'none', 'important');
          container.style.setProperty('pointer-events', 'none', 'important');
          container.remove();
        } catch (_) {}
      }
    };

    const removeKnownOverlayNode = (node) => {
      if (!(node instanceof Element)) return;
      purgeFakeCaptcha(node);
      if (isVideoAdSlot(node)) {
        try { node.remove(); } catch (_) {}
      }
      const candidates = [node];
      if (node.querySelectorAll) {
        node.querySelectorAll('iframe[src],script[src],object[data],embed[src]').forEach((child) => candidates.push(child));
        node.querySelectorAll('div,section,aside,dialog').forEach(purgeFakeCaptcha);
      }
      candidates.forEach((candidate) => {
        const source = candidate.getAttribute('src') || candidate.getAttribute('data');
        if (hasKnownHost(source)) candidate.remove();
      });
    };

    const sweep = () => {
      document.querySelectorAll('iframe[src],script[src],object[data],embed[src]')
        .forEach((node) => removeKnownOverlayNode(node));
      document.querySelectorAll('div,section,aside,dialog').forEach((node) => {
        purgeFakeCaptcha(node);
        if (isVideoAdSlot(node)) {
          try { node.remove(); } catch (_) {}
        }
      });
    };

    const observer = new MutationObserver((records) => {
      records.forEach((record) => record.addedNodes.forEach(removeKnownOverlayNode));
    });
    observer.observe(document, { childList: true, subtree: true });
    if (document.readyState === 'loading') {
      document.addEventListener('DOMContentLoaded', sweep, { once: true });
    } else {
      sweep();
    }
    let sweeps = 0;
    const interval = setInterval(() => {
      sweep();
      if (++sweeps > 20) clearInterval(interval);
    }, 500);
  } catch (_) {}
})();
""";
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var messageGeneration = Volatile.Read(ref _loadGeneration);
            var raw = e.TryGetWebMessageAsString() ?? e.WebMessageAsJson;


            if (raw is null || raw.Length > MaxPlayerMessageChars
                || !TryParseTrustedPlayerMessage(raw, out var playerMessage)
                || !AcceptsPlayerMessage(_isEmbedMode, e.Source, playerMessage.Type))
            {
                return;
            }

            if (!IsCurrentCleanPlayerMessageLoad(playerMessage.LoadGeneration, messageGeneration))
            {
                return;
            }

            switch (playerMessage.Type)
            {
                case "f11":
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (IsCurrentLoad(messageGeneration)) ToggleFullscreen();
                    }));
                    break;
                case "esc":
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (IsCurrentLoad(messageGeneration)) HandlePlayerEscape();
                    }));
                    break;
                case "next" when NextEpisodeButton.IsEnabled:
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (IsCurrentLoad(messageGeneration)) OnNextEpisodeClick(this, new RoutedEventArgs());
                    }));
                    break;
                case "prev" when PrevEpisodeButton.IsEnabled:
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (IsCurrentLoad(messageGeneration)) OnPrevEpisodeClick(this, new RoutedEventArgs());
                    }));
                    break;
                case "playing":
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!IsCurrentLoad(messageGeneration)) return;
                        _awaitingCleanPlayerPlayback = false;
                        SetPlaybackStatus("Playing");
                        HidePlayerLoading();
                        GoFullscreenOnPlay();
                    }));
                    break;
                case "progress" when playerMessage.HasPosition:
                    _lastPlaybackPositionSec = playerMessage.PositionSec;
                    RememberWatchSnapshot(playerMessage);
                    SaveProgress();
                    break;
                case "intro-skipped" when playerMessage.HasPosition:
                    _lastPlaybackPositionSec = playerMessage.PositionSec;
                    SaveProgress(persistImmediately: true);
                    break;
                case "media-error":


                    _ = DispatchMediaErrorAsync(messageGeneration);
                    break;
                case "ended":
                    _watchEnded = true;
                    _watchPercent = 100;
                    if (NextEpisodeButton.IsEnabled)
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (IsCurrentLoad(messageGeneration)) OnNextEpisodeClick(this, new RoutedEventArgs());
                        }));
                    }
                    break;
            }
        }
        catch { }
    }

    private async Task DispatchMediaErrorAsync(int expectedLoadGeneration)
    {
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            var operation = Dispatcher.InvokeAsync(
                () => HandleMediaErrorAsync(expectedLoadGeneration),
                DispatcherPriority.Normal);
            var handler = await operation.Task.ConfigureAwait(true);
            await handler.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {


        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"Media-error fallback dispatch failed: {ex.Message}");
        }
    }

    private async Task HandleMediaErrorAsync(int expectedLoadGeneration)
    {
        if (!IsCurrentLoad(expectedLoadGeneration))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _mediaErrorFallbackInFlight, 1, 0) != 0)
        {
            return;
        }

        AppLogger.Warn("anime.player", "HTML5 media error.");
        if (!_isEmbedMode && _scraper is not null && !string.IsNullOrWhiteSpace(_play.StreamUrl)
            && Interlocked.CompareExchange(ref _streamRefreshAttempted, 1, 0) == 0)
        {
            if (await TryRefreshAndRetryDirectStreamAsync(expectedLoadGeneration).ConfigureAwait(true))
            {
                return;
            }
        }
        if (_isFullscreen) ExitFullscreen();
        if (!_isEmbedMode && !string.IsNullOrWhiteSpace(_play.EmbedUrl))
        {
            SetPlaybackStatus("Direct stream error; falling back to embed player.");
            ShowPlayerLoading("Direct stream error; trying embed player.");
            AppLogger.Info("anime.player", $"Media error fallback to embed target={DescribeExternalUrl(_play.EmbedUrl)}");
            await StartEmbedPlayerAsync(_play.EmbedUrl, expectedLoadGeneration);
            return;
        }

        ShowPlaybackUnavailable("Video failed to load. Try again.");
    }

    private async Task<bool> TryRefreshAndRetryDirectStreamAsync(int expectedLoadGeneration)
    {
        try
        {
            SetPlaybackStatus("Stream expired; refreshing video source.");
            ShowPlayerLoading("Stream expired; refreshing video source.");
            var previousStreamUrl = _play.StreamUrl;
            var refreshed = await _scraper!.GetEpisodePlayInfoAsync(
                _play.Site,
                _play.SeriesId,
                BuildPreferredPlayerEpisodeId(_play.EpisodeId),
                _play.Title,
                _playerLifetimeCts.Token).ConfigureAwait(false);
            if (_closed || _playerLifetimeCts.IsCancellationRequested
                || expectedLoadGeneration != Volatile.Read(ref _loadGeneration))
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(refreshed.StreamUrl)
                || IsKnownUnsafeEmbedRedirectUrl(refreshed.StreamUrl)
                || string.Equals(refreshed.StreamUrl, previousStreamUrl, StringComparison.Ordinal))
            {
                return false;
            }
            var navigation = await Dispatcher.InvokeAsync(() =>
            {
                if (_closed || expectedLoadGeneration != Volatile.Read(ref _loadGeneration))
                {
                    return Task.CompletedTask;
                }
                _play = refreshed;
                return NavigateToCurrentPlayAsync(resetUnsafeProviderRecovery: false);
            }, DispatcherPriority.Normal).Task.ConfigureAwait(false);
            await navigation.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_closed || _playerLifetimeCts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"Direct stream refresh failed ({ex.GetType().Name}).");
            return false;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePlayerKey(e.Key))
            e.Handled = true;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePlayerKey(e.Key))
            e.Handled = true;
    }

    private bool HandlePlayerKey(Key key)
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox)
            return false;

        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
            return false;

        if (key is Key.F11 or Key.F)
        {
            ToggleFullscreen();
            return true;
        }

        if (key == Key.Escape)
        {
            HandlePlayerEscape();
            return true;
        }

        if (key == Key.N && NextEpisodeButton.IsEnabled)
        {
            OnNextEpisodeClick(this, new RoutedEventArgs());
            return true;
        }

        if (key == Key.P && PrevEpisodeButton.IsEnabled)
        {
            OnPrevEpisodeClick(this, new RoutedEventArgs());
            return true;
        }

        return false;
    }

    private void HandlePlayerEscape()
    {
        if (_isFullscreen)
        {
            ExitFullscreen();
            return;
        }

        CancelEpisodeResolve();
        Close();
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (_isFullscreen) ExitFullscreen();
        else EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_isFullscreen || _closed) return;
        try
        {
            _preFsStyle = WindowStyle;
            _preFsState = WindowState;
            _preFsResize = ResizeMode;
            _preFsTopmost = Topmost;
            _preFsLeft = Left;
            _preFsTop = Top;
            _preFsWidth = Width;
            _preFsHeight = Height;

            TopChrome.Visibility = Visibility.Collapsed;
            TopChromeRow.Height = new GridLength(0);

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            Topmost = true;
            ApplyExclusiveFullscreenBounds();

            _isFullscreen = true;
            ShowFullscreenHint();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"EnterFullscreen failed: {ex.Message}");
            try { RestoreWindowedLayout(); } catch { }
            _isFullscreen = false;
        }
    }

    private void ApplyExclusiveFullscreenBounds()
    {
        try
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            if (helper.Handle == IntPtr.Zero) helper.EnsureHandle();

            var screen = System.Windows.Forms.Screen.FromHandle(helper.Handle);
            var bounds = screen.Bounds;
            var source = PresentationSource.FromVisual(this) ?? PresentationSource.FromVisual(RootGrid);
            if (source?.CompositionTarget is not null)
            {
                var fromDevice = source.CompositionTarget.TransformFromDevice;
                var topLeft = fromDevice.Transform(new System.Windows.Point(bounds.Left, bounds.Top));
                var bottomRight = fromDevice.Transform(new System.Windows.Point(bounds.Right, bounds.Bottom));
                Left = topLeft.X;
                Top = topLeft.Y;
                Width = Math.Max(1, bottomRight.X - topLeft.X);
                Height = Math.Max(1, bottomRight.Y - topLeft.Y);
            }
            else
            {
                Left = bounds.Left;
                Top = bounds.Top;
                Width = bounds.Width;
                Height = bounds.Height;
            }
        }
        catch
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen || _closed) return;
        try
        {
            RestoreWindowedLayout();
            _isFullscreen = false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"ExitFullscreen failed: {ex.Message}");
            _isFullscreen = false;
        }
    }

    private void RestoreWindowedLayout()
    {
        Topmost = _preFsTopmost;
        WindowState = WindowState.Normal;
        WindowStyle = _preFsStyle;
        ResizeMode = _preFsResize;
        Left = _preFsLeft;
        Top = _preFsTop;
        Width = _preFsWidth;
        Height = _preFsHeight;
        if (_preFsState == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }

        TopChrome.Visibility = Visibility.Visible;
        TopChromeRow.Height = GridLength.Auto;
        FullscreenHint.Visibility = Visibility.Collapsed;
    }

    private void ShowFullscreenHint()
    {
        try
        {
            FullscreenHint.Visibility = Visibility.Visible;
            _hintTimer?.Stop();
            _hintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
            _hintTimer.Tick += (_, _) =>
            {
                _hintTimer?.Stop();
                FullscreenHint.Visibility = Visibility.Collapsed;
            };
            _hintTimer.Start();
        }
        catch { }
    }

    private async void OnNextEpisodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_scraper is null || _playlistIndex <= 0) return;
            await SwitchPlaylistIndexAsync(_playlistIndex - 1);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("anime_player", "OnNextEpisodeClick failed.", ex);
        }
    }

    private async void OnPrevEpisodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_scraper is null || _playlistIndex < 0 || _playlistIndex >= _playlist.Count - 1) return;
            await SwitchPlaylistIndexAsync(_playlistIndex + 1);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("anime_player", "OnPrevEpisodeClick failed.", ex);
        }
    }

    private CancellationTokenSource CreateEpisodeResolveCts()
    {
        lock (_resolveCtsGate)
        {
            try { _episodeResolveCts?.Cancel(); } catch { }
            try { _episodeResolveCts?.Dispose(); } catch { }
            _episodeResolveCts = CancellationTokenSource.CreateLinkedTokenSource(_playerLifetimeCts.Token);
            return _episodeResolveCts;
        }
    }

    private void CancelEpisodeResolve()
    {
        lock (_resolveCtsGate)
        {
            try { _episodeResolveCts?.Cancel(); } catch { }
        }
    }

    private async Task SwitchPlaylistIndexAsync(int index)
    {
        if (_closed || _isEpisodeTransitioning || _scraper is null || index < 0 || index >= _playlist.Count)
        {
            return;
        }

        _isEpisodeTransitioning = true;
        var ep = _playlist[index];
        try
        {


            SaveProgress(persistImmediately: true);
            SetPlaybackStatus($"Loading {ep.Name}…");
            ShowPlayerLoading($"Loading {ep.Name}…");
            PrevEpisodeButton.IsEnabled = false;
            NextEpisodeButton.IsEnabled = false;

            var resolveCts = CreateEpisodeResolveCts();
            using var resolveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
            using var resolveLimit = CancellationTokenSource.CreateLinkedTokenSource(resolveCts.Token, resolveTimeout.Token);
            EpisodePlayInfo play;
            try
            {
                play = await _scraper.GetEpisodePlayInfoAsync(
                    _site,
                    _seriesId,
                    BuildPreferredPlayerEpisodeId(ep.Id),
                    ep.Name,
                    resolveLimit.Token).WaitAsync(resolveLimit.Token);
            }
            catch (OperationCanceledException) when (resolveTimeout.IsCancellationRequested && !resolveCts.IsCancellationRequested)
            {
                ShowPlayerError("This episode took too long to load. Try another source.", index);
                return;
            }
            catch (TimeoutException)
            {
                ShowPlayerError("This episode took too long to load. Try another source.", index);
                return;
            }
            if (_closed || _playerLifetimeCts.IsCancellationRequested)
            {
                return;
            }

            if (!play.HasPlayableMedia)
            {
                ShowPlayerError("No stream for that episode.", index);
                UpdateNavButtons();
                return;
            }

            _play = play;
            Volatile.Write(ref _streamRefreshAttempted, 0);
            _playlistIndex = index;
            _lastPlaybackPositionSec = 0;
            var savedProgress = WatchingProgressService.Instance.TryGetEpisode(_site, _seriesId, _play.EpisodeId);
            if (savedProgress is not null
                && savedProgress.PositionSec is double position
                && double.IsFinite(position)
                && position > 0)
            {
                _lastPlaybackPositionSec = Math.Clamp(position, 0, 86_400);
            }
            await NavigateToCurrentPlayAsync();
        }
        catch (OperationCanceledException) when (_playerLifetimeCts.IsCancellationRequested || _closed)
        {


        }
        catch (OperationCanceledException)
        {

            if (_closed || _playerLifetimeCts.IsCancellationRequested)
            {
                return;
            }

            SetPlaybackStatus("Episode load cancelled.");
            HidePlayerLoading();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("anime.player", $"Switch episode failed ({ex.GetType().Name}).");
            ShowPlayerError("Could not load episode. Try again.", index);
        }
        finally
        {
            _isEpisodeTransitioning = false;
            if (!_closed)
            {
                UpdateNavButtons();
            }
        }
    }

    private void OnOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        var url = IsSafeBrowserHandoffUrl(_play.PageUrl)
            ? _play.PageUrl
            : IsSafeBrowserHandoffUrl(_play.EmbedUrl)
                ? _play.EmbedUrl
                : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            SetPlaybackStatus("No safe browser URL is available for this episode.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            SetPlaybackStatus("Could not open browser.");
        }
    }

    private async Task<IReadOnlyList<AnimeSkipInterval>> ResolveAutomaticIntroIntervalsAsync()
    {
        if (!UserPreferencesService.Instance.EnableAnimeIntroAutoSkip)
        {
            return [];
        }

        try
        {
            var resolved = await AnimeSkipMetadataService.Instance
                .GetOpeningIntervalsAsync(_seriesTitle, _play.Title)
                .WaitAsync(TimeSpan.FromSeconds(7), _playerLifetimeCts.Token);
            if (_closed || _playerLifetimeCts.IsCancellationRequested)
            {
                return [];
            }

            if (!UserPreferencesService.Instance.EnableAnimeIntroAutoSkip)
            {
                return [];
            }

            return resolved;
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (TimeoutException)
        {
            AppLogger.Info("anime.skip", "Automatic opening timing lookup timed out.");
            return [];
        }
        catch (Exception ex)
        {
            AppLogger.Info("anime.skip", $"Automatic opening timing lookup failed ({ex.GetType().Name}).");
            return [];
        }
    }

    internal static bool ShouldAttachEmbeddedAutoSkip(double? resumePositionSec) =>
        resumePositionSec is not double position
        || !double.IsFinite(position)
        || position <= 0;

    private async Task ConfigureEmbeddedAutoSkipAsync(
        IReadOnlyList<AnimeSkipInterval> intervals,
        int expectedLoadGeneration)
    {
        ClearEmbeddedAutoSkipScript();
        if (_core is null || intervals.Count == 0)
        {
            return;
        }

        var core = _core;
        var configurationGeneration = Interlocked.Increment(ref _embeddedAutoSkipConfigurationGeneration);
        try
        {
            var scriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(
                BuildEmbeddedAutoSkipScript(intervals, expectedLoadGeneration));
            if (!IsCurrentLoad(expectedLoadGeneration)
                || !ReferenceEquals(_core, core)
                || configurationGeneration != Volatile.Read(ref _embeddedAutoSkipConfigurationGeneration))
            {
                try { core.RemoveScriptToExecuteOnDocumentCreated(scriptId); } catch { }
                return;
            }

            _embeddedAutoSkipScriptId = scriptId;
        }
        catch (Exception ex)
        {
            AppLogger.Info("anime.skip", $"Could not attach embedded opening skip ({ex.GetType().Name}).");
        }
    }

    private void ClearEmbeddedAutoSkipScript()
    {
        Interlocked.Increment(ref _embeddedAutoSkipConfigurationGeneration);
        if (_core is null || string.IsNullOrWhiteSpace(_embeddedAutoSkipScriptId))
        {
            _embeddedAutoSkipScriptId = null;
            return;
        }

        try { _core.RemoveScriptToExecuteOnDocumentCreated(_embeddedAutoSkipScriptId); } catch { }
        _embeddedAutoSkipScriptId = null;
    }

    internal static string BuildEmbeddedAutoSkipScript(
        IReadOnlyList<AnimeSkipInterval> intervals,
        int loadGeneration)
    {
        var serializedIntervals = JsonSerializer.Serialize(intervals.Select(interval => new
        {
            start = interval.StartSeconds,
            end = interval.EndSeconds,
            length = interval.ReferenceEpisodeLengthSeconds,
        }));

        var serializedLoadGeneration = Math.Max(1, loadGeneration)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

        return """
(function(){
  const intervals=__INTERVALS__;
  if(!Array.isArray(intervals)||intervals.length===0||window.__hiddenAutoSkipAttached)return;
  window.__hiddenAutoSkipAttached=true;
  function attach(video){
    if(!video||video.__hiddenAutoSkipVideo)return;
    video.__hiddenAutoSkipVideo=true;
    const skipped={};
    function maybeSkip(){
      if(!isFinite(video.duration)||video.duration<=1)return;
      for(let i=0;i<intervals.length;i++){
        const item=intervals[i]||{},offset=item.length>0?video.duration-item.length:0;
        const start=Math.max(0,Number(item.start||0)+offset),end=Math.min(video.duration-1,Number(item.end||0)+offset);
        if(!skipped[i]&&end>start&&video.currentTime>=start&&video.currentTime<end){
          skipped[i]=true; video.currentTime=end;
          try{chrome.webview.postMessage(JSON.stringify({type:'intro-skipped',position:end,g:__LOAD_GENERATION__}));}catch(_){}
          return;
        }
      }
    }
    video.addEventListener('loadedmetadata',maybeSkip,{once:true});
    video.addEventListener('timeupdate',maybeSkip);
  }
  function scan(){document.querySelectorAll('video').forEach(attach);}
  scan();
  new MutationObserver(scan).observe(document.documentElement||document,{childList:true,subtree:true});
})();
""".Replace("__INTERVALS__", serializedIntervals)
    .Replace("__LOAD_GENERATION__", serializedLoadGeneration);
    }


    internal static bool IsSafeExternalNavigationUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)
            || !Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        return !IsPrivateOrLoopbackHost(uri);
    }

    internal static bool IsAllowedCleanPlayerSubresourceUrl(string? candidate) =>
        candidate?.TrimStart().StartsWith("blob:", StringComparison.OrdinalIgnoreCase) == true
        || IsOfflineVirtualHostUrl(candidate)
        || IsSafeExternalNavigationUrl(candidate);


    internal static readonly TimeSpan ExternalNavigationDnsTimeout = TimeSpan.FromSeconds(8);

    internal enum ExternalNavigationHost
    {
        Public,
        Blocked,
        TimedOut,
    }

    internal static async Task<bool> IsResolvedExternalNavigationUrlPublicAsync(
        string? candidate,
        CancellationToken cancellationToken = default)
    {
        var lookup = await ClassifyExternalNavigationHostAsync(candidate, cancellationToken)
            .ConfigureAwait(false);
        return lookup == ExternalNavigationHost.Public;
    }

    internal static async Task<ExternalNavigationHost> ClassifyExternalNavigationHostAsync(
        string? candidate,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeExternalNavigationUrl(candidate)
            || !Uri.TryCreate(candidate!.Trim(), UriKind.Absolute, out var uri))
        {
            return ExternalNavigationHost.Blocked;
        }

        if (IPAddress.TryParse(uri.DnsSafeHost, out var literal))
        {
            return AreAllResolvedAddressesPublic([literal])
                ? ExternalNavigationHost.Public
                : ExternalNavigationHost.Blocked;
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost)
                .WaitAsync(ExternalNavigationDnsTimeout, cancellationToken)
                .ConfigureAwait(false);
            return AreAllResolvedAddressesPublic(addresses)
                ? ExternalNavigationHost.Public
                : ExternalNavigationHost.Blocked;
        }
        catch (TimeoutException)
        {
            return ExternalNavigationHost.TimedOut;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return ExternalNavigationHost.Blocked;
        }
    }

    private void NoteEmbedPlaybackStarted()
    {
        if (Interlocked.Exchange(ref _embedObservedMedia, 1) != 0)
        {
            return;
        }

        CancelEmbedPlaybackWatch();
    }

    private void CancelEmbedPlaybackWatch()
    {
        var watch = Interlocked.Exchange(ref _embedPlaybackWatchCts, null);
        if (watch is null)
        {
            return;
        }

        try { watch.Cancel(); } catch { }
        try { watch.Dispose(); } catch { }
    }

    private void ArmEmbedPlaybackWatch(int generation)
    {
        CancelEmbedPlaybackWatch();
        Interlocked.Exchange(ref _embedObservedMedia, 0);
        var watch = CancellationTokenSource.CreateLinkedTokenSource(_playerLifetimeCts.Token);
        _embedPlaybackWatchCts = watch;
        _ = ObserveEmbedPlaybackDeadlineAsync(generation, watch);
    }

    private async Task ObserveEmbedPlaybackDeadlineAsync(int generation, CancellationTokenSource watch)
    {
        try
        {
            await Task.Delay(CleanPlayerStartupTimeoutMs, watch.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!IsCurrentLoad(generation) || !_isEmbedMode || Volatile.Read(ref _embedObservedMedia) != 0)
        {
            return;
        }

        AppLogger.Warn("anime.player.embed", "Embed playback produced no completed video response before the deadline.");
        ShowPlaybackUnavailable("This video server did not start playback. Try another source.");
    }

    private void ClearPendingEmbedMediaRequests()
    {
        lock (_embedMediaRequestGate)
        {
            _embedMediaRequestUris.Clear();
        }
    }

    private void NotePendingEmbedMediaRequest(string uri)
    {
        lock (_embedMediaRequestGate)
        {
            if (_embedMediaRequestUris.Count >= 64 && !_embedMediaRequestUris.Contains(uri))
            {
                return;
            }

            _embedMediaRequestUris.Add(uri);
        }
    }

    private bool TakePendingEmbedMediaRequest(string uri)
    {
        lock (_embedMediaRequestGate)
        {
            return _embedMediaRequestUris.Remove(uri);
        }
    }

    private void OnEmbedWebResourceResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            if (!_isEmbedMode)
            {
                return;
            }

            var uri = e.Request?.Uri;
            if (string.IsNullOrWhiteSpace(uri) || !TakePendingEmbedMediaRequest(uri))
            {
                return;
            }

            var status = e.Response?.StatusCode ?? 0;
            if (status is >= 200 and < 300)
            {
                NoteEmbedPlaybackStarted();
            }
        }
        catch { }
    }

    internal static bool AreAllResolvedAddressesPublic(IEnumerable<IPAddress>? addresses)
    {
        if (addresses is null)
        {
            return false;
        }

        var found = false;
        foreach (var address in addresses)
        {
            found = true;
            if (IsPrivateOrLoopbackAddress(address))
            {
                return false;
            }
        }

        return found;
    }

    private static bool IsSafeBrowserHandoffUrl(string? candidate)
    {


        return IsSafeExternalNavigationUrl(candidate)
            && !IsKnownUnsafeEmbedRedirectUrl(candidate);
    }

    private static string? NormalizeSafeHttpUrl(string? candidate)
    {
        return IsSafeExternalNavigationUrl(candidate)
            && Uri.TryCreate(candidate!.Trim(), UriKind.Absolute, out var uri)
            ? uri.AbsoluteUri
            : null;
    }

    private static bool IsPrivateOrLoopbackHost(Uri uri)
    {
        if (uri.IsLoopback
            || string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(uri.DnsSafeHost, out var address))
        {
            return false;
        }

        return IsPrivateOrLoopbackAddress(address);
    }

    private static bool IsPrivateOrLoopbackAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return IsPrivateOrLoopbackAddress(address.MapToIPv4());
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 0
                || bytes[0] == 10
                || bytes[0] == 127
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))
                || bytes[0] >= 224;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.IPv6None)
                || address.IsIPv6Multicast
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || (bytes[0] & 0xfe) == 0xfc;
        }

        return true;
    }


    internal static string SerializePlayerSourceForScript(string value) => JsonSerializer.Serialize(value ?? string.Empty);

    private readonly record struct TrustedPlayerMessage(
        string Type,
        int LoadGeneration,
        double PositionSec,
        bool HasPosition,
        double DurationSec = 0,
        bool HasDuration = false,
        double PlaybackRate = 1,
        bool HasPlaybackRate = false,
        string SubtitleLanguage = "",
        bool HasSubtitle = false);

    private void RememberWatchSnapshot(TrustedPlayerMessage playerMessage)
    {
        if (!_watchSessionOpen)
        {
            return;
        }

        if (playerMessage.HasDuration && playerMessage.DurationSec > 1)
        {
            var percent = (int)Math.Clamp(
                Math.Round(playerMessage.PositionSec / playerMessage.DurationSec * 100d),
                0,
                100);
            _watchPercent = percent;
        }

        if (playerMessage.HasPlaybackRate)
        {
            _watchRate = playerMessage.PlaybackRate;
        }

        if (playerMessage.HasSubtitle)
        {
            _watchSubtitle = playerMessage.SubtitleLanguage;
        }
    }

    private static bool TryParseTrustedPlayerMessage(string? raw, out TrustedPlayerMessage message)
    {
        message = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxPlayerMessageChars)
        {
            return false;
        }

        var payload = raw.Trim();
        for (var depth = 0; depth < 2; depth++)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    payload = root.GetString() ?? string.Empty;
                    continue;
                }

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var typeValue)
                    || typeValue.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var candidate = typeValue.GetString() ?? string.Empty;
                if (!TrustedPlayerMessageTypes.Contains(candidate))
                {
                    return false;
                }

                if (!root.TryGetProperty("g", out var generationValue)
                    || generationValue.ValueKind != JsonValueKind.Number
                    || !generationValue.TryGetInt32(out var loadGeneration)
                    || loadGeneration <= 0)
                {
                    return false;
                }

                var positionSec = 0.0;
                var hasPosition = root.TryGetProperty("position", out var position)
                    && position.ValueKind == JsonValueKind.Number
                    && position.TryGetDouble(out positionSec)
                    && double.IsFinite(positionSec);
                if (hasPosition)
                {
                    positionSec = Math.Clamp(positionSec, 0, 86_400);
                }

                var durationSec = 0.0;
                var hasDuration = root.TryGetProperty("duration", out var duration)
                    && duration.ValueKind == JsonValueKind.Number
                    && duration.TryGetDouble(out durationSec)
                    && double.IsFinite(durationSec);
                if (hasDuration)
                {
                    durationSec = Math.Clamp(durationSec, 0, 86_400);
                }

                var playbackRate = 1.0;
                var hasPlaybackRate = root.TryGetProperty("playbackRate", out var rate)
                    && rate.ValueKind == JsonValueKind.Number
                    && rate.TryGetDouble(out playbackRate)
                    && double.IsFinite(playbackRate)
                    && playbackRate is >= 0.25 and <= 4;
                if (!hasPlaybackRate)
                {
                    playbackRate = 1;
                }

                var subtitleLanguage = string.Empty;
                var hasSubtitle = root.TryGetProperty("subtitleLanguage", out var subtitle)
                    && subtitle.ValueKind == JsonValueKind.String;
                if (hasSubtitle)
                {
                    subtitleLanguage = (subtitle.GetString() ?? string.Empty).Trim();
                    if (subtitleLanguage.Length > 32)
                    {
                        subtitleLanguage = subtitleLanguage[..32];
                    }
                }

                message = new TrustedPlayerMessage(
                    candidate,
                    loadGeneration,
                    positionSec,
                    hasPosition,
                    durationSec,
                    hasDuration,
                    playbackRate,
                    hasPlaybackRate,
                    subtitleLanguage,
                    hasSubtitle);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    internal static bool TryParseTrustedPlayerMessageType(string? raw, out string type)
    {
        type = string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxPlayerMessageChars)
        {
            return false;
        }

        var payload = raw.Trim();
        for (var depth = 0; depth < 2; depth++)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.ValueKind == JsonValueKind.String)
                {
                    payload = document.RootElement.GetString() ?? string.Empty;
                    continue;
                }

                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("type", out var typeValue)
                    || typeValue.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var candidate = typeValue.GetString() ?? string.Empty;
                if (!TrustedPlayerMessageTypes.Contains(candidate))
                {
                    return false;
                }

                type = candidate;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    internal static bool TryGetTrustedPlayerLoadGeneration(string? raw, out int loadGeneration)
    {
        loadGeneration = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxPlayerMessageChars)
        {
            return false;
        }

        var payload = raw.Trim();
        for (var depth = 0; depth < 2; depth++)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.ValueKind == JsonValueKind.String)
                {
                    payload = document.RootElement.GetString() ?? string.Empty;
                    continue;
                }

                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("g", out var generationValue)
                    && generationValue.ValueKind == JsonValueKind.Number
                    && generationValue.TryGetInt32(out loadGeneration)
                    && loadGeneration > 0;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    internal static bool IsCurrentCleanPlayerMessageLoad(int playerLoadGeneration, int activeLoadGeneration) =>
        playerLoadGeneration > 0 && playerLoadGeneration == activeLoadGeneration;

    private static bool TryGetTrustedPlayerPosition(string? raw, out double positionSec)
    {
        positionSec = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxPlayerMessageChars)
        {
            return false;
        }

        var payload = raw.Trim();
        for (var depth = 0; depth < 2; depth++)
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    payload = root.GetString() ?? string.Empty;
                    continue;
                }

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("position", out var position)
                    || position.ValueKind != JsonValueKind.Number
                    || !position.TryGetDouble(out var candidate)
                    || !double.IsFinite(candidate))
                {
                    return false;
                }

                positionSec = Math.Clamp(candidate, 0, 86_400);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return false;
    }

    internal static bool IsTrustedPlayerMessageSource(string? source)
    {
        return string.Equals(source?.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase)
            || IsOfflineVirtualHostUrl(source);
    }


    internal static bool AcceptsCleanPlayerMessage(bool isEmbedMode, string? source) =>
        !isEmbedMode && IsTrustedPlayerMessageSource(source);

    internal static bool AcceptsPlayerMessage(bool isEmbedMode, string? source, string? type)
    {
        if (string.Equals(type, "intro-skipped", StringComparison.Ordinal))
        {
            return true;
        }

        return AcceptsCleanPlayerMessage(isEmbedMode, source);
    }

    internal static bool IsAllowedCleanPlayerTopLevelNavigation(string? candidate)
    {
        return string.Equals(candidate?.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase)
            || IsOfflineVirtualHostUrl(candidate);
    }


    internal static bool IsAppGeneratedHtmlDocumentUrl(string? candidate)
    {
        return !string.IsNullOrWhiteSpace(candidate)
            && candidate.Trim().StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase);
    }


    internal static string DescribeExternalUrl(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return "[none]";
        }

        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri))
        {
            return "[invalid]";
        }

        if (uri.IsFile)
        {
            return "[local-file]";
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return "[non-web]";
        }

        var authority = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
        return $"{uri.Scheme}://{authority}";
    }

    private void OnPlayerLoadingCancelClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        CancelEpisodeResolve();
        if (_isEpisodeTransitioning)
        {
            return;
        }

        Close();
    }

    private async void OnPlayerRetryClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (_closed || _isEpisodeTransitioning)
            {
                return;
            }

            HidePlayerError();
            var retryIndex = _playerRetryEpisodeIndex;
            _playerRetryEpisodeIndex = -1;
            if (retryIndex >= 0 && retryIndex < _playlist.Count && _scraper is not null)
            {
                await SwitchPlaylistIndexAsync(retryIndex);
                return;
            }

            await NavigateToCurrentPlayAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportWebViewStartupFailure(ex, "the anime player");
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen) ExitFullscreen();
        Close();
    }

    private void OnThemeChanged()
    {
        if (_closed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            try
            {
                Dispatcher.BeginInvoke(OnThemeChanged);
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        ApplyWebViewBackground();
    }

    // theme-audit-begin: Copies the theme base into the WebView host colour.
    private void ApplyWebViewBackground()
    {
        try
        {
            if (_closed)
            {
                return;
            }

            if (TryFindResource("ThemePrimaryBlackColor") is System.Windows.Media.Color theme)
            {
                Browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(theme.A, theme.R, theme.G, theme.B);
            }
        }
        catch { }
    }
    // theme-audit-end

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        ThemeService.ThemeChanged -= OnThemeChanged;
        Interlocked.Increment(ref _loadGeneration);
        try { _playerLifetimeCts.Cancel(); } catch { }
        CancelEpisodeResolve();
        try { _playerLifetimeCts.Dispose(); } catch { }
        lock (_resolveCtsGate)
        {
            try { _episodeResolveCts?.Dispose(); } catch { }
            _episodeResolveCts = null;
        }
        try { _hintTimer?.Stop(); } catch { }
        EndWatchingAnalyticsSession();
        SaveProgress(persistImmediately: true);

        try
        {
            DiscordRichPresenceService.Instance.PublishSeriesPresence(
                _seriesTitle,
                _site,
                _playlist.Count > 0 ? _playlist.Count : 0,
                _coverUrl,
                isAnime: true);
        }
        catch
        {
            try { DiscordRichPresenceService.Instance.PublishIdlePresence(); } catch { }
        }

        try
        {
            if (_core is not null)
            {
                try { _core.WebResourceRequested -= OnWebResourceRequested; } catch { }
                try { _core.WebResourceResponseReceived -= OnEmbedWebResourceResponseReceived; } catch { }
                try { _core.NewWindowRequested -= OnNewWindowRequested; } catch { }
                try { _core.NavigationStarting -= OnNavigationStarting; } catch { }
                try { _core.FrameNavigationStarting -= OnFrameNavigationStarting; } catch { }
                try { _core.NavigationCompleted -= OnNavigationCompleted; } catch { }
                try { _core.WebMessageReceived -= OnWebMessageReceived; } catch { }
                try { _core.ContainsFullScreenElementChanged -= OnContainsFullScreenElementChanged; } catch { }
                try { _core.ScriptDialogOpening -= OnScriptDialogOpening; } catch { }
                try { _core.PermissionRequested -= OnPermissionRequested; } catch { }
                try { _core.DownloadStarting -= OnDownloadStarting; } catch { }
                ClearEmbeddedAutoSkipScript();
                ClearOfflineVirtualHostMapping();
                _core = null;
            }

            try { Browser.Dispose(); } catch { }
        }
        catch { }
    }
}
