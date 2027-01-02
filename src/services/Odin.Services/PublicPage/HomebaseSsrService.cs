using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Profile;
using Odin.Services.PublicPage.Seo;
using Odin.Services.PublicPage.Sites;

namespace Odin.Services.PublicPage;

public class HomebaseSsrService(
    HomebaseProfileContentService profileContentService,
    HomebaseChannelContentService channelContentService,
    ILogger<HomebaseSsrService> logger)
{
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
                var posts = await channelContentService.GetChannelPosts(channel.DriveAlias, odinContext, maxPosts: MaxFeedItems,
                    cancellationToken: cancellationToken, dataType: HomebaseChannelContentService.ArticleDataType, readsOldPosts: true);

                foreach (var post in posts.Posts.Where(p => p.Content.IsArticle))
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

    /// <summary>What the website is, for an AI (<see cref="LlmsTxt"/>)</summary>
    public async Task<string> BuildLlmsTxt(IOdinContext odinContext) =>
        LlmsTxt.Build(odinContext.Tenant.DomainName, (await profileContentService.LoadPersonSchema()).Name);

    /// <param name="site">The active site when it is one in the block format, or null</param>
    public async Task WriteSitemap(StringBuilder contentBuilder, Site site, IOdinContext odinContext)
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

        List<ChannelDefinition> channels = [];
        try
        {
            channels = await channelContentService.GetChannels(odinContext);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed loading the channels for the sitemap");
        }

        foreach (var channel in channels)
        {
            // as the feed: one bad channel must not take the others with it
            try
            {
                var channelKey = channel.Slug;
                var idList = await channelContentService.GetChannelPostIds(channel.DriveAlias, odinContext, 1000);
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
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Failed rendering posts of channel {slug} in sitemap", channel.Slug);
            }
        }

        foreach (var path in PageOutline.IndexedPaths(site))
        {
            contentBuilder.AppendLine(Template(Page(path), path is "/" or "/posts" ? latestPost : null));
        }

        contentBuilder.Append(channelEntries);

        contentBuilder.AppendLine("</urlset>");
    }

    /// <summary>The text of a channel's page: its posts, and the links the page has above them</summary>
    public void WriteChannelPostListBody(ChannelDefinition thisChannel, StringBuilder contentBuilder, IReadOnlyList<ChannelPost> posts)
    {
        contentBuilder.AppendLine("<nav><a href=\"/\">Home</a> <a href=\"/posts\">Posts</a></nav>");
        contentBuilder.AppendLine($"<h1>{E(thisChannel.Name ?? "")}</h1>");
        if (!string.IsNullOrWhiteSpace(thisChannel.Description))
        {
            contentBuilder.AppendLine($"<p>{E(thisChannel.Description)}</p>");
        }

        foreach (var post in posts)
        {
            PageText.WriteListedPost(contentBuilder, thisChannel.Slug, post, rank: 2);
        }
    }

    /// <summary>The text of a post's page, with the links that page has: to its channel, and under an article to the latest ones</summary>
    /// <param name="isPicture">For the page of one of its pictures, which has the caption and not the whole post</param>
    /// <returns>The newest articles of the post's channel, when the page has the latest under it</returns>
    public async Task<ChannelPage> WritePostBodyContent(string channelKey, ChannelPost post,
        StringBuilder contentBuilder,
        IOdinContext odinContext,
        bool isPicture,
        CancellationToken cancellationToken)
    {
        // as odin-js RelatedArticles: of the channel's newest four articles the first three that aren't this one
        var latest = post.Content.IsArticle && !isPicture
            ? await channelContentService.GetChannelPosts(post.DriveAlias, odinContext, maxPosts: 4,
                cancellationToken: cancellationToken, dataType: HomebaseChannelContentService.ArticleDataType)
            : null;
        WritePost(channelKey, post, contentBuilder, latest?.Posts.Where(p => p.FileId != post.FileId).Take(3) ?? [], isPicture);
        return latest;
    }

    /// <param name="latest">The posts that are linked under it</param>
    internal void WritePost(string channelKey, ChannelPost post, StringBuilder contentBuilder, IEnumerable<ChannelPost> latest, bool isPicture)
    {
        var channelSlug = post.Channel?.Slug ?? channelKey;
        WritePostArticle(channelSlug, post, contentBuilder, isPicture);

        var channelLink = $"<a href=\"{E(ChannelPath(channelSlug))}\">{E(post.Channel?.Name ?? channelSlug)}</a>";
        contentBuilder.AppendLine(post.Content.IsArticle || isPicture
            ? $"<nav>{channelLink}</nav>"
            : $"<nav><a href=\"/\">Home</a> <a href=\"/posts\">Posts</a> {channelLink}</nav>");

        var items = latest
            .Select(p => (p.Content.UrlKey, Title: MarkdownText.ToTitle(p.Content.Caption)))
            .Where(p => !string.IsNullOrWhiteSpace(p.UrlKey) && p.Title.Length > 0)
            .Select(p => $"<li><a href=\"{E(PostLink(channelSlug, p.UrlKey))}\">{E(p.Title)}</a></li>")
            .ToList();
        if (items.Count > 0)
        {
            contentBuilder.AppendLine($"<h2>Latest posts</h2>\n<ul>{string.Concat(items)}</ul>");
        }
    }

    /// <summary>
    /// The post itself: caption, main picture, abstract, date, body and comment preview. Every value from the post is encoded.
    /// </summary>
    internal void WritePostArticle(string channelKey, ChannelPost post, StringBuilder contentBuilder, bool isPicture = false)
    {
        var caption = MarkdownText.ToPlain(post.Content.Caption);
        if (!string.IsNullOrWhiteSpace(caption))
        {
            contentBuilder.AppendLine($"<h1>{E(caption).Replace("\n", "<br/>")}</h1>");
        }

        if (!string.IsNullOrWhiteSpace(post.ImageUrl))
        {
            contentBuilder.AppendLine($"<img src=\"{E(post.ImageUrl)}\" alt=\"{E(MarkdownText.ToTitle(post.Content.Caption))}\"/>");
        }

        if (!isPicture && post.Content.IsArticle && !string.IsNullOrWhiteSpace(post.Content.Abstract))
        {
            contentBuilder.AppendLine($"<p>{E(post.Content.Abstract)}</p>");
        }

        var published = post.PublishedDate.ToDateTimeOffset().UtcDateTime;
        contentBuilder.AppendLine(
            $"<p><time datetime='{published:s}Z'>{published.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}</time></p>");
        if (!isPicture)
        {
            WriteBody(channelKey, post, contentBuilder);
        }

        var comments = (post.ReactionSummary?.Comments ?? []).Select(comment =>
        {
            var text = CommentText(comment);
            return $"<li><a href=\"{E($"https://{comment.OdinId}")}\">{E(comment.OdinId)}</a>{(text == null ? "" : $": {E(text)}")}</li>";
        }).ToList();
        if (comments.Count > 0)
        {
            contentBuilder.AppendLine($"<ul>{string.Concat(comments)}</ul>");
        }
    }

    private void WriteBody(string channelKey, ChannelPost post, StringBuilder contentBuilder)
    {
        try
        {
            var bodyJson = Convert.ToString(post.Content.Body) ?? string.Empty;
            if (!string.IsNullOrEmpty(bodyJson))
            {
                contentBuilder.AppendLine($"<div>{ArticleBodyRenderer.Render(bodyJson, post.Content.BodyDoc)}</div>");
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to render the body of post {f} on channel [{ck}]", post.FileId, channelKey);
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

    /// <summary>A post's page: the channel and the client-written slug escaped as path segments</summary>
    internal static string PostLink(string channelKey, string slug) => $"{ChannelPath(channelKey)}/{Segment(slug)}";

    /// <summary>A channel's page, its client-written slug escaped as a path segment</summary>
    internal static string ChannelPath(string channelKey) => $"/posts/{Segment(channelKey)}";

    /// <summary>A path segment, escaped; "." and ".." too, which EscapeDataString leaves for a browser to resolve upwards</summary>
    private static string Segment(string value) => (value ?? "") switch
    {
        "." => "%2E",
        ".." => "%2E%2E",
        var v => Uri.EscapeDataString(v)
    };
}
