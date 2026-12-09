using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public static class VenvBootstrapService
{
    private const string VenvAssetName = "hidden-venv.zip";


    internal const long MaximumVenvArchiveBytes = 1L * 1024 * 1024 * 1024;
    private const long MaximumExtractedVenvBytes = 4L * 1024 * 1024 * 1024;
    private const int MaximumVenvArchiveEntries = 100_000;


    internal const long MinimumPythonExecutableBytes = 32 * 1024;


    private static readonly string[] AllowedVenvZipSha256 =
    [

        "0881357ec0d7c0c788e59459942ee2dd9e70dac7b6f7e6c27ad61879f5f81eef",

        "33ce0346ecc9dc608e46f6495b158ce9c84747f2b3cd6f3405884469c5d0a551",
        "fda96874d48802c8da2094cfbff69a4002a196125cc40bd9c023b0d7dc807420",
        "b43cfe71d7108adfddfafc120b40c08f111f0bd5b06899ed399cfc5712924eed",

        "a9f4f37e45ec83a6acdd29a122c3e0dd3ef70b17aa713600d1801261d8938b22",
        "000e252bb62424c8ecac9f999c12646ec1096ce4673abb5e249623e6f7442998",
        "8a2829851899156b6ac079c580943d21dd1cc78ed0c86c0f334083d36a75caa9",
        "7ab7b008daa267e0a79d99fe43bab693ee5ff801e88a1d912bcf8cee66a38773",
    ];

    private static readonly HttpClient _http = BuildHttpClient();


    private static readonly SemaphoreSlim BootstrapGate = new(1, 1);

    public static void Shutdown()
    {
        try { _http.Dispose(); } catch { }
    }

    public static bool VenvExists(string appRoot)
    {
        var pythonPath = ProjectPaths.ResolvePythonExecutable(appRoot);
        return IsUsablePythonExecutable(pythonPath);
    }

    internal static bool IsUsablePythonExecutable(string? pythonPath)
    {
        if (string.IsNullOrWhiteSpace(pythonPath))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(pythonPath);
            if (!info.Exists || info.Length < MinimumPythonExecutableBytes)
            {
                return false;
            }

            using var stream = new FileStream(
                info.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            Span<byte> dosHeader = stackalloc byte[64];
            if (stream.Read(dosHeader) != dosHeader.Length
                || dosHeader[0] != (byte)'M'
                || dosHeader[1] != (byte)'Z')
            {
                return false;
            }

            var peOffset = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(dosHeader[0x3C..0x40]);
            if (peOffset < dosHeader.Length || peOffset > stream.Length - 4)
            {
                return false;
            }

            stream.Position = peOffset;
            Span<byte> peSignature = stackalloc byte[4];
            return stream.Read(peSignature) == peSignature.Length
                && peSignature.SequenceEqual("PE\0\0"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }


    public static async Task<(bool Success, string? Error)> DownloadAndExtractAsync(
        string appRoot,
        Action<double, string>? onProgress = null,
        CancellationToken ct = default)
    {
        var entered = false;
        try
        {
            await BootstrapGate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;


            if (VenvExists(appRoot))
            {
                return (true, null);
            }

            return await DownloadAndExtractCoreAsync(onProgress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "Download canceled.");
        }
        finally
        {
            if (entered)
            {
                BootstrapGate.Release();
            }
        }
    }

    private static async Task<(bool Success, string? Error)> DownloadAndExtractCoreAsync(
        Action<double, string>? onProgress,
        CancellationToken ct)
    {
        var zipPath = Path.Combine(Path.GetTempPath(), $"hidden_venv_bootstrap_{Guid.NewGuid():N}.zip");
        var persistentRoot = Path.GetDirectoryName(ProjectPaths.PersistentVenvRoot())!;
        var useBundled = false;


        try
        {

            var bundledZip = Path.Combine(AppContext.BaseDirectory, VenvAssetName);
            useBundled = File.Exists(bundledZip);

            if (useBundled)
            {
                onProgress?.Invoke(5, "Preparing bundled Python runtime...");
                zipPath = bundledZip;

            }
            else
            {
                onProgress?.Invoke(2, "Locating Python runtime on GitHub...");
                var downloadUrl = await GetVenvAssetUrlAsync(ct);

                if (string.IsNullOrWhiteSpace(downloadUrl))
                    return (false, $"Could not find '{VenvAssetName}' in the latest GitHub release.");

                onProgress?.Invoke(5, "Downloading Python runtime (one-time setup, ~200 MB)...");
                await DownloadWithProgressAsync(downloadUrl, zipPath, onProgress, ct);
            }

            ValidateVenvArchiveLength(new FileInfo(zipPath).Length);

            onProgress?.Invoke(90, "Verifying Python runtime integrity...");
            var zipSha256 = await ComputeFileSha256HexAsync(zipPath, ct);
            var shaAllowed = IsAllowedVenvZipSha256(zipSha256);

            if (!shaAllowed)
            {
                AppLogger.Warn("venv.bootstrap", $"Rejected runtime archive SHA256: {zipSha256}");
                return (false, "Python runtime integrity check failed. Please reinstall the application.");
            }

            onProgress?.Invoke(92, "Extracting Python runtime...");
            Directory.CreateDirectory(persistentRoot);


            await Task.Run(
                () => ExtractSafelyToPersistent(
                    zipPath,
                    persistentRoot,
                    onProgress,
                    deleteSourceArchive: !useBundled,
                    ct),
                ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            onProgress?.Invoke(100, "Python runtime ready.");
            AppLogger.Info("venv.bootstrap", "venv extracted successfully.");
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            if (!useBundled)
                CleanupPartial(zipPath, persistentRoot);
            return (false, "Download canceled.");
        }
        catch (Exception ex)
        {
            AppLogger.Error("venv.bootstrap", "Failed to bootstrap venv.", ex);

            if (!useBundled)
                CleanupPartial(zipPath, persistentRoot);
            var msg = ex is HttpRequestException or IOException or InvalidDataException
                ? ex.Message
                : $"Unexpected error ({ex.GetType().Name}): {ex.Message}";
            return (false, msg);
        }
    }

    internal static void ExtractSafelyToPersistent(
        string zipPath,
        string parentDir,
        Action<double, string>? onProgress,
        bool deleteSourceArchive,
        CancellationToken ct = default)
    {
        var venvTarget = Path.Combine(parentDir, "venv");
        var venvBackup = venvTarget + "_backup";


        var preservedBackup = venvTarget + "_backup_previous_" + Guid.NewGuid().ToString("N");
        var tempExtract = Path.Combine(parentDir, $"venv_extract_tmp_{Guid.NewGuid():N}");
        var movedCurrentTarget = false;
        var installedReplacement = false;
        var movedPreviousBackupAside = false;

        ct.ThrowIfCancellationRequested();
        CleanupStaleExtractionDirectories(parentDir, ct);

        try
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(venvBackup))
            {
                Directory.Move(venvBackup, preservedBackup);
                movedPreviousBackupAside = true;
            }

            if (Directory.Exists(venvTarget))
            {
                Directory.Move(venvTarget, venvBackup);
                movedCurrentTarget = true;
            }

            onProgress?.Invoke(93, "Extracting Python runtime...");
            ExtractZipSafely(zipPath, tempExtract, ct);

            ct.ThrowIfCancellationRequested();
            var extractedVenv = ResolveExtractedVenvRoot(tempExtract);
            Directory.Move(extractedVenv, venvTarget);
            installedReplacement = true;

            ct.ThrowIfCancellationRequested();
            if (!IsUsableVenvDirectory(venvTarget))
            {
                throw new InvalidDataException("Extracted Python runtime is missing a usable python.exe.");
            }


            TryDeleteDirectory(venvBackup);
            TryDeleteDirectory(preservedBackup);
            TryDeleteDirectory(tempExtract);
            CleanupStaleVenvBackupDirectories(parentDir);
            if (deleteSourceArchive)
            {
                TryDeleteFile(zipPath);
            }
        }
        catch
        {
            if (installedReplacement && Directory.Exists(venvTarget))
                TryDeleteDirectory(venvTarget);
            if (Directory.Exists(tempExtract))
                TryDeleteDirectory(tempExtract);

            if (movedCurrentTarget || installedReplacement)
            {
                var backupCandidates = new List<string> { preservedBackup, venvBackup };
                backupCandidates.AddRange(EnumerateStaleVenvBackupDirectories(parentDir));
                RestoreBestVenvBackup(venvTarget, backupCandidates.ToArray());
            }
            else if (movedPreviousBackupAside && !Directory.Exists(venvBackup))
            {


                TryMoveDirectory(preservedBackup, venvBackup);
            }

            throw;
        }
    }

    private static void RestoreBestVenvBackup(string venvTarget, params string[] candidates)
    {


        foreach (var candidate in candidates)
        {
            if (IsUsableVenvDirectory(candidate) && TryMoveDirectory(candidate, venvTarget))
            {
                return;
            }
        }


        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate) && TryMoveDirectory(candidate, venvTarget))
            {
                return;
            }
        }
    }

    private static bool IsUsableVenvDirectory(string directory) =>
        IsUsablePythonExecutable(Path.Combine(directory, "python.exe"))
        || IsUsablePythonExecutable(Path.Combine(directory, "Scripts", "python.exe"));

    private static string ResolveExtractedVenvRoot(string tempExtract)
    {
        var dotVenv = Path.Combine(tempExtract, ".venv");
        if (Directory.Exists(dotVenv))
            return dotVenv;

        var venv = Path.Combine(tempExtract, "venv");
        if (Directory.Exists(venv))
            return venv;

        var directPython = Path.Combine(tempExtract, "python.exe");
        if (File.Exists(directPython))
            return tempExtract;

        var scriptsPython = Path.Combine(tempExtract, "Scripts", "python.exe");
        if (File.Exists(scriptsPython))
            return tempExtract;

        throw new InvalidDataException("Downloaded runtime archive does not contain a .venv or venv folder.");
    }

    private static void CleanupPartial(string zipPath, string? parentDir)
    {
        TryDeleteFile(zipPath);
        if (parentDir is not null)
            CleanupStaleExtractionDirectories(parentDir);
    }

    private static void CleanupStaleExtractionDirectories(
        string parentDir,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(parentDir))
            return;

        foreach (var dir in Directory.EnumerateDirectories(parentDir, "venv_extract_tmp*"))
        {
            ct.ThrowIfCancellationRequested();
            TryDeleteDirectory(dir);
        }
    }

    private static IEnumerable<string> EnumerateStaleVenvBackupDirectories(string parentDir)
    {
        if (!Directory.Exists(parentDir))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory.EnumerateDirectories(parentDir, "venv_backup_previous_*")
                .OrderByDescending(static path => Directory.GetLastWriteTimeUtc(path))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Array.Empty<string>();
        }
    }

    private static void CleanupStaleVenvBackupDirectories(string parentDir)
    {
        foreach (var directory in EnumerateStaleVenvBackupDirectories(parentDir))
        {
            TryDeleteDirectory(directory);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static bool TryMoveDirectory(string source, string destination)
    {
        try
        {
            if (Directory.Exists(source) && !Directory.Exists(destination))
            {
                Directory.Move(source, destination);
                return true;
            }
        }
        catch { }

        return false;
    }

    private static Task<string?> GetVenvAssetUrlAsync(CancellationToken ct)
    {

        var directUrl = "https://github.com/mar1ontop/hidden-desktop/releases/latest/download/hidden-venv.zip";
        return Task.FromResult(IsAllowedGithubAssetUrl(directUrl) ? directUrl : null);
    }

    private static bool IsAllowedGithubAssetUrl(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Scheme == Uri.UriSchemeHttps &&
               string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
               (uri.AbsolutePath.StartsWith("/mar1ontop/hidden-desktop/releases/download/", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.StartsWith("/mar1ontop/hidden-desktop/releases/latest/download/", StringComparison.OrdinalIgnoreCase));
    }

    private static void ExtractZipSafely(
        string zipPath,
        string destinationDirectory,
        CancellationToken ct)
    {
        var zipFullPath = Path.GetFullPath(zipPath);
        Directory.CreateDirectory(destinationDirectory);
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        if (!destinationRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            destinationRoot += Path.DirectorySeparatorChar;
        }

        using var archive = ZipFile.OpenRead(zipFullPath);
        var entryCount = 0;
        long extractedBytes = 0;
        var buffer = new byte[64 * 1024];
        string? lastCreatedDirectory = null;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (++entryCount > MaximumVenvArchiveEntries)
            {
                throw new InvalidDataException("Python runtime archive contains too many entries.");
            }

            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var entryPath = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.IsPathRooted(entryPath))
            {
                throw new InvalidDataException($"Unsafe zip entry path: {entry.FullName}");
            }

            var targetPath = Path.GetFullPath(Path.Combine(destinationRoot, entryPath));
            if (!targetPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Zip entry escapes destination directory: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                lastCreatedDirectory = targetPath;
                continue;
            }

            if (entry.Length < 0 || entry.Length > MaximumExtractedVenvBytes - extractedBytes)
            {
                throw new InvalidDataException("Python runtime archive exceeds the allowed extracted size.");
            }

            var entryDirectory = Path.GetDirectoryName(targetPath)!;
            if (!string.Equals(entryDirectory, lastCreatedDirectory, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(entryDirectory);
                lastCreatedDirectory = entryDirectory;
            }
            using var source = entry.Open();
            using var destination = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                extractedBytes += read;
                if (extractedBytes > MaximumExtractedVenvBytes)
                {
                    throw new InvalidDataException("Python runtime archive exceeds the allowed extracted size.");
                }

                destination.Write(buffer, 0, read);
            }
        }
    }

    private static async Task DownloadWithProgressAsync(
        string url, string destPath,
        Action<double, string>? onProgress,
        CancellationToken ct)
    {
        if (!IsAllowedGithubAssetUrl(url))
        {
            throw new InvalidOperationException("Refusing to download Python runtime from an untrusted URL.");
        }

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? -1;
        if (total > MaximumVenvArchiveBytes)
        {
            throw new InvalidDataException("Python runtime archive exceeds the allowed download size.");
        }

        await using var dest = File.Create(destPath);
        await using var src = await response.Content.ReadAsStreamAsync(ct);

        var buf = new byte[131072];
        long downloaded = 0;
        int read;

        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            if (downloaded > MaximumVenvArchiveBytes - read)
            {
                throw new InvalidDataException("Python runtime archive exceeds the allowed download size.");
            }

            await dest.WriteAsync(buf.AsMemory(0, read), ct);
            downloaded += read;

            if (total > 0)
            {
                var pct = 5 + (downloaded / (double)total) * 85;
                var mb = downloaded / 1_048_576.0;
                var totalMb = total / 1_048_576.0;
                onProgress?.Invoke(pct, $"Downloading... {mb:0.0} / {totalMb:0.0} MB");
            }
        }

        ValidateVenvArchiveLength(downloaded);
    }

    internal static void ValidateVenvArchiveLength(long length)
    {
        if (length <= 0 || length > MaximumVenvArchiveBytes)
        {
            throw new InvalidDataException("Python runtime archive has an invalid size.");
        }
    }

    private static HttpClient BuildHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HiddenApp/1.0");
        client.Timeout = TimeSpan.FromMinutes(15);
        return client;
    }

    private static bool IsAllowedVenvZipSha256(string? sha256Hex)
    {
        if (string.IsNullOrWhiteSpace(sha256Hex))
        {
            return false;
        }

        return Array.Exists(
            AllowedVenvZipSha256,
            allowed => string.Equals(allowed, sha256Hex, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
