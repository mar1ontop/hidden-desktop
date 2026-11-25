using System.Text.RegularExpressions;

namespace Nf10.Desktop;


internal static partial class UsernamePolicy
{
    public const int UsernameMin = 3;
    public const int UsernameMax = 32;
    public const int DisplayNameMax = 48;

    public sealed record Result(bool Ok, string? Code = null, string? Message = null, string? Normalized = null);

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin", "administrator", "mod", "moderator", "support", "help", "hidden",
        "system", "root", "null", "undefined", "api", "staff", "official", "owner",
        "everyone", "here",
    };

    public static Result ValidateUsername(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Result(false, "empty", "Username is required.");
        }

        var trimmed = raw.Trim();
        if (trimmed.Length < UsernameMin)
        {
            return new Result(false, "too_short", $"Username must be at least {UsernameMin} characters.");
        }

        if (trimmed.Length > UsernameMax)
        {
            return new Result(false, "too_long", $"Username must be at most {UsernameMax} characters.");
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return new Result(false, "control_chars", "Username contains invalid characters.");
            }
        }

        if (UrlLikeRegex().IsMatch(trimmed) || trimmed.Contains(' ') || trimmed.Contains('.'))
        {
            return new Result(
                false,
                "link",
                "Usernames cannot contain links, domains, emails, or spaces. Use letters, numbers, and underscores only.");
        }

        var lower = trimmed.ToLowerInvariant();
        if (!UsernameCharsRegex().IsMatch(lower))
        {
            return new Result(
                false,
                "invalid_chars",
                "Username may only use letters, numbers, and underscores, and must start with a letter or number (3–32 characters).");
        }

        if (Reserved.Contains(lower) || lower.StartsWith("admin", StringComparison.Ordinal) || lower.StartsWith("mod_", StringComparison.Ordinal))
        {
            return new Result(false, "reserved", "That username is reserved. Please choose another.");
        }

        if (HateRegex().IsMatch(lower))
        {
            return new Result(false, "hate", "That username is not allowed.");
        }

        return new Result(true, Normalized: lower);
    }

    public static Result ValidateDisplayName(string? raw, string? fallbackUsername = null)
    {
        var text = string.IsNullOrWhiteSpace(raw) ? (fallbackUsername?.Trim() ?? string.Empty) : raw.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return new Result(false, "empty", "Display name is required.");
        }

        if (text.Length > DisplayNameMax)
        {
            return new Result(false, "too_long", $"Display name must be at most {DisplayNameMax} characters.");
        }

        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not '\t')
            {
                return new Result(false, "control_chars", "Display name contains invalid characters.");
            }
        }

        if (UrlLikeRegex().IsMatch(text) || HttpSchemeRegex().IsMatch(text) || WwwRegex().IsMatch(text))
        {
            return new Result(false, "link", "Display names cannot contain links, websites, or emails.");
        }

        if (HateRegex().IsMatch(text))
        {
            return new Result(false, "hate", "That display name is not allowed.");
        }

        return new Result(true, Normalized: text);
    }

    [GeneratedRegex(@"(?:https?|ftp|javascript|data)\s*:|www\.|\.[a-z]{2,}(?:/|$)|@|discord\.gg|t\.me", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlLikeRegex();

    [GeneratedRegex(@"https?:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpSchemeRegex();

    [GeneratedRegex(@"\bwww\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WwwRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_]{2,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernameCharsRegex();

    [GeneratedRegex(
        @"\b(?:nigger|nigga|niggah|n1gger|n1gga|niqqa|coon|kike|kyke|chink|gook|spic|spick|wetback|beaner|raghead|towelhead|faggot|tranny|retard|redskin|honky|cracker|1488)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HateRegex();
}
