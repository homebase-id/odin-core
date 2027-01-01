#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Services.Apps;
using Odin.Services.Drives;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Sites;

namespace Odin.Services.Tests.PublicPage;

/// <summary>The data a page is sent with (#2441)</summary>
public class PageAnswersTests
{
    private const string Text = "</script><!-- <script>alert(1)</script> --> & \" ' \\ \u2028\u2029 æøå \U0001F600";

    /// <summary>Every field an owner or visitor can write in is JSON in JSON, or raw in the published file</summary>
    [Test]
    public void NothingInIt_CanEndTheElement_AndItReadsBackAsItWas()
    {
        var post = new SharedSecretEncryptedFileHeader
        {
            TargetDrive = new TargetDrive { Alias = Guid.NewGuid(), Type = Guid.NewGuid() },
            FileMetadata = new ClientFileMetadata
            {
                AppData = new() { Content = JsonSerializer.Serialize(new { caption = Text }) },
                ReactionPreview = new() { Comments = [new() { Content = Text, OdinId = Text }] }
            }
        };
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(new { body = Text }));
        var file = new PublicFile(post, new Dictionary<string, JsonElement> { [Text] = body.RootElement });
        // as the publisher writes it, and as a file of its own may have it: the characters themselves
        var siteData = $"[{{\"name\":{JsonSerializer.Serialize(Text)},\"raw\":\"{Text.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"}}]";

        var html = new PageAnswers
        {
            SiteData = siteData.ToUtf8ByteArray(),
            Posts = PageAnswers.CollectionOf([new QueryBatchResponse { Name = Text, SearchResults = [post] }]),
            Channel = file,
            Post = file,
            Following = new() { Results = [new() { OdinId = Text }], Cursor = Text }
        }.ToScript();

        const string start = "<script type=\"application/json\" id=\"page-data\">", end = "</script>";
        Assert.That(html, Does.StartWith(start).And.EndWith(end));
        var json = html[start.Length..^end.Length];
        Assert.That(json.IndexOfAny(['<', '>', '&', '\u2028', '\u2029']), Is.EqualTo(-1), json);

        var data = JsonDocument.Parse(json).RootElement;
        Assert.That(data.GetProperty("siteData")[0].GetProperty("name").GetString(), Is.EqualTo(Text));
        Assert.That(data.GetProperty("siteData")[0].GetProperty("raw").GetString(), Is.EqualTo(Text));
        Assert.That(data.GetProperty("post").GetProperty("payloads").GetProperty(Text).GetProperty("body").GetString(), Is.EqualTo(Text));
        Assert.That(data.GetProperty("following").GetProperty("results")[0].GetProperty("odinId").GetString(), Is.EqualTo(Text));
        var header = data.GetProperty("posts").GetProperty("results")[0].GetProperty("searchResults")[0].GetProperty("fileMetadata");
        Assert.That(header.GetProperty("reactionPreview").GetProperty("comments")[0].GetProperty("content").GetString(), Is.EqualTo(Text));
        Assert.That(JsonDocument.Parse(header.GetProperty("appData").GetProperty("content").GetString()!).RootElement.GetProperty("caption").GetString(), Is.EqualTo(Text));
    }

    /// <summary>The cursor goes by the row as well as the date, for posts of the same moment</summary>
    [Test]
    public void AnAnswerWithSomeOfThePosts_GoesOnRightAfterTheLastOne([Values] bool hasMore)
    {
        var drive = Guid.NewGuid();
        var files = new[] { 5000, 5000, 4000 }.Select(date => new SharedSecretEncryptedFileHeader
        {
            FileId = Guid.NewGuid(), FileMetadata = new ClientFileMetadata { AppData = new() { UserDate = new UnixTimeUtc(date) } }
        }).ToList();
        var posts = files.Select(file => new ChannelPost { FileId = file.FileId }).ToList();
        var page = new ChannelPage(drive, new QueryBatchResult
        {
            SearchResults = files, HasMoreRows = hasMore, IncludeMetadataHeader = true,
            Cursor = new QueryBatchCursor { pagingCursor = new TimeRowCursor(new UnixTimeUtc(4000), 7) },
            Records = files.Select((file, i) => new DriveMainIndexRecord { fileId = file.FileId, userDate = file.FileMetadata.AppData.UserDate!.Value, rowId = 9 - i }).ToList()
        }, posts);

        foreach (var (last, count, time, row) in new (ChannelPost?, int, long?, long?)[]
                 {
                     (null, 0, null, null), (posts[0], 1, 5000, 9), (posts[1], 2, 5000, 8), (posts[2], 3, 4000, 7)
                 })
        {
            var answer = page.AnswerUntil(last);
            Assert.That(answer.SearchResults.Select(file => file.FileId), Is.EqualTo(files.Take(count).Select(file => file.FileId)));
            var cursor = new QueryBatchCursor(answer.CursorState).pagingCursor;
            Assert.That((cursor?.Time.milliseconds, cursor?.rowId), Is.EqualTo((time, row)), $"after {count}");
            Assert.That(answer.HasMoreRows, Is.EqualTo(count < 3 || hasMore), $"after {count}");
            Assert.That(answer.Name, Is.EqualTo(drive.ToString("N")));
        }
    }

    /// <summary>A block that looks for pictures, or leaves out a post without anything to show, has the ones before it too: a cursor can't skip</summary>
    [TestCase("""{"kind":"posts","look":"list"}""", 11)]
    [TestCase("""{"kind":"posts","look":"list","limit":3}""", 4)]
    [TestCase("""{"kind":"posts","look":"cards"}""", 7)]
    [TestCase("""{"kind":"pictures","limit":1}""", 5)]
    [TestCase("""{"kind":"pictures"}""", 30)]
    public void AListHasThePosts_UpToTheLastOneItShows(string block, int expected)
    {
        var posts = Enumerable.Range(0, 40).Select(i => new ChannelPost
        {
            Content = new PostContent { Caption = i == 1 ? "" : $"Post {i}", UserDate = new UnixTimeUtc(1_000_000 - i) },
            IsWithoutText = i == 4, HasPicture = i == 4
        }).Take(PagePosts.Loaded).ToList();
        var channel = new ChannelPosts(new ChannelDefinition { Slug = "news", ShowOnHomePage = true, DriveAlias = Guid.NewGuid() }, PageTextTests.PageOf(posts));
        using var site = JsonDocument.Parse($$"""{"home":"home","pages":[{"address":"home","blocks":[{{block}}]}]}""");
        var page = PageOutline.At(site.RootElement, SiteReader.Read(site.RootElement), "/")!;

        var (together, perChannel) = new PagePosts([channel]).DrawnFirst(page.AllBlocks);

        Assert.That(perChannel, Is.Empty);
        Assert.That(together!.Values.Single(), Is.EqualTo(expected));
    }
}
