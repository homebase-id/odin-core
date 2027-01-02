#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Drives;
using Odin.Services.Membership.Connections;
using Odin.Services.PublicPage.Posts;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// What the browser app would ask for to draw the page it is sent with, each as the API answers it (odin-js common-app
/// pageData/): with it, opening a page asks the API for nothing. All of it is what anyone may ask for.
/// </summary>
public sealed class PageAnswers
{
    private static readonly JsonSerializerOptions Options = new(OdinSystemSerializer.JsonSerializerOptions!)
    {
        // what can end a script element or start a comment in it is encoded on the whole, below
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>sitedata.json, as it is published</summary>
    [JsonConverter(typeof(AsItIs))]
    public byte[]? SiteData { get; init; }

    /// <summary>The newest posts of the channels on the homepage, as far as the page shows them first; each goes on from its own cursor</summary>
    public QueryBatchCollectionResponse? Posts { get; set; }

    /// <summary>As <see cref="Posts"/>, of each channel the page shows by itself; also without any post, to tell whether there are</summary>
    public QueryBatchCollectionResponse? ChannelPosts { get; set; }

    /// <summary>The channel whose page it is, or whose post</summary>
    public PublicFile? Channel { get; set; }

    public PublicFile? Post { get; set; }

    /// <summary>The newest articles of the post's channel, to read next</summary>
    public QueryBatchResponse? LatestArticles { get; set; }

    public CursoredResult<RedactedIdentityConnectionRegistration>? Connections { get; set; }

    public CursoredResult<FollowEntry>? Following { get; set; }

    /// <summary>Set when the visitor sent no sign-in cookie, so that there is nothing to ask about it</summary>
    public bool IsSignedOut { get; set; }

    internal static QueryBatchCollectionResponse CollectionOf(IEnumerable<QueryBatchResponse> answers) => new() { Results = answers.ToList() };

    public string ToScript()
    {
        var json = new StringBuilder(JsonSerializer.Serialize(this, Options));

        // these are only ever inside a string of the JSON
        json.Replace("<", "\\u003C").Replace(">", "\\u003E").Replace("&", "\\u0026").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029");
        return $"<script type=\"application/json\" id=\"page-data\">{json}</script>";
    }

    /// <summary>JSON that is written already</summary>
    private sealed class AsItIs : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
            writer.WriteRawValue(value, skipInputValidation: true);
    }
}
