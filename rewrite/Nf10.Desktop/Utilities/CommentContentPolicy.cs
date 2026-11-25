using System;
using System.Text.RegularExpressions;

namespace Nf10.Desktop;

internal static partial class CommentContentPolicy
{
    public const int MaxLength = 500;

    public sealed record Result(bool Ok, string? Code = null, string? Message = null);

    public static Result Validate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new Result(false, "empty", "Comment cannot be empty.");
        }

        var text = raw.Trim();
        if (text.Length > MaxLength)
        {
            return new Result(false, "too_long", $"Comment is too long (max {MaxLength} characters).");
        }

        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not '\t' and not '\r' and not '\n')
            {
                return new Result(false, "control_chars", "Comment contains invalid characters.");
            }
        }

        if (SpamRepetitionRegex().IsMatch(text) || SpamWordRepetitionRegex().IsMatch(text))
        {
            return new Result(
                false,
                "spam",
                "Repetitive spam or character flooding is not allowed in comments.");
        }

        var normalized = NormalizeForInspection(text);
        bool Hit(Regex regex) => regex.IsMatch(text) || regex.IsMatch(normalized);

        if (Hit(UrlSchemeRegex()) || Hit(WwwRegex()) || Hit(BareDomainRegex())
            || Hit(Ipv4Regex()) || Hit(EmailRegex()) || Hit(MarkdownLinkRegex()))
        {
            return new Result(
                false,
                "link",
                "Links, websites, and email addresses are not allowed in comments.");
        }

        if (Hit(ObfuscatedLinkRegex()))
        {
            return new Result(
                false,
                "obfuscated_link",
                "Disguised or obfuscated links are not allowed in comments.");
        }

        if (Hit(InviteRegex()))
        {
            return new Result(
                false,
                "invite",
                "Invites and external chat links are not allowed in comments.");
        }

        if (Hit(HtmlTagRegex()))
        {
            return new Result(false, "html", "HTML or markup is not allowed in comments.");
        }

        if (Hit(HateSpeechRegex()))
        {
            return new Result(
                false,
                "hate",
                "Racist, bigoted, or hateful language is not allowed in comments.");
        }

        if (Hit(NsfwRegex()))
        {
            return new Result(
                false,
                "nsfw",
                "Sexual or NSFW language is not allowed in comments.");
        }

        return new Result(true);
    }

    public static bool TriggersServerWarning(string? code) =>
        code is "link" or "invite" or "html" or "nsfw" or "hate" or "obfuscated_link" or "control_chars" or "spam";

    private static string NormalizeForInspection(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        var s = input
            .Replace('．', '.')
            .Replace('･', '.')
            .Replace('•', '.')
            .Replace('·', '.')
            .Replace('․', '.')
            .Replace('‥', '.')
            .Replace('⁄', '/')
            .Replace('∕', '/');

        s = Regex.Replace(s, @"%2e", ".", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"%2f", "/", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"&#46;", ".", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"&#47;", "/", RegexOptions.IgnoreCase);

        s = Regex.Replace(s, @"[\u200B-\u200D\uFEFF\u00AD]", "");

        s = Regex.Replace(s, @"[\[\(\{]\s*(?:dot|\.)\s*[\]\)\}]", ".", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[\[\(\{]\s*(?:slash|\/)\s*[\]\)\}]", "/", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[\[\(\{]\s*(?:at|@)\s*[\]\)\}]", "@", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+dot\s+", ".", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+slash\s+", "/", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+at\s+", "@", RegexOptions.IgnoreCase);

        s = Regex.Replace(s, @"([a-z0-9])\s*\.\s*([a-z]{2,})\b", "$1.$2", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bh\s+t\s+t\s+p\s*s?\s*:\s*/\s*/", "https://", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bw\s+w\s+w\b", "www", RegexOptions.IgnoreCase);

        s = Regex.Replace(s, @"\bd1sc0rd\b", "discord", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\by0utub3\b", "youtube", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bt3l3gr4m\b", "telegram", RegexOptions.IgnoreCase);

        return s;
    }

    [GeneratedRegex(@"(?:https?|ftp|ftps|file|javascript|data|vbscript)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlSchemeRegex();

    [GeneratedRegex(@"\bwww\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WwwRegex();

    [GeneratedRegex(
        @"\b[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+\.(?:com|net|org|io|co|gg|me|tv|app|dev|xyz|info|biz|online|site|club|top|icu|click|link|live|store|shop|blog|page|zip|mov|ru|cn|tk|ml|ga|cf|gq|ly|to|cc|ws|pw|su|uk|us|de|fr|es|it|nl|pl|br|in|jp|kr|au|ca|edu|gov|mil|cfd|sbs|buzz|fun|space|fit|cyou)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareDomainRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"\b[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\[[^\]]*\]\s*\(\s*[^)]+\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(
        @"\b(?:hxxps?|h\s*t\s*t\s*p\s*s?)\b|\[\s*(?:dot|\.)\s*\]|\(\s*(?:dot|\.)\s*\)|\{\s*(?:dot|\.)\s*\}|\bdot\b|\bslash\b|\[\s*(?:slash|\/)\s*\]|\(\s*(?:slash|\/)\s*\)|\{\s*(?:slash|\/)\s*\}|\b[a-z0-9_-]+\s*[\.\s\[\(\{\]]*(?:com|net|org|io|co|gg|me|tv|app|dev|xyz|site|top|online|link|ru|tk|ml|cfd|sbs|buzz|fun|space|fit|icu|cyou|shop|store|live)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ObfuscatedLinkRegex();

    [GeneratedRegex(
        @"\b(?:discord(?:\.gg|\.com/invite|app\.com/invite)|t\.me|telegram\.me|chat\.whatsapp\.com)(?:/\S*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InviteRegex();

    [GeneratedRegex(@"</?[a-z][\s\S]*?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"(.)\1{14,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpamRepetitionRegex();

    [GeneratedRegex(@"\b(\w{2,})\s+(?:\1\s+){4,}\1\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpamWordRepetitionRegex();

    [GeneratedRegex(
        @"\b(?:porn|porno|pornhub|xvideos|xhamster|onlyfans|hentai|rule34|r34|nsfw|xxx|nude|nudes|naked|boobs|tits|pussy|cock|dick|penis|vagina|blowjob|handjob|cumshot|creampie|deepthroat|anal|orgasm|masturbat\w*|dildo|vibrator|escort|hooker|prostitut\w*|camgirl|sexcam|gooncave|fap|jerk\s*off|suck\s+my|eat\s+my)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NsfwRegex();

    [GeneratedRegex(
        @"\b(?:nigger|niggers|nigga|niggas|niggah|niggaz|nigguh|niggur|n1gger|n1gga|n1gg3r|nigg3r|niqqa|niqqer|knee\s*grow|kneegrow|coon|coons|jigaboo|jiggaboo|porch\s*monkey|porchmonkey|spearchucker|sambo|pickaninny|kike|kikes|kyke|hymie|heeb|heebs|chink|chinks|chinky|gook|gooks|zipperhead|slant\s*eye|slanteye|ching\s*chong|chingchong|spic|spics|spick|wetback|wetbacks|beaner|beaners|redskin|redskins|injun|injuns|squaw|raghead|ragheads|towelhead|towelheads|sand\s*nigg(?:er|a)|sandnigg(?:er|a)|camel\s*jockey|cameljockey|cracker|crackers|honky|honkie|whitey|gyppo|gypo|pikey|faggot|faggots|f@ggot|faqqot|tranny|trannies|retard|retards|retarded|heil\s*hitler|sieg\s*heil|1488|14/88|14\s*words)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HateSpeechRegex();
}
