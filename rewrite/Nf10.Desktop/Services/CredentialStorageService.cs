using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nf10.Desktop.Services;


internal static class CredentialStorageService
{
    private const int MaxCredentialFileBytes = 32 * 1024;
    private const int MaxFieldLength = 512;

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("NF10.Session.v1");
    private static readonly object _fileLock = new();
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    public sealed record StoredCredential(string? Username, string? SecretToken, string? ExtraMetadata);


    public static string ProtectString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var data = Encoding.UTF8.GetBytes(value);


        try
        {
            var encrypted = ProtectedData.Protect(data, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(encrypted);
        }
        catch (CryptographicException cx)
        {
            AppLogger.Warn("credentials", $"DPAPI Protect with CurrentUser scope failed ({cx.GetType().Name}).");
            throw;
        }
        catch (PlatformNotSupportedException pnx)
        {
            AppLogger.Warn("credentials", $"DPAPI is not supported in this context ({pnx.GetType().Name}).");
            throw;
        }
    }


    public static string? UnprotectString(string? encryptedBase64)
    {
        if (string.IsNullOrWhiteSpace(encryptedBase64))
        {
            return null;
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(encryptedBase64.Trim());
        }
        catch (FormatException ex)
        {
            AppLogger.Warn("credentials", $"Invalid base64 payload for credential decryption: {ex.Message}");
            return null;
        }

        return UnprotectBytes(data);
    }


    public static string? UnprotectBytes(byte[] data)
    {
        if (data == null || data.Length == 0)
        {
            return null;
        }


        var attempts = new (byte[]? Entropy, DataProtectionScope Scope)[]
        {
            (DpapiEntropy, DataProtectionScope.CurrentUser),
            (null, DataProtectionScope.CurrentUser),
            (DpapiEntropy, DataProtectionScope.LocalMachine),
            (null, DataProtectionScope.LocalMachine),
        };

        Exception? lastError = null;
        foreach (var attempt in attempts)
        {
            try
            {
                var decrypted = ProtectedData.Unprotect(data, attempt.Entropy, attempt.Scope);
                return Encoding.UTF8.GetString(decrypted);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        AppLogger.Warn("credentials", $"DPAPI unprotect failed across all scopes (user profile may have changed or data belongs to another machine): {lastError?.Message}");
        return null;
    }

    private static string? ProtectIfPresent(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : ProtectString(value.Trim());
    }


    public static void SaveCredential(string filePath, string? username, string? secretToken, string? extraMetadata = null)
    {
        lock (_fileLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var safeUsername = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
                if (safeUsername != null && safeUsername.Length > MaxFieldLength)
                {
                    safeUsername = safeUsername[..MaxFieldLength];
                }

                string? encryptedToken = ProtectIfPresent(secretToken);
                string? encryptedMetadata = ProtectIfPresent(extraMetadata);

                var payload = new
                {
                    Username = safeUsername,
                    SecretToken = encryptedToken,
                    ExtraMetadata = encryptedMetadata,
                    SavedAtUtc = DateTime.UtcNow.ToString("o")
                };

                var json = JsonSerializer.Serialize(payload, IndentedJsonOptions);
                AtomicFileWriter.WriteTextAtomic(filePath, json, createBackup: false);
            }
            catch (Exception ex)
            {
                AppLogger.Error("credentials", $"Failed to save credentials to {filePath}: {ex.Message}", ex);
            }
        }
    }


    public static StoredCredential? TryLoadCredential(string filePath)
    {
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    return null;
                }

                var info = new FileInfo(filePath);
                if (info.Length <= 0 || info.Length > MaxCredentialFileBytes)
                {
                    AppLogger.Warn("credentials", $"Credential file at {filePath} is empty or exceeds maximum size.");
                    return null;
                }

                if (!BoundedFileReader.TryReadUtf8Text(filePath, MaxCredentialFileBytes, out var json))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var username = root.TryGetProperty("Username", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString()
                    : null;
                if (username != null && username.Length > MaxFieldLength)
                {
                    username = username[..MaxFieldLength];
                }

                string? secretToken = null;
                if (root.TryGetProperty("SecretToken", out var st) && st.ValueKind == JsonValueKind.String)
                {
                    secretToken = UnprotectString(st.GetString());
                }
                else if (root.TryGetProperty("RememberToken", out var rt) && rt.ValueKind == JsonValueKind.String)
                {

                    secretToken = UnprotectString(rt.GetString());
                }

                string? extraMetadata = null;
                if (root.TryGetProperty("ExtraMetadata", out var em) && em.ValueKind == JsonValueKind.String)
                {
                    extraMetadata = UnprotectString(em.GetString());
                }

                if (string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(secretToken))
                {
                    return null;
                }

                return new StoredCredential(username, secretToken, extraMetadata);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("credentials", $"Failed to load credential file {filePath}: {ex.Message}");
                return null;
            }
        }
    }


    public static void ClearCredential(string filePath)
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                AtomicFileWriter.DeleteTransientFiles(filePath);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("credentials", $"Failed to clear credential file {filePath}: {ex.Message}");
            }
        }
    }
}
