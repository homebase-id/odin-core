using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Drives;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Profile;
using Odin.Services.PublicPage.Seo;
using Odin.Services.Membership.Connections;

namespace Odin.Services.PublicPage;

public class HomebaseSsrService(
    HomebaseProfileContentService profileContentService,
    FollowerService followerService,
    CircleNetworkService cn,
    HomebaseChannelContentService channelContentService,
    ILogger<HomebaseSsrService> logger)
{
    public void WriteHomeBodyContent(StringBuilder contentBuilder, PersonSchema person, IOdinContext odinContext)
    {
        var imageUrl = profileContentService.GetPublicImageUrl();
        contentBuilder.AppendLine($"<img src='{E(imageUrl)}' width='600'/>");
        WriteProfileHeader(contentBuilder, person);

        if (!string.IsNullOrEmpty(person.Bio))
        {
            contentBuilder.AppendLine($"<hr/>");
            contentBuilder.AppendLine($"<p>Bio: {E(person.Bio)}</p>");
        }

        CreateMenu(contentBuilder);
    }

    public async Task WriteConnectionsBodyContent(StringBuilder contentBuilder, PersonSchema person, IOdinContext odinContext)
    {
        WriteProfileHeader(contentBuilder, person);

        var count = Int32.MaxValue;
        if (odinContext.PermissionsContext?.HasPermission(PermissionKeys.ReadConnections) ?? false)
        {
            var result = await cn.GetConnectedIdentitiesAsync(count, null, odinContext);
            var connections = result.Results.Select(p => p.Redacted()).ToList();

            contentBuilder.AppendLine("<h3>My Connections</h3>");
            contentBuilder.AppendLine("<ul>");

            foreach (var identity in connections)
            {
                var odinId = identity.OdinId;
                var imageUrl = $"https://{odinId}/pub/image";
                contentBuilder.AppendLine("<li>");
                contentBuilder.AppendLine($"<img src=\"{E(imageUrl)}\" alt=\"Status\" width=\"24\" height=\"24\"" +
                                          $" style=\"vertical-align: middle; margin-right: 8px;\"/>");
                contentBuilder.AppendLine($"<a href='{E($"https://{odinId}/")}'>{E(odinId)}</a>");

                contentBuilder.AppendLine("  </li>");
            }

            contentBuilder.AppendLine("</ul>");
        }

        if (odinContext.PermissionsContext?.HasPermission(PermissionKeys.ReadWhoIFollow) ?? false)
        {
            var peopleIFollow = await followerService.GetIdentitiesIFollowAsync(count, null, odinContext);
            contentBuilder.AppendLine("<h3>Who I follow</h3>");
            contentBuilder.AppendLine("<ul>");

            foreach (var identity in peopleIFollow.Results)
            {
                var odinId = identity;
                var imageUrl = $"https://{odinId}/pub/image";
                contentBuilder.AppendLine("  <li>");

                contentBuilder.AppendLine($"<img src=\"{E(imageUrl)}\" alt=\"Status\" width=\"24\" " +
                                          $"height=\"24\" style=\"vertical-align: middle; margin-right: 8px;\"/>");
                contentBuilder.AppendLine($"<a href='{E($"https://{odinId}/")}'>{E(odinId)}</a>");
                contentBuilder.AppendLine("  </li>");
            }

            contentBuilder.AppendLine("</ul>");
        }

        CreateMenu(contentBuilder);
    }

    public async Task WriteLinksBodyContent(StringBuilder contentBuilder, PersonSchema person)
    {
        var links = await profileContentService.LoadLinks();

        WriteProfileHeader(contentBuilder, person);

        contentBuilder.AppendLine("<h3>My Links</h3>");
        contentBuilder.AppendLine("<ul>");
        foreach (var link in links)
        {
            contentBuilder.AppendLine("  <li>");
            contentBuilder.AppendLine($"    {Link(link.Url, link.Type)}");
            contentBuilder.AppendLine("  </li>");
        }

        contentBuilder.AppendLine("</ul>");
        CreateMenu(contentBuilder);
    }

    public async Task<bool> WriteAboutBodyContent(StringBuilder contentBuilder, PersonSchema person, IOdinContext odinContext)
    {
        WriteProfileHeader(contentBuilder, person, withSummary: false);

        var aboutSection = await profileContentService.LoadAboutSection(odinContext);
        if (null == aboutSection)
        {
            return false;
        }

        contentBuilder.AppendLine("<br/><hr/><br/>");

        contentBuilder.AppendLine("<h2>Status</h2>");
        foreach (var status in aboutSection.Status)
        {
            contentBuilder.AppendLine($"<p>{E(status)}</p>");
        }

        contentBuilder.AppendLine("<br/><hr/><br/>");

        contentBuilder.AppendLine("<h2>Bio</h2>");
        foreach (var bio in aboutSection.Bio)
        {
            try
            {
                if (!string.IsNullOrEmpty(bio))
                {
                    // An older bio is plain text, not JSON: ParseJson gives null for it, so it is shown encoded
                    var bodyHtml = HtmlSafe.ParseJson(bio) is { } json ? PlateRichTextParser.Parse(json) : E(bio);
                    contentBuilder.AppendLine($"<div>");
                    contentBuilder.Append(bodyHtml);
                    contentBuilder.AppendLine($"</div>");
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not parse bio in about section");
            }
        }

        contentBuilder.AppendLine("<br/><hr/><br/>");

        contentBuilder.AppendLine("<h2>ShortBio</h2>");
        foreach (var shortBio in aboutSection.ShortBio)
        {
            try
            {
                if (!string.IsNullOrEmpty(shortBio))
                {
                    contentBuilder.AppendLine($"<p>");
                    contentBuilder.Append(E(shortBio));
                    contentBuilder.AppendLine($"</p>");
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not parse shortBio in about section");
            }
        }

        contentBuilder.AppendLine("<br/><hr/><br/>");

        contentBuilder.AppendLine("<h2>Experience</h2>");
        foreach (var exp in aboutSection.Experience)
        {
            if (HtmlSafe.SafeUrl(exp.ImageUrl) is { } imageUrl)
            {
                contentBuilder.AppendLine($"<img src='{E(imageUrl)}'/>");
            }

            contentBuilder.AppendLine($"<h3>{E(exp.Title)}</h3>");
            try
            {
                if (!string.IsNullOrEmpty(exp.Description))
                {
                    // as the bio: a plain-text description is not JSON, and is shown encoded
                    var bodyHtml = HtmlSafe.ParseJson(exp.Description) is { } json ? PlateRichTextParser.Parse(json) : E(exp.Description);
                    contentBuilder.AppendLine($"<div>");
                    contentBuilder.Append(bodyHtml);
                    contentBuilder.AppendLine($"</div>");
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not parse an experience description in about section");
            }

            contentBuilder.AppendLine(Link(exp.Link, exp.Link));
            contentBuilder.AppendLine("<br/><hr/><br/>");
        }

        CreateMenu(contentBuilder);

        return true;
    }

    private const int MaxFeedItems = 20;

    /// <summary>RSS 2.0 feed of the latest public articles across all channels</summary>
    public async Task<string> BuildFeed(IOdinContext odinContext, CancellationToken cancellationToken)
    {
        var tenant = odinContext.Tenant.DomainName;
        var person = await profileContentService.LoadPersonSchema();
        var items = new List<RssItem>();

        // as the sitemap: a failure leaves a partial (cached) feed, not an error
        List<ChannelDefinition> channels = [];
        try
        {
            channels = await channelContentService.GetChannels(odinContext);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed loading the channels for the feed");
        }

        foreach (var channel in channels)
        {
            // one bad channel must not take the others with it
            try
            {
                // by drive alias, as a slug would scan every channel drive again
                var (posts, _) = await channelContentService.GetChannelPosts(
                    channel.DriveAlias.ToString(), odinContext, maxPosts: MaxFeedItems, includePayloadBody: false,
                    cancellationToken: cancellationToken, dataType: HomebaseChannelContentService.ArticleDataType);

                foreach (var post in posts.Where(p => p.Content.IsArticle))
                {
                    items.Add(new RssItem(MarkdownText.ToTitle(post.Content.Caption), RssFeed.PostUrl(tenant, channel.Slug, post.Content.UrlKey),
                        post.FileId.ToString(), ArticleBodyRenderer.Description(post.Content), post.PublishedDate.ToDateTimeOffset()));
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Failed rendering posts of channel {slug} in feed", channel.Slug);
            }
        }

        return RssFeed.Build(
            person?.Name ?? tenant,
            $"https://{tenant}/",
            person?.BioSummary ?? LinkPreviewDefaults.DefaultDescription,
            $"https://{tenant}/feed.xml",
            items.OrderByDescending(i => i.Published).Take(MaxFeedItems));
    }

    public async Task WriteSitemap(StringBuilder contentBuilder, IOdinContext odinContext)
    {
        // AbsoluteUri keeps an escaped segment escaped, which a <loc> needs (ToString() would unescape a slug's '&')
        string Page(string path) => new UriBuilder { Scheme = "https", Host = odinContext.Tenant, Path = path }.Uri.AbsoluteUri;

        string Template(string loc, DateTime? lastModified = null, string freq = "weekly")
        {
            // left out when the date isn't known: a made-up one teaches crawlers to ignore them all
            var lastmod = lastModified == null
                ? ""
                : $"\n                <lastmod>{lastModified.Value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}</lastmod>";
            var s = $@"
            <url>
                <loc>{loc}</loc>{lastmod}
                <changefreq>{freq}</changefreq>
                <priority>1.0</priority>
              </url>";
            return s;
        }

        contentBuilder.AppendLine("<?xml version='1.0' encoding='UTF-8'?>");
        contentBuilder.AppendLine("<urlset xmlns='http://www.sitemaps.org/schemas/sitemap/0.9'>");

        // the home, posts and channel pages list posts, so they change when their latest post does
        var channelEntries = new StringBuilder();
        DateTime? latestPost = null;

        try
        {
            var channels = await channelContentService.GetChannels(odinContext);

            foreach (var channel in channels)
            {
                var channelKey = channel.Slug;
                var (idList, _) = await channelContentService.GetChannelPostIds(channelKey, odinContext, 1000);
                DateTime? channelLatest = idList.Count == 0 ? null : idList.Max(p => p.modified.ToDateTime());
                latestPost = new[] { latestPost, channelLatest }.Max();
                channelEntries.AppendLine(Template(Page(ChannelPath(channelKey)), channelLatest));

                foreach (var (id, modified) in idList)
                {
                    // logger.LogDebug("Content: {id}|{slug}|{caption}", content.Id, content.Slug, content.Caption);
                    channelEntries.AppendLine(Template(
                        loc: RssFeed.PostUrl(odinContext.Tenant, channelKey, id),
                        lastModified: modified.ToDateTime(),
                        freq: "monthly"));
                }
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed rendering posts in sitemap");
        }

        contentBuilder.AppendLine(Template(Page("/"), latestPost));
        contentBuilder.AppendLine(Template(Page("/connections")));
        contentBuilder.AppendLine(Template(Page("/links")));
        contentBuilder.AppendLine(Template(Page("/about")));
        contentBuilder.AppendLine(Template(Page("/posts"), latestPost));
        contentBuilder.Append(channelEntries);

        contentBuilder.AppendLine("</urlset>");
    }

    /// <summary>The list of channels, for /posts</summary>
    public async Task WriteChannelListBody(StringBuilder contentBuilder, IOdinContext odinContext)
    {
        // as the feed: a failure leaves an empty list, not an error
        List<ChannelDefinition> channels = [];
        try
        {
            channels = await channelContentService.GetChannels(odinContext);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed loading the channels for the posts page");
        }

        foreach (var channel in channels)
        {
            contentBuilder.AppendLine("<div>");

            // Channel name with link to /posts/{slug}
            contentBuilder.AppendLine($"<h1><a href='{E(ChannelPath(channel.Slug))}'>{E(channel.Name ?? "")}</a></h1>");

            if (!string.IsNullOrWhiteSpace(channel.Description))
            {
                contentBuilder.AppendLine($"  <p>{E(channel.Description)}</p>");
            }

            contentBuilder.AppendLine("</div>");
            contentBuilder.AppendLine("<hr/>");
        }

        CreateMenu(contentBuilder);
    }

    public void WriteChannelPostListBody(string channelKey, ChannelDefinition thisChannel, StringBuilder contentBuilder,
        List<ChannelPost> posts)
    {
        contentBuilder.AppendLine($"<h1>{E(thisChannel.Name ?? "")}</h1>");

        foreach (var post in posts)
        {
            var content = post.Content;
            if (content == null)
            {
                continue;
            }

            var link = PostLink(channelKey, content.UrlKey);

            contentBuilder.AppendLine("<div>");

            var title = MarkdownText.ToTitle(content.Caption);

            // Title with link
            if (title.Length > 0)
            {
                contentBuilder.AppendLine($"  <h3><a href=\"{E(link)}\">{E(title)}</a></h3>");
            }

            // Abstract
            if (!string.IsNullOrWhiteSpace(content.Abstract))
            {
                contentBuilder.AppendLine($"  <p>{E(content.Abstract)}</p>");
            }

            // Image
            if (!string.IsNullOrWhiteSpace(post.ImageUrl) && title.Length > 0)
            {
                contentBuilder.AppendLine($"<a href=\"{E(link)}\">");
                contentBuilder.AppendLine(
                    $"  <img src=\"{E(post.ImageUrl)}\" alt=\"{E(title)}\" />");
                contentBuilder.AppendLine("</a>");
            }

            contentBuilder.AppendLine("</div>");
            contentBuilder.AppendLine("<hr/>"); // spacing between posts
        }

        CreateMenu(contentBuilder);
    }

    public async Task WritePostBodyContent(string channelKey, ChannelPost post,
        StringBuilder contentBuilder,
        IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        WritePostArticle(channelKey, post, contentBuilder);

        var (posts, _) = await channelContentService.GetChannelPosts(
            channelKey,
            odinContext,
            post.Content.UserDate,
            maxPosts: 10,
            includePayloadBody: false, // "See More" list only needs caption/slug/date from the header
            cancellationToken: cancellationToken);

        var otherPosts = posts.Where(p => p.FileId != post.FileId).ToList();

        contentBuilder.AppendLine($"<hr/>");
        contentBuilder.AppendLine($"<h3>See More ({otherPosts.Count} posts)</h3>");

        contentBuilder.AppendLine($"<ul>");
        foreach (var anovahPost in otherPosts)
        {
            var title = MarkdownText.ToTitle(anovahPost?.Content?.Caption);
            if (anovahPost?.Content != null &&
                !string.IsNullOrWhiteSpace(anovahPost.Content.UrlKey) &&
                title.Length > 0)
            {
                var link = PostLink(channelKey, anovahPost.Content.UrlKey);
                contentBuilder.AppendLine(
                    $"<li><a href=\"{E(link)}\">{E(title)}</a> ({anovahPost.Content.UserDate.GetValueOrDefault().ToDateTime()})</li>");
            }
        }

        contentBuilder.AppendLine($"</ul>");

        CreateMenu(contentBuilder);
    }

    /// <summary>
    /// The post itself: caption, image, abstract, date, body and comment preview. Every value from the post is encoded.
    /// </summary>
    internal void WritePostArticle(string channelKey, ChannelPost post, StringBuilder contentBuilder)
    {
        contentBuilder.AppendLine($"<h1>{E(MarkdownText.ToPlain(post.Content.Caption)).Replace("\n", "<br/>")}</h1>");
        if (!string.IsNullOrWhiteSpace(post.ImageUrl))
        {
            contentBuilder.AppendLine($"<img src='{E(post.ImageUrl)}' width='600'/>");
        }

        if (!string.IsNullOrWhiteSpace(post.Content.Abstract))
        {
            contentBuilder.AppendLine($"<p>{E(post.Content.Abstract)}</p>");
        }

        var published = post.PublishedDate.ToDateTimeOffset().UtcDateTime;
        contentBuilder.AppendLine(
            $"<p><time datetime='{published:s}Z'>{published.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}</time></p>");
        contentBuilder.AppendLine($"<hr/>");
        try
        {
            var bodyJson = Convert.ToString(post.Content.Body) ?? string.Empty;
            if (!string.IsNullOrEmpty(bodyJson))
            {
                var bodyHtml = ArticleBodyRenderer.Render(bodyJson, post.Content.BodyDoc, post.PayloadUrl);
                contentBuilder.AppendLine($"<div>");
                contentBuilder.Append(bodyHtml);
                contentBuilder.AppendLine($"</div>");
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to render the body of post {f} on channel [{ck}]", post.FileId, channelKey);
        }

        // the reaction preview renders even when the body could not
        try
        {
            if (null != post.ReactionSummary)
            {
                contentBuilder.AppendLine($"<h3>Comments {post.ReactionSummary.TotalCommentCount}</h3>");
                contentBuilder.AppendLine("<ul>");
                foreach (var comment in post.ReactionSummary.Comments ?? [])
                {
                    contentBuilder.AppendLine("<li>");
                    var href = $"<a href='{E($"https://{comment.OdinId}")}'>{E(comment.OdinId)}</a>";
                    var text = CommentText(comment);
                    contentBuilder.AppendLine(text == null
                        ? $"{href} ({comment.Updated.ToDateTime()})"
                        : $"{href} : {E(text)} ({comment.Updated.ToDateTime()})");

                    contentBuilder.AppendLine("<span>");
                    foreach (var reaction in comment.Reactions ?? [])
                    {
                        contentBuilder.AppendLine($"{E(reaction.ReactionContent)} ({reaction.Count})");
                    }

                    contentBuilder.AppendLine("</span>");

                    contentBuilder.AppendLine("</li>");
                }

                contentBuilder.AppendLine("</ul>");
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to render reaction summary");
        }
    }

    /// <summary>
    /// The body of a comment preview, whose content is the comment's JSON, {"body": "..."}; null when it is encrypted,
    /// empty, or has no string body
    /// </summary>
    private string CommentText(CommentPreview comment)
    {
        if (comment.IsEncrypted || string.IsNullOrEmpty(comment.Content))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(comment.Content);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                ? body.GetString()
                : null;
        }
        catch (JsonException e)
        {
            // not JSON: shown as is it could print raw JSON
            logger.LogWarning(e, "Comment preview {FileId} is not JSON; its text is left out", comment.FileId);
            return null;
        }
    }

    /// <summary>Encodes text or a quoted attribute value</summary>
    private static string E(string s) => HtmlSafe.Enc(s);

    /// <summary>The profile's name, status and, unless <paramref name="withSummary"/> is false, its summary</summary>
    internal static void WriteProfileHeader(StringBuilder contentBuilder, PersonSchema person, bool withSummary = true)
    {
        // An identity with no public profile card has no person
        if (person == null)
        {
            return;
        }

        contentBuilder.AppendLine($"<h1>{E(person.Name)}</h1>");
        contentBuilder.AppendLine($"<h2>{E(person.Status)}</h2>");
        if (withSummary && person.BioSummary != null)
        {
            contentBuilder.AppendLine($"<h3>Summary: {E(person.BioSummary)}</h3>");
        }
    }

    /// <summary>A link to an http(s) or mailto URL the owner wrote; any other (javascript:, data:) is shown as its text only</summary>
    internal static string Link(string url, string text) =>
        HtmlSafe.SafeUrl(url, allowMailto: true) is { } safe ? $"<a href='{E(safe)}'>{E(text)}</a>" : E(text);

    /// <summary>A post's page: the channel and the client-written slug escaped as path segments</summary>
    internal static string PostLink(string channelKey, string slug) => $"{ChannelPath(channelKey)}/{Segment(slug)}";

    /// <summary>A channel's page, its client-written slug escaped as a path segment</summary>
    private static string ChannelPath(string channelKey) => $"/posts/{Segment(channelKey)}";

    /// <summary>A path segment, escaped; "." and ".." too, which EscapeDataString leaves for a browser to resolve upwards</summary>
    private static string Segment(string value) => (value ?? "") switch
    {
        "." => "%2E",
        ".." => "%2E%2E",
        var v => Uri.EscapeDataString(v)
    };

    private static void CreateMenu(StringBuilder contentBuilder)
    {
        contentBuilder.AppendLine($"<ul>");
        contentBuilder.AppendLine("<li><a href='/posts'>See my Posts</a></li>");
        contentBuilder.AppendLine("<li><a href='/connections'>See my connections</a></li>");
        contentBuilder.AppendLine("<li><a href='/about'>About me</a></li>");
        contentBuilder.AppendLine("<li><a href='/links'>See my links</a></li>");
        contentBuilder.AppendLine($"</ul>");
    }
}