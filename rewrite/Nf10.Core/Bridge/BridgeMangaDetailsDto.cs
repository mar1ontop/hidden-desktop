using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;


public sealed class BridgeMangaDetailsDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("mangaId")]
    public string? MangaId { get; set; }

    [JsonPropertyName("manga_id")]
    public string? MangaIdSnake { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }

    [JsonPropertyName("cover")]
    public string? Cover { get; set; }

    [JsonPropertyName("thumbnail")]
    public string? Thumbnail { get; set; }

    public string ResolveImage() =>
        ScraperBridgeJson.ResolveCoverImage(Image, ImageUrl, Cover, Thumbnail);

    public string ResolveId() =>
        ScraperBridgeJson.FirstNonEmpty(Id, MangaId, MangaIdSnake);

    public string ResolveTitle() => ScraperBridgeJson.TrimOrEmpty(Title);

    public string ResolveDescription() => ScraperBridgeJson.TrimOrEmpty(Description);
}
