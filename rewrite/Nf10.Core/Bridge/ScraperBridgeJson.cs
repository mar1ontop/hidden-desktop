using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace Nf10.Core.Bridge;


public static class ScraperBridgeJson
{
    private static readonly string[] PlaceholderCoverTokens =
    [
        "placeholder",
        "blank.gif",
        "spacer.gif",
        "default-placeholder",
        "no-image",
        "noimage",
        "no_cover",
        "nocover",
        "missing-cover",
        "/thumbnail.jpg",
    ];

    private static readonly string[] BridgeErrorPropertyNames =
    [
        "error",
        "_error",
        "errorType",
        "error_type",
        "err",
    ];

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true,

        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static string NormalizePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        return json.Trim().TrimStart('\uFEFF');
    }


    public static string TrimOrEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? string.Empty : s.Trim();


    public static bool TryGetBridgeError(string? json, out string? message)
    {
        message = null;
        var normalized = NormalizePayload(json);
        if (normalized.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(normalized, DocumentOptions);
            return TryGetBridgeError(doc.RootElement, out message);
        }
        catch (JsonException)
        {

            return ContainsLegacyErrorMarkers(normalized);
        }
    }


    public static bool TryGetBridgeErrorWithDetail(string? json, out string? message, out string? errorCode, out double? retryAfterSeconds)
    {
        message = null;
        errorCode = null;
        retryAfterSeconds = null;
        var normalized = NormalizePayload(json);
        if (normalized.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(normalized, DocumentOptions);
            if (!TryGetBridgeError(doc.RootElement, out message))
            {
                return false;
            }

            TryGetBridgeErrorDetail(doc.RootElement, out errorCode, out retryAfterSeconds);
            return true;
        }
        catch (JsonException)
        {
            return ContainsLegacyErrorMarkers(normalized);
        }
    }

    public static bool TryGetBridgeErrorDetail(JsonElement root, out string? errorCode, out double? retryAfterSeconds)
    {
        errorCode = null;
        retryAfterSeconds = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty("errorCode", out var codeNode) && codeNode.ValueKind == JsonValueKind.String)
        {
            errorCode = codeNode.GetString();
        }
        else if (root.TryGetProperty("error_code", out var snakeNode) && snakeNode.ValueKind == JsonValueKind.String)
        {
            errorCode = snakeNode.GetString();
        }

        if (root.TryGetProperty("retryAfterSeconds", out var retryNode) && retryNode.ValueKind == JsonValueKind.Number && retryNode.TryGetDouble(out var seconds))
        {
            retryAfterSeconds = seconds;
        }
        else if (root.TryGetProperty("retry_after_seconds", out var snakeRetry) && snakeRetry.ValueKind == JsonValueKind.Number && snakeRetry.TryGetDouble(out var snakeSeconds))
        {
            retryAfterSeconds = snakeSeconds;
        }

        return !string.IsNullOrWhiteSpace(errorCode);
    }

    public static bool TryGetBridgeErrorDetail(string? json, out string? errorCode, out double? retryAfterSeconds)
    {
        errorCode = null;
        retryAfterSeconds = null;
        var normalized = NormalizePayload(json);
        if (normalized.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(normalized, DocumentOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("errorCode", out var codeNode) && codeNode.ValueKind == JsonValueKind.String)
            {
                errorCode = codeNode.GetString();
            }
            else if (root.TryGetProperty("error_code", out var snakeNode) && snakeNode.ValueKind == JsonValueKind.String)
            {
                errorCode = snakeNode.GetString();
            }

            if (root.TryGetProperty("retryAfterSeconds", out var retryNode) && retryNode.ValueKind == JsonValueKind.Number && retryNode.TryGetDouble(out var seconds))
            {
                retryAfterSeconds = seconds;
            }
            else if (root.TryGetProperty("retry_after_seconds", out var snakeRetry) && snakeRetry.ValueKind == JsonValueKind.Number && snakeRetry.TryGetDouble(out var snakeSeconds))
            {
                retryAfterSeconds = snakeSeconds;
            }

            return !string.IsNullOrWhiteSpace(errorCode);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryGetBridgeError(JsonElement root, out string? message)
    {
        message = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }


        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            return false;
        }


        foreach (var propertyName in BridgeErrorPropertyNames)
        {
            if (TryGetNonEmptyErrorNode(root, propertyName, out var errorNode)
                && TryFormatNonEmptyBridgeError(errorNode, out message))
            {
                return true;
            }
        }

        if (HasExplicitFailureFlag(root))
        {
            if (TryGetNonEmptyErrorNode(root, "message", out var e6)
                && TryFormatNonEmptyBridgeError(e6, out message))
            {
                return true;
            }

            message = "The scraper bridge reported an unsuccessful response.";
            return true;
        }

        return false;
    }

    private static bool HasExplicitFailureFlag(JsonElement root)
    {
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            return true;
        if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            return true;
        if (root.TryGetProperty("failed", out var failed) && failed.ValueKind is JsonValueKind.True)
            return true;
        return false;
    }

    private static bool ContainsLegacyErrorMarkers(string normalized) =>
        normalized.Contains("\"_error\"", StringComparison.Ordinal) ||
        normalized.Contains("\"error\"", StringComparison.Ordinal) ||
        normalized.Contains("\"errorType\"", StringComparison.Ordinal);

    private static bool TryGetNonEmptyErrorNode(JsonElement root, string propertyName, out JsonElement node)
    {
        if (root.TryGetProperty(propertyName, out node) &&
            node.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null)
        {
            return true;
        }
        node = default;
        return false;
    }

    private static bool TryFormatNonEmptyBridgeError(JsonElement errorNode, out string? message)
    {
        message = FormatBridgeErrorMessage(errorNode);
        return !string.IsNullOrWhiteSpace(message);
    }

    private static string? FormatBridgeErrorMessage(JsonElement errorNode) =>
        errorNode.ValueKind switch
        {
            JsonValueKind.String => errorNode.GetString(),
            JsonValueKind.Number => errorNode.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Object => errorNode.TryGetProperty("message", out var messageNode)
                ? FormatBridgeErrorMessage(messageNode)
                : errorNode.GetRawText(),
            _ => errorNode.GetRawText(),
        };

    public static bool TryDeserialize<T>(string? json, [NotNullWhen(true)] out T? value)
    {
        value = default;
        var normalized = NormalizePayload(json);
        if (normalized.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(normalized, DocumentOptions);
            if (TryGetBridgeError(doc.RootElement, out _))
            {
                return false;
            }

            value = doc.RootElement.Deserialize<T>(DeserializeOptions);
            return value is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }


    public static bool IsPlaceholderCoverUrl(string? url)
    {
        var trimmed = TrimOrEmpty(url);
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }


        foreach (var token in PlaceholderCoverTokens)
        {
            if (trimmed.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }


    public static string ResolveCoverImage(
        string? image = null,
        string? imageUrl = null,
        string? cover = null,
        string? thumbnail = null)
    {

        var t = TrimOrEmpty(image);
        if (t.Length > 0 && !IsPlaceholderCoverUrl(t)) return t;
        t = TrimOrEmpty(imageUrl);
        if (t.Length > 0 && !IsPlaceholderCoverUrl(t)) return t;
        t = TrimOrEmpty(cover);
        if (t.Length > 0 && !IsPlaceholderCoverUrl(t)) return t;
        t = TrimOrEmpty(thumbnail);
        if (t.Length > 0 && !IsPlaceholderCoverUrl(t)) return t;

        return string.Empty;
    }


    public static string FirstNonEmpty(string? a, string? b = null, string? c = null, string? d = null)
    {
        var t = TrimOrEmpty(a);
        if (t.Length > 0) return t;
        t = TrimOrEmpty(b);
        if (t.Length > 0) return t;
        t = TrimOrEmpty(c);
        if (t.Length > 0) return t;
        t = TrimOrEmpty(d);
        if (t.Length > 0) return t;
        return string.Empty;
    }


    public static string ResolveSeriesId(string? id = null, string? mangaId = null)
    {

        var t = TrimOrEmpty(id);
        if (t.Length > 0) return t;
        t = TrimOrEmpty(mangaId);
        if (t.Length > 0) return t;
        return string.Empty;
    }
}
