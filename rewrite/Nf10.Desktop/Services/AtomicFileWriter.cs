using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public static class AtomicFileWriter
{
    private const int DefaultMaxRetries = 8;
    private const int BaseDelayMs = 15;
    private const int MaxDelayMs = 250;
    internal const long DefaultMaxReadBytes = 8L * 1024 * 1024;
    private const int PathSwapStripeCount = 64;
    private static readonly object[] PathSwapStripes = CreatePathSwapStripes();
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static object[] CreatePathSwapStripes()
    {
        var stripes = new object[PathSwapStripeCount];
        for (var i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new object();
        }

        return stripes;
    }


    public static void WriteTextAtomic(
        string targetPath,
        string content,
        Encoding? encoding = null,
        bool createBackup = true,
        int maxRetries = DefaultMaxRetries)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target path cannot be null or empty.", nameof(targetPath));
        }

        encoding ??= Utf8NoBom;
        var bytes = encoding.GetBytes(content ?? string.Empty);
        WriteBytesAtomic(targetPath, bytes, createBackup, maxRetries);
    }


    public static void WriteBytesAtomic(
        string targetPath,
        byte[] bytes,
        bool createBackup = true,
        int maxRetries = DefaultMaxRetries)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target path cannot be null or empty.", nameof(targetPath));
        }

        ArgumentNullException.ThrowIfNull(bytes);

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        var backupPath = createBackup ? targetPath + ".bak" : null;

        try
        {

            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.WriteThrough))
            {
                if (bytes.Length > 0)
                {
                    fs.Write(bytes, 0, bytes.Length);
                }
                fs.Flush(flushToDisk: true);
            }


            lock (GetPathSwapGate(targetPath))
            {
                SwapWithRetry(tempPath, targetPath, backupPath, maxRetries);
            }
        }
        finally
        {

            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }


    public static async Task WriteBytesAtomicAsync(
        string targetPath,
        byte[] bytes,
        CancellationToken ct = default,
        bool createBackup = true,
        int maxRetries = DefaultMaxRetries)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target path cannot be null or empty.", nameof(targetPath));
        }

        ArgumentNullException.ThrowIfNull(bytes);

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        var backupPath = createBackup ? targetPath + ".bak" : null;

        try
        {

            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                if (bytes.Length > 0)
                {
                    await fs.WriteAsync(bytes.AsMemory(0, bytes.Length), ct).ConfigureAwait(false);
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }


            lock (GetPathSwapGate(targetPath))
            {
                SwapWithRetry(tempPath, targetPath, backupPath, maxRetries);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }


    public static void DeleteTransientFiles(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(targetPath);
            var fileName = Path.GetFileName(targetPath);
            if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(directory))
            {
                return;
            }

            var exactLegacyTemp = fileName + ".tmp";
            var uniqueTempPrefix = exactLegacyTemp + ".";
            foreach (var candidate in Directory.EnumerateFiles(directory, fileName + ".tmp*", SearchOption.TopDirectoryOnly))
            {
                var candidateName = Path.GetFileName(candidate);
                if (!string.Equals(candidateName, exactLegacyTemp, StringComparison.OrdinalIgnoreCase)
                    && !candidateName.StartsWith(uniqueTempPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { File.Delete(candidate); } catch { }
            }
        }
        catch
        {


        }
    }


    public static void DeleteRecoveryArtifacts(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        foreach (var candidate in new[] { targetPath + ".bak", targetPath + ".corrupt" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch
            {


            }
        }

        DeleteTransientFiles(targetPath);
    }

    private static readonly JsonSerializerOptions DefaultWriteOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions DefaultReadOptions = new() { PropertyNameCaseInsensitive = true };


    public static void WriteJsonAtomic<T>(
        string targetPath,
        T value,
        JsonSerializerOptions? options = null,
        bool createBackup = true,
        int maxRetries = DefaultMaxRetries)
    {
        options ??= DefaultWriteOptions;
        var json = JsonSerializer.Serialize(value, options);
        WriteTextAtomic(targetPath, json, Encoding.UTF8, createBackup, maxRetries);
    }


    public static bool TryReadJson<T>(
        string targetPath,
        JsonSerializerOptions? options,
        out T? result,
        out bool recoveredFromBackup,
        long maxBytes = DefaultMaxReadBytes)
    {
        result = default;
        recoveredFromBackup = false;
        string? observedJson = null;

        if (string.IsNullOrWhiteSpace(targetPath) || maxBytes <= 0 || !File.Exists(targetPath))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(targetPath);
            if (info.Length == 0)
            {
                observedJson = string.Empty;
                throw new JsonException($"File '{targetPath}' is 0 bytes (zero-byte corruption).");
            }

            if (info.Length > maxBytes)
            {
                AppLogger.Warn("storage.atomic", $"Skipped '{targetPath}' because it exceeds the {maxBytes} byte read limit.");
                return false;
            }

            var json = ReadTextWithRetry(targetPath, maxBytes, maxRetries: 5);
            observedJson = json;
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new JsonException($"File '{targetPath}' contains empty text content.");
            }

            options ??= DefaultReadOptions;
            result = JsonSerializer.Deserialize<T>(json, options);
            if (result is not null)
            {
                return true;
            }

            throw new JsonException($"File '{targetPath}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            AppLogger.Warn("storage.atomic", $"Corrupted or invalid JSON in '{targetPath}': {ex.Message}");
            QuarantineCorruptFileIfUnchanged(targetPath, observedJson, maxBytes);
            return TryRecoverFromBackup(targetPath, options, out result, out recoveredFromBackup, maxBytes);
        }
        catch (IOException ex)
        {
            AppLogger.Warn("storage.atomic", $"Could not read '{targetPath}' after retrying: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            AppLogger.Warn("storage.atomic", $"Access to '{targetPath}' was denied: {ex.Message}");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("storage.atomic", $"Failed to read '{targetPath}' without changing it: {ex.Message}");
        }

        return false;
    }

    private static bool TryRecoverFromBackup<T>(
        string targetPath,
        JsonSerializerOptions? options,
        out T? result,
        out bool recoveredFromBackup,
        long maxBytes)
    {
        result = default;
        recoveredFromBackup = false;
        var backupPath = targetPath + ".bak";
        if (!File.Exists(backupPath))
        {
            return false;
        }

        try
        {
            var backupInfo = new FileInfo(backupPath);
            if (backupInfo.Length == 0 || backupInfo.Length > maxBytes)
            {
                return false;
            }

            var backupJson = ReadTextWithRetry(backupPath, maxBytes, maxRetries: 5);
            if (string.IsNullOrWhiteSpace(backupJson))
            {
                return false;
            }

            var recovered = JsonSerializer.Deserialize<T>(
                backupJson,
                options ?? DefaultReadOptions);
            if (recovered is null)
            {
                return false;
            }

            result = recovered;
            recoveredFromBackup = true;
            AppLogger.Info("storage.atomic", $"Successfully recovered data from '{backupPath}'.");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("storage.atomic", $"Failed to recover from backup '{backupPath}': {ex.Message}");
            return false;
        }
    }


    public static string ReadTextWithRetry(string path, int maxRetries = 5) =>
        ReadTextWithRetry(path, DefaultMaxReadBytes, maxRetries);

    private static string ReadTextWithRetry(string path, long maxBytes, int maxRetries)
    {
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        var attempts = 0;
        while (true)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > maxBytes)
                {
                    throw new InvalidDataException($"File '{path}' exceeds the {maxBytes} byte read limit.");
                }

                using var reader = new StreamReader(stream, Encoding.UTF8);
                var text = new StringBuilder((int)Math.Min(maxBytes, 4096));
                var buffer = new char[4096];
                long utf8BytesRead = 0;
                while (true)
                {
                    var charsRead = reader.Read(buffer, 0, buffer.Length);
                    if (charsRead <= 0)
                    {
                        return text.ToString();
                    }

                    utf8BytesRead += Encoding.UTF8.GetByteCount(buffer, 0, charsRead);
                    if (utf8BytesRead > maxBytes)
                    {
                        throw new InvalidDataException($"File '{path}' exceeds the {maxBytes} byte read limit.");
                    }

                    text.Append(buffer, 0, charsRead);
                }
            }
            catch (IOException) when (attempts < maxRetries)
            {
                attempts++;
                Thread.Sleep(BaseDelayMs * attempts);
            }
        }
    }

    private static void SwapWithRetry(string tempPath, string targetPath, string? backupPath, int maxRetries)
    {
        var attempts = 0;
        while (true)
        {
            try
            {
                if (File.Exists(targetPath))
                {

                    File.Replace(tempPath, targetPath, backupPath, ignoreMetadataErrors: true);
                }
                else
                {

                    File.Move(tempPath, targetPath);


                    if (!string.IsNullOrWhiteSpace(backupPath))
                    {
                        try
                        {
                            File.Copy(targetPath, backupPath, overwrite: true);
                        }
                        catch { }
                    }
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                attempts++;
                if (attempts > maxRetries)
                {
                    AppLogger.Error("storage.atomic", $"Atomic swap exhausted {maxRetries} retries for '{targetPath}'.", ex);
                    throw;
                }


                var jitter = Random.Shared.Next(5, 25);
                var delay = Math.Min(MaxDelayMs, (int)(BaseDelayMs * Math.Pow(1.5, attempts)) + jitter);
                Thread.Sleep(delay);
            }
        }
    }

    private static void QuarantineCorruptFileIfUnchanged(
        string targetPath,
        string? observedJson,
        long maxBytes)
    {
        try
        {
            lock (GetPathSwapGate(targetPath))
            {
                if (observedJson is null || !File.Exists(targetPath))
                {
                    return;
                }


                var currentJson = ReadTextWithRetry(targetPath, maxBytes, maxRetries: 2);
                if (!string.Equals(currentJson, observedJson, StringComparison.Ordinal))
                {
                    AppLogger.Info("storage.atomic", $"Skipped quarantine for '{targetPath}' because it changed after the failed read.");
                    return;
                }

                var corruptPath = targetPath + ".corrupt";
                if (File.Exists(corruptPath))
                {
                    try { File.Delete(corruptPath); } catch { }
                }

                if (File.Exists(targetPath))
                {
                    File.Move(targetPath, corruptPath, overwrite: true);
                    AppLogger.Warn("storage.atomic", $"Preserved corrupted file as '{corruptPath}'.");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("storage.atomic", $"Failed to quarantine corrupt file '{targetPath}': {ex.Message}");
        }
    }

    private static object GetPathSwapGate(string targetPath)
    {
        var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(targetPath));
        return PathSwapStripes[(hash & int.MaxValue) % PathSwapStripes.Length];
    }
}
