using System;
using System.IO;
using System.Net;

namespace Nf10.Desktop.Services;


internal static class ChapterPageUriResolver
{
    public static bool TryResolve(string repoRoot, string? page, out string resolvedUri)
    {
        resolvedUri = string.Empty;
        if (string.IsNullOrWhiteSpace(page))
        {
            return false;
        }

        var trimmed = page.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            trimmed = "https:" + trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
        {
            if (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
            {
                if (!IsAllowedRemotePageUrl(absolute))
                {
                    return false;
                }

                resolvedUri = ImageCacheService.NormalizeImageUrl(absolute.AbsoluteUri);
                return !string.IsNullOrWhiteSpace(resolvedUri);
            }

            if (absolute.Scheme == Uri.UriSchemeFile)
            {
                if (!absolute.IsFile)
                {
                    return false;
                }

                string fileCandidate;
                try
                {
                    fileCandidate = Path.GetFullPath(absolute.LocalPath);
                }
                catch
                {
                    return false;
                }

                if (!IsTrustedLocalFile(fileCandidate) || !IsPathUnderTrustedRoots(fileCandidate, repoRoot))
                {
                    return false;
                }

                return TryGetAbsoluteUri(new Uri(fileCandidate), out resolvedUri);
            }
        }

        if (!IsSafeRelativeOfflinePath(trimmed))
        {
            return false;
        }

        try
        {
            var relative = trimmed.Replace('/', Path.DirectorySeparatorChar);
            var offlineRoot = Path.GetFullPath(ProjectPaths.OfflineDataDirectory(repoRoot));
            var candidate = Path.GetFullPath(Path.Combine(ProjectPaths.DataDirectory(repoRoot), relative));
            if (!IsPathUnderRoot(candidate, offlineRoot) || !IsTrustedLocalFile(candidate))
            {
                return false;
            }

            return TryGetAbsoluteUri(new Uri(candidate), out resolvedUri);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAllowedRemotePageUrl(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (host.Contains(' ', StringComparison.Ordinal) ||
            host.Contains('\t', StringComparison.Ordinal))
        {
            return false;
        }

        if (ImageCacheService.IsBlockedRemoteHost(host))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return !ImageCacheService.IsPrivateOrReservedIp(ip);
        }


        return true;
    }

    private static bool IsTrustedLocalFile(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        try
        {
            var attributes = File.GetAttributes(filePath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private static bool TryGetAbsoluteUri(Uri uri, out string resolvedUri)
    {
        resolvedUri = string.Empty;
        try
        {
            resolvedUri = uri.AbsoluteUri;
            return !string.IsNullOrWhiteSpace(resolvedUri);
        }
        catch
        {
            return false;
        }
    }

    private static readonly Lazy<string> CachedImageCacheRoot = new(() => EnsureTrailingSeparator(Path.GetFullPath(Path.Combine(
        AppDataPaths.LocalApplicationData,
        "NF10",
        "ImageCache"))));

    private static bool IsPathUnderTrustedRoots(string fullPath, string repoRoot)
    {
        // Callers pass GetFullPath results, so compare against pre-normalized
        // roots instead of rebuilding + renormalizing the list per resolve.
        if (fullPath.StartsWith(CachedImageCacheRoot.Value, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string offlineRoot;
        try
        {
            offlineRoot = EnsureTrailingSeparator(Path.GetFullPath(ProjectPaths.OfflineDataDirectory(repoRoot)));
        }
        catch
        {
            return false;
        }

        return fullPath.StartsWith(offlineRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingSeparator(string rootPath)
    {
        return rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootPath
            : rootPath + Path.DirectorySeparatorChar;
    }

    private static bool IsPathUnderRoot(string fullPath, string rootPath)
    {
        var normalizedRoot = Path.GetFullPath(rootPath);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedRoot += Path.DirectorySeparatorChar;
        }

        var normalizedPath = Path.GetFullPath(fullPath);
        return normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeRelativeOfflinePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.Contains('\\', StringComparison.Ordinal) ||
            Path.IsPathRooted(path) ||
            path.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return path.StartsWith("offline_chapters/", StringComparison.OrdinalIgnoreCase);
    }
}
