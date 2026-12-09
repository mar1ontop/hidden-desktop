using System.Diagnostics;
using System.IO;
using Nf10.Desktop.Services;

namespace Nf10.Desktop;

internal static class ProjectPaths
{
    private static readonly object DataLayoutGate = new();
    private static readonly Dictionary<string, string> ResolvedDataDirectories = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> OperationalMigrationAttempts = new(StringComparer.OrdinalIgnoreCase);
    private static string DefaultConfigJson =>
        $"{{\"supabase_url\":\"{ResolveDefaultSupabaseUrl()}\",\"bookmark_collections\":[\"hidden\"]}}";

    
    internal static string ResolveDefaultSupabaseUrl() =>
        SecretProtectionService.SupabaseUrl
        ?? $"https://{SecretProtectionService.KnownSupabaseHost}";

    private static string? _preferredDataDirectoryOverrideForTests;
    private static string? _persistentSessionPathOverrideForTests;

    
    internal static string? LastDataLayoutWarning { get; private set; }

    public static string ResolveRepoRoot()
    {
        var fromBase = TryResolveRoot(AppContext.BaseDirectory);
        if (!string.IsNullOrWhiteSpace(fromBase))
        {
            return fromBase;
        }

        var fromCwd = TryResolveRoot(Directory.GetCurrentDirectory());
        if (!string.IsNullOrWhiteSpace(fromCwd))
        {
            return fromCwd;
        }

        return AppContext.BaseDirectory;
    }

    public static string BackendDirectory(string repoRoot) =>
        Path.Combine(RequireRepoRoot(repoRoot), "backend");

    public static string BridgeScriptPath(string repoRoot)
    {
        repoRoot = RequireRepoRoot(repoRoot);
        var modern = Path.Combine(repoRoot, "backend", "scraper_bridge.py");
        if (File.Exists(modern))
        {
            return modern;
        }

        return Path.Combine(repoRoot, "scraper_bridge.py");
    }

    public static string DataDirectory(string repoRoot)
    {
        repoRoot = RequireRepoRoot(repoRoot);
        var key = GetRepoRootKey(repoRoot);
        lock (DataLayoutGate)
        {
            return ResolvedDataDirectories.TryGetValue(key, out var resolved)
                ? resolved
                : GetPreferredDataDirectory(repoRoot);
        }
    }

    public static string BookmarksPath(string repoRoot) =>
        BookmarksPath(repoRoot, mangaMode: true);

    
    public static string BookmarksPath(string repoRoot, bool mangaMode) =>
        Path.Combine(
            DataDirectory(repoRoot),
            mangaMode ? "bookmarks.json" : "bookmarks_anime.json");

    public static string BookmarksPathForMode(string repoRoot, Nf10.Core.Models.AppMediaMode mode) =>
        Path.Combine(
            DataDirectory(repoRoot),
            mode switch
            {
                Nf10.Core.Models.AppMediaMode.Anime => "bookmarks_anime.json",
                Nf10.Core.Models.AppMediaMode.LightNovel => "bookmarks_ln.json",
                _ => "bookmarks.json",
            });

    public static string OfflineAnimeDirectory(string repoRoot) =>
        Path.Combine(OfflineDataDirectory(repoRoot), "anime");

    public static string OfflineLightNovelDirectory(string repoRoot) =>
        Path.Combine(OfflineDataDirectory(repoRoot), "lightnovel");

