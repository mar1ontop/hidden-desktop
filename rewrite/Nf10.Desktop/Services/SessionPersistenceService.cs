using System;
using System.IO;
using System.Text.Json;

namespace Nf10.Desktop.Services;


internal static class SessionPersistenceService
{
    private const int MaxSessionFileBytes = 16 * 1024;
    private const int MaxUsernameLength = 256;
    private const string CurrentProtectionVersion = "current-user-v1";

    private static readonly object _fileLock = new();


    internal sealed record SavedSession(string? Username, string? Password, string? RememberToken);

    public static SavedSession? TryLoad()
    {
        lock (_fileLock)
        {
            try
            {
                var path = ResolveSessionPath();
                PromoteValidTempNoLock(path);

                if (!File.Exists(path))
                {
                    return null;
                }

                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxSessionFileBytes)
                {
                    DeleteSessionNoLock(path);
                    return null;
                }

                if (!BoundedFileReader.TryReadUtf8Text(path, MaxSessionFileBytes, out var json))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    DeleteSessionNoLock(path);
                    return null;
                }

                var username = root.TryGetProperty("Username", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString()
                    : null;
                if (username is { Length: > MaxUsernameLength })
                {
                    username = username[..MaxUsernameLength];
                }


                var rememberToken = TryDecryptField(root, "RememberToken");

                if (string.IsNullOrWhiteSpace(username)
                    && string.IsNullOrWhiteSpace(rememberToken))
                {
                    DeleteSessionNoLock(path);
                    return null;
                }

                var protectionVersion = root.TryGetProperty("ProtectionVersion", out var version)
                    && version.ValueKind == JsonValueKind.String
                    ? version.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(rememberToken)
                    && !string.Equals(protectionVersion, CurrentProtectionVersion, StringComparison.Ordinal))
                {
                    TryMigrateToCurrentUserProtectionNoLock(path, username, rememberToken);
                }

                return new SavedSession(username, Password: null, rememberToken);
            }
            catch (JsonException ex)
            {
                AppLogger.Warn("session", $"Failed to load saved session: {ex.Message}");

                try
                {
                    var path = ResolveSessionPath();

                    var corruptPath = path + ".corrupt";
                    if (File.Exists(path))
                    {
                        if (File.Exists(corruptPath)) { try { File.Delete(corruptPath); } catch { } }
                        File.Move(path, corruptPath, overwrite: true);
                    }
                }
                catch (Exception cleanupEx)
                {
                    AppLogger.Warn("session", $"Failed to preserve corrupt session file: {cleanupEx.Message}");
                    try
                    {
                        var path = ResolveSessionPath();
                        if (File.Exists(path)) File.Delete(path);
                    }
                    catch { }
                }

                return null;
            }
            catch (IOException ex)
            {
                AppLogger.Warn("session", $"Saved session is temporarily unavailable: {ex.Message}");
                return null;
            }
            catch (UnauthorizedAccessException ex)
            {
                AppLogger.Warn("session", $"Access to saved session was denied: {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session", $"Failed to load saved session without changing it: {ex.Message}");
                return null;
            }
        }
    }

    public static void Save(string username, string? password, string? rememberToken, bool rememberMe)
    {

        _ = password;
        lock (_fileLock)
        {
            try
            {
                var path = ResolveSessionPath();
                if (!rememberMe)
                {
                    ClearNoLock(path);
                    return;
                }

                var safeUsername = username.Trim();
                if (safeUsername.Length > MaxUsernameLength)
                {
                    safeUsername = safeUsername[..MaxUsernameLength];
                }

                if (string.IsNullOrWhiteSpace(safeUsername) && string.IsNullOrWhiteSpace(rememberToken))
                {
                    ClearNoLock(path);
                    return;
                }


                string? encryptedRememberToken = null;
                if (!string.IsNullOrWhiteSpace(rememberToken))
                {
                    encryptedRememberToken = ProtectString(rememberToken.Trim());
                }

                var sessionData = new
                {
                    Username = safeUsername,
                    Password = (string?)null,
                    RememberToken = encryptedRememberToken,
                    ProtectionVersion = CurrentProtectionVersion,
                };

                WriteSessionAtomic(path, JsonSerializer.Serialize(sessionData));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session", $"Failed to save session: {ex.Message}");
            }
        }
    }

    public static void Clear()
    {
        ClearAtRoot(ProjectPaths.ResolveRepoRoot());
    }

    internal static void ClearAtRoot(string repoRoot)
    {
        lock (_fileLock)
        {
            try
            {


                ProjectPaths.MarkLegacySessionMigrationBlocked();
                ClearNoLock(ProjectPaths.PersistentSessionPath());
                ClearNoLock(ProjectPaths.SessionPath(repoRoot));


                foreach (var legacyPath in ProjectPaths.LegacySessionPaths(repoRoot))
                {
                    ProjectPaths.DeleteLegacySessionArtifacts(legacyPath);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session", $"Failed to clear session: {ex.Message}");
            }
        }
    }

    private static string ResolveSessionPath()
    {
        var repoRoot = ProjectPaths.ResolveRepoRoot();
        ProjectPaths.TryMigrateLegacySession(repoRoot);

        var persistentPath = ProjectPaths.PersistentSessionPath();
        if (File.Exists(persistentPath))
        {
            return persistentPath;
        }

        var legacyPath = ProjectPaths.SessionPath(repoRoot);
        return File.Exists(legacyPath) ? legacyPath : persistentPath;
    }

    private static void ClearNoLock(string path)
        => ClearSessionArtifacts(path);

    internal static void ClearSessionArtifacts(string path)
    {


        foreach (var candidate in new[] { path, path + ".bak", path + ".corrupt" })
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

        AtomicFileWriter.DeleteTransientFiles(path);
    }

    private static void DeleteSessionNoLock(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void PromoteValidTempNoLock(string path)
    {
        try
        {
            var candidates = GetAtomicStagingFiles(path);
            if (candidates.Count == 0)
            {
                return;
            }


            var primaryIsValid = File.Exists(path) && IsValidSessionJsonFile(path);
            if (!primaryIsValid)
            {
                var newestValid = candidates
                    .Where(IsValidSessionJsonFile)
                    .OrderByDescending(static candidate => File.GetLastWriteTimeUtc(candidate))
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(newestValid))
                {
                    File.Move(newestValid, path, overwrite: true);
                }
            }


            foreach (var candidate in candidates)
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
        }
        catch (Exception ex)
        {
            AppLogger.Warn("session", $"Failed to promote session temp file: {ex.Message}");
            DeleteInvalidTempNoLock(path);
        }
    }

    private static void DeleteInvalidTempNoLock(string path)
    {
        foreach (var temp in GetAtomicStagingFiles(path))
        {
            try
            {
                if (!IsValidSessionJsonFile(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("session", $"Failed to delete invalid session temp file: {ex.Message}");
            }
        }
    }

    internal static void PromoteValidStagingFiles(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_fileLock)
        {
            PromoteValidTempNoLock(path);
        }
    }

    private static List<string> GetAtomicStagingFiles(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            var fileName = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(directory)
                || string.IsNullOrWhiteSpace(fileName)
                || !Directory.Exists(directory))
            {
                return [];
            }

            var exactLegacyTemp = fileName + ".tmp";
            var uniqueTempPrefix = exactLegacyTemp + ".";
            return Directory.EnumerateFiles(directory, fileName + ".tmp*", SearchOption.TopDirectoryOnly)
                .Where(candidate =>
                {
                    var candidateName = Path.GetFileName(candidate);
                    return string.Equals(candidateName, exactLegacyTemp, StringComparison.OrdinalIgnoreCase)
                        || candidateName.StartsWith(uniqueTempPrefix, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static bool IsValidSessionJsonFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length <= 0 || info.Length > MaxSessionFileBytes)
            {
                return false;
            }

            if (!BoundedFileReader.TryReadUtf8Text(filePath, MaxSessionFileBytes, out var json))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteSessionAtomic(string path, string json)
    {
        AtomicFileWriter.WriteTextAtomic(path, json, createBackup: false);
    }

    private static void TryMigrateToCurrentUserProtectionNoLock(
        string path,
        string? username,
        string rememberToken)
    {
        try
        {
            var encryptedRememberToken = ProtectString(rememberToken);
            var sessionData = new
            {
                Username = username,
                Password = (string?)null,
                RememberToken = encryptedRememberToken,
                ProtectionVersion = CurrentProtectionVersion,
            };
            WriteSessionAtomic(path, JsonSerializer.Serialize(sessionData));
            try
            {
                if (File.Exists(path + ".bak"))
                {
                    File.Delete(path + ".bak");
                }

                AtomicFileWriter.DeleteTransientFiles(path);
            }
            catch
            {
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("session", $"Could not migrate remembered session protection: {ex.Message}");
        }
    }

    private static string? TryDecryptField(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var encrypted = prop.GetString();
        if (string.IsNullOrEmpty(encrypted))
        {
            return null;
        }

        try
        {
            var data = Convert.FromBase64String(encrypted);
            return UnprotectString(data);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("session", $"Failed to decrypt session field '{propertyName}': {ex.Message}");
            return null;
        }
    }

    private static string? UnprotectString(byte[] data)
    {
        return CredentialStorageService.UnprotectBytes(data);
    }

    private static string ProtectString(string value)
    {
        return CredentialStorageService.ProtectString(value);
    }
}
