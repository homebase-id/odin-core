using System.Text.Json;
using System.Text.Json.Serialization;
using Odin.Core.Time;

namespace Odin.Services.PublicPage.Posts;

// Modeled after the Article and PostContent in odin-js
// I only pulled in what is needed for link preview


public class PostContent
{
    [JsonPropertyName("id")] 
    public string Id { get; set; }

    [JsonPropertyName("channelId")] 
    public string ChannelId { get; set; }

    [JsonPropertyName("caption")] 
    public string Caption { get; set; }
    
    // Marked as ignore since we dont need this field. however I
    // do not want the deserializer to fail due to a missing member
    [JsonIgnore]
    [JsonPropertyName("captionAsRichText")]
    public object CaptionAsRichText { get; set; }
    
    [JsonPropertyName("abstract")]
    public string Abstract { get; set; }

    [JsonPropertyName("body")]
    public object Body { get; set; }
    
    /// <summary>
    /// Tiptap copy of the body, {format, doc, slateHash}; only valid while slateHash matches the stored body.
    /// Kept as raw JSON so a bodyDoc in an odd shape never fails the whole post; <see cref="ArticleBodyRenderer"/> checks it.
    /// </summary>
    [JsonPropertyName("bodyDoc")]
    public JsonElement? BodyDoc { get; set; }

    [JsonPropertyName("slug")] 
    public string Slug { get; set; }
    
    [JsonPropertyName("type")]
    //type: 'Article' | 'Media' | 'Tweet';
    public string Type { get; set; }

    [JsonPropertyName("primaryMediaFile")]
    public PrimaryMediaFile PrimaryMediaFile { get; set; }
    
    /// <summary>Kept as raw JSON so a readingTimeStats in an odd shape never fails the whole post; see <see cref="WordCount"/></summary>
    [JsonPropertyName("readingTimeStats")]
    public JsonElement? ReadingTimeStats { get; set; }

    /// <summary>readingTimeStats.words as a positive whole number, or null when it is missing or not a usable number</summary>
    [JsonIgnore]
    public int? WordCount =>
        ReadingTimeStats is { ValueKind: JsonValueKind.Object } stats &&
        stats.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Number &&
        words.TryGetDouble(out var count) && count is >= 1 and <= int.MaxValue
            ? (int)count
            : null;

    /// <summary>readingTimeStats.minutes as a positive whole number, or null when it is missing or not a usable number</summary>
    [JsonIgnore]
    public int? ReadingMinutes =>
        ReadingTimeStats is { ValueKind: JsonValueKind.Object } stats &&
        stats.TryGetProperty("minutes", out var minutes) && minutes.ValueKind == JsonValueKind.Number &&
        minutes.TryGetDouble(out var count) && count is >= 1 and <= int.MaxValue
            ? (int)count
            : null;

    [JsonIgnore]
    public UnixTimeUtc? UserDate { get; set; }

    [JsonIgnore]
    public bool IsArticle => string.Equals(Type, "Article", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The key in the post's URL, /posts/channel/key: its slug, or its id when the slug is missing or a GUID, as
    /// <see cref="HomebaseChannelContentService.GetPost"/> finds a GUID key by the id the post is tagged with
    /// </summary>
    [JsonIgnore]
    public string UrlKey => string.IsNullOrWhiteSpace(Slug) || System.Guid.TryParse(Slug, out _) ? Id : Slug.Trim();

}
