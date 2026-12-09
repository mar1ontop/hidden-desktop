namespace Nf10.Desktop;


internal static class UiCopy
{
    private const int MaxQueryDisplayLength = 120;
    private const int MaxDetailLength = 200;

    public const string HomeFeedEmptyTitle = "Nothing here yet";

    public static string HomeFeedEmptyDetail(string sourceName) =>
        $"No titles are available from {sourceName}. If the source is blocked, verify Cloudflare or try another source. Pull to refresh or pick a different source chip.";

    public const string SearchEmptyTitle = "No search results";

    public static string SearchEmptyDetail(string query)
    {
        var displayQuery = FormatQuotedQuery(query);
        return string.IsNullOrWhiteSpace(displayQuery)
            ? "Enter a search term to find titles. Results depend on the active sources."
            : $"Nothing matched {displayQuery}. Try different keywords, remove filters, or switch sources.";
    }

    public static string SearchStatusNoResults(string query, string scope) =>
        $"No results for {FormatQuotedQuery(query)} on {scope}.";

    public const string SearchFilteredEmptyTitle = "No results for this source";

    public static string SearchFilteredEmptyDetail(string query, string sourceName)
    {
        var displayQuery = FormatQuotedQuery(query);
        return string.IsNullOrWhiteSpace(displayQuery)
            ? $"Nothing matched on {sourceName}. Click another source chip or All Sources to broaden."
            : $"Nothing matched {displayQuery} on {sourceName}. Click another source chip or All Sources.";
    }

    public const string BookmarksEmptyTitle = "No bookmarks yet";

    public const string BookmarksEmptyDetail =
        "Open a series and use the bookmark button on the series page to save it here. Bookmarks sync across sessions.";

    public const string BookmarksFilteredEmptyTitle = "No matching bookmarks";

    public const string BookmarksFilteredEmptyDetail =
        "Try clearing filters or adjusting your search.";

    public const string BookmarksFolderEmptyTitle = "No bookmarked series in this folder yet";

    public const string BookmarksFolderEmptyDetail =
        "Add a bookmark or move a series into this folder to see it here.";

    public const string HistoryEmptyTitle = "No history yet";

    public const string HistoryEmptyDetail =
        "Start reading any chapter and it will appear here.";

    public const string DownloadedEmptyTitle = "Nothing saved offline yet";

    public const string DownloadedEmptyDetail =
        "Open a series and tap download on a chapter. It will show up here so you can read without a connection.";

    public const string OfflineHomeTitle = "You're offline";

    public const string OfflineHomeDetail =
        "Popular and online titles need a connection. You can still open titles you have downloaded.";

    public const string OfflineSearchStatus =
        "Offline — search needs a network connection. Open Downloaded or your bookmarks instead.";

    public const string OfflineBookmarkUpdateStatus =
        "Updates need a network connection. You can still open bookmarked titles you have downloaded.";

    public const string OfflineSeriesUnavailable =
        "This title is not available offline. Connect to the internet or download chapters/episodes first.";

    public const string DownloadQueueEmptyTitle = "Download queue empty";

    public const string DownloadQueueEmptyDetail =
        "Tap download on a chapter, or use Download all on a series page.";

    public const string DownloadQueueTitle = "Downloads";

    public const string HomeFeedErrorTitle = "Could not load feed";

    public const string HomeFeedErrorDetail =
        "The home feed failed to render. Use the source selector or refresh button to retry. Check your connection or Cloudflare status if persistent.";

    public static string HomeFeedPartialFailureDetail(int failedSources, int totalSources) =>
        $"{failedSources} of {totalSources} sources could not be reached. Showing titles from available sources.";

    public static string SourceLoadTimeout(string sourceName) =>
        $"Loading {sourceName} timed out. The site may be slow or Cloudflare-blocked — retry, run Cloudflare verify for this source, or switch sources.";

    public static string SourceCloudflareBlocked(string sourceName) =>
        $"{sourceName} appears Cloudflare-blocked or challenged. Verify Cloudflare for this source, then reload.";

    public static string SourceLoadUnreachable(string sourceName) =>
        $"Could not reach {sourceName}. Check your connection, try again, or pick another source.";


