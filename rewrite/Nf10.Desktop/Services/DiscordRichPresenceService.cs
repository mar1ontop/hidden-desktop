using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;

public sealed class DiscordRichPresenceService : IDisposable
{
    private static string DefaultClientId => SecretProtectionService.DefaultDiscordClientId;
    private static readonly Lazy<DiscordRichPresenceService> _instance = new(() => new DiscordRichPresenceService());

    private readonly object _gate = new();
    private Process? _pythonProcess;
    private StreamWriter? _writer;
    private string _activeClientId = string.Empty;
    private bool _initialized;

    public static DiscordRichPresenceService Instance => _instance.Value;

    private DiscordRichPresenceService()
    {
    }

    public void Initialize()
    {
        lock (_gate)
        {
            EnsureInitializedUnsafe();
        }
    }

    public void PublishIdlePresence()
    {
        Publish(new Dictionary<string, object?> { ["cmd"] = "idle" });
    }

    public void PublishReadingPresence(string title, string chapterName, string source, string? coverImageUrl)
    {
        Publish(new Dictionary<string, object?>
        {
            ["cmd"] = "reading",
            ["media"] = "manga",
            ["title"] = Truncate(title, 128),
            ["chapter"] = Truncate(chapterName, 96),
            ["source"] = Truncate(source, 64),
            ["cover"] = BuildCoverAssetKey(coverImageUrl)
        });
    }


    public void PublishWatchingPresence(string title, string episodeName, string source, string? coverImageUrl)
    {
        Publish(new Dictionary<string, object?>
        {
            ["cmd"] = "watching",
            ["media"] = "anime",
            ["isAnime"] = true,
            ["title"] = Truncate(title, 128),
            ["episode"] = Truncate(episodeName, 96),
            ["source"] = Truncate(source, 64),
            ["cover"] = BuildCoverAssetKey(coverImageUrl)
        });
    }

    public void PublishSeriesPresence(
        string title,
        string source,
        int chapterCount,
        string? coverImageUrl,
        bool isAnime = false)
    {
        Publish(new Dictionary<string, object?>
        {
            ["cmd"] = "series",
            ["media"] = isAnime ? "anime" : "manga",
            ["isAnime"] = isAnime,
            ["title"] = Truncate(title, 128),
            ["source"] = Truncate(source, 64),
            ["chapterCount"] = Math.Max(0, chapterCount),
            ["cover"] = BuildCoverAssetKey(coverImageUrl)
        });
    }

    private void Publish(Dictionary<string, object?> payload)
    {
        lock (_gate)
        {
            if (!EnsureInitializedUnsafe())
            {
                return;
            }

            try
            {
                SendPayloadUnsafe(payload);
            }
            catch
            {

            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            DisposeUnsafe();
        }
    }

    private void SendPayloadUnsafe(object payload)
    {
        if (_writer == null) 
        {
            AppLogger.Debug("discord.rpc", "Writer is null, cannot send payload");
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(payload);
#if DEBUG
            AppLogger.Debug("discord.rpc", $"Sending: {json}");
#endif
            _writer.WriteLine(json);
            _writer.Flush();
        }
        catch (Exception ex)
        {
            AppLogger.Error("discord.rpc", "Error sending payload.", ex);
        }
    }

    private bool EnsureInitializedUnsafe()
    {
        if (!IsEnabledByPreference())
        {
            DisposeUnsafe();
            return false;
        }

        var clientId = ResolveClientId();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return false;
        }

        if (_initialized
            && _pythonProcess is not null
            && !_pythonProcess.HasExited
            && string.Equals(_activeClientId, clientId, StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            DisposeUnsafe();

            var root = ProjectPaths.ResolveRepoRoot();
            var bridgeScriptPath = Path.Combine(root, "backend", "discord_rpc_bridge.py");
            if (!File.Exists(bridgeScriptPath))
            {
                return false;
            }

            var executable = ProjectPaths.ResolvePythonExecutable(root);
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            {
                return false;
            }

            _pythonProcess = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
                EnableRaisingEvents = true,
            };


            PythonProcessEnvironment.Apply(_pythonProcess.StartInfo, executable);
            _pythonProcess.StartInfo.ArgumentList.Add(bridgeScriptPath);
            _pythonProcess.StartInfo.Environment["NF10_DISCORD_CLIENT_ID"] = clientId;

            _pythonProcess.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data))
                {
                    AppLogger.Debug("discord.rpc", $"[stderr] {AppLogger.Redact(args.Data)}");
                }
            };


            _pythonProcess.OutputDataReceived += (_, _) =>
            {
            };

            _pythonProcess.Start();
            PythonProcessEnvironment.TrackProcess(_pythonProcess);
            _pythonProcess.BeginErrorReadLine();
            _pythonProcess.BeginOutputReadLine();
            _writer = _pythonProcess.StandardInput;

            _initialized = true;
            _activeClientId = clientId;
        }
        catch
        {
            _initialized = false;
            _activeClientId = string.Empty;
            try { if (_pythonProcess is not null && !_pythonProcess.HasExited) _pythonProcess.Kill(entireProcessTree: true); } catch { }
            try { _pythonProcess?.Dispose(); } catch { }
            _pythonProcess = null;
            _writer = null;
        }

        return _initialized;
    }

    private static bool IsEnabledByPreference()
    {
        try
        {
            return UserPreferencesService.Instance.EnableDiscordRichPresence;
        }
        catch
        {
            return false;
        }
    }

    private void DisposeUnsafe()
    {
        try
        {
            if (_writer != null)
            {
                SendPayloadUnsafe(new Dictionary<string, object?> { ["cmd"] = "exit" });
                _writer.Flush();
                _writer.Close();
                _writer.Dispose();
            }
        }
        catch { }

        var processToClean = _pythonProcess;
        _pythonProcess = null;
        _writer = null;
        _initialized = false;
        _activeClientId = string.Empty;

        if (processToClean != null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (!processToClean.HasExited)
                    {
                        if (!processToClean.WaitForExit(250))
                        {
                            processToClean.Kill(entireProcessTree: true);
                        }
                    }
                }
                catch { }
                finally
                {
                    try { processToClean.Dispose(); } catch { }
                }
            });
        }
    }

    private static string ResolveClientId()
    {
        try
        {
            var userClientId = UserPreferencesService.Instance.DiscordClientId;
            if (!string.IsNullOrWhiteSpace(userClientId))
                return userClientId;
        }
        catch { }
        return DefaultClientId;
    }

    private static string? BuildCoverAssetKey(string? coverImageUrl)
    {
        if (string.IsNullOrWhiteSpace(coverImageUrl))
        {
            return null;
        }

        var trimmed = coverImageUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }


        var encoded = Uri.EscapeDataString(trimmed);
        var proxied = $"https://wsrv.nl/?url={encoded}&w=480&output=webp";
        if (proxied.Length <= 2048)
        {
            return proxied;
        }


        return null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        return trimmed[..Math.Max(0, maxLength - 3)] + "...";
    }
}
