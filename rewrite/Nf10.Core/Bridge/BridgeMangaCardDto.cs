using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;


public sealed class BridgeMangaCardDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("mangaId")]
    public string? MangaId { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("cover")]
    public string? Cover { get; set; }

    [JsonPropertyName("thumbnail")]
    public string? Thumbnail { get; set; }

    [JsonPropertyName("latestChapter")]
    public string? LatestChapter { get; set; }

    [JsonPropertyName("latest_chapter")]
    public string? LatestChapterSnake { get; set; }

    [JsonPropertyName("chapter")]
    public string? Chapter { get; set; }

    public string ResolveLatestChapterHint() =>
        ScraperBridgeJson.FirstNonEmpty(LatestChapter, LatestChapterSnake, Chapter);

    public string ResolveId() =>
        ScraperBridgeJson.ResolveSeriesId(Id, MangaId);

    public string ResolveImage() =>
        ScraperBridgeJson.ResolveCoverImage(Image, ImageUrl, Cover, Thumbnail);


    public string ResolveTitle() => ScraperBridgeJson.TrimOrEmpty(Title);
}
