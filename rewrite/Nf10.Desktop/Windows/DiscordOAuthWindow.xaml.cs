using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nf10.Desktop.Controls;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

public partial class DiscordOAuthWindow : Window
{
    private static string ClientId => Services.SecretProtectionService.DefaultDiscordClientId;
    private const string LocalRedirect = "http://localhost:9999/callback";
    private const int ListenPort = 9999;
    private const int MaxTokenExchangeResponseBytes = 64 * 1024;
    private const int MaxAuthorizationCodeLength = 4096;
    private const int MaxDiscordAccessTokenLength = 8192;
    private const int MaxOAuthDiagnosticLength = 320;
    private static readonly TimeSpan TokenExchangeTimeout = TimeSpan.FromSeconds(30);

    public string? AccessToken { get; private set; }
    private CancellationTokenSource? _cts;
    private int _finishState;
    private bool _isClosed;
    private readonly string _oauthState = Guid.NewGuid().ToString("N");
    private readonly string _codeVerifier = GenerateCodeVerifier();

    public DiscordOAuthWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
        OfflineSessionPolicy.LocalOnlyModeChanged += OnLocalOnlyModeChanged;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        OfflineSessionPolicy.LocalOnlyModeChanged -= OnLocalOnlyModeChanged;
        _isClosed = true;
        PreviewKeyDown -= OnPreviewKeyDown;
        if (TryFindResource("DotsAnimation") is Storyboard dotsAnimation)
        {
            try { dotsAnimation.Stop(this); } catch { }
        }
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }

        if (cts is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(2000).ConfigureAwait(false); } catch { }
                try { cts.Dispose(); } catch { }
            });
        }
    }


    public void ClearSensitiveData()
    {
        AccessToken = null;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (!WindowDragHelper.ShouldBeginDrag(e))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {

        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            Complete(success: false);
            return;
        }

        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        if (UserPreferencesService.Instance.ReduceMotion)
        {
            SetReducedMotionVisualState();
        }
        else if (TryFindResource("DotsAnimation") is Storyboard dotsAnimation)
        {
            dotsAnimation.Begin(this, true);
        }

        await Task.Delay(200);

        if (_isClosed || _finishState != 0 || OfflineSessionPolicy.IsLocalOnlyMode)
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                Complete(success: false);
            }
            return;
        }

        var scope = "identify";
        var codeChallenge = ComputeCodeChallenge(_codeVerifier);
        var authUrl =
            $"https://discord.com/oauth2/authorize?client_id={ClientId}" +
            $"&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(LocalRedirect)}" +
            $"&scope={scope}" +
            $"&state={Uri.EscapeDataString(_oauthState)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256";

        try
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                Complete(success: false);
                return;
            }
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
        }
        catch
        {
            DarkMessageBox.Show(this, "Error", "Failed to open browser.", "OK");
            Complete(success: false);
            return;
        }

        try
        {
            var token = await ListenForOAuthCallbackAsync(_oauthState, _codeVerifier, _cts.Token);
            if (!string.IsNullOrEmpty(token))
            {
                Complete(success: true, token: token);
            }
            else
            {
                Complete(success: false);
            }
        }
        catch (OperationCanceledException)
        {
            Complete(success: false);
        }
        catch (HttpListenerException ex) when (ex.ErrorCode == 32 || ex.ErrorCode == 183 || ex.ErrorCode == 5 || ex.NativeErrorCode == 32 || ex.NativeErrorCode == 183 || ex.NativeErrorCode == 5)
        {
            AppLogger.Error("discord.oauth", "Local callback listener failed to bind port", ex);
            DarkMessageBox.Show(this, "Error", "Could not start Discord sign-in (port may be in use). Close other Hidden instances and try again.", "OK");
            Complete(success: false);
        }
        catch (HttpListenerException ex) when (ex.ErrorCode == 995 || ex.NativeErrorCode == 995 || _isClosed || (_cts?.IsCancellationRequested ?? true))
        {
            AppLogger.Info("discord.oauth", "OAuth listener cancelled/aborted gracefully.");
            Complete(success: false);
        }
        catch (ObjectDisposedException)
        {
            Complete(success: false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("discord.oauth", $"OAuth callback listener exception: {ex.Message}");
            Complete(success: false);
        }
    }

    private void Complete(bool success, string? token = null)
    {
        if (_isClosed || Interlocked.CompareExchange(ref _finishState, 1, 0) != 0)
        {
            return;
        }

        _cts?.Cancel();
        AccessToken = success ? token : null;

        async Task CloseDialogAsync()
        {
            if (success && !UserPreferencesService.Instance.ReduceMotion)
            {
                try
                {
                    if (FindResource("SuccessAnimation") is System.Windows.Media.Animation.Storyboard sb)
                    {
                        if (TitleText != null) TitleText.Text = "Sign-in successful!";
                        if (SubtitleText != null) SubtitleText.Visibility = Visibility.Collapsed;
                        if (CancelBtn != null) CancelBtn.Visibility = Visibility.Collapsed;
                        sb.Begin(this);
                        await Task.Delay(1200);
                    }
                }
                catch { }
            }

            try
            {
                DialogResult = success;
            }
            catch (InvalidOperationException)
            {

            }
            finally
            {
                try
                {
                    Close();
                }
                catch
                {

                }
            }

            if (_isClosed)
            {
                return;
            }
        }

        if (Dispatcher.CheckAccess())
        {
            _ = CloseDialogAsync();
        }
        else
        {
            try
            {
                Dispatcher.BeginInvoke((Action)(() => _ = CloseDialogAsync()));
            }
            catch (InvalidOperationException)
            {

            }
        }
    }

    private static string GenerateCodeVerifier()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    private static string ComputeCodeChallenge(string verifier)
    {
        var bytes = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(bytes);
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static async Task<string?> ExchangeCodeForTokenAsync(
        string code,
        string codeVerifier,
        CancellationToken ct)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return null;
        }


        using var remoteRequestCts = LocalOnlyModePolicy.CreateDatabaseRequestCancellationSource(ct);
        ct = remoteRequestCts.Token;
        using var client = new HttpClient { Timeout = TokenExchangeTimeout };
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("client_id", ClientId),
            new KeyValuePair<string, string>("grant_type", "authorization_code"),
            new KeyValuePair<string, string>("code", code),
            new KeyValuePair<string, string>("redirect_uri", LocalRedirect),
            new KeyValuePair<string, string>("code_verifier", codeVerifier),
        });

        string? responseBody = null;
        try
        {
            using var response = await client.PostAsync("https://discord.com/api/oauth2/token", content, ct);
            responseBody = await BoundedHttpContentReader.ReadUtf8Async(response.Content, MaxTokenExchangeResponseBytes, ct);

            if (!response.IsSuccessStatusCode)
            {
                AppLogger.Warn("discord.oauth", $"Token exchange failed. Status={(int)response.StatusCode} Body={RedactOAuthResponse(responseBody)}");
                return null;
            }


            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String)
            {
                var token = at.GetString();
                if (!string.IsNullOrWhiteSpace(token) && token.Length <= MaxDiscordAccessTokenLength)
                    return token;
            }


            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                var error = err.ValueKind == JsonValueKind.String ? err.GetString() : null;
                var desc = doc.RootElement.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString()
                    : null;
                AppLogger.Warn("discord.oauth", $"Token exchange returned error: {FormatOAuthDiagnostic(error)} {FormatOAuthDiagnostic(desc)}");
            }
            else
            {
                AppLogger.Warn("discord.oauth", $"Token exchange succeeded but no access_token in response: {RedactOAuthResponse(responseBody)}");
            }

            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("discord.oauth", "Exception during token exchange", ex);
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                AppLogger.Warn("discord.oauth", $"Partial response body: {RedactOAuthResponse(responseBody)}");
            }

            return null;
        }
    }

    private static string RedactOAuthResponse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return "(empty)";
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("access_token", out _))
            {
                return "(response contained access_token; redacted)";
            }

            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                var errorText = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                var description = doc.RootElement.TryGetProperty("error_description", out var detail) && detail.ValueKind == JsonValueKind.String
                    ? detail.GetString()
                    : null;
                return $"OAuth error={FormatOAuthDiagnostic(errorText)}; detail={FormatOAuthDiagnostic(description)}";
            }

            return "(OAuth response body omitted)";
        }
        catch
        {
            return responseBody.Contains("access_token", StringComparison.OrdinalIgnoreCase)
                ? "(response contained access_token; redacted)"
                : "(unparseable OAuth response body omitted)";
        }
    }

    private static string FormatOAuthDiagnostic(string? value)
    {
        var redacted = AppLogger.Redact(value?.Trim() ?? string.Empty);
        return redacted.Length <= MaxOAuthDiagnosticLength
            ? redacted
            : redacted[..MaxOAuthDiagnosticLength] + "…";
    }

    private static async Task<string?> ListenForOAuthCallbackAsync(
        string expectedState,
        string codeVerifier,
        CancellationToken ct)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return null;
        }

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{ListenPort}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            AppLogger.Error("discord.oauth", $"Could not start local callback listener on port {ListenPort}", ex);
            throw;
        }

        try
        {
            while (!ct.IsCancellationRequested && !OfflineSessionPolicy.IsLocalOnlyMode && listener.IsListening)
            {
                var contextTask = listener.GetContextAsync();
                var completedTask = await Task.WhenAny(contextTask, Task.Delay(Timeout.Infinite, ct));
                if (completedTask != contextTask || ct.IsCancellationRequested)
                {
                    return null;
                }

                HttpListenerContext context;
                try
                {
                    context = await contextTask;
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 995 || ex.NativeErrorCode == 995 || ct.IsCancellationRequested)
                {
                    return null;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }

                var requestUrl = context.Request.Url?.ToString() ?? "";
                var path = context.Request.Url?.AbsolutePath ?? "";

                if (path.Equals("/callback", StringComparison.OrdinalIgnoreCase))
                {
                    var query = context.Request.Url?.Query ?? "";
                    if (query.StartsWith('?'))
                    {
                        query = query[1..];
                    }

                    var queryParams = HttpUtility.ParseQueryString(query);
                    var state = queryParams["state"];
                    var code = queryParams["code"];
                    var error = queryParams["error"];

                    if (!string.Equals(state, expectedState, StringComparison.Ordinal))
                    {
                        await WriteHtmlResponseAsync(
                            context,
                            "Authentication failed",
                            "Invalid OAuth state. Return to Hidden and try again.",
                            ct);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        await WriteHtmlResponseAsync(
                            context,
                            "Authentication failed",
                            "Discord authorization was denied or failed.",
                            ct);
                        AppLogger.Warn("discord.oauth", $"OAuth callback returned error: {FormatOAuthDiagnostic(error)}");
                        return null;
                    }

                    if (string.IsNullOrWhiteSpace(code))
                    {
                        await WriteHtmlResponseAsync(
                            context,
                            "Authentication failed",
                            "Missing authorization code.",
                            ct);
                        return null;
                    }

                    if (code.Length > MaxAuthorizationCodeLength)
                    {
                        await WriteHtmlResponseAsync(
                            context,
                            "Authentication failed",
                            "The authorization response was invalid. Return to Hidden and try again.",
                            ct);
                        return null;
                    }

                    var accessToken = await ExchangeCodeForTokenAsync(code, codeVerifier, ct);
                    if (string.IsNullOrWhiteSpace(accessToken))
                    {
                        await WriteHtmlResponseAsync(
                            context,
                            "Authentication failed",
                            "Could not complete Discord sign-in.",
                            ct);
                        return null;
                    }

                    await WriteHtmlResponseAsync(
                        context,
                        "Done!",
                        "You can close this tab and return to Hidden.",
                        ct);

                    return accessToken;
                }

                if (requestUrl.Contains("/callback", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }

                context.Response.StatusCode = 404;
                context.Response.Close();
            }
        }
        finally
        {
            try
            {
                if (listener.IsListening)
                {
                    listener.Stop();
                }
                listener.Close();
            }
            catch
            {

            }
        }

        return null;
    }

    private static async Task WriteHtmlResponseAsync(
        HttpListenerContext context,
        string title,
        string message,
        CancellationToken ct)
    {
        // theme-audit-begin: Local OAuth page uses the app base and text tokens. It is HTML, so it cannot take a DynamicResource.
        var html = $@"<!DOCTYPE html>
<html><head><title>Hidden</title>
<style>
body {{ background: #0A0A0A; color: #F2F2F2; font-family: -apple-system, sans-serif; display: flex; justify-content: center; align-items: center; height: 100vh; margin: 0; }}
.box {{ text-align: center; }}
h2 {{ font-size: 18px; margin-bottom: 8px; }}
p {{ color: #7A7A7A; font-size: 14px; }}
</style></head><body>
<div class=""box"">
<h2>{HttpUtility.HtmlEncode(title)}</h2>
<p>{HttpUtility.HtmlEncode(message)}</p>
</div>
</body></html>";
        // theme-audit-end

        var buffer = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html";
        context.Response.ContentLength64 = buffer.Length;
        await context.Response.OutputStream.WriteAsync(buffer, ct);
        context.Response.Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Complete(success: false);
    }

    private void OnLocalOnlyModeChanged(bool enabled)
    {
        if (!enabled || _isClosed)
        {
            return;
        }

        try { _cts?.Cancel(); } catch { }
        try
        {
            _ = Dispatcher.BeginInvoke(new Action(() => Complete(success: false)));
        }
        catch (InvalidOperationException)
        {

        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            Complete(success: false);
            e.Handled = true;
        }
    }

    private void SetReducedMotionVisualState()
    {
        foreach (var dot in new[] { Dot1, Dot2, Dot3 })
        {
            if (dot?.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            }
        }

        DotsPanel.BeginAnimation(UIElement.OpacityProperty, null);
        DotsPanel.Opacity = 1;
    }
}
