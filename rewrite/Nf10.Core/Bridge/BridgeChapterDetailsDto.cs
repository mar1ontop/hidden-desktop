using System.Text.Json.Serialization;
using Nf10.Core.Models;

namespace Nf10.Core.Bridge;


public sealed class BridgeChapterDetailsDto
{
    private const int MaxSubtitleTracks = 16;
    private const int MaxSubtitleUrlLength = 8_192;
    private const int MaxSubtitleLabelLength = 128;

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("chapterId")]
    public string? ChapterId { get; set; }

    [JsonPropertyName("chapter_id")]
    public string? ChapterIdSnake { get; set; }

    [JsonPropertyName("mangaId")]
    public string? MangaId { get; set; }

    [JsonPropertyName("manga_id")]
    public string? MangaIdSnake { get; set; }

    private List<string> _pages = [];

    [JsonPropertyName("pages")]
    public List<string> Pages
    {
        get => _pages;
        set => _pages = value ?? [];
    }


    public string ResolveChapterId(string? fallbackChapterId = null)
    {
        var t = ScraperBridgeJson.TrimOrEmpty(Id);
        if (t.Length > 0) return t;
        t = ScraperBridgeJson.FirstNonEmpty(ChapterId, ChapterIdSnake);
        if (t.Length > 0) return t;
        return ScraperBridgeJson.TrimOrEmpty(fallbackChapterId);
    }


    public string ResolveMangaId(string? fallbackMangaId = null)
    {
        var resolved = ScraperBridgeJson.FirstNonEmpty(MangaId, MangaIdSnake);
        return resolved.Length > 0 ? resolved : ScraperBridgeJson.TrimOrEmpty(fallbackMangaId);
    }

    public IReadOnlyList<string> ResolvePages() => _pages;

    public const int MaxProseChars = 500_000;

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    public string ResolveText()
    {
        var value = ScraperBridgeJson.FirstNonEmpty(Text, Body);
        if (value.Length > MaxProseChars)
        {
            value = value[..MaxProseChars];
        }

        return value;
    }


    [JsonPropertyName("streamPageUrl")]
    public string? StreamPageUrl { get; set; }

    [JsonPropertyName("stream_page_url")]
    public string? StreamPageUrlSnake { get; set; }

    [JsonPropertyName("embedUrl")]
    public string? EmbedUrl { get; set; }

    [JsonPropertyName("embed_url")]
    public string? EmbedUrlSnake { get; set; }

    [JsonPropertyName("streamUrl")]
    public string? StreamUrl { get; set; }

    [JsonPropertyName("stream_url")]
    public string? StreamUrlSnake { get; set; }

    [JsonPropertyName("streamReferer")]
    public string? StreamReferer { get; set; }

    [JsonPropertyName("stream_referer")]
    public string? StreamRefererSnake { get; set; }

    [JsonPropertyName("hasSubtitles")]
    public bool? HasSubtitles { get; set; }

    [JsonPropertyName("has_subtitles")]
    public bool? HasSubtitlesSnake { get; set; }

    [JsonPropertyName("subtitleLanguage")]
    public string? SubtitleLanguage { get; set; }

    [JsonPropertyName("subtitle_language")]
    public string? SubtitleLanguageSnake { get; set; }

    private List<BridgeSubtitleTrackDto> _subtitles = [];


    [JsonPropertyName("subtitles")]
    public List<BridgeSubtitleTrackDto> Subtitles
    {
        get => _subtitles;
        set => _subtitles = value ?? [];
    }

    public string ResolveStreamPageUrl() =>
        ScraperBridgeJson.FirstNonEmpty(StreamPageUrl, StreamPageUrlSnake);

    public string ResolveEmbedUrl() =>
        ScraperBridgeJson.FirstNonEmpty(EmbedUrl, EmbedUrlSnake);

    public string ResolveStreamUrl() =>
        ScraperBridgeJson.FirstNonEmpty(StreamUrl, StreamUrlSnake);

    public string ResolveStreamReferer() =>
        ScraperBridgeJson.FirstNonEmpty(StreamReferer, StreamRefererSnake);

    public bool ResolveHasSubtitles(bool defaultValue = true)
    {
        if (HasSubtitles is bool b) return b;
        if (HasSubtitlesSnake is bool b2) return b2;
        return defaultValue;
    }

    public string ResolveSubtitleLanguage() =>
        ScraperBridgeJson.FirstNonEmpty(SubtitleLanguage, SubtitleLanguageSnake);

    public IReadOnlyList<SubtitleTrack> ResolveSubtitleTracks()
    {
        if (_subtitles.Count == 0)
        {
            return Array.Empty<SubtitleTrack>();
        }

        var resolved = new List<SubtitleTrack>(Math.Min(_subtitles.Count, MaxSubtitleTracks));
        var seenUrls = new HashSet<string>(MaxSubtitleTracks, StringComparer.OrdinalIgnoreCase);
        foreach (var track in _subtitles)
        {
            if (resolved.Count >= MaxSubtitleTracks)
            {
                break;
            }

            if (track is null)
            {
                continue;
            }

            var url = track.ResolveUrl();
            if (url.Length == 0
                || url.Length > MaxSubtitleUrlLength
                || ScraperBridgeJson.ContainsControlChars(url)
                || !seenUrls.Add(url))
            {
                continue;
            }

            resolved.Add(new SubtitleTrack
            {
                Url = url,
                Language = TruncateSubtitleText(track.ResolveLanguage()),
                Label = TruncateSubtitleText(track.ResolveLabel()),
                IsDefault = track.ResolveIsDefault(),
            });
        }

        return resolved;
    }

    private static string TruncateSubtitleText(string trimmedValue)
    {
        return trimmedValue.Length <= MaxSubtitleLabelLength ? trimmedValue : trimmedValue[..MaxSubtitleLabelLength];
    }
}


public sealed class BridgeSubtitleTrackDto
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("file")]
    public string? File { get; set; }

    [JsonPropertyName("src")]
    public string? Source { get; set; }

    [JsonPropertyName("lang")]
    public string? Language { get; set; }

    [JsonPropertyName("language")]
    public string? LanguageLong { get; set; }

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("default")]
    public bool? IsDefault { get; set; }

    public string ResolveUrl() => ScraperBridgeJson.FirstNonEmpty(Url, File, Source);

    public string ResolveLanguage() => ScraperBridgeJson.FirstNonEmpty(Language, LanguageLong);

    public string ResolveLabel() => ScraperBridgeJson.FirstNonEmpty(Label, Name);

    public bool ResolveIsDefault() => IsDefault is true;
}
