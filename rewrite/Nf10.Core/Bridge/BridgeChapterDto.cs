using System.Text.Json.Serialization;

namespace Nf10.Core.Bridge;


public sealed class BridgeChapterDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("chapterId")]
    public string? ChapterId { get; set; }

    [JsonPropertyName("chapter_id")]
    public string? ChapterIdSnake { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }


    public string ResolveId() =>
        ScraperBridgeJson.FirstNonEmpty(Id, ChapterId, ChapterIdSnake);


    public string ResolveName() =>
        ScraperBridgeJson.FirstNonEmpty(Name, Title);
}
