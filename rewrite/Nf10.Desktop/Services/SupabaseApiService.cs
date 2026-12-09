using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nf10.Core.Models;
using Nf10.Desktop.Models;
using Nf10.Desktop.Utilities;

namespace Nf10.Desktop.Services;


public record UserWarningRecord(DateTime IssuedAt, string? Reason, DateTime ExpiresAt);


internal sealed class SupabaseApiService
{
    private readonly record struct CloudRestoreOwner(string UserId, long SessionVersion);
    internal readonly record struct CloudPreferenceWorkOwner(string UserId, long SessionVersion);


    internal readonly record struct ReadHistoryWorkOwner(
        string UserId,
        long SessionVersion,
        long Generation);

    private static readonly Lazy<SupabaseApiService> _instance = new(() => new SupabaseApiService());
    public static SupabaseApiService Instance => _instance.Value;

    private static readonly HttpClient _httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        AllowAutoRedirect = false,
    })
    { Timeout = TimeSpan.FromSeconds(20) };
    private readonly object _authLock = new();
    private readonly object _configLock = new();
    private readonly SemaphoreSlim _tokenRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _cloudRestoreLock = new(1, 1);
    private readonly SemaphoreSlim _readHistoryMutationLock = new(1, 1);


    private static long _rateLimitedUntilUtcTicks;
    private static readonly TimeSpan MaxRateLimitBackoff = TimeSpan.FromMinutes(5);
    private readonly object _cloudRestoreLocalWriteGate = new();
    private string _supabaseUrl = "";
    private long _sessionVersion;
    private long _readHistoryGeneration;
    private string? _jwtToken;
    private string? _rememberToken;
    private DateTime _tokenExpiry = DateTime.MinValue;
    private static readonly TimeSpan TokenRefreshLeadTime = TimeSpan.FromMinutes(5);
    internal const int MaxApiResponseBytes = 8 * 1024 * 1024;
    private const int MaxCloudBookmarkTitleLength = 1_024;
    private const int MaxCloudBookmarkImageUrlLength = 4_096;
    private const int MaxCloudBookmarkSectionLength = 256;
    private const int MaxCloudHistorySiteLength = 96;
    private const int MaxCloudHistoryMangaIdLength = 1_024;
    private const int MaxCloudHistoryChapterIdLength = 1_024;
    private const int MaxAuthTokenLength = 8_192;
    private const int MaxAuthUserIdLength = 128;
    private const int MaxAuthUsernameLength = 64;
    private const int MaxAuthErrorLength = 512;
    private const int MaxAuthCodeLength = 96;


    private static readonly HashSet<string> RetrySafeQueryOperations = new(StringComparer.Ordinal)
    {
        "SELECT",
        "COUNT",
        "GET_READING_STREAK",
        "GET_REACTIONS",
        "GET_COMMENTS",
        "GET_PROFILE",
        "GET_COMMUNITY_FEED",
    };
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private string? _currentUserId;
    private string? _currentUsername;
    private string? _currentDisplayName;
    private bool _isAdmin;
    private bool _isMuted;
    private bool _isSupporter;
    private bool _isBetaTester;
    private bool _isVerified;
    private bool _isVip;
    private int _cloudReadingStreakCurrent;
    private int _cloudReadingStreakBest;
    private string? _cloudReadingStreakLastDay;
    private PublicUserProfile? _currentUserProfileCache;
    private string? _currentUserProfileCacheUserId;
    private long _currentUserProfileCacheSessionVersion;
    private DateTime _currentUserProfileCacheExpiresUtc = DateTime.MinValue;
    private long _currentUserProfileRequestGeneration;
    private static readonly TimeSpan CurrentUserProfileCacheLifetime = TimeSpan.FromSeconds(45);

    private bool _cloudReadingStreakKnown;
    private long _readingStreakRefreshGeneration;
    private DateTime? _mutedUntil;
    private bool _isPermanentlyMuted;


    private int _warningCount;
    private DateTime? _lastWarningAt;
    private bool _commentsDisabled;
    private readonly List<UserWarningRecord> _activeWarnings = new();

    public bool IsConfigured
    {
        get
        {
            lock (_configLock)
            {
                return !string.IsNullOrEmpty(_supabaseUrl);
            }
        }
    }

    public event Action<bool>? AuthStateChanged;

    internal void WaitForCloudRestoreLocalWrites()
    {
        lock (_cloudRestoreLocalWriteGate)
        {
        }
    }

    public void NotifyAuthStateChanged()
    {
        try
        {
            AuthStateChanged?.Invoke(IsLoggedIn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("auth.service", "AuthStateChanged event subscriber exception.", ex);
        }
    }

    public bool IsLoggedIn
    {
        get
        {
            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                return false;
            }

            lock (_authLock)
            {
                return !string.IsNullOrEmpty(_jwtToken) && DateTime.UtcNow < _tokenExpiry;
            }
        }
    }

    public string? CurrentUserId
    {
        get { lock (_authLock) return _currentUserId; }
    }

    public string? CurrentUsername
    {
        get { lock (_authLock) return _currentUsername; }
    }

    public string? CurrentDisplayName
    {
        get { lock (_authLock) return _currentDisplayName; }
    }


    public bool CurrentUserIsAdmin
    {
        get { lock (_authLock) return _isAdmin; }
    }

    public bool CurrentUserIsSupporter
    {
        get { lock (_authLock) return _isSupporter; }
    }

    public bool CurrentUserIsBetaTester
    {
        get { lock (_authLock) return _isBetaTester; }
    }

    public bool CurrentUserIsVerified
    {
        get { lock (_authLock) return _isVerified; }
    }

    public bool CurrentUserIsVip
    {
        get { lock (_authLock) return _isVip; }
    }

    public int CloudReadingStreakCurrent
    {
        get { lock (_authLock) return _cloudReadingStreakCurrent; }
    }

    public int CloudReadingStreakBest
    {
        get { lock (_authLock) return _cloudReadingStreakBest; }
    }

    public string? CloudReadingStreakLastDay
    {
        get { lock (_authLock) return _cloudReadingStreakLastDay; }
    }

    public bool CloudReadingStreakKnown
    {
        get { lock (_authLock) return _cloudReadingStreakKnown; }
    }

    public DateTime? MutedUntil
    {
        get { lock (_authLock) return _mutedUntil; }
    }

    public bool IsPermanentlyMuted
    {
        get { lock (_authLock) return _isPermanentlyMuted; }
    }

    public int WarningCount
    {
        get { lock (_authLock) return _warningCount; }
    }

    public DateTime? LastWarningAt
    {
        get { lock (_authLock) return _lastWarningAt; }
    }

    public bool CommentsDisabled
    {
        get { lock (_authLock) return _commentsDisabled || _warningCount >= 3; }
    }

    public IReadOnlyList<UserWarningRecord> ActiveWarnings
    {
        get { lock (_authLock) return _activeWarnings.ToArray(); }
    }

    public bool IsMuted
    {
        get
        {
            lock (_authLock)
            {
                return ComputeIsEffectivelyMutedLocked();
            }
        }
    }

    private SupabaseApiService() { }

    private string FunctionUrl(string name)
    {
        lock (_configLock)
        {
            return $"{_supabaseUrl}/functions/v1/{name}";
        }
    }

    public void Configure(string supabaseUrl)
    {
        if (string.IsNullOrWhiteSpace(supabaseUrl))
        {
            AppLogger.Warn("api.service", "Configure called with empty Supabase URL.");
            return;
        }

        if (!Uri.TryCreate(supabaseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            AppLogger.Warn("api.service", "Supabase URL must be a valid HTTPS endpoint.");
            return;
        }

        if (!IsAllowedSupabaseHost(uri))
        {
            AppLogger.Warn("api.service", "Supabase URL host is not an allowed Supabase endpoint.");
            return;
        }

        var newUrl = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        string? previousUrl;
        lock (_configLock)
        {
            previousUrl = string.IsNullOrEmpty(_supabaseUrl) ? null : _supabaseUrl;
            _supabaseUrl = newUrl;
        }

        if (previousUrl is not null
            && !string.Equals(previousUrl, newUrl, StringComparison.OrdinalIgnoreCase))
        {
            Logout();
            AppLogger.Info("api.service", "Supabase URL changed; cleared previous session.");
        }

        AppLogger.Info("api.service", "Supabase API configured.");
    }


    public async Task<(bool Success, string? UserId, string? DisplayName, string? Error, bool RequiresPasswordReset, string? AuthToken, string? ErrorCode, string? RememberToken)> LoginAsync(
        string username,
        string password,
        string? discordAccessToken = null,
        bool rememberMe = false,
        CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return (false, null, null, "Local-only mode is enabled. Disable it to sign in.", false, null, "local_only", null);

        if (!IsConfigured)
            return (false, null, null, "API not configured.", false, null, null, null);

        try
        {
            var clientVersion = GetClientVersion();

            object body = !string.IsNullOrWhiteSpace(discordAccessToken)
                ? (object)new Dictionary<string, object?>
                {
                    ["discord_access_token"] = discordAccessToken,
                    ["remember_me"] = rememberMe,
                    ["client_version"] = clientVersion,
                }
                : new Dictionary<string, object?>
                {
                    ["username"] = username.Trim().ToLowerInvariant(),
                    ["password"] = password,
                    ["remember_me"] = rememberMe,
                    ["client_version"] = clientVersion,
                };
            long sessionVersion;
            lock (_authLock)
            {
                sessionVersion = _sessionVersion;
            }

            await _tokenRefreshLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await CompleteLoginFromAuthResponseAsync(
                    await PostAuthAsync(FunctionUrl("auth-login"), body, ct),
                    username,
                    applyOnlyIfSessionVersion: sessionVersion).ConfigureAwait(false);
            }
            finally
            {
                _tokenRefreshLock.Release();
            }
        }
        catch (LocalOnlyModeException)
        {
            return (false, null, null, "Local-only mode is enabled. Disable it to sign in.", false, null, "local_only", null);
        }
        catch (OperationCanceledException)
        {
            return (false, null, null, "Request timed out.", false, null, null, null);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Login failed.", ex);
            var isNet = ex is System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException or System.IO.IOException;
            return (false, null, null, isNet ? "Network error. Check your connection or skip to use offline." : "Login failed. Please try again.", false, null, null, null);
        }
    }

    public async Task<(bool Success, string? UserId, string? DisplayName, string? Error, bool RequiresPasswordReset, string? AuthToken, string? ErrorCode, string? RememberToken)> LoginWithRememberTokenAsync(
        string rememberToken,
        CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return (false, null, null, "Local-only mode is enabled. Disable it to restore your account session.", false, null, "local_only", null);

        if (!IsConfigured)
            return (false, null, null, "API not configured.", false, null, null, null);

        if (string.IsNullOrWhiteSpace(rememberToken))
            return (false, null, null, "Missing remember token.", false, null, null, null);

        var trimmedRemember = rememberToken.Trim();
        try
        {
            var clientVersion = GetClientVersion();

            var body = new Dictionary<string, object?>
            {
                ["remember_token"] = trimmedRemember,
                ["client_version"] = clientVersion,
            };
            long sessionVersion;
            lock (_authLock)
            {
                sessionVersion = _sessionVersion;
            }

            await _tokenRefreshLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await CompleteLoginFromAuthResponseAsync(
                    await PostAuthAsync(FunctionUrl("auth-login"), body, ct),
                    fallbackUsername: string.Empty,
                    applyOnlyIfSessionVersion: sessionVersion,
                    clearRememberTokenIfOmitted: false,
                    authenticatingRememberToken: trimmedRemember).ConfigureAwait(false);
            }
            finally
            {
                _tokenRefreshLock.Release();
            }
        }
        catch (LocalOnlyModeException)
        {
            return (false, null, null, "Local-only mode is enabled. Disable it to restore your account session.", false, null, "local_only", null);
        }
        catch (OperationCanceledException)
        {
            return (false, null, null, "Request timed out.", false, null, "timeout", null);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("server returned an error", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Empty response", StringComparison.OrdinalIgnoreCase))
        {


            AppLogger.Warn("api.service", $"Remember-token login hit unstructured server error: {ex.Message}");
            return (false, null, null, "Account service temporarily unavailable. Please try again.", false, null, "server_error", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException)
        {
            AppLogger.Error("api.service", "Remember-token login network failure.", ex);
            return (false, null, null, "Network error. Please check your connection and try again.", false, null, "network_error", null);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Remember-token login failed.", ex);
            var isNet = ex is System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException or System.IO.IOException;
            return (false, null, null, isNet ? "Network error restoring session. Try again or sign in fresh." : "Login failed. Please try again.", false, null, null, null);
        }
    }


    private Task<(bool Success, string? UserId, string? DisplayName, string? Error, bool RequiresPasswordReset, string? AuthToken, string? ErrorCode, string? RememberToken)> CompleteLoginFromAuthResponseAsync(
        JsonElement result,
        string fallbackUsername,
        long? applyOnlyIfSessionVersion = null,
        bool clearRememberTokenIfOmitted = true,
        string? authenticatingRememberToken = null)
    {
        static Task<(bool Success, string? UserId, string? DisplayName, string? Error, bool RequiresPasswordReset, string? AuthToken, string? ErrorCode, string? RememberToken)> LoginResult(
            bool success,
            string? userId,
            string? displayName,
            string? error,
            bool requiresPasswordReset,
            string? authToken,
            string? errorCode,
            string? rememberToken)
            => Task.FromResult((
                Success: success,
                UserId: userId,
                DisplayName: displayName,
                Error: error,
                RequiresPasswordReset: requiresPasswordReset,
                AuthToken: authToken,
                ErrorCode: errorCode,
                RememberToken: rememberToken));


        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return LoginResult(false, null, null,
                "Local-only mode was enabled before sign-in completed.",
                false, null, "local_only", null);
        }

        if (!TryGetBooleanProperty(result, "success", out var isSuccess) || !isSuccess)
        {
            var err = GetAuthError(result, "Login failed");
            var code = GetBoundedStringProperty(result, "code", MaxAuthCodeLength);
            var reset = TryGetBooleanProperty(result, "requiresPasswordReset", out var requiresReset) && requiresReset;
            if (reset)
            {
                var resetUserId = GetBoundedStringProperty(result, "userId", MaxAuthUserIdLength);
                var resetUsername = NormalizeResponseUsername(GetBoundedStringProperty(result, "username", MaxAuthUsernameLength));
                var resetToken = GetBoundedStringProperty(result, "token", MaxAuthTokenLength);
                if (Guid.TryParse(resetUserId, out _)
                    && !string.IsNullOrWhiteSpace(resetUsername)
                    && !string.IsNullOrWhiteSpace(resetToken))
                {
                    return LoginResult(false, resetUserId, resetUsername, err, true, resetToken, code, null);
                }

                return LoginResult(false, null, null, "Invalid password reset response from server.", false, null, null, null);
            }

            return LoginResult(false, null, null, err, false, null, code, null);
        }

        var token = GetBoundedStringProperty(result, "token", MaxAuthTokenLength);
        var userId = GetBoundedStringProperty(result, "userId", MaxAuthUserIdLength);
        var responseUsername = NormalizeResponseUsername(GetBoundedStringProperty(result, "username", MaxAuthUsernameLength));
        var fallbackNormalizedUsername = NormalizeResponseUsername(fallbackUsername);
        var effectiveUsername = responseUsername ?? fallbackNormalizedUsername;
        var displayName = NormalizeResponseDisplayName(
            GetBoundedStringProperty(result, "displayName", UsernamePolicy.DisplayNameMax),
            effectiveUsername);
        var rememberToken = GetBoundedStringProperty(result, "rememberToken", MaxAuthTokenLength);

        if (string.IsNullOrEmpty(token) || !Guid.TryParse(userId, out _) || string.IsNullOrWhiteSpace(effectiveUsername))
            return LoginResult(false, null, null, "Invalid response from server.", false, null, null, null);

        string? effectiveRememberToken;
        bool stateChanged;
        lock (_authLock)
        {
            if (applyOnlyIfSessionVersion.HasValue && _sessionVersion != applyOnlyIfSessionVersion.Value)
            {
                AppLogger.Info("api.service", "Skipped applying auth response because the session was cleared during refresh.");
                return LoginResult(false, null, null, "Session ended during refresh.", false, null, null, null);
            }

            var previousUserId = _currentUserId;
            var wasLoggedIn = !string.IsNullOrEmpty(_jwtToken) && _tokenExpiry > DateTime.UtcNow;

            _jwtToken = token;


            if (!string.IsNullOrWhiteSpace(rememberToken))
            {
                effectiveRememberToken = rememberToken.Trim();
                _rememberToken = effectiveRememberToken;
            }
            else if (!clearRememberTokenIfOmitted)
            {
                effectiveRememberToken = !string.IsNullOrWhiteSpace(authenticatingRememberToken)
                    ? authenticatingRememberToken.Trim()
                    : _rememberToken;
                _rememberToken = string.IsNullOrWhiteSpace(effectiveRememberToken) ? null : effectiveRememberToken;
            }
            else
            {
                effectiveRememberToken = null;
                _rememberToken = null;
            }

            _currentUserId = userId;
            _currentUsername = effectiveUsername;
            _currentDisplayName = displayName ?? effectiveUsername;
            ParseJwtUnsafe(token);

            if (_tokenExpiry <= DateTime.UtcNow)
            {
                AppLogger.Warn("api.service", "JWT expiry missing or invalid; rejecting session.");
                _jwtToken = null;
                _rememberToken = null;
                _currentUserId = null;
                _currentUsername = null;
                _currentDisplayName = null;
                _isAdmin = false;
                _isMuted = false;
                _isSupporter = false;
                _isBetaTester = false;
                _isVerified = false;
                _isVip = false;
                _cloudReadingStreakCurrent = 0;
                _cloudReadingStreakBest = 0;
                _cloudReadingStreakLastDay = null;
                _cloudReadingStreakKnown = false;
                _mutedUntil = null;
                _isPermanentlyMuted = false;

                _warningCount = 0;
                _lastWarningAt = null;
                _commentsDisabled = false;
                _tokenExpiry = DateTime.UtcNow;
                return LoginResult(false, null, null, "Invalid session token.", false, null, null, null);
            }

            stateChanged = !wasLoggedIn || !string.Equals(previousUserId, userId, StringComparison.Ordinal);
            if (stateChanged)
            {


                _sessionVersion++;
                _readHistoryGeneration++;
            }
        }

        if (stateChanged)
        {
            AppLogger.Info("api.service", "Account session established.");
            NotifyAuthStateChanged();
            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncClientTelemetryAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("api.service", $"Background SyncClientTelemetryAsync failed: {ex.Message}");
                }
            });
        }
        else
        {
            AppLogger.Info("api.service", "Account session refreshed.");
        }

        return LoginResult(true, userId, displayName, null, false, null, null, effectiveRememberToken);
    }

    public async Task SyncClientTelemetryAsync(CancellationToken ct = default)
    {


        if (OfflineSessionPolicy.IsLocalOnlyMode || !IsConfigured || !IsLoggedIn)
        {
            return;
        }

        var userId = CurrentUserId;
        if (string.IsNullOrWhiteSpace(userId) || !TryGetSessionToken(out var token) || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        try
        {
            var analytics = ReadingAnalyticsService.Instance.BuildSummary();
            var totalMinutes = (int)Math.Max(0, analytics.LifetimeHours * 60);
            var totalChapters = analytics.TotalChapters;
            var streakDays = analytics.CurrentStreakDays;
            var clientVersion = GetClientVersion();

            var data = new Dictionary<string, object?>
            {
                ["client_version"] = clientVersion,
                ["total_reading_minutes"] = totalMinutes,
                ["total_read_chapters"] = totalChapters,
                ["reading_streak_days"] = streakDays,
                ["last_active_at"] = DateTime.UtcNow.ToString("o"),
            };

            var filters = new Dictionary<string, object?>
            {
                ["id"] = userId,
            };

            var body = new Dictionary<string, object?>
            {
                ["token"] = token,
                ["operation"] = "UPDATE",
                ["table"] = "users",
                ["filters"] = filters,
                ["data"] = data,
            };

            if (OfflineSessionPolicy.IsLocalOnlyMode)
            {
                return;
            }

            await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            AppLogger.Info("api.service", $"Client telemetry synchronized (v{clientVersion}).");
        }
        catch (Exception ex)
        {
            AppLogger.Debug("api.service", $"SyncClientTelemetryAsync failed: {ex.Message}");
        }
    }


    public async Task<(bool Success, string? UserId, string? Username, string? Error, string? Code)> RegisterAsync(
        string username, string displayName, string password, string? captchaToken = null, string? discordAccessToken = null, CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return (false, null, null, "Local-only mode is enabled. Disable it to create an account.", "local_only");

        if (!IsConfigured) return (false, null, null, "API not configured.", "not_configured");

        try
        {
            var clientVersion = GetClientVersion();
            object body = !string.IsNullOrWhiteSpace(discordAccessToken)
                ? (object)new Dictionary<string, object?>
                {
                    ["username"] = username.Trim().ToLowerInvariant(),
                    ["display_name"] = displayName,
                    ["discord_access_token"] = discordAccessToken,
                    ["client_version"] = clientVersion,
                }
                : new Dictionary<string, object?>
                {
                    ["username"] = username.Trim().ToLowerInvariant(),
                    ["display_name"] = displayName,
                    ["password"] = password,
                    ["client_version"] = clientVersion,
                };
            var result = await PostAuthAsync(FunctionUrl("auth-register"), body, ct);

            if (!TryGetBooleanProperty(result, "success", out var isSuccess) || !isSuccess)
            {
                var err = GetAuthError(result, "Registration failed");
                var code = GetBoundedStringProperty(result, "code", MaxAuthCodeLength);
                var linkedUsername = NormalizeResponseUsername(GetBoundedStringProperty(result, "username", MaxAuthUsernameLength));


                if (string.Equals(code, "discord_already_linked", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(linkedUsername))
                {
                    return (false, null, linkedUsername.Trim().ToLowerInvariant(), err, code);
                }

                return (false, null, null, err, code);
            }

            var userId = GetBoundedStringProperty(result, "userId", MaxAuthUserIdLength);
            var responseUsername = NormalizeResponseUsername(GetBoundedStringProperty(result, "username", MaxAuthUsernameLength));
            return Guid.TryParse(userId, out _) && !string.IsNullOrWhiteSpace(responseUsername)
                ? (true, userId, responseUsername, null, null)
                : (false, null, null, "Invalid response from server.", "invalid_response");
        }
        catch (LocalOnlyModeException)
        {
            return (false, null, null, "Local-only mode is enabled. Disable it to create an account.", "local_only");
        }
        catch (OperationCanceledException)
        {
            return (false, null, null, "Request timed out.", "timeout");
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Registration failed.", ex);
            var isNet = IsDirectNetworkFailure(ex);
            return (false, null, null, isNet ? "Network error during registration. Check connection or continue offline." : "Registration failed. Please try again.", "internal_error");
        }
    }

    public async Task<(bool Success, string? Error)> UpdatePasswordAsync(
        string userId, string newPassword, string? authToken = null, CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return (false, "Local-only mode is enabled. Disable it to update your password.");

        if (!IsConfigured) return (false, "API not configured.");

        string? token;
        lock (_authLock)
        {
            token = authToken ?? _jwtToken;
        }

        try
        {
            var body = new Dictionary<string, object?>
            {
                ["user_id"] = userId,
                ["new_password"] = newPassword,
                ["token"] = string.IsNullOrWhiteSpace(token) ? null : token,
            };
            var result = await PostAuthAsync(FunctionUrl("auth-update-password"), body, ct);

            if (!TryGetBooleanProperty(result, "success", out var isSuccess) || !isSuccess)
            {
                return (false, GetAuthError(result, "Password update failed"));
            }
            return (true, null);
        }
        catch (LocalOnlyModeException)
        {
            return (false, "Local-only mode is enabled. Disable it to update your password.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Password update failed.", ex);
            return (false, "Password update failed. Please try again.");
        }
    }


    public async Task<(bool Success, string? Error)> DeleteAccountAsync(CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return (false, "Local-only mode is enabled. Disable it to delete your account.");

        if (!IsConfigured)
        {
            return (false, "API not configured.");
        }


        if (!HasRefreshableSession())
        {
            return (false, "Not signed in.");
        }

        try
        {
            if (!await EnsureFreshTokenAsync(ct).ConfigureAwait(false) || !TryGetSessionToken(out var token)
                || string.IsNullOrWhiteSpace(token))
            {
                return (false, "Session expired. Sign in again, then retry delete.");
            }

            var body = new Dictionary<string, object?>
            {
                ["token"] = token,
                ["confirm"] = "DELETE",
            };
            var result = await PostAuthAsync(FunctionUrl("account-delete"), body, ct).ConfigureAwait(false);

            if (!TryGetBooleanProperty(result, "success", out var isSuccess) || !isSuccess)
            {
                return (false, GetAuthError(result, "Account delete failed"));
            }

            Logout();
            return (true, null);
        }
        catch (LocalOnlyModeException)
        {
            return (false, "Local-only mode is enabled. Disable it to delete your account.");
        }
        catch (OperationCanceledException)
        {
            return (false, "Request timed out.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Account delete failed.", ex);
            var isNet = IsDirectNetworkFailure(ex);
            return (false, isNet
                ? "Network error while deleting account. Check your connection and try again."
                : "Account delete failed. Please try again.");
        }
    }


    public async Task<bool> CheckReachableAsync(CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
            return false;

        if (!IsConfigured)
            return false;

        string baseUrl;
        lock (_configLock)
        {
            baseUrl = _supabaseUrl;
        }

        if (string.IsNullOrEmpty(baseUrl))
            return false;

        using var remoteCts = TryCreateDatabaseRequestScope(ct);
        if (remoteCts is null)
        {
            return false;
        }

        var remoteToken = remoteCts.Token;
        const int maxAttempts = 2;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            remoteToken.ThrowIfCancellationRequested();
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(remoteToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/functions/v1/");
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);
                return (int)response.StatusCode < 500;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (attempt < maxAttempts - 1 && IsTransientNetworkError(ex))
            {
                AppLogger.Warn("api.service", $"Transient error during reachability check (attempt {attempt + 1}): {ex.Message}. Retrying...");
                try { await Task.Delay(300, remoteToken); } catch (OperationCanceledException) { return false; }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("api.service", $"API reachability check failed: {ex.Message}");
                return false;
            }
        }
        return false;
    }

    private static CancellationTokenSource? TryCreateDatabaseRequestScope(CancellationToken ct)
    {
        try
        {
            return LocalOnlyModePolicy.CreateDatabaseRequestCancellationSource(ct);
        }
        catch (LocalOnlyModeException)
        {
            return null;
        }
    }

    public void Logout()
    {
        lock (_authLock)
        {
            _sessionVersion++;
            _readHistoryGeneration++;
            _jwtToken = null;
            _rememberToken = null;
            _currentUserId = null;
            _currentUsername = null;
            _currentDisplayName = null;
            _isAdmin = false;
            _isMuted = false;
            _isSupporter = false;
            _isBetaTester = false;
            _isVerified = false;
            _isVip = false;
            _cloudReadingStreakCurrent = 0;
            _cloudReadingStreakBest = 0;
            _cloudReadingStreakLastDay = null;
            _cloudReadingStreakKnown = false;
            _currentUserProfileCache = null;
            _currentUserProfileCacheUserId = null;
            _currentUserProfileCacheSessionVersion = 0;
            _currentUserProfileCacheExpiresUtc = DateTime.MinValue;
            _mutedUntil = null;
            _isPermanentlyMuted = false;

            _warningCount = 0;
            _lastWarningAt = null;
            _commentsDisabled = false;
            _activeWarnings.Clear();
            _tokenExpiry = DateTime.MinValue;
        }

        AppLogger.Info("api.service", "Account session cleared.");
        NotifyAuthStateChanged();
    }


    private bool TryGetSessionToken(out string? token) =>
        TryGetSessionContext(out token, out _);

    private bool TryGetSessionContext(out string? token, out string? userId)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            token = null;
            userId = null;
            return false;
        }

        lock (_authLock)
        {
            if (string.IsNullOrEmpty(_jwtToken) || DateTime.UtcNow >= _tokenExpiry)
            {
                token = null;
                userId = null;
                return false;
            }

            token = _jwtToken;
            userId = _currentUserId;
            return true;
        }
    }

    private async Task<(bool Ok, string? Token, string? UserId)> TryGetFreshSessionContextAsync(CancellationToken ct)
    {
        await EnsureFreshTokenAsync(ct).ConfigureAwait(false);
        return TryGetSessionContext(out var token, out var userId)
            ? (true, token, userId)
            : (false, null, null);
    }

    private async Task<(string? Token, string? UserId)> TryGetOptionalFreshSessionAsync(CancellationToken ct)
    {
        if (!HasRefreshableSession())
        {
            return (null, null);
        }

        var (_, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        return (token, userId);
    }


    internal static bool IsExpectedSessionUser(string? actualUserId, string? expectedUserId)
    {
        if (string.IsNullOrWhiteSpace(actualUserId))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(expectedUserId)
               || string.Equals(actualUserId, expectedUserId, StringComparison.Ordinal);
    }

    internal static bool IsExpectedSessionOwner(
        string? actualUserId,
        long actualSessionVersion,
        string? expectedUserId,
        long expectedSessionVersion) =>
        IsExpectedSessionUser(actualUserId, expectedUserId)
        && actualSessionVersion == expectedSessionVersion;

    internal static bool IsExpectedReadHistoryOwner(
        string? actualUserId,
        long actualSessionVersion,
        long actualGeneration,
        ReadHistoryWorkOwner expectedOwner) =>
        !string.IsNullOrWhiteSpace(actualUserId)
        && string.Equals(actualUserId, expectedOwner.UserId, StringComparison.Ordinal)
        && actualSessionVersion == expectedOwner.SessionVersion
        && actualGeneration == expectedOwner.Generation;

    internal ReadHistoryWorkOwner? CaptureReadHistoryWorkOwner()
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return null;
        }

        lock (_authLock)
        {
            return HasRefreshableSessionLocked() && !string.IsNullOrWhiteSpace(_currentUserId)
                ? new ReadHistoryWorkOwner(_currentUserId, _sessionVersion, _readHistoryGeneration)
                : null;
        }
    }


    internal ReadHistoryWorkOwner? BeginClearReadHistory()
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return null;
        }

        lock (_authLock)
        {
            if (!HasRefreshableSessionLocked() || string.IsNullOrWhiteSpace(_currentUserId))
            {
                return null;
            }

            _readHistoryGeneration++;
            return new ReadHistoryWorkOwner(_currentUserId, _sessionVersion, _readHistoryGeneration);
        }
    }

    internal bool IsReadHistoryWorkOwnerCurrent(ReadHistoryWorkOwner expectedOwner)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return false;
        }

        lock (_authLock)
        {
            return HasRefreshableSessionLocked()
                && IsExpectedReadHistoryOwner(
                    _currentUserId,
                    _sessionVersion,
                    _readHistoryGeneration,
                    expectedOwner);
        }
    }

    internal CloudPreferenceWorkOwner? CaptureCloudPreferenceWorkOwner()
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return null;
        }

        lock (_authLock)
        {
            return HasRefreshableSessionLocked() && !string.IsNullOrWhiteSpace(_currentUserId)
                ? new CloudPreferenceWorkOwner(_currentUserId, _sessionVersion)
                : null;
        }
    }

    internal static bool IsExpectedCloudPreferenceWorkOwner(
        string? actualUserId,
        long actualSessionVersion,
        CloudPreferenceWorkOwner expectedOwner) =>
        IsExpectedSessionOwner(
            actualUserId,
            actualSessionVersion,
            expectedOwner.UserId,
            expectedOwner.SessionVersion);

    internal bool IsCloudPreferenceWorkOwnerCurrent(CloudPreferenceWorkOwner expectedOwner)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return false;
        }

        lock (_authLock)
        {
            return HasRefreshableSessionLocked()
                && IsExpectedCloudPreferenceWorkOwner(
                    _currentUserId,
                    _sessionVersion,
                    expectedOwner);
        }
    }


    internal bool HasRefreshableSession()
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return false;
        }

        lock (_authLock)
        {
            return HasRefreshableSessionLocked();
        }
    }

    // Caller holds _authLock.
    private bool HasRefreshableSessionLocked() =>
        !string.IsNullOrWhiteSpace(_rememberToken)
        || (!string.IsNullOrEmpty(_jwtToken) && DateTime.UtcNow < _tokenExpiry);

    private async Task<bool> EnsureFreshTokenAsync(CancellationToken ct)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return false;
        }

        string? rememberToken;
        bool shouldRefresh;
        lock (_authLock)
        {
            rememberToken = _rememberToken;
            if (string.IsNullOrEmpty(_jwtToken))
            {
                if (string.IsNullOrWhiteSpace(rememberToken))
                    return false;

                shouldRefresh = true;
            }
            else
            {
                shouldRefresh = DateTime.UtcNow >= _tokenExpiry
                    || _tokenExpiry - DateTime.UtcNow <= TokenRefreshLeadTime;
            }
        }

        if (!shouldRefresh)
            return true;

        if (string.IsNullOrWhiteSpace(rememberToken))
            return TryGetSessionToken(out _);

        long sessionVersion;
        var sessionIdentityCleared = false;
        var hasUsableSession = false;
        await _tokenRefreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_authLock)
            {
                if (!string.IsNullOrEmpty(_jwtToken)
                    && DateTime.UtcNow < _tokenExpiry
                    && _tokenExpiry - DateTime.UtcNow > TokenRefreshLeadTime)
                {
                    return true;
                }

                rememberToken = _rememberToken;
                sessionVersion = _sessionVersion;
            }

            if (string.IsNullOrWhiteSpace(rememberToken))
                return TryGetSessionToken(out _);

            var body = new Dictionary<string, object?> { ["remember_token"] = rememberToken.Trim() };
            var result = await PostAuthAsync(FunctionUrl("auth-login"), body, ct).ConfigureAwait(false);


            var loginResult = await CompleteLoginFromAuthResponseAsync(
                result,
                string.Empty,
                sessionVersion,
                clearRememberTokenIfOmitted: false,
                authenticatingRememberToken: rememberToken).ConfigureAwait(false);
            if (!loginResult.Success)
            {
                if (ShouldClearRememberToken(loginResult.ErrorCode))
                {
                    lock (_authLock)
                    {
                        _rememberToken = null;
                        if (DateTime.UtcNow >= _tokenExpiry)
                        {
                            if (_jwtToken is not null || _currentUserId is not null)
                            {
                                sessionIdentityCleared = true;
                                _sessionVersion++;
                                _readHistoryGeneration++;
                            }

                            _jwtToken = null;
                            _currentUserId = null;
                            _currentUsername = null;
                            _currentDisplayName = null;
                        }
                    }


                    try { SessionPersistenceService.Clear(); }
                    catch (Exception clearEx)
                    {
                        AppLogger.Warn("api.service", $"Failed to clear persisted session after remember rejection: {clearEx.Message}");
                    }

                    AppLogger.Warn("api.service", "Remember token rejected during session refresh; cleared stored session.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(loginResult.RememberToken)
                     && !string.Equals(loginResult.RememberToken, rememberToken, StringComparison.Ordinal))
            {

                var username = CurrentUsername;
                if (!string.IsNullOrWhiteSpace(username))
                {
                    try
                    {
                        SessionPersistenceService.Save(username, password: null, loginResult.RememberToken, rememberMe: true);
                    }
                    catch (Exception persistEx)
                    {
                        AppLogger.Warn("api.service", $"Failed to persist rotated remember token: {persistEx.Message}");
                    }
                }
            }

            hasUsableSession = TryGetSessionToken(out _);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Session refresh failed.", ex);
            hasUsableSession = TryGetSessionToken(out _);
        }
        finally
        {
            _tokenRefreshLock.Release();
        }

        if (sessionIdentityCleared)
        {
            NotifyAuthStateChanged();
        }

        return hasUsableSession;
    }

    private static bool TryGetBooleanProperty(JsonElement result, string propertyName, out bool value)
    {
        value = false;
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty(propertyName, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = property.GetBoolean();
        return true;
    }

    private static string? GetBoundedStringProperty(JsonElement result, string propertyName, int maximumLength)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = property.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) || value.Length > maximumLength ? null : value;
    }

    private static string GetAuthError(JsonElement result, string fallback)
    {
        var detail = GetBoundedStringProperty(result, "error", MaxAuthErrorLength);
        var sanitized = UiCopy.SanitizeDetail(detail);
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    private static string? NormalizeResponseUsername(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > MaxAuthUsernameLength || normalized.Any(char.IsControl))
        {
            return null;
        }

        return normalized.ToLowerInvariant();
    }

    private static string? NormalizeResponseDisplayName(string? value, string? fallbackUsername)
    {
        var result = UsernamePolicy.ValidateDisplayName(value, fallbackUsername);
        return result.Ok ? result.Normalized : fallbackUsername;
    }

    private static bool IsApiSuccess(JsonElement result)
    {
        return result.ValueKind == JsonValueKind.Object && result.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
    }

    private static string? GetApiError(JsonElement result)
    {
        return result.ValueKind == JsonValueKind.Object && result.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
    }

    private static void LogApiFailure(string operation, JsonElement result)
    {
        var message = GetApiError(result) ?? "Unknown API error";
        AppLogger.Warn("api.service", $"{operation} rejected by server: {AppLogger.Redact(message)}");
    }

    private static bool ShouldClearRememberToken(string? errorCode)
    {
        return string.Equals(errorCode, "remember_expired", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "user_not_found", StringComparison.OrdinalIgnoreCase)
            || string.Equals(errorCode, "revoked", StringComparison.OrdinalIgnoreCase);
    }


    private bool ComputeIsEffectivelyMutedLocked()
    {
        var timedMuteActive = _mutedUntil.HasValue && _mutedUntil.Value > DateTime.UtcNow;
        return _isMuted || timedMuteActive;
    }

    public async Task<bool> SyncBookmarksToCloudAsync(
        string bookmarksJson,
        IReadOnlyList<string> managedSites,
        CloudPreferenceWorkOwner expectedOwner,
        CancellationToken ct = default)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode
            || !IsCloudPreferenceWorkOwnerCurrent(expectedOwner))
        {
            return false;
        }

        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok
            || !IsCloudPreferenceWorkOwnerCurrent(expectedOwner)
            || !string.Equals(userId, expectedOwner.UserId, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var body = new
            {
                token,
                operation = "UPSERT_BOOKMARKS",
                data = bookmarksJson,
                managed_sites = managedSites ?? Array.Empty<string>(),
            };
            return await TryPostQueryAsync(body, "Bookmark sync", ct).ConfigureAwait(false) is not null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Bookmark sync failed.", ex);
            return false;
        }
    }

    public async Task<List<MainWindow.BookmarkRow>?> DownloadCloudBookmarksAsync(
        CancellationToken ct = default,
        string? expectedUserId = null)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId)) return null;
        try
        {
            var body = new { token, operation = "SELECT", table = "user_bookmarks", filters = new { user_id = userId } };
            if (await TryPostQueryAsync(body, "Download cloud bookmarks", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return null;
            }
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                var list = new List<MainWindow.BookmarkRow>();
                foreach (var row in data.EnumerateArray())
                {
                    if (list.Count >= BookmarkFileStorage.MaxRows)
                    {
                        break;
                    }

                    var site = GetBoundedResponseText(row, "site", MaxCloudHistorySiteLength, required: true);
                    var mangaId = GetBoundedResponseText(row, "manga_id", MaxCloudHistoryMangaIdLength, required: true);
                    var title = GetBoundedResponseText(row, "title", MaxCloudBookmarkTitleLength);
                    var imageUrl = GetBoundedResponseText(row, "image_url", MaxCloudBookmarkImageUrlLength);
                    var sectionName = GetBoundedResponseText(row, "section_name", MaxCloudBookmarkSectionLength);

                    if (TryNormalizeStoredContentSource(site, out var normalizedSite) && mangaId is not null)
                    {
                        list.Add(new MainWindow.BookmarkRow
                        {
                            Site = normalizedSite,
                            Id = mangaId,
                            Title = title ?? mangaId,
                            Image = imageUrl ?? "",
                            Section = string.IsNullOrWhiteSpace(sectionName) ? "Unsorted" : sectionName
                        });
                    }
                }
                return list;
            }
            return [];
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Downloading cloud bookmarks failed.", ex);
            return null;
        }
    }

    internal sealed record CloudChapterProgress(
        string SeriesKey,
        string ChapterId,
        int? ReadPercent,
        int? PageIndex,
        int? PageCount,
        double? PageFraction,
        DateTime ReadAtUtc);

    internal sealed record CloudReadHistorySnapshot(
        Dictionary<string, List<string>> History,
        DateTime? MaxReadAtUtc,
        IReadOnlyList<CloudChapterProgress>? Progress = null);

    internal async Task<CloudReadHistorySnapshot?> DownloadCloudReadHistorySnapshotAsync(
        CancellationToken ct = default,
        string? expectedUserId = null)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId)) return null;
        try
        {
            var body = new { token, operation = "SELECT", table = "user_read_history", filters = new { user_id = userId } };
            if (await TryPostQueryAsync(body, "Download cloud read history", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return null;
            }
            DateTime? maxReadAtUtc = null;
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                var unique = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                var progress = new List<CloudChapterProgress>();
                var totalEntries = 0;
                foreach (var row in data.EnumerateArray())
                {
                    if (totalEntries >= ReadHistoryStorage.MaxEntryCount)
                    {
                        break;
                    }

                    var site = GetBoundedResponseText(row, "site", MaxCloudHistorySiteLength, required: true);
                    var mangaId = GetBoundedResponseText(row, "manga_id", MaxCloudHistoryMangaIdLength, required: true);
                    var chapterId = GetBoundedResponseText(row, "chapter_id", MaxCloudHistoryChapterIdLength, required: true);

                    if (TryNormalizeStoredContentSource(site, out var normalizedSite)
                        && mangaId is not null
                        && chapterId is not null)
                    {
                        var keyPipe = $"{normalizedSite}|{mangaId}";
                        if (keyPipe.Length > ReadHistoryStorage.MaxKeyLength)
                        {
                            continue;
                        }

                        if (!unique.TryGetValue(keyPipe, out var chapters))
                        {
                            if (unique.Count >= ReadHistoryStorage.MaxSeriesCount)
                            {
                                continue;
                            }

                            chapters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            unique[keyPipe] = chapters;
                        }

                        if (chapters.Count < ReadHistoryStorage.MaxEntriesPerSeries && chapters.Add(chapterId))
                        {
                            totalEntries++;
                        }

                        if (TryReadCloudChapterProgress(row, keyPipe, chapterId, out var chapterProgress))
                        {
                            progress.Add(chapterProgress);
                            if (maxReadAtUtc is null || chapterProgress.ReadAtUtc > maxReadAtUtc.Value)
                            {
                                maxReadAtUtc = chapterProgress.ReadAtUtc;
                            }
                        }
                        else if (TryParseUtcDateTime(row, "read_at") is DateTime normalizedReadAtUtc
                            && (maxReadAtUtc is null || normalizedReadAtUtc > maxReadAtUtc.Value))
                        {
                            maxReadAtUtc = normalizedReadAtUtc;
                        }
                    }
                }
                return new CloudReadHistorySnapshot(
                    unique.ToDictionary(
                        static pair => pair.Key,
                        static pair => pair.Value.ToList(),
                        StringComparer.OrdinalIgnoreCase),
                    maxReadAtUtc,
                    progress);
            }
            return new CloudReadHistorySnapshot(
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
                maxReadAtUtc);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Downloading cloud read history failed.", ex);
            return null;
        }
    }

    private static async Task EnqueueLocalHistoryForRestoreAsync(string root, CloudRestoreOwner expectedOwner)
    {
        try
        {
            Dictionary<string, HashSet<string>> local;
            lock (MainWindow.ReadHistoryFileGate)
            {
                if (!ReadHistoryStorage.TryRead(ProjectPaths.ReadHistoryPath(root), out var parsed) || parsed is null)
                {
                    return;
                }

                local = parsed;
            }

            var rows = new List<(string Site, string MangaId, string ChapterId)>();
            foreach (var pair in local)
            {
                if (pair.Value is null || !TrySplitSeriesKey(pair.Key, out var site, out var mangaId))
                {
                    continue;
                }
                foreach (var chapterId in pair.Value)
                {
                    if (string.IsNullOrWhiteSpace(chapterId))
                    {
                        continue;
                    }

                    rows.Add((site, mangaId, chapterId));
                }
            }

            if (rows.Count == 0)
            {
                return;
            }

            var historyOwner = Instance.CaptureReadHistoryWorkOwner();
            if (historyOwner is null
                || !string.Equals(historyOwner.Value.UserId, expectedOwner.UserId, StringComparison.Ordinal))
            {
                return;
            }

            var (enqueued, dropped) = await OfflineSyncQueue.Instance
                .EnqueueMissingLocalHistoryAsync(rows, historyOwner.Value).ConfigureAwait(false);
            if (enqueued > 0 || dropped > 0)
            {
                AppLogger.Info("api.service", $"Pre-restore history enqueue: {enqueued} queued, {dropped} dropped (cap).");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("api.service", $"Pre-restore local history enqueue failed: {ex.Message}");
        }
    }

    public async Task RestoreCloudUserDataAsync(CancellationToken ct = default)
    {
        var expectedOwner = CaptureCloudRestoreOwner();
        if (expectedOwner is null) return;

        await _cloudRestoreLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsCloudOwnerCurrent(expectedOwner.Value))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncClientTelemetryAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("api.service", $"RestoreCloudUserDataAsync telemetry sync failed: {ex.Message}");
                }
            });

            var root = ProjectPaths.ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);


            try
            {
                await BookmarkSyncOutbox.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {


                AppLogger.Warn("api.service", $"Pre-restore bookmark flush failed: {ex.Message}");
            }

            if (!IsCloudOwnerCurrent(expectedOwner.Value))
            {
                return;
            }

            await EnqueueLocalHistoryForRestoreAsync(root, expectedOwner.Value).ConfigureAwait(false);
            var preRestoreDrain = await OfflineSyncQueue.Instance.ProcessNowAsync().ConfigureAwait(false);
            if (!IsCloudOwnerCurrent(expectedOwner.Value))
            {
                return;
            }

            if (preRestoreDrain.PendingAfter > 0)
            {


                AppLogger.Info("api.service", $"Continuing cloud restore with {preRestoreDrain.PendingAfter} queued row(s) still pending upload.");
            }


            var cloudBookmarks = await DownloadCloudBookmarksAsync(ct, expectedOwner.Value.UserId).ConfigureAwait(false);
            if (!IsCloudOwnerCurrent(expectedOwner.Value))
            {
                return;
            }

            if (cloudBookmarks != null)
            {
                var mangaBookmarks = cloudBookmarks.Where(b => SiteNameHelper.SiteBelongsToMode(b.Site, Nf10.Core.Models.AppMediaMode.Manga)).ToList();
                var animeBookmarks = cloudBookmarks.Where(b => SiteNameHelper.SiteBelongsToMode(b.Site, Nf10.Core.Models.AppMediaMode.Anime)).ToList();
                var lightNovelBookmarks = cloudBookmarks.Where(b => SiteNameHelper.SiteBelongsToMode(b.Site, Nf10.Core.Models.AppMediaMode.LightNovel)).ToList();

                lock (_cloudRestoreLocalWriteGate)
                {
                    if (!IsCloudOwnerCurrent(expectedOwner.Value))
                    {
                        return;
                    }


                    MergeCloudBookmarksFile(root, Nf10.Core.Models.AppMediaMode.Manga, mangaBookmarks);
                    MergeCloudBookmarksFile(root, Nf10.Core.Models.AppMediaMode.Anime, animeBookmarks);
                    MergeCloudBookmarksFile(root, Nf10.Core.Models.AppMediaMode.LightNovel, lightNovelBookmarks);
                }
            }


            var historyMerged = false;
            await _readHistoryMutationLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!IsCloudOwnerCurrent(expectedOwner.Value))
                {
                    return;
                }

                var historyEpoch = Volatile.Read(ref MainWindow.ReadHistoryEpoch);
                var historyPath = ProjectPaths.ReadHistoryPath(root);
                var historySnapshot = await DownloadCloudReadHistorySnapshotAsync(ct, expectedOwner.Value.UserId).ConfigureAwait(false);
                if (!IsCloudOwnerCurrent(expectedOwner.Value))
                {
                    return;
                }

                if (historySnapshot is null)
                {
                    return;
                }

                if (historyEpoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
                {


                    AppLogger.Info("api.service", "Skipping cloud read-history merge: local history changed during restore.");
                    return;
                }

                var lastClearUtc = ReadHistoryDeleteOutbox.GetLastClearUtc(expectedOwner.Value.UserId);
                if (lastClearUtc.HasValue
                    && historySnapshot.MaxReadAtUtc.HasValue
                    && historySnapshot.MaxReadAtUtc.Value <= lastClearUtc.Value)
                {
                    AppLogger.Info("api.service", "Skipping cloud read-history merge: snapshot predates the last local clear.");
                    return;
                }

                var normalizedCloudHistory = ReadHistoryStorage.Normalize(historySnapshot.History.Select(static pair =>
                    new KeyValuePair<string, IEnumerable<string>?>(pair.Key, pair.Value)));
                foreach (var pair in normalizedCloudHistory)
                {
                    if (!IsCloudOwnerCurrent(expectedOwner.Value))
                    {
                        return;
                    }

                    if (historyEpoch != Volatile.Read(ref MainWindow.ReadHistoryEpoch))
                    {
                        AppLogger.Info("api.service", "Stopping cloud read-history merge: local history changed during restore.");
                        return;
                    }


                    if (!TrySplitSeriesKey(pair.Key, out var site, out var mangaId))
                    {
                        continue;
                    }

                    MainWindow.MergeReadHistoryChapterIdsStatic(
                        site,
                        mangaId,
                        pair.Value,
                        historyPath,
                        advanceHistoryEpoch: false);
                }

                ApplyCloudChapterProgress(historySnapshot.Progress);

                historyMerged = true;
            }
            finally
            {
                _readHistoryMutationLock.Release();
            }

            if (historyMerged)
            {
                MainWindow.NotifyReadHistoryPersisted();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "RestoreCloudUserDataAsync failed.", ex);
        }
        finally
        {
            _cloudRestoreLock.Release();
        }
    }

    private CloudRestoreOwner? CaptureCloudRestoreOwner()
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return null;
        }

        lock (_authLock)
        {
            if (string.IsNullOrWhiteSpace(_currentUserId) || !HasRefreshableSessionLocked())
            {
                return null;
            }

            return new CloudRestoreOwner(_currentUserId, _sessionVersion);
        }
    }

    private bool IsCloudOwnerCurrent(CloudRestoreOwner expectedOwner)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return false;
        }

        lock (_authLock)
        {
            return HasRefreshableSessionLocked()
                && IsExpectedSessionOwner(
                    _currentUserId,
                    _sessionVersion,
                    expectedOwner.UserId,
                    expectedOwner.SessionVersion);
        }
    }

    private static void MergeCloudBookmarksFile(string root, Nf10.Core.Models.AppMediaMode mode, List<MainWindow.BookmarkRow> cloudRows)
    {
        var path = ProjectPaths.BookmarksPathForMode(root, mode);
        var merged = new List<MainWindow.BookmarkRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string RowKey(MainWindow.BookmarkRow row) =>
            $"{row.Site ?? string.Empty}{'\u0001'}{row.Id ?? string.Empty}";


        if (BookmarkFileStorage.TryReadRows(path, out var localRows))
        {
            foreach (var row in localRows)
            {
                if (row is null || string.IsNullOrWhiteSpace(row.Id))
                {
                    continue;
                }

                if (seen.Add(RowKey(row)))
                {
                    merged.Add(row);
                }
            }
        }

        foreach (var row in cloudRows)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.Id))
            {
                continue;
            }

            if (seen.Add(RowKey(row)))
            {
                merged.Add(row);
            }
        }

        var rows = merged
            .Take(BookmarkFileStorage.MaxRows)
            .ToList();
        var jsonToSave = JsonSerializer.Serialize(rows, IndentedJsonOptions);
        WriteAllTextAtomic(path, jsonToSave);
    }

    private static void WriteAllTextAtomic(string path, string content)
    {
        try
        {
            AtomicFileWriter.WriteTextAtomic(path, content, createBackup: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", $"WriteAllTextAtomic failed for {path}", ex);
        }
    }

    private static string? GetBoundedResponseText(
        JsonElement row,
        string propertyName,
        int maxLength,
        bool required = false)
    {
        if (!row.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return required ? null : string.Empty;
        }

        var text = value.GetString()?.Trim() ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(text) > maxLength || (required && text.Length == 0))
        {
            return null;
        }

        return text;
    }

    private static bool TryReadCloudChapterProgress(
        JsonElement row,
        string seriesKey,
        string chapterId,
        out CloudChapterProgress progress)
    {
        progress = null!;
        if (TryParseUtcDateTime(row, "read_at") is not DateTime readAtUtc)
        {
            return false;
        }

        progress = new CloudChapterProgress(
            seriesKey,
            chapterId,
            ReadOptionalBoundedInt(row, "read_percent", 100),
            ReadOptionalBoundedInt(row, "progress_page_index", 100000),
            ReadOptionalBoundedInt(row, "progress_page_count", 100000),
            ReadOptionalUnitFraction(row, "progress_page_fraction"),
            readAtUtc);
        return progress.ReadPercent is not null
            || (progress.PageCount is > 0 && progress.PageIndex is not null);
    }

    private static int? ReadOptionalBoundedInt(JsonElement row, string name, int max)
    {
        if (!row.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            return null;
        }

        return value >= 0 && value <= max ? value : null;
    }

    private static double? ReadOptionalUnitFraction(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value))
        {
            return null;
        }

        return double.IsFinite(value) && value is >= 0 and <= 1 ? value : null;
    }

    private static void ApplyCloudChapterProgress(IReadOnlyList<CloudChapterProgress>? progress)
    {
        if (progress is null || progress.Count == 0)
        {
            return;
        }

        foreach (var latest in progress
            .GroupBy(item => item.SeriesKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.ReadAtUtc).First()))
        {
            if (!TrySplitSeriesKey(latest.SeriesKey, out var site, out var mangaId))
            {
                continue;
            }
            var local = ReadingProgressService.Instance.TryGet(site, mangaId);
            if (local is not null && local.UpdatedAtUtc > latest.ReadAtUtc)
            {
                continue;
            }

            if (latest.PageCount is int pageCount && pageCount > 0 && latest.PageIndex is int pageIndex)
            {
                ReadingProgressService.Instance.Save(
                    site,
                    mangaId,
                    latest.ChapterId,
                    pageIndex,
                    latest.PageFraction ?? 0,
                    pageCount);
                continue;
            }

            if (latest.ReadPercent is int percent)
            {
                ReadingProgressService.Instance.Save(site, mangaId, latest.ChapterId, percent, 0, 100);
            }
        }
    }

    private static bool TryNormalizeStoredContentSource(string? rawSite, out string normalizedSite)
    {
        normalizedSite = string.Empty;
        if (!SiteNameHelper.TryNormalizeSite(rawSite, out var normalized)
            || string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "community_pulse", StringComparison.OrdinalIgnoreCase)
            || !SiteNameHelper.IsSupportedSite(normalized))
        {
            return false;
        }

        normalizedSite = normalized;
        return true;
    }

    private static bool TrySplitSeriesKey(string? key, out string site, out string mangaId)
    {
        site = string.Empty;
        mangaId = string.Empty;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        var separator = key.IndexOf('|');
        if (separator <= 0 || separator >= key.Length - 1)
        {
            return false;
        }

        site = key.Substring(0, separator);
        mangaId = key.Substring(separator + 1);
        return true;
    }


    // Caller holds _readHistoryMutationLock.
    private async Task<(string Token, string UserId)?> TryGetCurrentReadHistorySessionAsync(
        ReadHistoryWorkOwner expectedOwner,
        CancellationToken ct)
    {
        if (!IsReadHistoryWorkOwnerCurrent(expectedOwner))
        {
            return null;
        }

        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok
            || !IsReadHistoryWorkOwnerCurrent(expectedOwner)
            || !string.Equals(userId, expectedOwner.UserId, StringComparison.Ordinal))
        {
            return null;
        }

        return (token!, userId!);
    }

    public async Task<bool> RecordReadHistoryAsync(
        string site,
        string mangaId,
        string chapterId,
        string chapterName,
        ReadHistoryWorkOwner expectedOwner,
        CancellationToken ct = default,
        DateTime? readAt = null,
        int? readPercent = null,
        int? progressPageIndex = null,
        int? progressPageCount = null,
        double? progressPageFraction = null)
    {
        await _readHistoryMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await TryGetCurrentReadHistorySessionAsync(expectedOwner, ct).ConfigureAwait(false);
            if (session is not { } readHistorySession)
            {
                return false;
            }

            var (token, userId) = readHistorySession;


            var body = new
            {
                token,
                operation = "UPSERT",
                table = "user_read_history",
                on_conflict = "user_id,site,manga_id,chapter_id",
                data = new
                {
                    user_id = userId,
                    site,
                    manga_id = mangaId,
                    chapter_id = chapterId,
                    chapter_name = chapterName ?? string.Empty,
                    read_at = (readAt is null || readAt.Value == default ? DateTime.UtcNow : readAt.Value).ToString("o"),
                    read_percent = ReadingResumeHelper.NormalizeReadPercent(readPercent),
                    progress_page_index = progressPageIndex is >= 0 ? progressPageIndex : null,
                    progress_page_count = progressPageCount is >= 0 ? progressPageCount : null,
                    progress_page_fraction = ReadingResumeHelper.NormalizePageFraction(progressPageFraction),
                },
            };
            var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            if (IsApiSuccess(result))
            {
                return true;
            }


            if (IsUniqueViolationError(GetApiError(result)))
            {
                AppLogger.Info("api.service", "Read history already on server (unique); counting as synced.");
                return true;
            }

            LogApiFailure("Record read history", result);
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Recording read history failed.", ex);
            return false;
        }
        finally
        {
            _readHistoryMutationLock.Release();
        }
    }

    internal sealed record ReadHistoryBatchRow(
        string Site,
        string MangaId,
        string ChapterId,
        DateTime ReadAtUtc,
        string ChapterName = "",
        int? ReadPercent = null,
        int? ProgressPageIndex = null,
        int? ProgressPageCount = null,
        double? ProgressPageFraction = null);

    public async Task<bool> RecordReadHistoryBatchAsync(
        IReadOnlyList<ReadHistoryBatchRow> rows,
        ReadHistoryWorkOwner expectedOwner,
        CancellationToken ct = default)
    {
        if (rows is null || rows.Count == 0)
        {
            return true;
        }

        await _readHistoryMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await TryGetCurrentReadHistorySessionAsync(expectedOwner, ct).ConfigureAwait(false);
            if (session is not { } readHistorySession)
            {
                return false;
            }

            var (token, userId) = readHistorySession;

            var payload = rows.Select(static row => new
            {
                series_key = $"{row.Site}|{row.MangaId}",
                chapter_id = row.ChapterId,
                chapter_name = row.ChapterName ?? string.Empty,
                read_at = (row.ReadAtUtc == default ? DateTime.UtcNow : row.ReadAtUtc).ToString("o"),
                read_percent = row.ReadPercent,
                progress_page_index = row.ProgressPageIndex,
                progress_page_count = row.ProgressPageCount,
                progress_page_fraction = row.ProgressPageFraction,
            }).ToList();
            var body = new
            {
                token,
                operation = "UPSERT_HISTORY_BATCH",
                rows = payload,
            };
            var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            if (IsApiSuccess(result))
            {
                return true;
            }

            if (IsUniqueViolationError(GetApiError(result)))
            {
                AppLogger.Info("api.service", "Read history batch already on server (unique); counting as synced.");
                return true;
            }

            LogApiFailure("Record read history batch", result);
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Recording read history batch failed.", ex);
            return false;
        }
        finally
        {
            _readHistoryMutationLock.Release();
        }
    }

    private static bool IsUniqueViolationError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unique constraint", StringComparison.OrdinalIgnoreCase)
            || message.Contains("23505", StringComparison.Ordinal);
    }

    public async Task RecordReadingSessionAsync(
        string site,
        string mangaId,
        string chapterId,
        string chapterName,
        DateTime startUtc,
        DateTime endUtc,
        double durationSeconds,
        string? expectedUserId = null,
        CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId)) return;
        try
        {

            var activeDay = endUtc.ToLocalTime().Date.ToString("yyyy-MM-dd");
            var body = new
            {
                token,
                operation = "LOG_READING_SESSION",
                site,
                manga_id = mangaId,
                chapter_id = chapterId,
                chapter_name = chapterName,
                start_utc = startUtc.ToString("o"),
                end_utc = endUtc.ToString("o"),
                duration_seconds = (int)durationSeconds,
                active_day = activeDay,
            };
            if (await TryPostQueryAsync(body, "Record reading session", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return;
            }

            ApplyCloudStreakFromResult(result);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Recording reading session failed.", ex);
        }
    }

    internal async Task<bool> LogActivityEventsAsync(
        string expectedUserId,
        IReadOnlyList<ActivityTrackingService.ActivityEventDraft> events,
        CancellationToken ct = default)
    {
        if (events.Count == 0 || OfflineSessionPolicy.IsLocalOnlyMode)
        {
            return events.Count == 0;
        }

        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId))
        {
            return false;
        }

        try
        {
            var payload = events.Take(25).Select(static row => new
            {
                bucket = row.Bucket,
                event_type = row.EventType,
                site = row.Site,
                series_id = row.SeriesId,
                item_id = row.ItemId,
                item_name = row.ItemName,
                progress_percent = row.ProgressPercent,
                playback_speed = row.PlaybackSpeed,
                subtitle_language = row.SubtitleLanguage,
                detail = row.Detail,
                occurred_at = row.OccurredUtc.ToString("o"),
            }).ToList();
            var body = new
            {
                token,
                operation = "LOG_ACTIVITY_EVENTS",
                events = payload,
            };
            if (await TryPostQueryAsync(body, "Record activity", ct).ConfigureAwait(false) is not JsonElement result
                || !result.TryGetProperty("processed", out var processed)
                || processed.ValueKind != JsonValueKind.Number
                || !processed.TryGetInt32(out var processedCount))
            {
                return false;
            }

            return processedCount > 0;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Recording activity failed.", ex);
            return false;
        }
    }


    public async Task SyncReadingDaysAsync(IEnumerable<string> activeDaysYyyyMmDd, string? expectedUserId = null, CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId)) return;
        try
        {
            var days = activeDaysYyyyMmDd
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim())
                .Where(d => d.Length == 10)
                .Distinct(StringComparer.Ordinal)
                .Take(400)
                .ToList();

            var body = new
            {
                token,
                operation = "SYNC_READING_DAYS",
                days,
                anchor_day = DateTime.Now.Date.ToString("yyyy-MM-dd"),
            };
            if (await TryPostQueryAsync(body, "Sync reading days", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return;
            }

            ApplyCloudStreakFromResult(result);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Sync reading days failed.", ex);
        }
    }

    public async Task RefreshCloudReadingStreakAsync(string? expectedUserId = null, CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId)) return;
        var refreshGeneration = Interlocked.Increment(ref _readingStreakRefreshGeneration);
        try
        {
            var body = new
            {
                token,
                operation = "GET_READING_STREAK",
                anchor_day = DateTime.Now.Date.ToString("yyyy-MM-dd"),
            };
            if (await TryPostQueryAsync(body, "Get reading streak", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return;
            }

            lock (_authLock)
            {
                if (Volatile.Read(ref _readingStreakRefreshGeneration) != refreshGeneration
                    || !string.Equals(_currentUserId, userId, StringComparison.Ordinal))
                {
                    return;
                }

                ApplyCloudStreakFromResultLocked(result);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Get reading streak failed.", ex);
        }
    }

    private void ApplyCloudStreakFromResult(JsonElement result)
    {
        lock (_authLock)
        {
            ApplyCloudStreakFromResultLocked(result);
        }
    }

    // Caller holds _authLock.
    private void ApplyCloudStreakFromResultLocked(JsonElement result)
    {
        if (result.TryGetProperty("reading_streak_current", out var cur) && cur.ValueKind == JsonValueKind.Number)
            _cloudReadingStreakCurrent = Math.Max(0, cur.GetInt32());
        if (result.TryGetProperty("reading_streak_best", out var best) && best.ValueKind == JsonValueKind.Number)
            _cloudReadingStreakBest = Math.Max(0, best.GetInt32());
        if (result.TryGetProperty("reading_streak_last_day", out var last))
        {
            _cloudReadingStreakLastDay = last.ValueKind == JsonValueKind.String
                ? last.GetString()
                : null;
        }

        _cloudReadingStreakKnown = true;
    }

    public async Task<bool> ClearAllReadHistoryAsync(
        ReadHistoryWorkOwner expectedOwner,
        CancellationToken ct = default)
    {
        await _readHistoryMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await TryGetCurrentReadHistorySessionAsync(expectedOwner, ct).ConfigureAwait(false);
            if (session is not { } readHistorySession)
            {
                return false;
            }

            var (token, userId) = readHistorySession;

            var body = new { token, operation = "DELETE", table = "user_read_history", filters = new { user_id = userId } };
            if (await TryPostQueryAsync(body, "Clear read history", ct).ConfigureAwait(false) is null)
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Clear read history failed.", ex);
            return false;
        }
        finally
        {
            _readHistoryMutationLock.Release();
        }
    }


    public async Task<bool> DeleteReadHistoryAsync(
        string site,
        string mangaId,
        ReadHistoryWorkOwner expectedOwner,
        CancellationToken ct = default)
    {
        await _readHistoryMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await TryGetCurrentReadHistorySessionAsync(expectedOwner, ct).ConfigureAwait(false);
            if (session is not { } readHistorySession)
            {
                return false;
            }

            var (token, userId) = readHistorySession;

            var body = new { token, operation = "DELETE", table = "user_read_history", filters = new { user_id = userId, site, manga_id = mangaId } };
            if (await TryPostQueryAsync(body, "Delete read history", ct).ConfigureAwait(false) is null)
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Delete read history failed.", ex);
            return false;
        }
        finally
        {
            _readHistoryMutationLock.Release();
        }
    }

    public async Task<bool> DeleteReadHistoryChaptersAsync(
        string site,
        string mangaId,
        IReadOnlyCollection<string> chapterIds,
        ReadHistoryWorkOwner expectedOwner,
        DateTime clearedAtUtc,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(site)
            || string.IsNullOrWhiteSpace(mangaId)
            || chapterIds is null
            || chapterIds.Count == 0)
        {
            return chapterIds is { Count: 0 };
        }

        var ids = chapterIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.Trim().Length <= 256)
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0) return false;

        await _readHistoryMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await TryGetCurrentReadHistorySessionAsync(expectedOwner, ct).ConfigureAwait(false);
            if (session is not { } readHistorySession) return false;
            var (token, userId) = readHistorySession;

            for (var offset = 0; offset < ids.Length; offset += 1000)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsReadHistoryWorkOwnerCurrent(expectedOwner)) return false;
                var batch = ids[offset..Math.Min(offset + 1000, ids.Length)];
                var body = new
                {
                    token,
                    operation = "DELETE",
                    table = "user_read_history",
                    filters = new { user_id = userId, site, manga_id = mangaId, chapter_ids = batch, cleared_at = clearedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
                };
                var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
                if (!IsApiSuccess(result))
                {
                    LogApiFailure("Delete chapter read history", result);
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Deleting chapter read history failed.", ex);
            return false;
        }
        finally
        {
            _readHistoryMutationLock.Release();
        }
    }

    public async Task<bool> SaveCloudPreferencesAsync(
        string preferencesJson,
        CancellationToken ct = default,
        CloudPreferenceWorkOwner? expectedOwner = null)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok
            || string.IsNullOrWhiteSpace(userId)
            || (expectedOwner is CloudPreferenceWorkOwner owner
                && !IsCloudPreferenceWorkOwnerCurrent(owner))) return false;
        const int maxAttempts = 3;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (expectedOwner is CloudPreferenceWorkOwner attemptOwner
                && !IsCloudPreferenceWorkOwnerCurrent(attemptOwner)) return false;
            try
            {
                var body = new
                {
                    token,
                    operation = "UPSERT",
                    table = "user_preferences",
                    data = new { user_id = userId, preferences_json = preferencesJson }
                };
                if (await TryPostQueryAsync(body, "Save preferences", ct).ConfigureAwait(false) is null)
                {
                    return false;
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex) when (attempt < maxAttempts - 1 && IsTransientNetworkError(ex))
            {
                AppLogger.Warn("api.service", $"Transient error saving preferences (attempt {attempt + 1}/{maxAttempts}): {ex.GetType().Name}. Retrying...");
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("api.service", "Saving preferences failed.", ex);
                return false;
            }
        }
    }

    public sealed class CloudPreferencesSnapshot
    {
        public string? PreferencesJson { get; init; }
        public DateTime? UpdatedAtUtc { get; init; }
    }

    public enum CloudPreferencesLoadStatus
    {
        Loaded,
        Empty,
        Error,
    }

    public sealed record CloudPreferencesLoadResult(
        CloudPreferencesLoadStatus Status,
        CloudPreferencesSnapshot? Snapshot)
    {
        public static readonly CloudPreferencesLoadResult Empty = new(CloudPreferencesLoadStatus.Empty, null);
        public static readonly CloudPreferencesLoadResult Error = new(CloudPreferencesLoadStatus.Error, null);
    }

    public async Task<CloudPreferencesSnapshot?> LoadCloudPreferencesAsync(
        CancellationToken ct = default,
        CloudPreferenceWorkOwner? expectedOwner = null)
    {
        var result = await LoadCloudPreferencesDetailedAsync(ct, expectedOwner).ConfigureAwait(false);
        return result.Status == CloudPreferencesLoadStatus.Loaded ? result.Snapshot : null;
    }

    public async Task<CloudPreferencesLoadResult> LoadCloudPreferencesDetailedAsync(
        CancellationToken ct = default,
        CloudPreferenceWorkOwner? expectedOwner = null)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok
            || string.IsNullOrWhiteSpace(userId)
            || (expectedOwner is CloudPreferenceWorkOwner owner
                && !IsCloudPreferenceWorkOwnerCurrent(owner))) return CloudPreferencesLoadResult.Error;
        try
        {
            var body = new { token, operation = "SELECT", table = "user_preferences", filters = new { user_id = userId } };
            if (await TryPostQueryAsync(body, "Load preferences", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return CloudPreferencesLoadResult.Error;
            }
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in data.EnumerateArray())
                {
                    if (!row.TryGetProperty("preferences_json", out var pj))
                    {
                        continue;
                    }

                    var updatedAtUtc = TryParseUtcDateTime(row, "updated_at");

                    return new CloudPreferencesLoadResult(
                        CloudPreferencesLoadStatus.Loaded,
                        new CloudPreferencesSnapshot
                        {
                            PreferencesJson = pj.GetString(),
                            UpdatedAtUtc = updatedAtUtc,
                        });
                }
            }
            return CloudPreferencesLoadResult.Empty;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Loading preferences failed.", ex);
            return CloudPreferencesLoadResult.Error;
        }
    }


    public async Task UpdateDisplayNameAsync(string newDisplayName, CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return;
        try
        {
            var body = new { token, operation = "UPDATE", table = "users", filters = new { id = userId }, data = new { display_name = newDisplayName } };
            if (await TryPostQueryAsync(body, "Update display name", ct).ConfigureAwait(false) is null)
            {
                return;
            }

            lock (_authLock)
            {
                if (string.Equals(_currentUserId, userId, StringComparison.Ordinal))
                    _currentDisplayName = newDisplayName;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Display name update failed.", ex);
        }
    }


    public async Task AddAppRuntimeAsync(double additionalSeconds, string? expectedUserId = null, CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok || !IsExpectedSessionUser(userId, expectedUserId)) return;
        try
        {
            var body = new { token, operation = "INCREMENT_RUNTIME", user_id = userId, seconds = (long)additionalSeconds };
            await TryPostQueryAsync(body, "Add app runtime", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Failed to add app runtime.", ex);
        }
    }

    public async Task<double> GetAppRuntimeAsync(CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return 0;
        try
        {
            var body = new { token, operation = "SELECT", table = "users", filters = new { id = userId } };
            if (await TryPostQueryAsync(body, "Get app runtime", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return 0;
            }
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in data.EnumerateArray())
                {
                    if (row.TryGetProperty("total_app_runtime_seconds", out var rt))
                        return rt.GetDouble();
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("api.service", $"Get app runtime failed: {ex.Message}");
            return 0;
        }
    }


    public async Task<bool> ToggleReactionAsync(string site, string mangaId, string reactionType, CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return false;
        try
        {
            var body = new { token, operation = "TOGGLE_REACTION", site, manga_id = mangaId, reaction_type = reactionType, user_id = userId };
            return await TryPostQueryAsync(body, "Toggle reaction", ct).ConfigureAwait(false) is not null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Toggle reaction failed.", ex);
            return false;
        }
    }

    public async Task<(Dictionary<string, int> Counts, HashSet<string> UserReactions)> GetReactionsAsync(string site, string mangaId, CancellationToken ct = default)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var userReactions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsConfigured) return (counts, userReactions);
        var (token, userId) = await TryGetOptionalFreshSessionAsync(ct).ConfigureAwait(false);
        try
        {
            var body = new { token, operation = "GET_REACTIONS", site, manga_id = mangaId, user_id = userId };
            if (await TryPostQueryAsync(body, "Get reactions", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return (counts, userReactions);
            }
            if (result.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in c.EnumerateObject())
                    counts[prop.Name] = prop.Value.GetInt32();
            }
            if (result.TryGetProperty("userReactions", out var ur) && ur.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ur.EnumerateArray())
                    userReactions.Add(item.GetString() ?? "");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Get reactions failed.", ex);
        }
        return (counts, userReactions);
    }

    public sealed record CommentPostResult(
        bool Success,
        string? ErrorMessage = null,
        string? ErrorCode = null,
        string? PolicyCode = null,
        bool WarningIssued = false,
        int? WarningCount = null,
        bool CommentsDisabledAfter = false,
        long? CommentId = null);

    public async Task<CommentPostResult> AddCommentDetailedAsync(
        string site,
        string mangaId,
        string commentText,
        long? parentCommentId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commentText))
        {
            return new CommentPostResult(false, "Comment cannot be empty.", "empty");
        }

        var local = CommentContentPolicy.Validate(commentText);


        if (!local.Ok && !CommentContentPolicy.TriggersServerWarning(local.Code))
        {
            return new CommentPostResult(false, local.Message, local.Code);
        }

        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok)
        {
            return new CommentPostResult(false, "You must be logged in to post comments.", "unauthorized");
        }

        try
        {
            var body = new
            {
                token,
                operation = "INSERT",
                table = "series_comments",
                data = new { user_id = userId, site, manga_id = mangaId, comment_text = commentText.Trim(), parent_comment_id = parentCommentId }
            };
            var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            if (!IsApiSuccess(result))
            {
                LogApiFailure("Add comment", result);
                var error = GetApiError(result) ?? "Failed to post comment.";
                var code = result.TryGetProperty("code", out var codeEl) ? codeEl.GetString() : null;
                var policyCode = result.TryGetProperty("policy_code", out var pcEl) ? pcEl.GetString() : null;
                var warningIssued = result.TryGetProperty("warning_issued", out var wiEl) && wiEl.ValueKind == JsonValueKind.True;
                int? warningCount = result.TryGetProperty("warning_count", out var wcEl) && wcEl.TryGetInt32(out var wc)
                    ? wc
                    : null;
                var commentsDisabledAfter = result.TryGetProperty("comments_disabled", out var cdEl)
                    && cdEl.ValueKind == JsonValueKind.True;


                if (warningIssued || string.Equals(code, "comment_policy_violation", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await RefreshCurrentUserStateAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("api.service", $"Could not refresh user state after a comment warning: {ex.Message}");
                    }
                }

                return new CommentPostResult(
                    false,
                    error,
                    code ?? policyCode,
                    policyCode,
                    warningIssued,
                    warningCount,
                    commentsDisabledAfter);
            }

            long? commentId = result.TryGetProperty("id", out var idElement)
                && idElement.ValueKind == JsonValueKind.Number
                && idElement.TryGetInt64(out var postedCommentId)
                    ? postedCommentId
                    : null;
            return new CommentPostResult(true, CommentId: commentId);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Add comment failed.", ex);
            return new CommentPostResult(false, "Failed to post comment. Please try again.", "exception");
        }
    }

    public async Task<CommentFetchResult> GetCommentsAsync(string site, string mangaId, int limit = 50, CancellationToken ct = default)
    {
        var results = new List<SeriesComment>();
        if (!IsConfigured) return new CommentFetchResult(false, results, "Supabase is not configured.");
        var (token, _) = await TryGetOptionalFreshSessionAsync(ct).ConfigureAwait(false);
        try
        {
            var body = new { token, operation = "GET_COMMENTS", site, manga_id = mangaId, limit };
            if (await TryPostQueryAsync(body, "Get comments", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return new CommentFetchResult(false, results, "The comments request failed.");
            }
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in data.EnumerateArray())
                {
                    results.Add(new SeriesComment
                    {
                        Id = row.TryGetProperty("id", out var id) && id.TryGetInt64(out var parsedId) ? parsedId : 0,
                        ParentCommentId = row.TryGetProperty("parent_comment_id", out var parentId) && parentId.ValueKind == JsonValueKind.Number && parentId.TryGetInt64(out var parsedParentId)
                            ? parsedParentId
                            : null,
                        Text = row.TryGetProperty("comment_text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "",
                        CreatedAt = row.TryGetProperty("created_at", out var ca)
                            && ca.ValueKind == JsonValueKind.String
                            && DateTime.TryParse(ca.GetString(), out var caDt)
                                ? caDt
                                : DateTime.MinValue,
                        DisplayName = GetDisplayNameOrUsername(row),
                        UserId = row.TryGetProperty("user_id", out var uid) && uid.ValueKind == JsonValueKind.String ? uid.GetString() ?? "" : "",
                        IsAdmin = TryGetJsonBoolean(row, "is_admin"),
                        IsSupporter = TryGetJsonBoolean(row, "is_supporter"),
                        IsBetaTester = TryGetJsonBoolean(row, "is_beta_tester"),
                        IsVerified = TryGetJsonBoolean(row, "is_verified"),
                        IsVip = TryGetJsonBoolean(row, "is_vip"),
                        IsMuted = TryGetJsonBoolean(row, "is_muted"),
                        MutedUntil = TryParseUtcDateTime(row, "muted_until"),
                        IsMember = TryGetJsonBoolean(row, "is_member"),
                        IsSourceComment = TryGetJsonBoolean(row, "is_source"),
                        SourceLikeCount = row.TryGetProperty("source_like_count", out var sourceLikes) && sourceLikes.TryGetInt32(out var parsedLikes)
                            ? parsedLikes
                            : 0,
                    });
                }
            }

            DateTime? fetchedAt = null;
            if (result.TryGetProperty("source_fetched_at", out var fetched)
                && fetched.ValueKind == JsonValueKind.String
                && DateTime.TryParse(fetched.GetString(), out var parsedFetched))
            {
                fetchedAt = DateTime.SpecifyKind(parsedFetched, DateTimeKind.Utc);
            }
            var hasMore = result.TryGetProperty("source_has_more", out var more) && more.ValueKind == JsonValueKind.True;
            var nextOffset = result.TryGetProperty("source_next_offset", out var next) && next.TryGetInt32(out var parsedNext)
                ? parsedNext
                : 0;
            return new CommentFetchResult(true, results, null, fetchedAt, hasMore, nextOffset);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Get comments failed.", ex);
            return new CommentFetchResult(false, results, "The comments response could not be read.");
        }
    }

    public async Task<bool> SyncSourceCommentsAsync(
        string site,
        string mangaId,
        PythonScraperService.SourceCommentPage page,
        bool replace,
        int offset,
        CancellationToken ct = default)
    {
        var (ok, token, _) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return false;
        try
        {
            var comments = page.Comments.Select(comment => new
            {
                key = comment.Key,
                parent_key = comment.ParentKey,
                author = comment.Author,
                text = comment.Text,
                likes = comment.Likes,
            }).ToArray();
            var body = new
            {
                token,
                operation = "SYNC_SOURCE_COMMENTS",
                site,
                manga_id = mangaId,
                replace,
                has_more = page.HasMore,
                offset,
                comments,
            };
            return await TryPostQueryAsync(body, "Sync source comments", ct).ConfigureAwait(false) is not null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Sync source comments failed.", ex);
            return false;
        }
    }

    public async Task<bool> DeleteCommentAsync(long commentId, CancellationToken ct = default)
    {
        var (success, _) = await DeleteCommentExAsync(commentId, ct).ConfigureAwait(false);
        return success;
    }

    public async Task<(bool Success, string? ErrorMessage)> DeleteCommentExAsync(long commentId, CancellationToken ct = default)
    {
        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return (false, "Session expired or invalid.");
        try
        {
            var body = new { token, operation = "DELETE_COMMENT", comment_id = commentId, user_id = userId };
            var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            if (!IsApiSuccess(result))
            {
                LogApiFailure("Delete comment", result);
                var errStr = result.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : "Could not delete comment.";
                return (false, errStr);
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Delete comment failed.", ex);
            return (false, ex.Message);
        }
    }


    public async Task MuteUserAsync(string userIdToMute, DateTime? mutedUntil, CancellationToken ct = default)
    {
        if (!await EnsureFreshTokenAsync(ct).ConfigureAwait(false) || !TryGetAdminSession(out var token)) return;
        try
        {
            var body = new { token, operation = "MUTE_USER", target_id = userIdToMute, permanent = !mutedUntil.HasValue, expiry = mutedUntil?.ToString("o") };
            await TryPostQueryAsync(body, "Mute user", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Mute user failed.", ex);
        }
    }

    public async Task<PublicUserProfile?> GetPublicProfileAsync(string targetUserId, CancellationToken ct = default)
    {
        if (App.IsTestMode)
        {

            return new PublicUserProfile
            {
                DisplayName = targetUserId.Length > 50 ? "LongTestUser" : targetUserId,
                CreatedAt = DateTime.UtcNow.AddDays(-100),
                IsAdmin = false,
                IsMuted = false,
                IsSupporter = false,
                IsBetaTester = false,
                IsVerified = false,
                IsVip = false,
                IsMember = true,
                TotalAppRuntimeSeconds = 98765,
                ChaptersReadCount = 99,
                CommentsCount = 12,
                IncludesPrivateDetails = true
            };
        }

        if (!IsConfigured) return null;
        if (TryGetCachedCurrentUserProfile(targetUserId, out var cachedProfile))
            return cachedProfile;
        var (ok, token, _) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return null;
        (long Generation, long SessionVersion)? currentUserFetch = null;
        lock (_authLock)
        {
            if (string.Equals(_currentUserId, targetUserId, StringComparison.Ordinal))
            {
                currentUserFetch = (++_currentUserProfileRequestGeneration, _sessionVersion);
            }
        }

        try
        {
            var body = new { token, operation = "GET_PROFILE", target_user_id = targetUserId };
            if (await TryPostQueryAsync(body, "Get profile", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return null;
            }
            if (!result.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
                return null;

            bool GetBoolLenient(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.True) return true;
                if (element.ValueKind == JsonValueKind.False) return false;
                if (element.ValueKind == JsonValueKind.Number) return element.GetInt32() != 0;
                if (element.ValueKind == JsonValueKind.String) return bool.TryParse(element.GetString(), out var b) && b;
                return false;
            }

            var profile = new PublicUserProfile
            {
                DisplayName = data.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "",
                IsAdmin = data.TryGetProperty("is_admin", out var ia) && GetBoolLenient(ia),
                IsMuted = data.TryGetProperty("is_muted", out var im) && GetBoolLenient(im),
                TotalAppRuntimeSeconds = data.TryGetProperty("total_app_runtime_seconds", out var rt) ? rt.GetInt64() : 0,
                ChaptersReadCount = data.TryGetProperty("chapters_read", out var cr) ? cr.GetInt32() : 0,
                CommentsCount = data.TryGetProperty("comments_count", out var cc) ? cc.GetInt32() : 0,
                CreatedAt = data.TryGetProperty("created_at", out var ca) && DateTime.TryParse(ca.GetString(), out var caDt) ? caDt : DateTime.MinValue,
                IsSupporter = data.TryGetProperty("is_supporter", out var isp) && GetBoolLenient(isp),
                IsBetaTester = data.TryGetProperty("is_beta_tester", out var ibt) && GetBoolLenient(ibt),
                IsVerified = data.TryGetProperty("is_verified", out var iv) && GetBoolLenient(iv),
                IsVip = data.TryGetProperty("is_vip", out var ivip) && GetBoolLenient(ivip),
                IsMember = data.TryGetProperty("is_member", out var imm) && GetBoolLenient(imm),
                IncludesPrivateDetails = data.TryGetProperty("chapters_read", out _),
            };
            if (currentUserFetch is { } fetch)
            {
                CacheCurrentUserProfile(targetUserId, profile, fetch.Generation, fetch.SessionVersion);
            }
            else
            {
                CacheCurrentUserProfile(targetUserId, profile);
            }
            return profile;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Get profile failed.", ex);
            return null;
        }
    }

    public async Task WarmCurrentUserProfileAsync(CancellationToken ct = default)
    {
        string? userId;
        long sessionVersion;
        lock (_authLock)
        {
            userId = _currentUserId;
            sessionVersion = _sessionVersion;
        }

        if (string.IsNullOrWhiteSpace(userId) || OfflineSessionPolicy.IsLocalOnlyMode)
            return;

        await GetPublicProfileAsync(userId, ct).ConfigureAwait(false);


        lock (_authLock)
        {
            if (!string.Equals(_currentUserId, userId, StringComparison.Ordinal)
                || _sessionVersion != sessionVersion)
            {
                _currentUserProfileCache = null;
                _currentUserProfileCacheUserId = null;
                _currentUserProfileCacheSessionVersion = 0;
                _currentUserProfileCacheExpiresUtc = DateTime.MinValue;
            }
        }
    }

    private bool TryGetCachedCurrentUserProfile(string targetUserId, out PublicUserProfile? profile)
    {
        lock (_authLock)
        {
            if (string.Equals(_currentUserId, targetUserId, StringComparison.Ordinal)
                && _currentUserProfileCache is not null
                && string.Equals(_currentUserProfileCacheUserId, targetUserId, StringComparison.Ordinal)
                && _currentUserProfileCacheSessionVersion == _sessionVersion
                && DateTime.UtcNow < _currentUserProfileCacheExpiresUtc)
            {
                profile = ClonePublicUserProfile(_currentUserProfileCache);
                return true;
            }
        }

        profile = null;
        return false;
    }

    private void CacheCurrentUserProfile(
        string targetUserId,
        PublicUserProfile profile,
        long? requestGeneration = null,
        long? requestSessionVersion = null)
    {
        lock (_authLock)
        {
            if (!string.Equals(_currentUserId, targetUserId, StringComparison.Ordinal))
                return;
            if (requestGeneration.HasValue
                && (requestGeneration.Value != _currentUserProfileRequestGeneration
                    || requestSessionVersion != _sessionVersion))
            {
                return;
            }

            _currentUserProfileCache = ClonePublicUserProfile(profile);
            _currentUserProfileCacheUserId = targetUserId;
            _currentUserProfileCacheSessionVersion = _sessionVersion;
            _currentUserProfileCacheExpiresUtc = DateTime.UtcNow + CurrentUserProfileCacheLifetime;
        }
    }

    private static PublicUserProfile ClonePublicUserProfile(PublicUserProfile source) => new()
    {
        DisplayName = source.DisplayName,
        IsAdmin = source.IsAdmin,
        IsMuted = source.IsMuted,
        TotalAppRuntimeSeconds = source.TotalAppRuntimeSeconds,
        ChaptersReadCount = source.ChaptersReadCount,
        CommentsCount = source.CommentsCount,
        CreatedAt = source.CreatedAt,
        IsSupporter = source.IsSupporter,
        IsBetaTester = source.IsBetaTester,
        IsVerified = source.IsVerified,
        IsVip = source.IsVip,
        IsMember = source.IsMember,
        IncludesPrivateDetails = source.IncludesPrivateDetails,
    };


    private bool IsUserStateRefreshCurrent(string? userId, long refreshGeneration)
    {
        lock (_authLock)
        {
            return string.Equals(_currentUserId, userId, StringComparison.Ordinal)
                && Volatile.Read(ref _userStateRefreshGeneration) == refreshGeneration;
        }
    }

    private long _lastUserStateRefreshTicksUtc;
    private long _userStateRefreshGeneration;
    private const int UserStateRefreshDebounceMs = 1500;

    public async Task RefreshCurrentUserStateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var refreshTicks = DateTime.UtcNow.Ticks;
        var debounceTicks = TimeSpan.FromMilliseconds(UserStateRefreshDebounceMs).Ticks;
        while (true)
        {
            var previousTicks = Volatile.Read(ref _lastUserStateRefreshTicksUtc);
            if (previousTicks > 0
                && refreshTicks >= previousTicks
                && refreshTicks - previousTicks < debounceTicks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastUserStateRefreshTicksUtc, refreshTicks, previousTicks) == previousTicks)
            {
                break;
            }
        }

        var (ok, token, userId) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return;
        var refreshGeneration = Interlocked.Increment(ref _userStateRefreshGeneration);
        try
        {
            var body = new { token, operation = "SELECT", table = "users", filters = new { id = userId } };
            if (await TryPostQueryAsync(body, "Refresh user state", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return;
            }
            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in data.EnumerateArray())
                {
                    TryGetBooleanProperty(row, "is_admin", out var isAdmin);
                    TryGetBooleanProperty(row, "is_muted", out var isMuted);
                    var mutedUntil = TryParseUtcDateTime(row, "muted_until");
                    TryGetBooleanProperty(row, "is_supporter", out var isSupporter);
                    TryGetBooleanProperty(row, "is_beta_tester", out var isBetaTester);
                    TryGetBooleanProperty(row, "is_verified", out var isVerified);
                    TryGetBooleanProperty(row, "is_vip", out var isVip);
                    var streakCurrent = 0;
                    var hasStreakCurrent = row.TryGetProperty("reading_streak_current", out var rsc)
                        && rsc.ValueKind == JsonValueKind.Number
                        && rsc.TryGetInt32(out streakCurrent);
                    var streakBest = 0;
                    var hasStreakBest = row.TryGetProperty("reading_streak_best", out var rsb)
                        && rsb.ValueKind == JsonValueKind.Number
                        && rsb.TryGetInt32(out streakBest);
                    var hasStreakLastDay = row.TryGetProperty("reading_streak_last_day", out var rsl);
                    var streakLastDay = hasStreakLastDay && rsl.ValueKind == JsonValueKind.String
                        ? rsl.GetString()
                        : null;
                    var warningCount = row.TryGetProperty("warning_count", out var wc)
                        && wc.ValueKind == JsonValueKind.Number
                        && wc.TryGetInt32(out var parsedWarningCount)
                        ? parsedWarningCount
                        : 0;
                    var lastWarningAt = TryParseUtcDateTime(row, "last_warning_at");
                    TryGetBooleanProperty(row, "comments_disabled", out var commentsDisabled);
                    var hasDisplayName = row.TryGetProperty("display_name", out var dn)
                        && dn.ValueKind is JsonValueKind.String or JsonValueKind.Null;
                    var displayName = hasDisplayName ? dn.GetString() : null;

                    lock (_authLock)
                    {
                        if (!string.Equals(_currentUserId, userId, StringComparison.Ordinal)
                            || Volatile.Read(ref _userStateRefreshGeneration) != refreshGeneration)
                            return;

                        _isAdmin = isAdmin;
                        _isMuted = isMuted;
                        _mutedUntil = mutedUntil;
                        _isPermanentlyMuted = isMuted && !mutedUntil.HasValue;
                        _isSupporter = isSupporter;
                        _isBetaTester = isBetaTester;
                        _isVerified = isVerified;
                        _isVip = isVip;
                        if (hasStreakCurrent)
                        {
                            _cloudReadingStreakCurrent = Math.Max(0, streakCurrent);
                            _cloudReadingStreakKnown = true;
                        }
                        if (hasStreakBest)
                        {
                            _cloudReadingStreakBest = Math.Max(0, streakBest);
                            _cloudReadingStreakKnown = true;
                        }
                        if (hasStreakLastDay)
                        {
                            _cloudReadingStreakLastDay = streakLastDay;
                        }

                        _warningCount = warningCount;
                        _lastWarningAt = lastWarningAt;
                        _commentsDisabled = commentsDisabled;

                        if (hasDisplayName)
                            _currentDisplayName = displayName;
                    }
                }
            }


            if (!IsUserStateRefreshCurrent(userId, refreshGeneration))
            {
                return;
            }

            try
            {
                var warnBody = new { token, operation = "SELECT", table = "user_warnings", filters = new { user_id = userId } };
                var warnResult = await PostAsync(FunctionUrl("query"), warnBody, ct).ConfigureAwait(false);
                if (IsApiSuccess(warnResult) && warnResult.TryGetProperty("data", out var warnData) && warnData.ValueKind == JsonValueKind.Array)
                {
                    var filterNow = DateTime.UtcNow;
                    var refreshedWarnings = new List<UserWarningRecord>();
                    foreach (var w in warnData.EnumerateArray())
                    {
                        if (w.TryGetProperty("expires_at", out var expProp))
                        {
                            var exp = TryParseUtcDateTimeFromString(expProp.GetString());
                            if (exp.HasValue && exp.Value > filterNow)
                            {
                                var issued = TryParseUtcDateTimeFromString(w.TryGetProperty("issued_at", out var ia) ? ia.GetString() : null) ?? filterNow;
                                var rsn = w.TryGetProperty("reason", out var rp) ? rp.GetString() : null;
                                refreshedWarnings.Add(new UserWarningRecord(issued, rsn, exp.Value));
                            }
                        }
                    }

                    lock (_authLock)
                    {
                        if (!string.Equals(_currentUserId, userId, StringComparison.Ordinal)
                            || Volatile.Read(ref _userStateRefreshGeneration) != refreshGeneration)
                        {
                            return;
                        }

                        _activeWarnings.Clear();
                        _activeWarnings.AddRange(refreshedWarnings);
                        _warningCount = _activeWarnings.Count;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("api.service", $"Could not refresh user warnings: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Refresh state failed.", ex);
        }
    }


    private static bool IsAllowedSupabaseHost(Uri uri)
    {
        var host = uri.Host;


        return string.Equals(host, SecretProtectionService.KnownSupabaseHost, StringComparison.OrdinalIgnoreCase);
    }

    private bool TryGetAdminSession(out string? token)
    {
        if (OfflineSessionPolicy.IsLocalOnlyMode)
        {
            token = null;
            return false;
        }

        lock (_authLock)
        {
            if (string.IsNullOrEmpty(_jwtToken) || DateTime.UtcNow >= _tokenExpiry || !_isAdmin)
            {
                token = null;
                return false;
            }

            token = _jwtToken;
            return true;
        }
    }

    private void ParseJwtUnsafe(string token)
    {
        _isAdmin = false;
        _isMuted = false;
        _isSupporter = false;
        _isBetaTester = false;
        _isVerified = false;
        _isVip = false;
        _cloudReadingStreakCurrent = 0;
        _cloudReadingStreakBest = 0;
        _cloudReadingStreakLastDay = null;
        _cloudReadingStreakKnown = false;
        _mutedUntil = null;
        _isPermanentlyMuted = false;

        _warningCount = 0;
        _lastWarningAt = null;
        _commentsDisabled = false;
        _tokenExpiry = DateTime.MinValue;

        var parts = token.Split('.');
        if (parts.Length != 3) return;
        try
        {
            var payload = parts[1];

            payload = payload.Replace('-', '+').Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
            }
            var decoded = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(decoded);
            var root = doc.RootElement;

            if (root.TryGetProperty("exp", out var exp))
                _tokenExpiry = UnixTimeStampToDateTime(exp.GetInt64());
            if (root.TryGetProperty("isAdmin", out var a))
                _isAdmin = a.GetBoolean();
            if (root.TryGetProperty("isMuted", out var m))
                _isMuted = m.GetBoolean();
            if (root.TryGetProperty("isSupporter", out var s))
                _isSupporter = s.GetBoolean();
            if (root.TryGetProperty("mutedUntil", out var mu) && mu.ValueKind != JsonValueKind.Null && DateTime.TryParse(mu.GetString(), out var muDt))
                _mutedUntil = muDt.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(muDt, DateTimeKind.Utc)
                    : muDt.ToUniversalTime();
            _isPermanentlyMuted = _isMuted && !_mutedUntil.HasValue;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("api.service", $"JWT claim parsing failed: {ex.Message}");
            _tokenExpiry = DateTime.UtcNow;
        }
    }

    private static DateTime? TryParseUtcDateTime(JsonElement row, string propertyName)
    {
        if (!row.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return TryParseUtcDateTimeFromString(value.GetString());
    }

    private static DateTime? TryParseUtcDateTimeFromString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        if (!DateTime.TryParse(
                value,
                null,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return null;
        }

        return parsed.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : parsed.ToUniversalTime();
    }


    private static async Task<JsonElement> PostAuthAsync(string url, object body, CancellationToken ct)
    {
        using var remoteCts = LocalOnlyModePolicy.CreateDatabaseRequestCancellationSource(ct);
        var remoteToken = remoteCts.Token;
        var uri = RequireHttpsEndpoint(url);
        var json = JsonSerializer.Serialize(body);


        var response = await SendWithRetryAsync(uri, json, allowRetry: false, ct: remoteToken);
        try
        {
            var responseText = await ReadResponseTextLimitedAsync(response.Content, remoteToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(responseText))
                throw new InvalidOperationException("Empty response from server.");

            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement.Clone();
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("Invalid response from server.");
            }

            if (!response.IsSuccessStatusCode)
            {
                if (root.TryGetProperty("success", out _))
                {
                    AppLogger.Info("api.service", $"Auth response {(int)response.StatusCode} with structured body.");
                    return root;
                }

                AppLogger.Warn("api.service", $"Auth request failed with status {(int)response.StatusCode}.");
                throw new InvalidOperationException("The server returned an error. Please try again.");
            }

            return root;
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task<JsonElement?> TryPostQueryAsync(object body, string failureOperation, CancellationToken ct)
    {
        var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
        if (IsApiSuccess(result))
        {
            return result;
        }

        LogApiFailure(failureOperation, result);
        return null;
    }

    private async Task<JsonElement> PostAsync(string url, object body, CancellationToken ct)
    {
        using var remoteCts = LocalOnlyModePolicy.CreateDatabaseRequestCancellationSource(ct);
        var remoteToken = remoteCts.Token;
        var uri = RequireHttpsEndpoint(url);
        var json = JsonSerializer.Serialize(body);

        var response = await SendWithRetryAsync(
            uri,
            json,
            allowRetry: IsRetrySafeQueryOperation(GetQueryOperation(json)),
            ct: remoteToken);
        try
        {
            var responseText = await ReadResponseTextLimitedAsync(response.Content, remoteToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                if (!string.IsNullOrWhiteSpace(responseText))
                {
                    try
                    {
                        using var errorDoc = JsonDocument.Parse(responseText);
                        var errorRoot = errorDoc.RootElement.Clone();
                        if (errorRoot.TryGetProperty("success", out _)
                            || errorRoot.TryGetProperty("error", out _))
                        {
                            AppLogger.Info("api.service", $"API response {(int)response.StatusCode} with structured body.");
                            ObserveServerSessionInvalidation(errorRoot);
                            return errorRoot;
                        }
                    }
                    catch (JsonException)
                    {

                    }
                }

                AppLogger.Warn("api.service", $"API request failed with status {(int)response.StatusCode}.");
                throw new InvalidOperationException("The server returned an error. Please try again.");
            }

            if (string.IsNullOrWhiteSpace(responseText))
                throw new InvalidOperationException("Empty response from server.");

            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement.Clone();
            ObserveServerSessionInvalidation(root);
            return root;
        }
        finally
        {
            response.Dispose();
        }
    }

    private static readonly Lazy<string> ClientVersionLazy = new(ResolveClientVersion);

    internal static string GetClientVersion() => ClientVersionLazy.Value;

    private static string ResolveClientVersion()
    {
        var assembly = typeof(SupabaseApiService).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Trim();
        }

        return assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private void ObserveServerSessionInvalidation(JsonElement response)
    {
        if (!response.TryGetProperty("code", out var codeProperty)
            || codeProperty.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var code = codeProperty.GetString();
        if (!string.Equals(code, "session_revoked", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(code, "account_disabled", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(code, "password_reset_required", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }


        Logout();
        try
        {
            SessionPersistenceService.Clear();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("api.service", $"Failed to clear persisted session after server revocation: {ex.Message}");
        }
    }


    private static async Task<HttpResponseMessage> SendWithRetryAsync(
        Uri uri,
        string jsonBody,
        bool allowRetry,
        CancellationToken ct)
    {
        const int maxRetryableAttempts = 3;
        var maxAttempts = allowRetry ? maxRetryableAttempts : 1;
        for (var attempt = 0; ; attempt++)
        {
            LocalOnlyModePolicy.ThrowIfDatabaseAccessDisabled();
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            try
            {


                var resp = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    ct).ConfigureAwait(false);

                ObserveRateLimitHeaders(resp);


                if (allowRetry && (int)resp.StatusCode >= 500 && attempt < maxAttempts - 1)
                {
                    resp.Dispose();
                    AppLogger.Warn("api.service", $"Server returned {(int)resp.StatusCode} on attempt {attempt + 1}/{maxAttempts}. Retrying...");
                    await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), ct).ConfigureAwait(false);
                    continue;
                }

                return resp;
            }
            catch (Exception ex) when (allowRetry && attempt < maxAttempts - 1 && IsTransientNetworkError(ex))
            {
                AppLogger.Warn("api.service", $"Transient network error on attempt {attempt + 1}/{maxAttempts}: {ex.GetType().Name}. Retrying...");
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }
    }

    private static void ObserveRateLimitHeaders(HttpResponseMessage response)
    {
        try
        {
            if ((int)response.StatusCode != 429)
            {
                return;
            }


            var now = DateTime.UtcNow;
            var until = now.AddSeconds(60);
            var retryAfter = response.Headers.RetryAfter;
            if (retryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
            {
                until = now + delta;
            }
            else if (retryAfter?.Date is DateTimeOffset date)
            {
                until = date.UtcDateTime;
            }

            if (until < now)
            {
                until = now;
            }

            var maxUntil = now + MaxRateLimitBackoff;
            if (until > maxUntil)
            {
                until = maxUntil;
            }

            var updated = until.ToBinary();
            long observed;
            do
            {
                observed = Interlocked.Read(ref _rateLimitedUntilUtcTicks);
                if (updated <= observed)
                {
                    break;
                }
            }
            while (Interlocked.CompareExchange(ref _rateLimitedUntilUtcTicks, updated, observed) != observed);
        }
        catch (Exception ex)
        {
            AppLogger.Debug("api.service", $"Rate-limit header observation failed: {ex.Message}");
        }
    }

    internal static TimeSpan GetRateLimitRetryDelay()
    {
        var ticks = Interlocked.Read(ref _rateLimitedUntilUtcTicks);
        if (ticks == 0)
        {
            return TimeSpan.Zero;
        }

        var remaining = DateTime.FromBinary(ticks) - DateTime.UtcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal static bool IsRetrySafeQueryOperation(string? operation) =>
        !string.IsNullOrWhiteSpace(operation)
        && RetrySafeQueryOperations.Contains(operation.Trim());

    private static string? GetQueryOperation(string jsonBody)
    {
        try
        {
            using var document = JsonDocument.Parse(jsonBody);
            return document.RootElement.TryGetProperty("operation", out var operation)
                   && operation.ValueKind == JsonValueKind.String
                ? operation.GetString()
                : null;
        }
        catch (JsonException)
        {


            return null;
        }
    }


    internal static async Task<string> ReadResponseTextLimitedAsync(HttpContent content, CancellationToken ct = default)
    {
        return await BoundedHttpContentReader.ReadUtf8Async(content, MaxApiResponseBytes, ct).ConfigureAwait(false);
    }

    private static Uri RequireHttpsEndpoint(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("API requests must use HTTPS.");
        }

        return uri;
    }

    private static bool IsDirectNetworkFailure(Exception ex) =>
        ex is HttpRequestException or SocketException or IOException;

    private static bool IsTransientNetworkError(Exception ex)
    {
        if (ex is OperationCanceledException)
            return false;

        var cur = ex;
        while (cur is not null)
        {
            if (cur is HttpRequestException
                or System.Net.Sockets.SocketException
                or IOException
                or TimeoutException
                or System.Net.Http.HttpProtocolException
                or System.Security.Authentication.AuthenticationException)
            {
                return true;
            }
            cur = cur.InnerException;
        }

        return false;
    }

    private static DateTime UnixTimeStampToDateTime(long unixTimeStamp)
    {
        return DateTimeOffset.FromUnixTimeSeconds(unixTimeStamp).UtcDateTime;
    }


    public class PublicUserProfile
    {
        public string DisplayName { get; set; } = "";
        public bool IsAdmin { get; set; }
        public bool IsMuted { get; set; }
        public long TotalAppRuntimeSeconds { get; set; }
        public int ChaptersReadCount { get; set; }
        public int CommentsCount { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsSupporter { get; set; }
        public bool IsBetaTester { get; set; }
        public bool IsVerified { get; set; }
        public bool IsVip { get; set; }
        public bool IsMember { get; set; }
        public bool IncludesPrivateDetails { get; set; }
    }


    internal sealed class SeriesComment
    {
        public long Id { get; set; }
        public long? ParentCommentId { get; set; }
        public string Text { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string DisplayName { get; set; } = "";
        public string UserId { get; set; } = "";
        public bool IsAdmin { get; set; }
        public bool IsSupporter { get; set; }
        public bool IsBetaTester { get; set; }
        public bool IsVerified { get; set; }
        public bool IsVip { get; set; }
        public bool IsMuted { get; set; }
        public DateTime? MutedUntil { get; set; }
        public bool IsMember { get; set; }


        public int LikeCount { get; set; }
        public int DislikeCount { get; set; }

        public string? UserVote { get; set; }
        public bool IsSourceComment { get; set; }
        public int SourceLikeCount { get; set; }
    }

    internal sealed record CommentFetchResult(
        bool Success,
        List<SeriesComment> Comments,
        string? ErrorMessage = null,
        DateTime? SourceFetchedAt = null,
        bool SourceHasMore = false,
        int SourceNextOffset = 0);

    private static string GetDisplayNameOrUsername(JsonElement row)
    {
        if (row.TryGetProperty("display_name", out var displayName)
            && displayName.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(displayName.GetString()))
        {
            return displayName.GetString()!;
        }

        return row.TryGetProperty("username", out var username)
            && username.ValueKind == JsonValueKind.String
            ? username.GetString() ?? ""
            : "";
    }

    private static bool TryGetJsonBoolean(JsonElement row, string propertyName) =>
        row.TryGetProperty(propertyName, out var value)
        && value.ValueKind == JsonValueKind.True;

    public sealed record CommentVoteResult(bool Success, string Action, string VoteType, string? ErrorMessage = null);

    public async Task<CommentVoteResult?> VoteCommentAsync(long commentId, string voteType, CancellationToken ct = default)
    {
        var (ok, token, _) = await TryGetFreshSessionContextAsync(ct).ConfigureAwait(false);
        if (!ok) return new CommentVoteResult(false, "", voteType, "Session expired.");
        try
        {
            var body = new { token, operation = "VOTE_COMMENT", comment_id = commentId, vote_type = voteType };
            var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            if (!IsApiSuccess(result))
            {
                var errStr = result.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
                    ? e.GetString() : "Unable to cast vote.";
                return new CommentVoteResult(false, "", voteType, errStr);
            }
            var action = result.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
            return new CommentVoteResult(true, action, voteType);
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Vote comment failed.", ex);
            return new CommentVoteResult(false, "", voteType, ex.Message);
        }
    }

    public sealed record CommentVoteData(int Likes, int Dislikes, string? UserVote);

    public async Task<Dictionary<long, CommentVoteData>> GetCommentVotesAsync(
        IReadOnlyList<long> commentIds, CancellationToken ct = default)
    {
        var results = new Dictionary<long, CommentVoteData>();
        if (!IsConfigured || commentIds.Count == 0) return results;
        var (token, _) = await TryGetOptionalFreshSessionAsync(ct).ConfigureAwait(false);
        try
        {
            var body = new { token, operation = "GET_COMMENT_VOTES", comment_ids = commentIds };
            var result = await PostAsync(FunctionUrl("query"), body, ct).ConfigureAwait(false);
            if (!IsApiSuccess(result)) return results;
            if (result.TryGetProperty("votes", out var votes) && votes.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in votes.EnumerateObject())
                {
                    if (!long.TryParse(prop.Name, out var cid)) continue;
                    var v = prop.Value;
                    var likes = v.TryGetProperty("likes", out var lk) ? lk.GetInt32() : 0;
                    var dislikes = v.TryGetProperty("dislikes", out var dl) ? dl.GetInt32() : 0;
                    var userVote = v.TryGetProperty("userVote", out var uv) && uv.ValueKind == JsonValueKind.String
                        ? uv.GetString() : null;
                    results[cid] = new CommentVoteData(likes, dislikes, userVote);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "Get comment votes failed.", ex);
        }
        return results;
    }

    public sealed record CommunityFeedItem
    {
        public string Site { get; init; } = "";
        public string MangaId { get; init; } = "";
        public string Title { get; init; } = "";
        public string ImageUrl { get; init; } = "";
        public long ReaderCount { get; init; }
        public long BookmarkCount { get; init; }
        public long Score { get; init; }
        public DateTime? LastActive { get; init; }
    }

    internal static IReadOnlyList<CommunityFeedItem> FilterCommunityFeedItemsForMode(
        IEnumerable<CommunityFeedItem> items,
        Nf10.Core.Models.AppMediaMode mediaMode,
        bool includeAdult)
    {
        var bestByKey = new Dictionary<string, CommunityFeedItem>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var item in items)
        {
            if (item is null
                || !TryNormalizeStoredContentSource(item.Site, out var normalizedSite)
                || string.IsNullOrWhiteSpace(item.MangaId)
                || !SiteNameHelper.SiteBelongsToMode(normalizedSite, mediaMode))
            {
                continue;
            }

            if (mediaMode != Nf10.Core.Models.AppMediaMode.LightNovel
                && !SiteNameHelper.IsBrowsableSite(normalizedSite, includeAdult))
            {
                continue;
            }

            var mangaId = item.MangaId.Trim();
            var key = $"{normalizedSite}|{mangaId}";
            var normalizedItem = string.Equals(item.Site, normalizedSite, StringComparison.Ordinal)
                && string.Equals(item.MangaId, mangaId, StringComparison.Ordinal)
                ? item
                : item with
                {
                    Site = normalizedSite,
                    MangaId = mangaId,
                    Title = !string.IsNullOrWhiteSpace(item.Title) ? item.Title.Trim() : mangaId,
                    ImageUrl = item.ImageUrl?.Trim() ?? string.Empty,
                };

            if (!bestByKey.TryGetValue(key, out var existing))
            {
                bestByKey[key] = normalizedItem;
                order.Add(key);
                continue;
            }

            // Merge duplicate rows from legacy case variants while keeping higher engagement metrics and metadata.
            bestByKey[key] = new CommunityFeedItem
            {
                Site = normalizedSite,
                MangaId = mangaId,
                Title = !string.IsNullOrWhiteSpace(existing.Title) && !string.Equals(existing.Title, mangaId, StringComparison.OrdinalIgnoreCase)
                    ? existing.Title
                    : normalizedItem.Title,
                ImageUrl = !string.IsNullOrWhiteSpace(existing.ImageUrl) ? existing.ImageUrl : normalizedItem.ImageUrl,
                ReaderCount = Math.Max(existing.ReaderCount, normalizedItem.ReaderCount),
                BookmarkCount = Math.Max(existing.BookmarkCount, normalizedItem.BookmarkCount),
                Score = Math.Max(existing.Score, normalizedItem.Score),
                LastActive = LaterTimestamp(existing.LastActive, normalizedItem.LastActive),
            };
        }

        return order.Select(key => bestByKey[key]).ToList();
    }

    // Nullable DateTime comparisons are false when either side is null, so a
    // direct >= would replace a real activity time with the missing one.
    private static DateTime? LaterTimestamp(DateTime? left, DateTime? right)
    {
        if (left is null)
        {
            return right;
        }

        if (right is null)
        {
            return left;
        }

        return left.Value >= right.Value ? left : right;
    }

    public Task<List<CommunityFeedItem>> GetCommunityFeedAsync(int limit = 60, int timeframeDays = 30, CancellationToken ct = default)
        => GetCommunityFeedAsync(limit, timeframeDays, UserPreferencesService.Instance.AppMediaMode, ct);

    public async Task<List<CommunityFeedItem>> GetCommunityFeedAsync(
        int limit,
        int timeframeDays,
        Nf10.Core.Models.AppMediaMode mediaMode,
        CancellationToken ct = default)
    {
        if (!IsConfigured) return [];
        limit = Math.Clamp(limit, 1, 100);
        timeframeDays = Math.Clamp(timeframeDays, 1, 365);
        try
        {
            TryGetSessionToken(out var token);
            var body = new
            {
                token,
                operation = "GET_COMMUNITY_FEED",
                timeframe_days = timeframeDays,
                limit = limit,
                media_mode = UserPreferencesService.FormatAppMediaMode(mediaMode),
            };

            if (await TryPostQueryAsync(body, "Get community feed", ct).ConfigureAwait(false) is not JsonElement result)
            {
                return [];
            }

            if (result.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                var raw = new List<CommunityFeedItem>();
                foreach (var row in data.EnumerateArray())
                {
                    var site = GetBoundedResponseText(row, "site", MaxCloudHistorySiteLength, required: true);
                    var mangaId = GetBoundedResponseText(row, "manga_id", MaxCloudHistoryMangaIdLength, required: true);
                    var title = GetBoundedResponseText(row, "title", MaxCloudBookmarkTitleLength);
                    var imageUrl = GetBoundedResponseText(row, "image_url", MaxCloudBookmarkImageUrlLength);
                    var readerCount = row.TryGetProperty("reader_count", out var rc) && rc.TryGetInt64(out var rcVal) ? rcVal : 0;
                    var bookmarkCount = row.TryGetProperty("bookmark_count", out var bc) && bc.TryGetInt64(out var bcVal) ? bcVal : 0;
                    var score = row.TryGetProperty("score", out var sc) && sc.TryGetInt64(out var scVal) ? scVal : 0;
                    DateTime? lastActive = null;
                    if (row.TryGetProperty("last_active", out var la) && la.ValueKind != JsonValueKind.Null && DateTime.TryParse(la.GetString(), out var laDt))
                    {
                        lastActive = laDt;
                    }

                    if (site is not null && mangaId is not null)
                    {
                        raw.Add(new CommunityFeedItem
                        {
                            Site = site,
                            MangaId = mangaId,
                            Title = !string.IsNullOrWhiteSpace(title) ? title : mangaId,
                            ImageUrl = imageUrl ?? "",
                            ReaderCount = readerCount,
                            BookmarkCount = bookmarkCount,
                            Score = score,
                            LastActive = lastActive,
                        });
                    }
                }

                return FilterCommunityFeedItemsForMode(
                        raw,
                        mediaMode,
                        UserPreferencesService.Instance.EnableAdultSources)
                    .Take(limit)
                    .ToList();
            }
            return [];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Error("api.service", "GetCommunityFeedAsync failed.", ex);
            return [];
        }
    }
}
