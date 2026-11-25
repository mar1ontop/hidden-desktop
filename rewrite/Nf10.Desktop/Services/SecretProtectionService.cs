using System;
using System.IO;
using System.Text.Json;

namespace Nf10.Desktop.Services;


internal static class SecretProtectionService
{
    internal const string KnownSupabaseHost = "ufjvxqxofwlugmwbpojb.supabase.co";

    private const int MaxSecretsFileBytes = 8 * 1024;
    private const int MinSupabaseAnonKeyLength = 20;
    private const string DiscordClientIdEnvVar = "NF10_DISCORD_CLIENT_ID";
    private const string SupabaseUrlEnvVar = "NF10_SUPABASE_URL";
    private const string SupabaseAnonKeyEnvVar = "NF10_SUPABASE_ANON_KEY";

    private static readonly object _loadGate = new();
    private static volatile bool _loaded;
    private static string? _discordClientId;
    private static string? _supabaseUrl;
    private static string? _supabaseAnonKey;


    private const string DefaultDiscordClientIdValue = "1489808092425359360";

    public static string DefaultDiscordClientId
    {
        get
        {
            EnsureLoaded();
            return _discordClientId ?? DefaultDiscordClientIdValue;
        }
    }


    public static string? SupabaseUrl
    {
        get { EnsureLoaded(); return _supabaseUrl; }
    }


    public static string? SupabaseAnonKey
    {
        get { EnsureLoaded(); return _supabaseAnonKey; }
    }

    internal static bool TryNormalizeSupabaseUrl(string? candidate, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (!Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !IsAllowedSupabaseHost(uri))
        {
            return false;
        }

        normalized = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        lock (_loadGate)
        {
            if (_loaded)
            {
                return;
            }

            TryLoadFromEnvironment();
            TryLoadFromLocalFile();
            _loaded = true;
        }
    }

    private static void TryLoadFromEnvironment()
    {
        try
        {
            ApplyDiscordClientId(Environment.GetEnvironmentVariable(DiscordClientIdEnvVar), DiscordClientIdEnvVar);
            ApplySupabaseUrl(Environment.GetEnvironmentVariable(SupabaseUrlEnvVar), SupabaseUrlEnvVar);
            ApplySupabaseAnonKey(Environment.GetEnvironmentVariable(SupabaseAnonKeyEnvVar), SupabaseAnonKeyEnvVar, warnWhenInvalid: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("secrets", $"Could not load secrets from environment: {ex.GetType().Name}");
        }
    }

    private static void ApplyDiscordClientId(string? candidate, string sourceName)
    {
        if (_discordClientId is not null)
        {
            return;
        }

        var id = candidate?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            return;
        }

        if (IsValidDiscordSnowflake(id))
        {
            _discordClientId = id;
        }
        else
        {
            AppLogger.Warn("secrets", $"Ignored {sourceName} (must be a 17-20 digit numeric snowflake).");
        }
    }

    private static void ApplySupabaseUrl(string? candidate, string sourceName)
    {
        if (_supabaseUrl is not null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        if (TryNormalizeSupabaseUrl(candidate, out var normalized))
        {
            _supabaseUrl = normalized;
        }
        else
        {
            AppLogger.Warn("secrets", $"Ignored {sourceName} (must be a valid HTTPS Supabase endpoint).");
        }
    }

    private static void ApplySupabaseAnonKey(string? candidate, string sourceName, bool warnWhenInvalid)
    {
        if (_supabaseAnonKey is not null)
        {
            return;
        }

        var key = candidate?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        if (key.Length > MinSupabaseAnonKeyLength)
        {
            _supabaseAnonKey = key;
            return;
        }

        if (warnWhenInvalid)
        {
            AppLogger.Warn("secrets", $"Ignored {sourceName} (must be longer than {MinSupabaseAnonKeyLength} characters).");
        }
    }

    private static void TryLoadFromLocalFile()
    {
        try
        {
            var repoRoot = ProjectPaths.ResolveRepoRoot();
            var path = ProjectPaths.SecretsLocalPath(repoRoot);
            if (!File.Exists(path))
            {
                return;
            }

            var fileInfo = new FileInfo(path);
            if (fileInfo.Length > MaxSecretsFileBytes)
            {
                AppLogger.Warn("secrets", $"secrets.local.json exceeds maximum size ({MaxSecretsFileBytes} bytes).");
                return;
            }

            if (!BoundedFileReader.TryReadUtf8Text(path, MaxSecretsFileBytes, out var json))
            {
                return;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (TryReadStringProperty(root, "discord_client_id", out var discordId))
            {
                ApplyDiscordClientId(discordId, "discord_client_id");
            }

            if (TryReadStringProperty(root, "supabase_url", out var supabaseUrl))
            {
                ApplySupabaseUrl(supabaseUrl, "supabase_url");
            }

            if (TryReadStringProperty(root, "supabase_anon_key", out var anonKey))
            {
                ApplySupabaseAnonKey(anonKey, "supabase_anon_key", warnWhenInvalid: false);
            }
            if (root.TryGetProperty("supabase_service_key", out _))
            {
                AppLogger.Warn("secrets", "supabase_service_key found in secrets.local.json — this is insecure and ignored. Set SUPABASE_SERVICE_ROLE_KEY only via Supabase Edge Function secrets / dashboard.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("secrets", $"Could not load secrets.local.json: {ex.GetType().Name}");
        }
    }

    private static bool TryReadStringProperty(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = prop.GetString()?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool IsAllowedSupabaseHost(Uri uri)
    {


        return string.Equals(uri.Host, KnownSupabaseHost, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidDiscordSnowflake(string id)
    {
        if (id.Length is < 17 or > 20)
        {
            return false;
        }

        foreach (var ch in id)
        {
            if (!char.IsDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