    public static string FormatSourceLoadFailure(string sourceName, Exception? ex)
    {
        if (ex is null)
        {
            return SourceLoadUnreachable(sourceName);
        }

        if (ex is TimeoutException || IsTimeoutMessage(ex.Message))
        {
            return SourceLoadTimeout(sourceName);
        }

        if (LooksLikeCloudflareFailure(ex))
        {
            return SourceCloudflareBlocked(sourceName);
        }

        return CouldNotLoad(sourceName, ex.Message);
    }

    public static bool LooksLikeCloudflareFailure(Exception ex)
    {
        if (ex is Nf10.Core.Bridge.BridgeErrorException bridgeEx
            && string.Equals(bridgeEx.ErrorCode, "cloudflare_blocked", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ex is System.Net.Http.HttpRequestException httpEx
            && httpEx.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            return true;
        }

        return LooksLikeCloudflareMessage(ex.Message);
    }

    public static bool LooksLikeCloudflareMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("cloudflare", StringComparison.OrdinalIgnoreCase)
               || message.Contains("captcha", StringComparison.OrdinalIgnoreCase)
               || message.Contains("challenge", StringComparison.OrdinalIgnoreCase)
               || message.Contains("browser check", StringComparison.OrdinalIgnoreCase)
               || message.Contains("just a moment", StringComparison.OrdinalIgnoreCase)
               || message.Contains("turnstile", StringComparison.OrdinalIgnoreCase)
               || message.Contains("cf_block", StringComparison.OrdinalIgnoreCase)
               || message.Contains("cf-ray", StringComparison.OrdinalIgnoreCase)
               || message.Contains("403", StringComparison.Ordinal)
               || message.Contains("forbidden", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTimeoutMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("timed out", StringComparison.OrdinalIgnoreCase)
               || message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
    }

    public const string CollectionsEmptyDetailDefault =
        "Be the first to publish your bookmarks.";

    public const string CollectionsEmptyDetailSearch =
        "No collections match your search.";

    public static string CouldNotLoad(string context, string? detail = null) =>
        string.IsNullOrWhiteSpace(detail)
            ? $"Could not load {context}."
            : $"Could not load {context}: {SanitizeDetail(detail)}";

    public static string SearchFailed(string detail) => $"Search failed: {SanitizeDetail(detail)}";

    public static string StartupError(string detail) => $"Startup error: {SanitizeDetail(detail)}";

    public static string SanitizeQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        var sanitized = StripControls(query.Trim());
        if (sanitized.Length > MaxQueryDisplayLength)
        {
            sanitized = sanitized[..MaxQueryDisplayLength] + "…";
        }

        return sanitized;
    }

    public static string SanitizeDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return string.Empty;
        }


        var redacted = Nf10.Desktop.Services.AppLogger.Redact(detail);
        var sanitized = StripControls(redacted.Trim());
        if (LooksLikeExceptionDetail(sanitized))
        {
            return "An unexpected error occurred. Try again.";
        }

        if (sanitized.Length > MaxDetailLength)
        {
            sanitized = sanitized[..MaxDetailLength] + "…";
        }

        return sanitized;
    }

    private static string FormatQuotedQuery(string? query)
    {
        var sanitized = SanitizeQuery(query);
        if (string.IsNullOrEmpty(sanitized))
        {
            return string.Empty;
        }

        var escaped = sanitized.Replace("\"", "'", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static string StripControls(string value)
    {
        var firstControl = -1;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                firstControl = i;
                break;
            }
        }

        if (firstControl < 0)
        {
            return value;
        }

        var builder = new System.Text.StringBuilder(value.Length - 1);
        builder.Append(value, 0, firstControl);
        for (var i = firstControl + 1; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static bool LooksLikeExceptionDetail(string detail) =>
        detail.Contains(" at ", StringComparison.Ordinal)
        || detail.Contains("Exception", StringComparison.OrdinalIgnoreCase)
        || detail.Contains("System.", StringComparison.Ordinal)
        || (detail.Contains('\\') && detail.Contains(".cs:", StringComparison.Ordinal));
}
