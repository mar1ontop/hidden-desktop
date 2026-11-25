using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Nf10.Desktop.Services;

public static class ReleaseUpdateService
{
    private const int MaxManifestBytes = 256 * 1024;
    private const int MaxUpdateConfigBytes = 256 * 1024;
    private const string AllowedRepoPathPrefix = "/mar1ontop/hidden-releases/";
    private static readonly HttpClient HttpClient = BuildHttpClient();


    internal static HttpCompletionOption ManifestResponseCompletionOption => HttpCompletionOption.ResponseHeadersRead;

    public static void Shutdown()
    {
        try { HttpClient.Dispose(); } catch { }
    }

    public sealed class UpdateCheckResult
    {
        public bool IsConfigured { get; init; }
        public bool IsUpdateAvailable { get; init; }
        public bool IsMandatory { get; init; }
        public string CurrentVersion { get; init; } = string.Empty;
        public string LatestVersion { get; init; } = string.Empty;
        public string DownloadUrl { get; init; } = string.Empty;
        public string ReleaseNotesUrl { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        var currentVersion = GetCurrentVersion();
        var config = LoadUpdateConfig();
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.ManifestUrl))
        {
            return new UpdateCheckResult
            {
                IsConfigured = false,
                IsUpdateAvailable = false,
                CurrentVersion = currentVersion.ToString(),
                Message = "Update checks are not configured.",
            };
        }

