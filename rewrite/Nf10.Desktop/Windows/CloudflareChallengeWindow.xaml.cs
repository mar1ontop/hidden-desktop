using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;
using System.Runtime.Versioning;

namespace Nf10.Desktop;

[SupportedOSPlatform("windows")]
public partial class CloudflareChallengeWindow : Window
{
    private static readonly IReadOnlyDictionary<string, string[]> CookieFileAliases =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["boxmanhwa"] = ["cf_cookies_mangak.json"],
            ["qimanhwa"] = ["cf_cookies_qiscans.json"],
            ["manhuaus"] = ["cf_cookies_manhua_us.json"],

            ["manhwatop"] = ["cf_cookies_manhwaraw.json"],
            ["manhwaraw"] = ["cf_cookies_manhwatop.json"],
            ["truemanga"] = ["cf_cookies_mangak.json"],
        };

    private readonly string _site;
    private readonly string _url;
    private readonly string _cookieSiteTag;
    private readonly string? _targetHost;
    private bool _coreReady;
    private bool _isClosed;
    private int _loadGeneration;
    private bool _webViewDisposed;
    private CoreWebView2? _coreWebView2;
    private bool _challengePassedDetected;
    private bool _statusCheckInFlight;
    private bool _saveInProgress;
    private DispatcherTimer? _clearancePollTimer;
    private DispatcherTimer? _sessionTimeoutTimer;
    private DispatcherTimer? _autoAttemptTimer;
    private readonly bool _automaticAttempt;
    private bool _awaitingManualCaptcha;
    private bool _startupFailed;
    private TaskCompletionSource<bool>? _captureNavigationTcs;
    private ulong? _captureNavigationId;
    private string? _captureTargetUrl;
    private static readonly TimeSpan ClearancePollInterval = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan AutomaticAttemptTimeout = TimeSpan.FromSeconds(5);
    public CloudflareChallengeWindow(string site, string url, bool automaticAttempt = false)
    {
        InitializeComponent();
        _automaticAttempt = automaticAttempt;
        _site = string.IsNullOrWhiteSpace(site) ? "source" : site;
        SourceInitialized += (_, _) => WindowTitleBarTheme.Apply(this);
        _cookieSiteTag = SiteNameHelper.NormalizeSupportedSite(_site);
        if (Uri.TryCreate(url, UriKind.Absolute, out var targetUri)
            && (string.Equals(targetUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            _url = targetUri.AbsoluteUri;
            _targetHost = targetUri.Host;
        }
        else
        {
            _url = "about:blank";
            _targetHost = null;
        }
        Loaded += OnLoaded;
        Closed += OnClosed;
        ThemeService.ThemeChanged += OnThemeChanged;
        ApplyWebViewBackground();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        ThemeService.ThemeChanged -= OnThemeChanged;
        _loadGeneration++;
        _captureNavigationTcs?.TrySetResult(false);
        StopTimers();
        try { Browser.NavigationCompleted -= OnNavigationCompleted; } catch { }
        if (_coreWebView2 is not null)
        {
            try { _coreWebView2.NavigationStarting -= OnNavigationStarting; } catch { }
            _coreWebView2 = null;
        }


        try
        {
            _ = Dispatcher.BeginInvoke(new Action(DisposeWebViewSafe), DispatcherPriority.Background);
        }
        catch
        {
            DisposeWebViewSafe();
        }
    }

    private void OnThemeChanged()
    {
        if (_isClosed)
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

    private void ApplyWebViewBackground()
    {
        try
        {
            if (_webViewDisposed)
            {
                return;
            }

            if (TryFindResource("ThemeSurface0A0A0AColor") is System.Windows.Media.Color theme)
            {
                // theme-audit: Copies the app base into the WebView host colour.
                Browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(theme.A, theme.R, theme.G, theme.B);
            }
        }
        catch { }
    }

    private void DisposeWebViewSafe()
    {
        if (_webViewDisposed)
        {
            return;
        }

        _webViewDisposed = true;
        try { Browser?.Dispose(); } catch { }
    }

    private void StopTimers()
    {
        if (_clearancePollTimer is not null)
        {
            _clearancePollTimer.Stop();
            _clearancePollTimer.Tick -= OnClearancePollTick;
            _clearancePollTimer = null;
        }

        if (_sessionTimeoutTimer is not null)
        {
            _sessionTimeoutTimer.Stop();
            _sessionTimeoutTimer.Tick -= OnSessionTimeoutTick;
            _sessionTimeoutTimer = null;
        }

        StopAutoAttemptTimer();
    }

    private void StopAutoAttemptTimer()
    {
        if (_autoAttemptTimer is null)
        {
            return;
        }

        _autoAttemptTimer.Stop();
        _autoAttemptTimer.Tick -= OnAutomaticAttemptElapsed;
        _autoAttemptTimer = null;
    }

    private void ShowManualCaptchaInstructions()
    {
        if (_isClosed)
        {
            return;
        }

        // The short check did not save cf_clearance. Stay on this WebView until the user finishes or cancels.
        _awaitingManualCaptcha = true;
        HeaderText.Text = $"Complete Cloudflare check for {SiteNameHelper.FormatDisplayName(_site)}";
        StatusText.Text = "Complete the CAPTCHA in the browser view, then click Done.";
        FooterHintText.Text = "Complete the CAPTCHA in the browser view, then click Done.";
        DoneButton.IsEnabled = true;
    }

    private void OnAutomaticAttemptElapsed(object? sender, EventArgs e)
    {
        StopAutoAttemptTimer();
        if (_isClosed || _challengePassedDetected || _saveInProgress || _awaitingManualCaptcha)
        {
            return;
        }

        if (_startupFailed || string.IsNullOrWhiteSpace(_targetHost))
        {
            return;
        }

        ShowManualCaptchaInstructions();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        var loadGen = ++_loadGeneration;
        if (_automaticAttempt)
        {
            HeaderText.Text = $"Checking Cloudflare for {SiteNameHelper.FormatDisplayName(_site)}";
            StatusText.Text = "Checking Cloudflare clearance...";
            _autoAttemptTimer = new DispatcherTimer { Interval = AutomaticAttemptTimeout };
            _autoAttemptTimer.Tick += OnAutomaticAttemptElapsed;
            _autoAttemptTimer.Start();
        }
        else
        {
            HeaderText.Text = $"Complete Cloudflare check for {SiteNameHelper.FormatDisplayName(_site)}";
        }

        if (string.IsNullOrWhiteSpace(_targetHost))
        {
            StopAutoAttemptTimer();
            StatusText.Text = "This source does not have a valid verification address.";
            FooterHintText.Text = "Close this window, then choose another source or refresh its configuration.";
            DoneButton.IsEnabled = false;
            return;
        }

        var userDataDir = ClearedSessionFetcher.ProfileFolder;
        Directory.CreateDirectory(userDataDir);

        try
        {
            await ClearedSessionFetcher.ReleaseProfileAsync();
            if (_isClosed || loadGen != _loadGeneration)
            {
                return;
            }

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            if (_isClosed || loadGen != _loadGeneration || _webViewDisposed)
            {
                return;
            }

            await Browser.EnsureCoreWebView2Async(env);
            if (_isClosed || loadGen != _loadGeneration || _webViewDisposed)
            {
                return;
            }

            var core = Browser.CoreWebView2;
            _coreWebView2 = core;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            try
            {
                core.Settings.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
            }
            catch (Exception)
            {

            }


            core.NavigationStarting += OnNavigationStarting;
            Browser.NavigationCompleted += OnNavigationCompleted;
            _coreReady = true;
            StartClearancePolling();
            StartSessionTimeout();
            core.Navigate(_url);
            if (!_awaitingManualCaptcha)
            {
                StatusText.Text = _automaticAttempt
                    ? "Checking Cloudflare clearance..."
                    : "Complete the verification in the browser. Hidden will save the resulting session.";
            }
        }
        catch (ObjectDisposedException)
        {

        }
        catch (Exception ex)
        {
            _startupFailed = true;
            StopAutoAttemptTimer();
            if (!_isClosed && loadGen == _loadGeneration)
            {
                var message = WebView2RuntimeSupport.DescribeFailure(ex, "Cloudflare verification");
                if (WebView2RuntimeSupport.IsRuntimeMissing(ex))
                {
                    StatusText.Text = "Microsoft Edge WebView2 Runtime is required. Install it, then retry verification.";
                    var choice = DarkMessageBox.Show(
                        this,
                        "WebView2 Runtime required",
                        message,
                        "Open Microsoft download page", "Close");
                    if (string.Equals(choice, "Open Microsoft download page", StringComparison.Ordinal))
                    {
                        _ = WebView2RuntimeSupport.TryOpenRuntimeDownloadPage();
                    }
                }
                else
                {
                    StatusText.Text = message;
                }
                DoneButton.IsEnabled = false;
            }
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(e.Uri))
        {
            return;
        }

        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri))
        {
            e.Cancel = true;
            return;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            e.Cancel = true;
            StatusText.Text = "Navigation blocked — verification only supports HTTP(S) web pages.";
            return;
        }

        if (IsAllowedNavigationHost(uri.Host))
        {
            if (_captureNavigationTcs is not null && !string.IsNullOrWhiteSpace(_captureTargetUrl))
            {
                _captureNavigationId = e.NavigationId;
            }

            return;
        }

        e.Cancel = true;
        StatusText.Text = "Navigation blocked — stay on the source site to complete verification.";
    }

    private bool IsAllowedNavigationHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, _targetHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_targetHost) && HostsShareSiteDomain(host, _targetHost))
        {
            return true;
        }

        return IsCloudflareOwnedHost(host);
    }

    private static bool IsCloudflareOwnedHost(string host)
    {
        return string.Equals(host, "cloudflare.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".cloudflare.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HostsShareSiteDomain(string host, string targetHost)
    {
        var normalizedHost = NormalizeComparableHost(host);
        var normalizedTarget = NormalizeComparableHost(targetHost);
        if (string.Equals(normalizedHost, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedHost.EndsWith("." + normalizedTarget, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeComparableHost(string host)
    {
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            return host[4..];
        }

        return host;
    }

    private void StartClearancePolling()
    {
        _clearancePollTimer?.Stop();
        _clearancePollTimer = new DispatcherTimer { Interval = ClearancePollInterval };
        _clearancePollTimer.Tick += OnClearancePollTick;
        _clearancePollTimer.Start();
    }

    private void StartSessionTimeout()
    {
        _sessionTimeoutTimer?.Stop();
        _sessionTimeoutTimer = new DispatcherTimer { Interval = SessionTimeout };
        _sessionTimeoutTimer.Tick += OnSessionTimeoutTick;
        _sessionTimeoutTimer.Start();
    }

    private void OnSessionTimeoutTick(object? sender, EventArgs e)
    {
        if (_isClosed || _challengePassedDetected)
        {
            return;
        }

        StatusText.Text = "Verification is taking longer than expected. Complete the challenge or click Cancel.";
        FooterHintText.Text = "This session has been open for 15 minutes — cancel and retry if the page appears stuck.";
    }

    private async void OnClearancePollTick(object? sender, EventArgs e)
    {
        if (_isClosed || !_coreReady || _challengePassedDetected)
        {
            return;
        }

        try
        {
            var currentUrl = _coreWebView2?.Source ?? string.Empty;
            await UpdateChallengeStatusAsync(currentUrl, httpStatusCode: null);
        }
        catch (ObjectDisposedException)
        {
            StopTimers();
        }
        catch (InvalidOperationException)
        {
            StopTimers();
        }
        catch (Exception ex)
        {
            AppLogger.Error("cloudflare_challenge", "OnClearancePollTick failed", ex);
        }
    }


    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isClosed || !_coreReady)
        {
            return;
        }

        if (_captureNavigationTcs is not null)
        {
            if (e.IsSuccess && (_captureNavigationId is null || e.NavigationId == _captureNavigationId.Value))
            {
                _captureNavigationTcs.TrySetResult(true);
            }

            return;
        }

        try
        {
            if (!e.IsSuccess)
            {
                if (_awaitingManualCaptcha)
                {
                    DoneButton.IsEnabled = true;
                    return;
                }

                if (!_challengePassedDetected)
                {
                    DoneButton.IsEnabled = false;
                    StatusText.Text = $"Navigation failed (HTTP {e.HttpStatusCode}). Retry or reload the page.";
                }

                return;
            }

            var currentUrl = _coreWebView2?.Source ?? string.Empty;
            await UpdateChallengeStatusAsync(currentUrl, e.HttpStatusCode);
        }
        catch (ObjectDisposedException)
        {
            StopTimers();
        }
        catch (InvalidOperationException)
        {
            StopTimers();
        }
        catch (Exception ex)
        {
            AppLogger.Error("cloudflare_challenge", "OnNavigationCompleted failed", ex);
        }
    }

    private async Task UpdateChallengeStatusAsync(string currentUrl, int? httpStatusCode)
    {
        if (_isClosed || !_coreReady || _challengePassedDetected || _statusCheckInFlight)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(currentUrl))
        {
            return;
        }

        _statusCheckInFlight = true;
        try
        {
            var hasClearance = await HasCloudflareClearanceCookieAsync(currentUrl);
            if (_isClosed || _challengePassedDetected)
            {
                return;
            }

            if (hasClearance && IsOnTargetSiteHost(currentUrl))
            {
                MarkChallengePassed();
                return;
            }

            if (_awaitingManualCaptcha)
            {
                return;
            }

            if (IsCloudflareChallengeUrl(currentUrl, httpStatusCode))
            {
                DoneButton.IsEnabled = false;
                StatusText.Text = "Cloudflare challenge in progress...";
                return;
            }

            DoneButton.IsEnabled = false;
            StatusText.Text = IsOnTargetSiteHost(currentUrl)
                ? "Cloudflare challenge in progress..."
                : "Site loaded, but CF clearance cookie not detected yet.";
        }
        finally
        {
            _statusCheckInFlight = false;
        }
    }

    private async void MarkChallengePassed()
    {
        try
        {
            _challengePassedDetected = true;
            StopTimers();
            DoneButton.IsEnabled = true;
            StatusText.Text = "Challenge passed — auto-saving cookies...";
            FooterHintText.Text = "Cloudflare challenge passed. Saving cookies...";
            await System.Threading.Tasks.Task.Delay(300);
            if (!_isClosed)
            {
                OnDoneClick(this, new RoutedEventArgs());
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("cloudflare_challenge", "MarkChallengePassed failed", ex);
        }
    }

    private async Task CaptureClearedHomeAsync()
    {
        // Cookie replay still receives the Cloudflare challenge. Read the listing from this WebView instead.
        if (_isClosed || _webViewDisposed || _coreWebView2 is null || string.IsNullOrWhiteSpace(_targetHost))
        {
            return;
        }

        StatusText.Text = "Loading the source page...";
        FooterHintText.Text = "Reading the source listing from this browser session.";

        var pages = new List<(string Url, string Html)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await TryCaptureCurrentPageAsync(pages, seen);
        if (_isClosed || _coreWebView2 is null)
        {
            return;
        }

        if (!Uri.TryCreate(_coreWebView2.Source ?? _url, UriKind.Absolute, out var originUri))
        {
            WriteClearedHomeFile(pages);
            return;
        }

        var origin = $"{originUri.Scheme}://{originUri.Host}";
        foreach (var target in ListingCaptureTargets(origin, _site))
        {
            if (pages.Count >= 3 || _isClosed)
            {
                break;
            }

            if (seen.Contains(NormalizePageKey(target)))
            {
                continue;
            }

            if (!await NavigateForCaptureAsync(target))
            {
                continue;
            }

            await TryCaptureCurrentPageAsync(pages, seen);
        }

        WriteClearedHomeFile(pages);
    }

    private async Task TryCaptureCurrentPageAsync(List<(string Url, string Html)> pages, HashSet<string> seen)
    {
        if (pages.Count >= 3 || _isClosed || _webViewDisposed)
        {
            return;
        }

        var current = _coreWebView2?.Source;
        if (string.IsNullOrWhiteSpace(current) || !IsCaptureUrlAllowed(current))
        {
            return;
        }

        var key = NormalizePageKey(current);
        if (!seen.Add(key))
        {
            return;
        }

        var html = await ReadDocumentHtmlAsync();
        if (html is null || html.Length > 700_000 || IsChallengeHtml(html) || IsNotFoundHtml(html))
        {
            return;
        }

        pages.Add((current, html));
    }

    private static string[] ListingCaptureTargets(string origin, string? site)
    {
        // DragonTea retired /manga/; its listing lives under /novel/ with / as backup.
        if (string.Equals(site, "dragontea", StringComparison.OrdinalIgnoreCase))
        {
            return [$"{origin}/", $"{origin}/novel/"];
        }

        return [$"{origin}/manga/?m_orderby=latest", $"{origin}/"];
    }

    private static bool IsNotFoundHtml(string html) =>
        html.Contains("Oops! page not found", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> NavigateForCaptureAsync(string url)
    {
        var core = _coreWebView2;
        if (core is null || _isClosed || _webViewDisposed)
        {
            return false;
        }

        if (UrlsMatch(url, core.Source))
        {
            return true;
        }

        var before = core.Source ?? "";
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _captureNavigationId = null;
        _captureTargetUrl = url;
        _captureNavigationTcs = tcs;
        try
        {
            core.Navigate(url);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(12)));
            if (completed != tcs.Task || _isClosed)
            {
                return false;
            }

            if (!await tcs.Task)
            {
                return false;
            }

            return await WaitForStableDocumentAsync(TimeSpan.FromSeconds(4), before, url);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_captureNavigationTcs, tcs))
            {
                _captureNavigationTcs = null;
                _captureTargetUrl = null;
                _captureNavigationId = null;
            }
        }
    }

    private async Task<bool> WaitForStableDocumentAsync(TimeSpan budget, string previousUrl, string targetUrl)
    {
        var core = _coreWebView2;
        if (core is null || _isClosed || _webViewDisposed)
        {
            return false;
        }

        var deadline = DateTime.UtcNow + budget;
        var previous = "";
        var stableAt = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline && !_isClosed && !_webViewDisposed)
        {
            var source = core.Source ?? "";
            if (!string.Equals(source, previous, StringComparison.Ordinal))
            {
                previous = source;
                stableAt = DateTime.UtcNow;
            }

            var ready = await ReadReadyStateAsync();
            var arrived = UrlsMatch(targetUrl, source)
                || !string.Equals(NormalizePageKey(source), NormalizePageKey(previousUrl), StringComparison.OrdinalIgnoreCase);
            if (arrived
                && IsCaptureUrlAllowed(source)
                && (ready == "complete" || ready == "interactive")
                && (DateTime.UtcNow - stableAt).TotalMilliseconds >= 400)
            {
                return true;
            }

            await Task.Delay(150);
        }

        return false;
    }

    private async Task<string?> ReadDocumentHtmlAsync()
    {
        var core = _coreWebView2;
        if (core is null || _isClosed || _webViewDisposed)
        {
            return null;
        }

        try
        {
            var json = await core.ExecuteScriptAsync(
                "document.documentElement ? document.documentElement.outerHTML : ''");
            if (string.IsNullOrWhiteSpace(json) || json == "null")
            {
                return null;
            }

            return System.Text.Json.JsonSerializer.Deserialize<string>(json);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async Task<string> ReadReadyStateAsync()
    {
        var core = _coreWebView2;
        if (core is null || _isClosed || _webViewDisposed)
        {
            return "";
        }

        try
        {
            var json = await core.ExecuteScriptAsync("document.readyState");
            return System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? "";
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return "";
        }
    }

    private void WriteClearedHomeFile(IReadOnlyList<(string Url, string Html)> pages)
    {
        var tag = (_cookieSiteTag ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsSafeSiteTag(tag) || pages.Count == 0 || _isClosed)
        {
            return;
        }

        var exportDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NF10");
        Directory.CreateDirectory(exportDir);
        var kept = pages.Take(3).ToList();
        while (kept.Count > 0)
        {
            var payload = new Dictionary<string, object?>
            {
                ["site"] = tag,
                ["savedAt"] = DateTime.UtcNow.ToString("O"),
                ["pages"] = kept.Select(static page => new Dictionary<string, string>
                {
                    ["url"] = page.Url,
                    ["html"] = page.Html,
                }).ToArray(),
            };
            var json = System.Text.Json.JsonSerializer.Serialize(payload);
            if (System.Text.Encoding.UTF8.GetByteCount(json) <= 2_500_000)
            {
                AtomicFileWriter.WriteTextAtomic(
                    Path.Combine(exportDir, $"cf_home_{tag}.json"),
                    json,
                    createBackup: false);
                AppLogger.Info("cloudflare.home", $"Saved {kept.Count} cleared listing page(s) for source '{_site}'.");
                return;
            }

            kept.RemoveAt(kept.Count - 1);
        }
    }

    private static bool IsSafeSiteTag(string tag)
    {
        if (string.IsNullOrEmpty(tag) || tag.Length > 128)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(tag[0]))
        {
            return false;
        }

        for (var i = 1; i < tag.Length; i++)
        {
            var c = tag[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsChallengeHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return true;
        }

        var sample = html.Length > 16000 ? html[..16000] : html;
        var lower = sample.ToLowerInvariant();
        return lower.Contains("just a moment", StringComparison.Ordinal)
               || lower.Contains("cf-browser-verification", StringComparison.Ordinal)
               || lower.Contains("challenge-platform", StringComparison.Ordinal)
               || lower.Contains("cf-challenge", StringComparison.Ordinal)
               || lower.Contains("attention required", StringComparison.Ordinal)
               || lower.Contains("checking your browser", StringComparison.Ordinal);
    }

    private bool IsCaptureUrlAllowed(string url)
    {
        return IsOnTargetSiteHost(url);
    }

    private static bool UrlsMatch(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected)
            || string.IsNullOrWhiteSpace(actual)
            || !Uri.TryCreate(expected, UriKind.Absolute, out var expectedUri)
            || !Uri.TryCreate(actual, UriKind.Absolute, out var actualUri))
        {
            return false;
        }

        return string.Equals(expectedUri.Scheme, actualUri.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(NormalizeComparableHost(expectedUri.Host), NormalizeComparableHost(actualUri.Host), StringComparison.OrdinalIgnoreCase)
               && string.Equals(expectedUri.AbsolutePath.TrimEnd('/'), actualUri.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
               && string.Equals(expectedUri.Query, actualUri.Query, StringComparison.Ordinal);
    }

    private static string NormalizePageKey(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        return $"{uri.Scheme}://{NormalizeComparableHost(uri.Host)}{uri.AbsolutePath.TrimEnd('/')}{uri.Query}";
    }

    private async void OnDoneClick(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _saveInProgress)
        {
            return;
        }

        if (!_coreReady)
        {
            DialogResult = false;
            Close();
            return;
        }

        _saveInProgress = true;
        DoneButton.IsEnabled = false;
        StatusText.Text = "Extracting and saving cookies...";
        var saveSucceeded = false;
        AppLogger.Info("cloudflare.cookies", $"Saving Cloudflare cookies for source '{_site}'.");

        try
        {
            var core = _coreWebView2;
            if (core is null || _webViewDisposed)
            {
                return;
            }

            var cookies = await CollectCookiesAsync(core.Source ?? _url);
            if (_isClosed || _webViewDisposed)
            {
                return;
            }

            var uaJson = await core.ExecuteScriptAsync("navigator.userAgent");
            if (_isClosed || _webViewDisposed)
            {
                return;
            }

            var ua = System.Text.Json.JsonSerializer.Deserialize<string>(uaJson) ?? string.Empty;

            var cookieRecords = CreateCookieRecords(cookies);
            if (cookieRecords.Count == 0)
            {
                StatusText.Text = "No usable source cookies were found. Complete the challenge, then click Done again.";
                FooterHintText.Text = "Cookie save failed because no cookies were exported.";
                AppLogger.Warn("cloudflare.cookies", $"No cookies exported for source '{_site}'.");
                return;
            }

            if (!cookieRecords.Any(static cookie => string.Equals(cookie.Name, "cf_clearance", StringComparison.OrdinalIgnoreCase)))
            {
                StatusText.Text = "Missing cf_clearance cookie. Finish the challenge, then click Done again.";
                FooterHintText.Text = "Cookie save aborted because Cloudflare clearance was not detected.";
                AppLogger.Warn("cloudflare.cookies", $"cf_clearance missing for source '{_site}'.");
                return;
            }

            _challengePassedDetected = true;
            try
            {
                await CaptureClearedHomeAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("cloudflare.home", $"Could not save the cleared listing for source '{_site}': {ex.Message}");
            }

            if (_isClosed || _webViewDisposed)
            {
                return;
            }

            StatusText.Text = "Extracting and saving cookies...";
            var cookieDict = MergeCookieNames(cookieRecords);

            var payload = new Dictionary<string, object?>
            {
                ["schemaVersion"] = 2,
                ["userAgent"] = ua,
                ["cookies"] = cookieDict,
                ["cookieRecords"] = cookieRecords.Select(static cookie => cookie.ToPayload()).ToArray(),
                ["savedAt"] = DateTime.UtcNow.ToString("O"),
                ["site"] = _cookieSiteTag,
                ["originHost"] = _targetHost ?? string.Empty,
            };

            var exportDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NF10");
            Directory.CreateDirectory(exportDir);

            var innerJson = System.Text.Json.JsonSerializer.Serialize(
                payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });


            string json;
            try
            {
                json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["schemaVersion"] = 3,
                    ["protected"] = CredentialStorageService.ProtectString(innerJson),
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("cloudflare.cookies", $"DPAPI seal failed, writing legacy plaintext cookie file: {ex.Message}");
                json = innerJson;
            }

            var cookieFileNames = GetCookieFileNames().ToArray();
            var writtenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (cookieFileNames.Length == 0)
            {
                throw new InvalidOperationException("No Cloudflare cookie destination is configured for this source.");
            }


            var canonicalFileName = cookieFileNames[0];
            AtomicFileWriter.WriteTextAtomic(
                Path.Combine(exportDir, canonicalFileName),
                json,
                createBackup: false);
            writtenFiles.Add(canonicalFileName);

            foreach (var fileName in cookieFileNames.Skip(1))
            {
                try
                {
                    AtomicFileWriter.WriteTextAtomic(
                        Path.Combine(exportDir, fileName),
                        json,
                        createBackup: false);
                    writtenFiles.Add(fileName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLogger.Warn(
                        "cloudflare.cookies",
                        $"Saved canonical Cloudflare state for '{_site}', but could not update compatibility alias '{fileName}': {ex.Message}");
                }
            }

            ApplicationCacheCoordinator.InvalidateSiteCaches(_cookieSiteTag, includeDisk: true);
            BustHomeCache(_cookieSiteTag);

            StatusText.Text = $"Saved {cookieRecords.Count} scoped cookie(s) for {SiteNameHelper.FormatDisplayName(_site)}.";
            FooterHintText.Text = writtenFiles.Count > 1
                ? $"Cookie save succeeded ({writtenFiles.Count} files). You can close this window."
                : "Cookie save succeeded. You can close this window.";
            AppLogger.Info("cloudflare.cookies", $"Saved {cookieRecords.Count} scoped cookies for source '{_site}' ({writtenFiles.Count} files).");
            saveSucceeded = true;
        }
        catch (IOException ex)
        {
            SetSaveFailureStatus($"Could not save cookies: {UiCopy.SanitizeDetail(ex.Message)}", "Cookie save failed. Keep this window open, then retry Done.");
            AppLogger.Error("cloudflare.cookies", "Cookie save failed due to file I/O error.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            SetSaveFailureStatus($"Could not save cookies: {UiCopy.SanitizeDetail(ex.Message)}", "Cookie save failed due to permissions. Keep this window open, then retry Done.");
            AppLogger.Error("cloudflare.cookies", "Cookie save failed due to access denied.", ex);
        }
        catch (Exception ex)
        {
            SetSaveFailureStatus($"Could not save cookies: {UiCopy.SanitizeDetail(ex.Message)}", "Cookie save failed. Keep this window open, then retry Done.");
            AppLogger.Error("cloudflare.cookies", "Cookie save failed due to unexpected error.", ex);
        }
        finally
        {
            _saveInProgress = false;
            if (!_isClosed && !saveSucceeded)
            {
                DoneButton.IsEnabled = true;
            }
        }

        if (!saveSucceeded || _isClosed)
        {
            return;
        }

        DialogResult = true;
        Close();
    }

    private void SetSaveFailureStatus(string status, string hint)
    {
        if (_isClosed)
        {
            return;
        }

        StatusText.Text = status;
        FooterHintText.Text = hint;
    }

    internal static bool HasSavedClearance(string site)
    {
        var tag = SiteNameHelper.NormalizeSupportedSite(site);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NF10",
            $"cf_cookies_{tag}.json");
        return File.Exists(path);
    }

    private IEnumerable<string> GetCookieFileNames()
    {
        var names = new List<string> { $"cf_cookies_{_cookieSiteTag}.json" };
        if (CookieFileAliases.TryGetValue(_cookieSiteTag, out var aliases))
        {
            names.AddRange(aliases);
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyList<CoreWebView2Cookie>> CollectCookiesAsync(string currentUrl)
    {
        var cookieManager = Browser.CoreWebView2.CookieManager;
        var cookies = new List<CoreWebView2Cookie>();
        foreach (var cookieUri in GetCookieLookupUris(currentUrl))
        {
            cookies.AddRange(await cookieManager.GetCookiesAsync(cookieUri));
        }

        return cookies;
    }

    private IEnumerable<string> GetCookieLookupUris(string currentUrl)
    {
        var uris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in new[] { currentUrl, _url })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                uris.Add(ResolveCookieUri(candidate));
            }
        }

        return uris;
    }

    private IReadOnlyList<ExportCookieRecord> CreateCookieRecords(IReadOnlyList<CoreWebView2Cookie> cookies)
    {
        if (string.IsNullOrWhiteSpace(_targetHost))
        {
            return [];
        }

        var nowUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var records = new Dictionary<string, ExportCookieRecord>(StringComparer.Ordinal);
        foreach (var cookie in cookies.OrderByDescending(ScoreCookie))
        {
            var domain = NormalizeCookieDomain(cookie.Domain);
            if (!IsCookieDomainForTargetHost(domain, _targetHost)
                || !IsSafeCookieName(cookie.Name)
                || !IsSafeCookieValue(cookie.Value))
            {
                continue;
            }

            var path = NormalizeCookiePath(cookie.Path);
            var expiresUnixSeconds = GetCookieExpiresUnixSeconds(cookie);
            if (expiresUnixSeconds is not null && expiresUnixSeconds <= nowUnixSeconds)
            {
                continue;
            }

            var record = new ExportCookieRecord(
                cookie.Name,
                cookie.Value ?? string.Empty,
                domain,
                path,
                cookie.IsSecure,
                expiresUnixSeconds);
            var key = $"{record.Name}\n{record.Domain}\n{record.Path}";
            records.TryAdd(key, record);
        }

        return records.Values
            .OrderBy(static cookie => cookie.Name, StringComparer.Ordinal)
            .ThenBy(static cookie => cookie.Domain, StringComparer.Ordinal)
            .ThenBy(static cookie => cookie.Path, StringComparer.Ordinal)
            .Take(128)
            .ToArray();
    }

    private static Dictionary<string, string> MergeCookieNames(IReadOnlyList<ExportCookieRecord> cookies)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cookie in cookies.OrderByDescending(ScoreCookie))
        {
            merged.TryAdd(cookie.Name, cookie.Value);
        }

        return merged;
    }

    private static int ScoreCookie(CoreWebView2Cookie cookie) =>
        ScoreCookie(cookie.Name, cookie.Domain, cookie.Path, cookie.IsSecure);

    private static int ScoreCookie(ExportCookieRecord cookie) =>
        ScoreCookie(cookie.Name, cookie.Domain, cookie.Path, cookie.Secure);

    private static int ScoreCookie(string name, string? domain, string? path, bool secure)
    {
        var score = path?.Length ?? 0;
        if (string.Equals(path, "/", StringComparison.Ordinal))
        {
            score += 4;
        }

        if (secure)
        {
            score += 1;
        }


        if (string.Equals(name, "cf_clearance", StringComparison.OrdinalIgnoreCase))
        {
            score += 8;
        }

        return score;
    }

    private static string NormalizeCookieDomain(string? domain) =>
        (domain ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();

    private static string NormalizeCookiePath(string? path)
    {
        var normalized = (path ?? string.Empty).Trim();
        return normalized.StartsWith("/", StringComparison.Ordinal) ? normalized : "/";
    }

    private static bool IsCookieDomainForTargetHost(string domain, string targetHost)
    {
        var target = NormalizeCookieDomain(targetHost);
        return !string.IsNullOrWhiteSpace(domain)
               && !string.IsNullOrWhiteSpace(target)
               && (string.Equals(domain, target, StringComparison.Ordinal)
                   || target.EndsWith("." + domain, StringComparison.Ordinal));
    }

    private static bool IsSafeCookieName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256)
        {
            return false;
        }

        return name.All(static character => character is > ' ' and < '\u007f' and not (';' or ',' or '='));
    }

    private static bool IsSafeCookieValue(string? value)
    {
        if (value is null || value.Length > 8192)
        {
            return false;
        }

        return value.All(static character => character is >= ' ' and <= '\u00ff' and not (';' or '\r' or '\n'));
    }

    private static long? GetCookieExpiresUnixSeconds(CoreWebView2Cookie cookie)
    {
        if (cookie.IsSession)
        {
            return null;
        }

        var expires = cookie.Expires;
        if (expires == DateTime.MinValue || expires == DateTime.MaxValue)
        {
            return null;
        }

        var utc = expires.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(expires, DateTimeKind.Utc)
            : expires.ToUniversalTime();
        return new DateTimeOffset(utc).ToUnixTimeSeconds();
    }

    private sealed record ExportCookieRecord(
        string Name,
        string Value,
        string Domain,
        string Path,
        bool Secure,
        long? ExpiresUnixSeconds)
    {
        public Dictionary<string, object?> ToPayload() => new(StringComparer.Ordinal)
        {
            ["name"] = Name,
            ["value"] = Value,
            ["domain"] = Domain,
            ["path"] = Path,
            ["secure"] = Secure,
            ["expiresUnixSeconds"] = ExpiresUnixSeconds,
        };
    }

    private async Task<bool> HasCloudflareClearanceCookieAsync(string currentUrl)
    {
        try
        {
            var cookies = await CollectCookiesAsync(currentUrl);
            return CreateCookieRecords(cookies)
                .Any(static cookie => string.Equals(cookie.Name, "cf_clearance", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private bool IsOnTargetSiteHost(string currentUrl)
    {
        if (string.IsNullOrWhiteSpace(_targetHost)
            || !Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Host, _targetHost, StringComparison.OrdinalIgnoreCase)
               || HostsShareSiteDomain(uri.Host, _targetHost);
    }

    private bool IsCloudflareChallengeUrl(string currentUrl, int? httpStatusCode)
    {
        if (string.IsNullOrWhiteSpace(currentUrl))
        {
            return true;
        }

        var lower = currentUrl.ToLowerInvariant();
        if (lower.Contains("/cdn-cgi/", StringComparison.Ordinal) ||
            lower.Contains("challenges.cloudflare.com", StringComparison.Ordinal) ||
            lower.Contains("challenge-platform", StringComparison.Ordinal))
        {
            return true;
        }


        return httpStatusCode is 403 or 503
               && IsOnTargetSiteHost(currentUrl);
    }

    private static string ResolveCookieUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        return $"{uri.Scheme}://{uri.Host}/";
    }

    private static void BustHomeCache(string safeSite)
    {

        try
        {
            var cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NF10", "home_cache");

            if (!Directory.Exists(cacheDir))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(cacheDir, $"home_*_{safeSite}.json"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {

                }
            }


            var legacyFile = Path.Combine(cacheDir, $"home_{safeSite}.json");
            if (File.Exists(legacyFile))
            {
                File.Delete(legacyFile);
            }
        }
        catch
        {

        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        try
        {
            DialogResult = false;
        }
        catch (InvalidOperationException)
        {

        }
        finally
        {
            Close();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            OnCancelClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

}