    public static string ReadHistoryPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "read_history.json");

    public static string ReadingProgressPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "reading_progress.json");

    public static string ConfigPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "config.json");


    public static string SecretsLocalPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "secrets.local.json");

    public static string SessionPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "session.json");

    public static string PersistentSessionPath() =>
        !string.IsNullOrWhiteSpace(_persistentSessionPathOverrideForTests)
            ? Path.GetFullPath(_persistentSessionPathOverrideForTests)
            : Path.Combine(
                AppDataPaths.LocalApplicationData,
                "NF10",
                "session.json");


    public static void TryMigrateLegacySession(string repoRoot)
    {
        var destination = PersistentSessionPath();
        if (File.Exists(destination))
        {
            return;
        }

        
        var migrationMarker = LegacySessionMigrationMarkerPath();
        if (File.Exists(migrationMarker))
        {
            return;
        }

        repoRoot = RequireRepoRoot(repoRoot);
        foreach (var legacy in LegacySessionPaths(repoRoot))
        {
            if (!File.Exists(legacy))
            {
                continue;
            }

            try
            {
                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                CopyFileToMissingDestination(legacy, destination);
                MarkLegacySessionMigrationBlocked("migrated");
                DeleteLegacySessionArtifacts(legacy);
                return;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("paths", $"TryMigrateLegacySession: copy failed for {legacy}: {ex.Message}");
            }
        }
    }

    internal static IEnumerable<string> LegacySessionPaths(string repoRoot)
    {
        repoRoot = RequireRepoRoot(repoRoot);
        return new[]
            {
                Path.Combine(LegacyDataDirectory(repoRoot), "session.json"),
                Path.Combine(repoRoot, "session.json"),
            }
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    
    internal static bool MarkLegacySessionMigrationBlocked(string reason = "cleared")
    {
        var marker = LegacySessionMigrationMarkerPath();
        try
        {
            var directory = Path.GetDirectoryName(marker);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            AtomicFileWriter.WriteTextAtomic(marker, reason, createBackup: false);
            return true;
        }
        catch (Exception ex)
        {
            
            
            AppLogger.Warn("paths", $"Could not block legacy session migration: {ex.Message}");
            return false;
        }
    }

    internal static void DeleteLegacySessionArtifacts(string path)
    {
        foreach (var candidate in new[] { path, path + ".bak", path + ".corrupt" })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); } catch { }
        }

        AtomicFileWriter.DeleteTransientFiles(path);
    }

    public static string OfflineChaptersPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "offline_chapters.json");

    public static string OfflineDataDirectory(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "offline_chapters");

    public static string DownloadQueuePath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "download_queue.json");

    public static string PendingSyncPath(string repoRoot) =>
        Path.Combine(DataDirectory(repoRoot), "pending_sync.json");


    public static string? ResolvePythonExecutable(string repoRoot)
    {
        return ResolvePythonExecutableFromRoots(PersistentVenvRoot(), repoRoot);
    }

    
    internal static string? ResolvePythonExecutableFromRoots(string persistentVenvRoot, string repoRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(persistentVenvRoot);
        repoRoot = RequireRepoRoot(repoRoot);

        foreach (var persistentPy in new[]
                 {
                     Path.Combine(persistentVenvRoot, "python.exe"),
                     Path.Combine(persistentVenvRoot, "Scripts", "python.exe"),
                 })
        {
            if (VenvBootstrapService.IsUsablePythonExecutable(persistentPy))
            {
                return persistentPy;
            }
        }

        
        foreach (var bundledPy in new[]
                 {
                     Path.Combine(repoRoot, ".venv", "python.exe"),
                     Path.Combine(repoRoot, ".venv", "Scripts", "python.exe"),
                     Path.Combine(repoRoot, "python.exe"),
                     Path.Combine(repoRoot, "Scripts", "python.exe"),
                 })
        {
            if (VenvBootstrapService.IsUsablePythonExecutable(bundledPy))
            {
                return bundledPy;
            }
        }

        return null;
    }

    public static string PersistentVenvRoot()
    {
        return Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10", "venv");
    }

    public static void EnsureDataLayout(string repoRoot)
    {
        repoRoot = RequireRepoRoot(repoRoot);
        lock (DataLayoutGate)
        {
            var dataDirectory = ResolveWritableDataDirectory(repoRoot);
            var repoKey = GetRepoRootKey(repoRoot);
            ResolvedDataDirectories[repoKey] = dataDirectory;

            var migrationKey = repoKey + "|" + Path.GetFullPath(dataDirectory);
            if (OperationalMigrationAttempts.Add(migrationKey))
            {
                TryMigrateLegacyOperationalData(repoRoot, dataDirectory);
            }

            Directory.CreateDirectory(dataDirectory);
            Directory.CreateDirectory(OfflineDataDirectory(repoRoot));

            EnsureDataFile(repoRoot, "bookmarks.json", BookmarksPath(repoRoot), "[]");
            EnsureDataFile(repoRoot, "read_history.json", ReadHistoryPath(repoRoot), "{}");
            EnsureDataFile(repoRoot, "reading_progress.json", ReadingProgressPath(repoRoot), "{}");
            EnsureDataFile(
                repoRoot,
                "config.json",
                ConfigPath(repoRoot),
                DefaultConfigJson);
            EnsureDataFile(repoRoot, "offline_chapters.json", OfflineChaptersPath(repoRoot), "{\"Version\":1,\"Chapters\":[]}");
        }
    }

    
    internal static IDisposable OverridePreferredDataDirectoryForTests(string preferredDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(preferredDirectory);
        lock (DataLayoutGate)
        {
            var previous = _preferredDataDirectoryOverrideForTests;
            _preferredDataDirectoryOverrideForTests = preferredDirectory;
            ResolvedDataDirectories.Clear();
            OperationalMigrationAttempts.Clear();
            LastDataLayoutWarning = null;
            return new DataDirectoryOverrideScope(previous);
        }
    }

    internal static IDisposable OverridePersistentSessionPathForTests(string persistentSessionPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(persistentSessionPath);
        lock (DataLayoutGate)
        {
            var previous = _persistentSessionPathOverrideForTests;
            _persistentSessionPathOverrideForTests = persistentSessionPath;
            return new PersistentSessionPathOverrideScope(previous);
        }
    }

    private static string ResolveWritableDataDirectory(string repoRoot)
    {
        LastDataLayoutWarning = null;
        var preferred = GetPreferredDataDirectory(repoRoot);
        if (TryEnsureWritableDirectory(preferred, out var preferredError))
        {
            return preferred;
        }

        var legacy = LegacyDataDirectory(repoRoot);
        if (!PathsEqual(preferred, legacy) && TryEnsureWritableDirectory(legacy, out _))
        {
            LastDataLayoutWarning =
                $"Hidden could not use its normal LocalAppData storage and is using the legacy data folder instead: {legacy}. " +
                "Check Windows profile-folder permissions before updating the app.";
            AppLogger.Warn("paths", LastDataLayoutWarning);
            return legacy;
        }

        var recovery = Path.Combine(Path.GetTempPath(), "NF10", "recovery-data");
        if (TryEnsureWritableDirectory(recovery, out _))
        {
            LastDataLayoutWarning =
                $"Hidden could not write to LocalAppData or the installed data folder. It is temporarily using: {recovery}. " +
                "Check Windows profile-folder permissions; progress and downloads may not survive cleanup of temporary files.";
            AppLogger.Warn("paths", LastDataLayoutWarning);
            return recovery;
        }

        throw new IOException(
            "Hidden cannot prepare a writable application-data folder. " +
            $"LocalAppData failure: {preferredError ?? "unknown error"}. " +
            "Check the permissions and free space for your Windows profile, then restart Hidden.");
    }

    private static bool TryEnsureWritableDirectory(string directory, out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".nf10-write-probe-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(
                    probe,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.WriteThrough))
                {
                    stream.WriteByte(0);
                    stream.Flush(flushToDisk: true);
                }
            }
            finally
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void TryMigrateLegacyOperationalData(string repoRoot, string destinationDirectory)
    {
        var legacyDirectory = LegacyDataDirectory(repoRoot);
        if (PathsEqual(legacyDirectory, destinationDirectory) || !Directory.Exists(legacyDirectory))
        {
            return;
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(legacyDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    
                    
                    if (IsLegacySessionArtifact(entry))
                    {
                        continue;
                    }

                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        AppLogger.Warn("paths", $"Skipping reparse-point while migrating legacy application data: {entry}");
                        continue;
                    }

                    var destination = Path.Combine(destinationDirectory, Path.GetFileName(entry));
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        CopyDirectoryToMissingDestination(entry, destination);
                    }
                    else
                    {
                        CopyFileToMissingDestination(entry, destination);
                    }
                }
                catch (Exception entryEx) when (entryEx is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    AppLogger.Warn("paths", $"Could not migrate legacy data item '{entry}': {entryEx.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppLogger.Warn("paths", $"Could not enumerate legacy data folder '{legacyDirectory}': {ex.Message}");
        }
    }

    private static void CopyFileToMissingDestination(string source, string destination)
    {
        if (File.Exists(destination))
        {
            return;
        }

        var destinationDirectory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            throw new IOException($"Cannot resolve destination directory for '{destination}'.");
        }

        Directory.CreateDirectory(destinationDirectory);
        var staging = destination + $".migration-{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(source, staging, overwrite: false);
            File.Move(staging, destination);
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); } catch { }
        }
    }

    private static void CopyDirectoryToMissingDestination(string source, string destination)
    {
        if (File.Exists(destination))
        {
            return;
        }

        
        if (Directory.Exists(destination))
        {
            MergeDirectoryContentsToMissingDestination(source, destination);
            return;
        }

        var staging = destination + $".migration-{Guid.NewGuid():N}";
        try
        {
            CopyDirectoryContents(source, staging);
            Directory.Move(staging, destination);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    private static void MergeDirectoryContentsToMissingDestination(string source, string destination)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.TopDirectoryOnly))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppLogger.Warn("paths", $"Skipping reparse-point while migrating legacy application data: {entry}");
                continue;
            }

            var target = Path.Combine(destination, Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0)
            {
                
                
                if (File.Exists(target))
                {
                    continue;
                }

                CopyDirectoryToMissingDestination(entry, target);
                continue;
            }

            
            if (Directory.Exists(target))
            {
                continue;
            }

            CopyFileToMissingDestination(entry, target);
        }
    }

    private static void CopyDirectoryContents(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.TopDirectoryOnly))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppLogger.Warn("paths", $"Skipping reparse-point while migrating legacy application data: {entry}");
                continue;
            }

            var target = Path.Combine(destination, Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0)
            {
                CopyDirectoryContents(entry, target);
            }
            else
            {
                File.Copy(entry, target, overwrite: false);
            }
        }
    }

    private static string GetPreferredDataDirectory(string repoRoot)
    {
        if (!string.IsNullOrWhiteSpace(_preferredDataDirectoryOverrideForTests))
        {
            return Path.GetFullPath(_preferredDataDirectoryOverrideForTests);
        }

        
        if (IsUnderDirectory(repoRoot, Path.GetTempPath()))
        {
            return LegacyDataDirectory(repoRoot);
        }

        return Path.Combine(
            AppDataPaths.LocalApplicationData,
            "NF10",
            "data");
    }

    private static string LegacyDataDirectory(string repoRoot) =>
        Path.Combine(repoRoot, "data");

    private static string LegacySessionMigrationMarkerPath() =>
        PersistentSessionPath() + ".legacy-migrated";

    private static bool IsLegacySessionArtifact(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("session.json", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("session.json.", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRepoRootKey(string repoRoot) => Path.GetFullPath(repoRoot);

    private static bool PathsEqual(string first, string second) =>
        string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderDirectory(string path, string parent)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var fullParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DataDirectoryOverrideScope(string? previous) : IDisposable
    {
        private string? _previous = previous;

        public void Dispose()
        {
            lock (DataLayoutGate)
            {
                if (_previous is null && _preferredDataDirectoryOverrideForTests is null)
                {
                    return;
                }

                _preferredDataDirectoryOverrideForTests = _previous;
                _previous = null;
                ResolvedDataDirectories.Clear();
                OperationalMigrationAttempts.Clear();
                LastDataLayoutWarning = null;
            }
        }
    }

    private sealed class PersistentSessionPathOverrideScope(string? previous) : IDisposable
    {
        private string? _previous = previous;

        public void Dispose()
        {
            lock (DataLayoutGate)
            {
                _persistentSessionPathOverrideForTests = _previous;
                _previous = null;
            }
        }
    }

    private static string RequireRepoRoot(string repoRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        return repoRoot;
    }

    private static string? TryResolveRoot(string? startPath)
    {
        if (string.IsNullOrWhiteSpace(startPath))
        {
            return null;
        }

        var current = new DirectoryInfo(startPath);

        while (current is not null)
        {
            var hasBridge = File.Exists(Path.Combine(current.FullName, "backend", "scraper_bridge.py"))
                            || File.Exists(Path.Combine(current.FullName, "scraper_bridge.py"));
            var hasRepoMarker = File.Exists(Path.Combine(current.FullName, "instruction.txt"))
                                || Directory.Exists(Path.Combine(current.FullName, ".git"))
                                || File.Exists(Path.Combine(current.FullName, "Nf10.slnx"))
                                || File.Exists(Path.Combine(current.FullName, "rewrite", "Nf10.slnx"));

            if (hasBridge)
            {


                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    private static void EnsureDataFile(string repoRoot, string legacyFileName, string destinationPath, string defaultContent)
    {
        if (File.Exists(destinationPath))
        {
            return;
        }

        
        var legacyCandidates = new[]
        {
            Path.Combine(LegacyDataDirectory(repoRoot), legacyFileName),
            Path.Combine(repoRoot, legacyFileName),
        };
        foreach (var legacyPath in legacyCandidates)
        {
            if (!File.Exists(legacyPath))
            {
                continue;
            }

            try
            {
                CopyFileToMissingDestination(legacyPath, destinationPath);
                return;
            }
            catch (Exception copyEx)
            {
                AppLogger.Warn("paths", $"EnsureDataFile: copy failed for {legacyPath}: {copyEx.Message}");
            }
        }

        WriteTextAtomic(destinationPath, defaultContent);
    }

    private static void WriteTextAtomic(string destinationPath, string content)
    {
        AtomicFileWriter.WriteTextAtomic(destinationPath, content, createBackup: false);
    }
}
