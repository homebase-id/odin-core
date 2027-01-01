#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Core.Time;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.YouAuth;
using Odin.Services.Authorization.Acl;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Optimization.Cdn;

namespace Odin.Hosting.Tests.V2.PublicPage;

/// <summary>
/// The data a public page is sent with (#2441): what the browser app would get by asking, so that drawing the page asks the
/// API for nothing. How many posts each page has is in the shared fixture of PageTextTests.
/// </summary>
[TestFixture]
public class PageDataPageTests : PublicPageFixture
{
    private const string Newest = """{"home":"home","pages":[{"address":"home","blocks":[{"kind":"posts","look":"list"}]},{"address":"about","blocks":[{"kind":"bio"}]}]}""";

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    private static Task SaveSiteAsync(OwnerSession owner, string site) =>
        PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts, site = JsonNode.Parse(site) });

    internal static JsonNode DataIn(string html)
    {
        var element = Regex.Match(html, "<script type=\"application/json\" id=\"page-data\">(.*?)</script>", RegexOptions.Singleline);
        Assert.That(element.Success, Is.True, html);
        return JsonNode.Parse(element.Groups[1].Value)!;
    }

    private static async Task<JsonNode> DataOfAsync(HttpClient visitor, string path)
    {
        var response = await visitor.GetAsync(path);
        return DataIn(await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonNode> AskAsync(HttpClient visitor, Guid drive, string? cursor, int count, int? dataType = null)
    {
        var response = await visitor.PostAsJsonAsync($"/api/v2/drives/{drive}/files/query-batch", new
        {
            queryParams = new { fileType = new[] { 101 }, dataType = dataType == null ? null : new[] { dataType }, fileState = new[] { 1 } },
            resultOptionsRequest = new { maxRecords = count, cursorState = cursor, includeMetadataHeader = true, ordering = "newestFirst", sorting = "userDate" }
        });
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        return JsonNode.Parse(body)!;
    }

    private static async Task<UploadResult> PostAsync(OwnerSession owner, TargetDrive channel, string caption, long date)
    {
        var id = Guid.NewGuid();
        var metadata = PageTextPageTests.Metadata(101,
            OdinSystemSerializer.Serialize(new { type = "Tweet", caption, id = id.ToString("N"), slug = id.ToString("N"), channelId = channel.Alias }), tag: id);
        metadata.AppData.UserDate = new UnixTimeUtc(date);
        var response = await owner.V1.Drive.UploadNewMetadata(channel, metadata);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return response.Content!;
    }

    private static Guid NameOf(JsonNode? answer) => Guid.Parse(answer!["name"]!.GetValue<string>());

    private static List<string> CaptionsOf(JsonNode answer) => answer["searchResults"]!.AsArray()
        .Select(file => JsonNode.Parse(file!["fileMetadata"]!["appData"]!["content"]!.GetValue<string>())!["caption"]!.GetValue<string>()).ToList();

    /// <summary>Without what the API says null of, which the page leaves out, and the one thing of a file that only V2 answers and no web app reads</summary>
    private static JsonNode? WithoutNulls(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Where(p => p.Value != null && p.Key != "versionUpdated").Select(p => KeyValuePair.Create(p.Key, WithoutNulls(p.Value)))),
        JsonArray a => new JsonArray(a.Select(WithoutNulls).ToArray()),
        _ => node?.DeepClone()
    };

    private static void AssertSame(JsonNode? actual, JsonNode? expected, string what) =>
        Assert.That(WithoutNulls(actual)?.ToJsonString(), Is.EqualTo(WithoutNulls(expected)?.ToJsonString()), what);

    /// <summary>Over three channels whose posts lie between each other, some at the same moment as another and one without any</summary>
    [Test]
    public async Task AListOfPosts_HasTheNewest_AndGoingOnFromItsCursorsGivesEachPostOnce()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSiteAsync(owner, Newest);
        var channels = new List<TargetDrive>();
        foreach (var name in new[] { "busy", "quiet", "old" }) channels.Add(await PageTextPageTests.CreateChannelAsync(owner, name, name));
        var empty = await PageTextPageTests.CreateChannelAsync(owner, "empty", "empty");
        var now = UnixTimeUtc.Now().milliseconds;
        // pairs at the same moment, so that the tenth and the eleventh of them all can be too
        for (var i = 0; i < 14; i++) await PostAsync(owner, channels[0], $"busy {i}", now - i / 2 * 2 * 1000);
        for (var i = 0; i < 4; i++) await PostAsync(owner, channels[1], $"quiet {i}", now - i * 4000);
        for (var i = 0; i < 3; i++) await PostAsync(owner, channels[2], $"old {i}", now - 900_000 - i);
        using var visitor = Visitor();

        var answers = (await DataOfAsync(visitor, "/"))["posts"]!["results"]!.AsArray();

        Assert.That(answers.Select(NameOf),
            Is.EquivalentTo(channels.Append(empty).Select(c => c.Alias.Value)), "a channel without one of the newest says whether it has any");
        JsonNode AnswerOf(TargetDrive channel) => answers.First(a => NameOf(a) == channel.Alias.Value)!;
        Assert.That(answers.Sum(a => CaptionsOf(a!).Count), Is.EqualTo(10));
        Assert.That(CaptionsOf(AnswerOf(channels[2])), Is.Empty);
        Assert.That(AnswerOf(channels[2])["hasMoreRows"]!.GetValue<bool>(), Is.True);
        Assert.That(AnswerOf(empty)["hasMoreRows"]!.GetValue<bool>(), Is.False);

        foreach (var (channel, count) in new[] { (channels[0], 14), (channels[1], 4), (channels[2], 3), (empty, 0) })
        {
            var all = CaptionsOf(await AskAsync(visitor, channel.Alias, null, 100));
            Assert.That(all, Has.Count.EqualTo(count));
            var answer = AnswerOf(channel);
            var seen = CaptionsOf(answer);
            while (answer["hasMoreRows"]!.GetValue<bool>())
            {
                answer = await AskAsync(visitor, channel.Alias, answer["cursorState"]!.GetValue<string>(), 3);
                seen.AddRange(CaptionsOf(answer));
            }

            Assert.That(seen, Is.EqualTo(all), $"{all.FirstOrDefault()}: each once, in the order the API has them");
        }
    }

    [Test]
    public async Task EachPart_IsWhatTheApiAnswers()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSiteAsync(owner, Newest);
        var channel = await PageTextPageTests.CreateChannelAsync(owner, "News", "news");
        var now = UnixTimeUtc.Now().milliseconds;
        for (var i = 0; i < 12; i++) await PostAsync(owner, channel, $"post {i}", now - 1000 - i);
        var id = Guid.NewGuid();
        var metadata = PageTextPageTests.Metadata(101, OdinSystemSerializer.Serialize(new { type = "Article", caption = "Bread", id = id.ToString("N"), slug = "bread" }), tag: id);
        metadata.AppData.DataType = 300;
        metadata.AppData.UserDate = new UnixTimeUtc(now);
        metadata.AppData.UniqueId = new Guid(Convert.ToHexString(System.Security.Cryptography.MD5.HashData("bread".ToUtf8ByteArray())));
        metadata.AppData.PreviewThumbnail = new ThumbnailContent { PixelWidth = 1600, PixelHeight = 900, ContentType = "image/webp", Content = [1, 2, 3] };
        var text = new TestPayloadDefinition { Key = "pst_text", ContentType = "application/json", Content = """{"type":"Article","body":[{"type":"p","children":[{"text":"Flour </script> & time"}]}]}""".ToUtf8ByteArray() };
        var saved = await owner.V1.Drive.UploadNewFile(channel, metadata, new UploadManifest { PayloadDescriptors = [text.ToPayloadDescriptor()] }, [text]);
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var visitor = Visitor();
        var file = $"/api/v2/drives/{channel.Alias}/files/{saved.Content!.File.FileId}";

        var page = await DataOfAsync(visitor, "/posts/news/bread");
        AssertSame(page["siteData"], JsonNode.Parse(await visitor.GetStringAsync("/cdn/sitedata.json")), "the published file");
        AssertSame(page["post"]!["header"], JsonNode.Parse(await visitor.GetStringAsync($"{file}/header")), "the post");
        AssertSame(page["post"]!["payloads"]!["pst_text"], JsonNode.Parse(await visitor.GetStringAsync($"{file}/payload/pst_text")), "its full text");
        Assert.That(page["post"]!["header"]!["fileMetadata"]!["appData"]!["previewThumbnail"]!["pixelWidth"]!.GetValue<int>(), Is.EqualTo(1600));
        Assert.That(page["channel"]!["header"]!["fileMetadata"]!["appData"]!["content"]!.GetValue<string>(), Does.Contain("\"News\""));
        AssertSame(page["latestArticles"]!["searchResults"], (await AskAsync(visitor, channel.Alias, null, 4, dataType: 300))["searchResults"], "the latest articles");
        Assert.That(page["posts"], Is.Null, "no other than this page draws");

        var ofChannel = await DataOfAsync(visitor, "/posts/news");
        var asked = await AskAsync(visitor, channel.Alias, null, 10);
        var posts = ofChannel["channelPosts"]!["results"]!.AsArray().Single()!;
        AssertSame(posts["searchResults"], asked["searchResults"], "the channel's posts");
        Assert.That(posts["cursorState"]!.GetValue<string>(), Is.EqualTo(asked["cursorState"]!.GetValue<string>()));
        Assert.That(posts["hasMoreRows"]!.GetValue<bool>(), Is.True);
        Assert.That(ofChannel["channel"], Is.Not.Null);

        foreach (var without in new[] { "/about", "/links" })
        {
            var data = await DataOfAsync(visitor, without);
            Assert.That(data.AsObject().Select(p => p.Key), Is.EquivalentTo(new[] { "siteData", "isSignedOut" }), without);
        }
    }

    [Test]
    public async Task Connections_AreTheirFirstPage_AndNoOneWhenTheyAreClosed()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        await PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        await PeerFlow.CreatePeerDriveAsync(owner, sam, DrivePermission.Read, "a drive", allowAnonymousReads: false);
        await owner.Followers.FollowAsync(sam.Identity);
        using var visitor = Visitor();

        await owner.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.AnonymousVisitorsCanViewConnections, bool.FalseString);
        await owner.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.AnonymousVisitorsCanViewWhoIFollow, bool.FalseString);
        var closed = await DataOfAsync(visitor, "/connections");
        Assert.That(closed["connections"]!["results"]!.AsArray(), Is.Empty);
        Assert.That(closed["following"]!["results"]!.AsArray(), Is.Empty);
        Assert.That(closed.ToJsonString(), Does.Not.Contain(Identities.Sam));

        await owner.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.AnonymousVisitorsCanViewConnections, bool.TrueString);
        await owner.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.AnonymousVisitorsCanViewWhoIFollow, bool.TrueString);
        var open = await DataOfAsync(visitor, "/connections");
        var connected = JsonNode.Parse(await visitor.GetStringAsync("/api/v2/connections/connected?count=30"))!;
        // of the rest the app shows nothing
        foreach (var identity in connected["results"]!.AsArray()) identity!.AsObject().Remove("originalContactData");
        AssertSame(open["connections"], connected, "connections");
        var followed = JsonNode.Parse(await visitor.GetStringAsync("/api/v2/followers/identities-i-follow?count=30"))!;
        foreach (var identity in followed["results"]!.AsArray()) identity!.AsObject().Remove("followedAt");
        AssertSame(open["following"], followed, "who the owner follows");
        Assert.That(open["connections"]!["results"]!.AsArray(), Has.Count.EqualTo(1));
    }

    /// <summary>The same data for everyone, also when the owner asks; only whether the visitor is signed in differs</summary>
    [Test]
    public async Task ItHasOnlyWhatAnyoneMaySee_WhoeverAsks()
    {
        const string secret = "For friends only";
        var owner = await LoginAsOwner(Identities.Frodo);
        await SaveSiteAsync(owner, """{"home":"home","pages":[{"address":"home","blocks":[{"kind":"posts","look":"list"},{"kind":"posts","look":"rows"},{"kind":"channels"},{"kind":"connections"}]}]}""");
        var news = await PageTextPageTests.CreateChannelAsync(owner, "News", "news");
        await PageTextPageTests.PostAsync(owner, news, "For anyone");
        await PageTextPageTests.PostAsync(owner, news, $"{secret}: a post", AccessControlList.Connected);
        var closed = await PageTextPageTests.CreateChannelAsync(owner, $"{secret}: a channel", "closed", anyoneReads: false, visibleTo: AccessControlList.Connected);
        await PageTextPageTests.PostAsync(owner, closed, $"{secret}: its post");
        using var visitor = Visitor();
        using var browser = Visitor();

        foreach (var path in new[] { "/", "/posts/news", "/posts/closed", "/about", "/connections" })
        {
            var anyones = await DataOfAsync(visitor, path);
            Assert.That(anyones["isSignedOut"]!.GetValue<bool>(), Is.True, path);
            Assert.That(anyones.ToJsonString(), Does.Not.Contain(secret), path);

            foreach (var (cookie, value) in new[] { (SignInHttp.OwnerCookie, owner.Token.ToString()), (SignInHttp.HomeCookie, "anything") })
            {
                var response = await browser.SendAsync(SignInHttp.Request(HttpMethod.Get, Identities.Frodo, path, (cookie, Uri.EscapeDataString(value))));
                var owners = DataIn(await response.Content.ReadAsStringAsync());
                Assert.That(owners["isSignedOut"]!.GetValue<bool>(), Is.False, $"{path} with {cookie}");
                foreach (var answer in new[] { "posts", "channelPosts" }) AssertSame(WithoutTimes(owners[answer]), WithoutTimes(anyones[answer]), $"{path} with {cookie}");
                Assert.That(owners.ToJsonString(), Does.Not.Contain(secret), $"{path} with {cookie}");
            }
        }

        var posts = (await DataOfAsync(visitor, "/"))["posts"]!["results"]!.AsArray();
        Assert.That(posts.SelectMany(a => a!["searchResults"]!.AsArray()).Select(file => file!["serverMetadata"]), Is.All.Null);

        static JsonNode? WithoutTimes(JsonNode? answers)
        {
            foreach (var answer in answers?["results"]?.AsArray() ?? []) answer!.AsObject().Remove("queryTime");
            return answers;
        }
    }

    /// <summary>So that the app never shows one for a moment, to take it away when it knows</summary>
    [Test]
    public async Task EveryChannelOfThePublishedList_SaysWhetherItHasPosts()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var news = await PageTextPageTests.CreateChannelAsync(owner, "News", "news");
        await PageTextPageTests.PostAsync(owner, news, "A post");
        var empty = await PageTextPageTests.CreateChannelAsync(owner, "Nothing yet", "empty");
        var closed = await PageTextPageTests.CreateChannelAsync(owner, "Closed", "closed", anyoneReads: false);
        await PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        using var visitor = Visitor();

        var data = await DataOfAsync(visitor, "/");

        var published = data["siteData"]!.AsArray().SelectMany(section => section!["files"]!.AsArray())
            .Select(file => file!["header"]!["fileMetadata"]!["appData"]!).Where(appData => appData["fileType"]!.GetValue<int>() == 103)
            .Select(appData => Guid.Parse(appData["uniqueId"]!.GetValue<string>())).ToList();
        Assert.That(published, Is.EquivalentTo(new[] { news, empty, closed }.Select(c => c.Alias.Value)), "arrange");
        var answers = data["channelPosts"]!["results"]!.AsArray().ToDictionary(NameOf, a => a!["hasMoreRows"]!.GetValue<bool>());
        Assert.That(answers, Is.EquivalentTo(new Dictionary<Guid, bool> { [news.Alias.Value] = true, [empty.Alias.Value] = false, [closed.Alias.Value] = false }));
    }

    /// <summary>A list without one of its channels would be taken for all there is, so the app gets none and asks; the text has the rest</summary>
    [Test]
    public async Task WhenAChannelCannotBeRead_TheListsAreLeftForTheAppToAskFor()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        await PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        var news = await PageTextPageTests.CreateChannelAsync(owner, "News", "news");
        await PageTextPageTests.PostAsync(owner, news, "A post");
        using var visitor = Visitor();
        Assert.That((await DataOfAsync(visitor, "/"))["posts"], Is.Not.Null, "arrange");

        var broken = new TargetDrive { Alias = Guid.NewGuid(), Type = SystemDriveConstants.ChannelDriveType };
        await owner.Admin.CreateDrive(broken, "Broken", allowAnonymousReads: true);
        var saved = await owner.V1.Drive.UploadNewMetadata(broken, PageTextPageTests.Metadata(103, "not json"));
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        ExpectErrorLogEvent("Failed reading the definition of channel");

        var page = await visitor.GetStringAsync("/");
        Assert.That(page, Does.Contain("A post</a>"));
        var data = DataIn(page);
        Assert.That(data["posts"], Is.Null);
        Assert.That(data["channelPosts"], Is.Null);
        Assert.That(data["siteData"], Is.Not.Null);
    }

    /// <summary>A page that isn't drawn by the app from them has none: a free page, the placeholder of a site that is off, a card</summary>
    [Test]
    public async Task WhereThereIsNothingToDraw_ThereIsNoData()
    {
        var owner = await LoginAsOwner(Identities.Frodo);
        var theme = await PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.VerticalPosts });
        using var visitor = Visitor();
        foreach (var path in new[] { "/card", "/preview" }) Assert.That(await visitor.GetStringAsync(path), Does.Not.Contain("page-data"), path);

        await PageTextPageTests.SaveSettingsAsync(owner, new { themeId = PublicSiteTheme.Disabled }, theme);
        Assert.That(await visitor.GetStringAsync("/"), Does.Not.Contain("page-data"));
    }
}
