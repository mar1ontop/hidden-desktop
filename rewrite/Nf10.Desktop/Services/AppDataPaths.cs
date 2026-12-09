using System;
using System.IO;

namespace Nf10.Desktop.Services;


internal static class AppDataPaths
{
    internal const string IsolatedProfileEnabledEnvironmentVariable = "NF10_TEST_ISOLATED_PROFILE";
    internal const string IsolatedProfileRootEnvironmentVariable = "NF10_TEST_LOCALAPPDATA";

#if DEBUG
    internal static string LocalApplicationData => ResolveLocalApplicationData();
#else
    private static readonly Lazy<string> CachedLocalApplicationData = new(ResolveLocalApplicationData);

    // The folder path never changes during a process; resolve once. DEBUG keeps
    // per-call resolution so test isolation env vars take effect immediately.
    internal static string LocalApplicationData => CachedLocalApplicationData.Value;
#endif

    internal static string CustomScrapersDirectory =>
        Path.Combine(LocalApplicationData, "NF10", "custom_scrapers");

    internal static string EnsureCustomScrapersDirectory()
    {
        var dir = CustomScrapersDirectory;
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static string ResolveLocalApplicationData()
    {
#if DEBUG
        if (string.Equals(
                Environment.GetEnvironmentVariable(IsolatedProfileEnabledEnvironmentVariable),
                "1",
                StringComparison.Ordinal) &&
            TryGetIsolatedProfileRoot(
                Environment.GetEnvironmentVariable(IsolatedProfileRootEnvironmentVariable),
                out var isolatedRoot))
        {
            return isolatedRoot;
        }
#endif

        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    private static bool TryGetIsolatedProfileRoot(string? candidate, out string root)
    {
        root = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(candidate.Trim());
            var volumeRoot = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(volumeRoot) ||
                string.Equals(
                    fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    volumeRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            root = fullPath;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