        if (!IsAllowedUpdateManifestUrl(config.ManifestUrl))
        {
            return new UpdateCheckResult
            {
                IsConfigured = true,
                IsUpdateAvailable = false,
                CurrentVersion = currentVersion.ToString(),
                Message = "Update manifest URL is not from an allowed source.",
            };
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));

            using var request = new HttpRequestMessage(HttpMethod.Get, config.ManifestUrl);
            using var response = await HttpClient.SendAsync(
                request,
                ManifestResponseCompletionOption,
                timeoutCts.Token);
            response.EnsureSuccessStatusCode();

            var payload = await ReadContentWithLimitAsync(response.Content, MaxManifestBytes, timeoutCts.Token);
            if (payload is null)
            {
                return new UpdateCheckResult
                {
                    IsConfigured = true,
                    IsUpdateAvailable = false,
                    CurrentVersion = currentVersion.ToString(),
                    Message = "Update manifest exceeded the size limit.",
                };
            }


            payload = payload.TrimStart('\uFEFF');
            using var doc = JsonDocument.Parse(payload);

            var root = doc.RootElement;
            var latestVersionText = ReadString(root, "latestVersion", "latest_version", "version");
            if (string.IsNullOrWhiteSpace(latestVersionText) ||
                !Version.TryParse(latestVersionText, out var latestVersion))
            {
                return new UpdateCheckResult
                {
                    IsConfigured = true,
                    IsUpdateAvailable = false,
                    CurrentVersion = currentVersion.ToString(),
                    Message = "Update manifest did not contain a valid latest version.",
                };
            }

            var manifestChannel = ReadString(root, "channel");
            if (!string.IsNullOrWhiteSpace(config.Channel) &&
                !string.IsNullOrWhiteSpace(manifestChannel) &&
                !string.Equals(config.Channel, manifestChannel, StringComparison.OrdinalIgnoreCase))
            {
                return new UpdateCheckResult
                {
                    IsConfigured = true,
                    IsUpdateAvailable = false,
                    CurrentVersion = currentVersion.ToString(),
                    LatestVersion = latestVersion.ToString(),
                    Message = "Update manifest channel does not match configured channel.",
                };
            }

            var downloadUrl = ReadString(root, "downloadUrl", "download_url", "installerUrl", "installer_url");
            if (!string.IsNullOrWhiteSpace(downloadUrl) && !IsAllowedUpdateDownloadUrl(downloadUrl))
            {
                downloadUrl = string.Empty;
            }

            var releaseNotesUrl = ReadString(root, "releaseNotesUrl", "release_notes_url", "notesUrl", "notes_url");
            if (!string.IsNullOrWhiteSpace(releaseNotesUrl) && !IsAllowedUpdateManifestUrl(releaseNotesUrl))
            {
                releaseNotesUrl = string.Empty;
            }
            var isMandatory = ReadBool(root, "mandatory", "required");

            var currentComparable = ToComparableVersion(currentVersion);
            var latestComparable = ToComparableVersion(latestVersion);
            var isUpdateAvailable = latestComparable > currentComparable && !string.IsNullOrWhiteSpace(downloadUrl);

            return new UpdateCheckResult
            {
                IsConfigured = true,
                IsUpdateAvailable = isUpdateAvailable,
                IsMandatory = isMandatory && isUpdateAvailable,
                CurrentVersion = currentVersion.ToString(),
                LatestVersion = latestVersion.ToString(),
                DownloadUrl = downloadUrl,
                ReleaseNotesUrl = releaseNotesUrl,
                Message = isUpdateAvailable
                    ? $"Update {latestVersion} is available."
                    : "No newer update is available.",
            };
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult
            {
                IsConfigured = true,
                IsUpdateAvailable = false,
                CurrentVersion = currentVersion.ToString(),
                Message = "Update check timed out or was canceled.",
            };
        }
        catch (Exception ex)
        {
            AppLogger.Error("update", "Update check failed.", ex);
            return new UpdateCheckResult
            {
                IsConfigured = true,
                IsUpdateAvailable = false,
                CurrentVersion = currentVersion.ToString(),
                Message = "Update check failed.",
            };
        }
    }

    public static bool TryOpenDownloadUrl(string downloadUrl)
    {
        if (!IsAllowedUpdateDownloadUrl(downloadUrl))
        {
            AppLogger.Warn("update", "Refusing to open untrusted update download URL.");
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = downloadUrl,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateHttpsUri(string? url, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsAllowedUpdateManifestUrl(string? url)
    {
        if (!TryCreateHttpsUri(url, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return uri.AbsolutePath.StartsWith(AllowedRepoPathPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedUpdateDownloadUrl(string? url)
    {
        if (!TryCreateHttpsUri(url, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
               uri.AbsolutePath.StartsWith(
                   "/mar1ontop/hidden-releases/releases/download/",
                   StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<string?> ReadContentWithLimitAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            return await BoundedHttpContentReader.ReadUtf8Async(content, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static Version GetCurrentVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return ToComparableVersion(version ?? new Version(1, 0, 0, 0));
    }

    private static Version ToComparableVersion(Version version)
    {
        return new Version(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));
    }

    private static UpdateConfig LoadUpdateConfig()
    {
        try
        {
            var root = ProjectPaths.ResolveRepoRoot();
            ProjectPaths.EnsureDataLayout(root);
            var path = ProjectPaths.ConfigPath(root);
            if (!File.Exists(path))
            {
                return new UpdateConfig();
            }

            if (!BoundedFileReader.TryReadUtf8Text(path, MaxUpdateConfigBytes, out var json))
            {
                return new UpdateConfig();
            }
            using var doc = JsonDocument.Parse(json);
            var node = doc.RootElement;

            return new UpdateConfig
            {
                Enabled = ReadBool(node, "update_check_enabled", "updateCheckEnabled"),
                ManifestUrl = ReadString(node, "update_manifest_url", "updateManifestUrl"),
                Channel = ReadString(node, "update_channel", "updateChannel"),
                TimeoutSeconds = ClampTimeoutSeconds(ReadInt(node, "update_check_timeout_seconds", "updateCheckTimeoutSeconds")),
            };
        }
        catch
        {
            return new UpdateConfig();
        }
    }

    private static int ClampTimeoutSeconds(int? timeoutSeconds)
    {
        if (!timeoutSeconds.HasValue)
        {
            return 4;
        }

        return Math.Clamp(timeoutSeconds.Value, 2, 20);
    }

    private static string ReadString(JsonElement node, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!node.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = value.GetString()?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return string.Empty;
    }

    private static bool ReadBool(JsonElement node, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!node.TryGetProperty(key, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (value.ValueKind == JsonValueKind.False)
            {
                return false;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (bool.TryParse(text, out var parsed))
                {
                    return parsed;
                }
            }
        }

        return false;
    }

    private static int? ReadInt(JsonElement node, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!node.TryGetProperty(key, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static HttpClient BuildHttpClient()
    {
        var client = new HttpClient(
            new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                AllowAutoRedirect = false,
            },
            disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("HiddenDesktopUpdater/1.0");
        return client;
    }

    private sealed class UpdateConfig
    {
        public bool Enabled { get; init; }
        public string ManifestUrl { get; init; } = string.Empty;
        public string Channel { get; init; } = "stable";
        public int TimeoutSeconds { get; init; } = 4;
    }
}
