using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Nf10.Desktop.Services;

internal enum ClearedPageKind
{
    Series,
    Chapter,
}

internal static class ClearedSessionFetcher
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan SelectorWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FreshPageAge = TimeSpan.FromMinutes(14);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static int _generation;
    private static Window? _window;
    private static WebView2? _browser;
    private static CoreWebView2? _core;
    private static bool _coreReady;

    internal static string ProfileFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NF10",
        "WebView2",
        "CloudflareProfile");

    internal static async Task ReleaseProfileAsync()
    {
        await RunOnUiAsync(ReleaseOnUiAsync);
        await Task.Delay(400);
    }

    internal static Task<bool> CaptureHtmlAsync(string site, string url, ClearedPageKind kind, CancellationToken cancellationToken)
    {
        return RunOnUiAsync(() => CaptureOnUiAsync(site, url, kind, cancellationToken));
    }

    internal static Task<byte[]?> FetchImageAsync(string site, string imageUrl, CancellationToken cancellationToken)
    {
        return RunOnUiAsync(() => FetchImageOnUiAsync(site, imageUrl, cancellationToken));
    }

    private static async Task<bool> CaptureOnUiAsync(
        string site,
        string url,
        ClearedPageKind kind,
        CancellationToken cancellationToken)
    {
        var canonical = CanonicalPageUrl(url);
        var tag = (site ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(canonical) || !IsSafeSiteTag(tag))
        {
            return false;
        }

        if (HasFreshPage(tag, canonical))
        {
            return true;
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (HasFreshPage(tag, canonical))
            {
                return true;
            }

            if (!await EnsureBrowserAsync(cancellationToken))
            {
                return false;
            }

            if (!await NavigateAsync(canonical, cancellationToken))
            {
                return false;
            }

            var selector = kind == ClearedPageKind.Chapter
                ? "!!document.querySelector('.reading-content img, .wp-manga-chapter-img, #readerarea img')"
                : "!!document.querySelector('.wp-manga-chapter a')";
            var settled = await WaitForScriptAsync(selector, SelectorWait, cancellationToken);
            if (kind == ClearedPageKind.Chapter)
            {
                try
                {
                    await _core!.ExecuteScriptAsync("window.scrollTo(0, document.body ? document.body.scrollHeight : 0)");
                    await Task.Delay(250, cancellationToken);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or TaskCanceledException)
                {
                }
            }

            var html = await ReadHtmlAsync();
            if (string.IsNullOrWhiteSpace(html) || IsChallengeHtml(html) || html.Length > 1_500_000)
            {
                return false;
            }

            WritePageFile(tag, canonical, html, settled);
            ScheduleIdleRelease();
            AppLogger.Info("cloudflare.page", $"Saved a cleared {kind.ToString().ToLowerInvariant()} page for source '{tag}'.");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn("cloudflare.page", $"Cleared page read failed for source '{tag}': {ex.Message}");
            return false;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<byte[]?> FetchImageOnUiAsync(string site, string imageUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var imageUri))
        {
            return null;
        }

        var origin = SiteNameHelper.GetBaseUrl(site).TrimEnd('/');
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
        {
            return null;
        }

        if (!HostsMatch(imageUri.Host, originUri.Host))
        {
            return null;
        }

        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!await EnsureBrowserAsync(cancellationToken))
            {
                return null;
            }

            var sourceHost = "";
            if (Uri.TryCreate(_core?.Source, UriKind.Absolute, out var current))
            {
                sourceHost = current.Host;
            }

            if (!HostsMatch(sourceHost, originUri.Host))
            {
                if (!await NavigateAsync(origin.EndsWith('/') ? origin : origin + "/", cancellationToken))
                {
                    return null;
                }
            }

            var bytes = await FetchImageBytesAsync(imageUrl, cancellationToken);
            ScheduleIdleRelease();
            if (bytes is { Length: > 32 })
            {
                AppLogger.Info("cloudflare.image", $"Read an image through the cleared session for source '{site}'.");
            }

            return bytes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<byte[]?> FetchImageBytesAsync(string imageUrl, CancellationToken cancellationToken)
    {
        var core = _core;
        if (core is null)
        {
            return null;
        }

        var token = Random.Shared.Next(1, int.MaxValue);
        var urlLiteral = JsonSerializer.Serialize(imageUrl);
        var start = $$"""
            window.__nf10Token = {{token}};
            window.__nf10Done = 0;
            window.__nf10Img = '';
            fetch({{urlLiteral}}, {credentials:'include'}).then(async (res) => {
                if (window.__nf10Token !== {{token}}) return;
                if (!res.ok) { window.__nf10Done = 1; return; }
                const buf = await res.arrayBuffer();
                const bytes = new Uint8Array(buf);
                if (!bytes.length || bytes.length > 12000000) { window.__nf10Done = 1; return; }
                const parts = [];
                const chunk = 8192;
                for (let i = 0; i < bytes.length; i += chunk) {
                    parts.push(String.fromCharCode.apply(null, bytes.subarray(i, Math.min(i + chunk, bytes.length))));
                }
                window.__nf10Img = btoa(parts.join(''));
                window.__nf10Done = 1;
            }).catch(() => { if (window.__nf10Token === {{token}}) window.__nf10Done = 1; });
            'started';
            """;
        await core.ExecuteScriptAsync(start);
        var deadline = DateTime.UtcNow + PageTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(200, cancellationToken);
            var json = await core.ExecuteScriptAsync(
                $"window.__nf10Token === {token} && window.__nf10Done ? (window.__nf10Img || '') : null");
            if (string.IsNullOrWhiteSpace(json) || json == "null")
            {
                continue;
            }

            var encoded = JsonSerializer.Deserialize<string>(json);
            if (string.IsNullOrWhiteSpace(encoded))
            {
                return null;
            }

            try
            {
                return Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return null;
    }

    private static async Task<bool> EnsureBrowserAsync(CancellationToken cancellationToken)
    {
        if (_coreReady && _core is not null && _window is not null)
        {
            return true;
        }

        ShutdownWindow();
        Directory.CreateDirectory(ProfileFolder);
        var window = new Window
        {
            Width = 960,
            Height = 720,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -20000,
            Top = -20000,
            Title = "Hidden source session",
        };
        var browser = new WebView2();
        window.Content = browser;
        window.Show();
        _window = window;
        _browser = browser;
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: ProfileFolder);
            cancellationToken.ThrowIfCancellationRequested();
            await browser.EnsureCoreWebView2Async(environment);
            _core = browser.CoreWebView2;
            _core.Settings.AreDevToolsEnabled = false;
            _core.Settings.AreDefaultContextMenusEnabled = false;
            _coreReady = true;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("cloudflare.page", $"Cleared browser session did not start: {ex.Message}");
            ShutdownWindow();
            return false;
        }
    }

    private static async Task<bool> NavigateAsync(string url, CancellationToken cancellationToken)
    {
        var core = _core;
        if (core is null)
        {
            return false;
        }

        if (UrlsMatch(url, core.Source))
        {
            return true;
        }

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess)
            {
                done.TrySetResult(true);
            }
        }

        core.NavigationCompleted += Completed;
        try
        {
            core.Navigate(url);
            var finished = await Task.WhenAny(done.Task, Task.Delay(PageTimeout, cancellationToken));
            return finished == done.Task && await done.Task;
        }
        finally
        {
            core.NavigationCompleted -= Completed;
        }
    }

    private static async Task<bool> WaitForScriptAsync(string expression, TimeSpan budget, CancellationToken cancellationToken)
    {
        var core = _core;
        if (core is null)
        {
            return false;
        }

        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var json = await core.ExecuteScriptAsync(expression);
                if (json == "true")
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }

            await Task.Delay(250, cancellationToken);
        }

        return false;
    }

    private static async Task<string?> ReadHtmlAsync()
    {
        var core = _core;
        if (core is null)
        {
            return null;
        }

        var json = await core.ExecuteScriptAsync(
            "document.documentElement ? document.documentElement.outerHTML : ''");
        if (string.IsNullOrWhiteSpace(json) || json == "null")
        {
            return null;
        }

        return JsonSerializer.Deserialize<string>(json);
    }

    private static void WritePageFile(string tag, string canonical, string html, bool settled)
    {
        var name = PageFileName(tag, canonical);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NF10");
        Directory.CreateDirectory(directory);
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["site"] = tag,
            ["url"] = canonical,
            ["savedAt"] = DateTime.UtcNow.ToString("O"),
            ["settled"] = settled,
            ["html"] = html,
        });
        if (Utf8.GetByteCount(payload) > 2_500_000)
        {
            return;
        }

        AtomicFileWriter.WriteTextAtomic(Path.Combine(directory, name), payload, createBackup: false);
    }

    private static bool HasFreshPage(string tag, string canonical)
    {
        var name = PageFileName(tag, canonical);
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NF10",
            name);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length is < 80 or > 2_500_000)
            {
                return false;
            }

            if (DateTime.UtcNow - info.LastWriteTimeUtc > FreshPageAge)
            {
                return false;
            }

            if (!BoundedFileReader.TryReadUtf8Text(path, 2_500_000, out var pageJson))
            {
                return false;
            }

            using var document = JsonDocument.Parse(pageJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("settled", out var settled) || settled.ValueKind != JsonValueKind.True)
            {
                return false;
            }

            var savedUrl = root.TryGetProperty("url", out var url) ? url.GetString() : "";
            return string.Equals(CanonicalPageUrl(savedUrl ?? ""), canonical, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string CanonicalPageUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return "";
        }

        var host = uri.IdnHost;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            host = host[4..];
        }

        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        if (!path.EndsWith('/'))
        {
            path += "/";
        }

        return $"https://{host.ToLowerInvariant()}{path}";
    }

    private static string PageFileName(string tag, string canonical)
    {
        if (!IsSafeSiteTag(tag) || string.IsNullOrWhiteSpace(canonical))
        {
            return "";
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(canonical)))[..20];
        return $"cf_page_{tag}_{hash}.json";
    }

    private static bool IsSafeSiteTag(string tag)
    {
        if (string.IsNullOrEmpty(tag) || tag.Length > 128 || !char.IsAsciiLetterOrDigit(tag[0]))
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

    private static bool HostsMatch(string left, string right)
    {
        var a = left.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? left[4..] : left;
        var b = right.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? right[4..] : right;
        return !string.IsNullOrWhiteSpace(a)
               && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool UrlsMatch(string expected, string? actual)
    {
        return !string.IsNullOrWhiteSpace(actual)
               && string.Equals(CanonicalPageUrl(expected), CanonicalPageUrl(actual), StringComparison.Ordinal);
    }

    private static bool IsChallengeHtml(string html)
    {
        // Span search: no 16K substring + lowercase copies per captured page.
        ReadOnlySpan<char> sample = html.Length > 16000 ? html.AsSpan(0, 16000) : html.AsSpan();
        return sample.IndexOf("just a moment", StringComparison.OrdinalIgnoreCase) >= 0
               || sample.IndexOf("cf-browser-verification", StringComparison.OrdinalIgnoreCase) >= 0
               || sample.IndexOf("challenge-platform", StringComparison.OrdinalIgnoreCase) >= 0
               || sample.IndexOf("attention required", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void ScheduleIdleRelease()
    {
        var generation = ++_generation;
        _ = ReleaseLaterAsync(generation);
    }

    private static async Task ReleaseLaterAsync(int generation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45));
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (generation != _generation)
        {
            return;
        }

        try
        {
            await ReleaseProfileAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or TaskCanceledException)
        {
        }
    }

    private static async Task ReleaseOnUiAsync()
    {
        await Gate.WaitAsync();
        try
        {
            _generation++;
            ShutdownWindow();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void ShutdownWindow()
    {
        _coreReady = false;
        _core = null;
        var browser = _browser;
        var window = _window;
        _browser = null;
        _window = null;
        try { browser?.Dispose(); } catch { }
        try { window?.Close(); } catch { }
    }

    private static async Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return await action();
        }

        if (dispatcher.CheckAccess())
        {
            return await action();
        }

        return await dispatcher.InvokeAsync(action, DispatcherPriority.Normal).Task.Unwrap();
    }

    private static async Task RunOnUiAsync(Func<Task> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            await action();
            return;
        }

        await dispatcher.InvokeAsync(action, DispatcherPriority.Normal).Task.Unwrap();
    }
}
