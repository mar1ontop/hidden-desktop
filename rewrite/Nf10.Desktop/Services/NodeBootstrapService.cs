using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;

namespace Nf10.Desktop.Services;

public static class NodeBootstrapService
{
    private const string DownloadUrl = "https://nodejs.org/dist/v20.18.1/win-x64/node.exe";


    private const string ExpectedNodeSha256Hex = "06c1dec1b428927d6ff01c8f5882f119ec13b61ac77483760aa7fba215c72cf5";
    private const long MinimumNodeExecutableBytes = 5_000_000;
    internal const long MaximumNodeDownloadBytes = 100L * 1024 * 1024;
    private static readonly byte[] ExpectedNodeSha256 = Convert.FromHexString(ExpectedNodeSha256Hex);
    private static readonly SemaphoreSlim BootstrapGate = new(1, 1);

    private static string PersistentNodeExecutablePath => Path.Combine(
        AppDataPaths.LocalApplicationData,
        "NF10",
        "node",
        "node.exe");

    public static string GetNodeExecutablePath()
    {


        return GetPinnedNodeCandidatePaths().FirstOrDefault(IsPinnedNodeExecutable)
               ?? PersistentNodeExecutablePath;
    }

    public static bool IsNodeAvailable()
    {
        foreach (var candidate in GetPinnedNodeCandidatePaths())
        {
            if (IsPinnedNodeExecutable(candidate))
            {
                return true;
            }
        }

        return false;
    }


    public static async Task<bool> IsNodeAvailableAsync(CancellationToken ct = default)
    {
        foreach (var candidate in GetPinnedNodeCandidatePaths())
        {
            if (await IsPinnedNodeExecutableAsync(candidate, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> GetPinnedNodeCandidatePaths()
    {
        var baseDir = AppContext.BaseDirectory;
        return BuildPinnedNodeCandidatePaths(baseDir, PersistentNodeExecutablePath);
    }


    internal static IReadOnlyList<string> BuildPinnedNodeCandidatePaths(
        string baseDir,
        string persistentNodeExecutablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(persistentNodeExecutablePath);
        return new[]
        {
            Path.Combine(baseDir, "backend", "consumet", "node.exe"),
            Path.Combine(baseDir, "tools", "node", "node.exe"),
            Path.Combine(baseDir, "node.exe"),
            persistentNodeExecutablePath,
        };
    }

    private static bool IsPinnedNodeExecutable(string candidate)
    {
        try
        {
            using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < MinimumNodeExecutableBytes || stream.Length > MaximumNodeDownloadBytes)
            {
                return false;
            }

            var hash = SHA256.HashData(stream);
            return hash.Length == ExpectedNodeSha256.Length &&
                   CryptographicOperations.FixedTimeEquals(hash, ExpectedNodeSha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task<bool> IsPinnedNodeExecutableAsync(string candidate, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(
                candidate,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length < MinimumNodeExecutableBytes || stream.Length > MaximumNodeDownloadBytes)
            {
                return false;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
            }

            var hash = hasher.GetHashAndReset();
            return hash.Length == ExpectedNodeSha256.Length &&
                   CryptographicOperations.FixedTimeEquals(hash, ExpectedNodeSha256);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public static async Task<(bool Success, string? Error)> EnsureNodeAvailableAsync(
        Action<double, string>? onProgress = null,
        CancellationToken ct = default,
        bool availabilityAlreadyChecked = false)
    {
        await BootstrapGate.WaitAsync(ct).ConfigureAwait(false);
        var targetExe = PersistentNodeExecutablePath;
        var targetDir = Path.GetDirectoryName(targetExe)!;
        var tempExe = Path.Combine(targetDir, $"node_{Guid.NewGuid():N}.tmp");

        try
        {


            if (!availabilityAlreadyChecked
                && await IsNodeAvailableAsync(ct).ConfigureAwait(false))
            {
                return (true, null);
            }

            Directory.CreateDirectory(targetDir);
            AppLogger.Info("node.bootstrap", "Node.js missing on user system. Downloading portable node.exe...");
            onProgress?.Invoke(15, "Downloading Node.js runtime...");

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler);
            client.Timeout = TimeSpan.FromMinutes(3);
            await DownloadAndVerifyNodeExecutableAsync(client, DownloadUrl, tempExe, ct).ConfigureAwait(false);

            onProgress?.Invoke(85, "Installing Node.js runtime...");
            File.Move(tempExe, targetExe, overwrite: true);
            AppLogger.Info("node.bootstrap", $"Node.exe downloaded successfully to {targetExe}");
            onProgress?.Invoke(100, "Node.js runtime ready");
            return (true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Error("node.bootstrap", "Failed to download portable node.exe", ex);
            return (false, DescribeBootstrapFailure(ex));
        }
        finally
        {


            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }

            BootstrapGate.Release();
        }
    }

    internal static string DescribeBootstrapFailure(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex switch
        {
            UnauthorizedAccessException =>
                "Windows denied access to Hidden's local runtime folder. Check your profile-folder permissions and try again.",
            HttpRequestException =>
                "Node.js could not be downloaded. Check your internet connection or firewall and try again.",
            InvalidDataException =>
                "The downloaded Node.js runtime did not pass its integrity check. Try again after checking your network/security software.",
            IOException =>
                "Node.js could not be saved because the local runtime folder is busy or unavailable. Close other Hidden windows and try again.",
            _ => $"Node.js setup failed: {ex.Message}",
        };
    }


    internal static async Task DownloadAndVerifyNodeExecutableAsync(
        HttpClient client,
        string downloadUrl,
        string temporaryPath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new ArgumentException("Download URL cannot be empty.", nameof(downloadUrl));
        }

        if (string.IsNullOrWhiteSpace(temporaryPath))
        {
            throw new ArgumentException("Temporary path cannot be empty.", nameof(temporaryPath));
        }

        using var response = await client
            .GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is long length &&
            (length < MinimumNodeExecutableBytes || length > MaximumNodeDownloadBytes))
        {
            throw new InvalidDataException("Downloaded Node.js runtime has an unexpected size.");
        }

        var directory = Path.GetDirectoryName(temporaryPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        long downloaded = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var destination = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                if (downloaded > MaximumNodeDownloadBytes - read)
                {
                    throw new InvalidDataException("Downloaded Node.js runtime exceeds the allowed size.");
                }

                hasher.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;
            }

            await destination.FlushAsync(ct).ConfigureAwait(false);
            destination.Flush(flushToDisk: true);
        }

        ValidateNodeExecutablePayload(downloaded, hasher.GetHashAndReset());
    }

    internal static void ValidateNodeExecutablePayload(long length, ReadOnlySpan<byte> sha256)
    {
        if (length < MinimumNodeExecutableBytes || length > MaximumNodeDownloadBytes)
        {
            throw new InvalidDataException("Downloaded Node.js runtime has an unexpected size.");
        }

        if (sha256.Length != ExpectedNodeSha256.Length ||
            !CryptographicOperations.FixedTimeEquals(sha256, ExpectedNodeSha256))
        {
            throw new InvalidDataException("Downloaded Node.js runtime failed integrity verification.");
        }
    }
}
