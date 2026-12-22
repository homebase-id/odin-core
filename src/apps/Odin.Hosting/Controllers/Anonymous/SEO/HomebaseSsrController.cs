using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Odin.Core.Exceptions;
using Odin.Hosting.Controllers.Base;
using Odin.Services.PublicPage;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Profile;
using Odin.Services.PublicPage.Seo;

namespace Odin.Hosting.Controllers.Anonymous.SEO;

[Route(LinkPreviewDefaults.SsrPath)]
[ApiController]
[RequirePublicWebPresence]
public class HomebaseSsrController(
    HomebaseSsrService ssrService,
    HomebaseProfileContentService profileContentService,
    HomebaseChannelContentService channelContentService,
    ILogger<HomebaseSsrController> logger) : OdinControllerBase
{
    [HttpGet("")]
    [HttpGet("home")]
    public async Task RenderHome()
    {
        var (head, person) = await BuildHeadSection();

        var contentBuilder = new StringBuilder();
        if (person != null)
        {
            ssrService.WriteHomeBodyContent(contentBuilder, person, WebOdinContext);
        }

        await WriteContent(head, contentBuilder.ToString());
    }

    [HttpGet("connections")]
    public async Task RenderConnections()
    {
        var (head, person) = await BuildHeadSection(suffix: "Connections");
        var contentBuilder = new StringBuilder();
        await ssrService.WriteConnectionsBodyContent(contentBuilder, person, WebOdinContext);
        await WriteContent(head, contentBuilder.ToString());
    }

    [HttpGet("links")]
    public async Task RenderLinks()
    {
        var (head, person) = await BuildHeadSection(suffix: "Links");
        var contentBuilder = new StringBuilder();
        await ssrService.WriteLinksBodyContent(contentBuilder, person);

        await WriteContent(head, contentBuilder.ToString());
    }

    [HttpGet("about")]
    public async Task RenderAbout()
    {
        var (head, person) = await BuildHeadSection(suffix: "About");

        var contentBuilder = new StringBuilder();
        await ssrService.WriteAboutBodyContent(contentBuilder, person, WebOdinContext);

        await WriteContent(head, contentBuilder.ToString());
    }

    [HttpGet("posts")]
    public async Task RenderChannelList()
    {
        var (head, _) = await BuildHeadSection(suffix: "Posts", siteType: "website");

        var contentBuilder = new StringBuilder();
        await ssrService.WriteChannelListBody(contentBuilder, WebOdinContext);
        await WriteContent(head, contentBuilder.ToString());
    }

    [HttpGet("posts/{channelKey}")]
    public async Task RenderPostsOnChannel(string channelKey)
    {
        if (string.IsNullOrWhiteSpace(channelKey))
        {
            throw new OdinClientException("Missing channel key");
        }

        var thisChannel = await channelContentService.GetChannel(channelKey, WebOdinContext);
        if (thisChannel == null)
        {
            logger.LogDebug("No channel [{ChannelKey}]", channelKey);
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var (head, _) = await BuildHeadSection(suffix: "Posts", siteType: "website");
        // by drive alias, as a slug would scan every channel drive again
        var (posts, _) = await channelContentService.GetChannelPosts(
            thisChannel.DriveAlias.ToString(), WebOdinContext, includePayloadBody: false);

        var contentBuilder = new StringBuilder();
        ssrService.WriteChannelPostListBody(channelKey, thisChannel, contentBuilder, posts);

        await WriteContent(head, contentBuilder.ToString());
    }
    
    [HttpGet("posts/{channelKey}/{postKey}")]
    public async Task RenderPostDetail(string channelKey, string postKey)
    {
        if (string.IsNullOrWhiteSpace(channelKey) || string.IsNullOrWhiteSpace(postKey))
        {
            throw new OdinClientException("Missing channel or post key");
        }

        ChannelPost post;
        try
        {
            post = await channelContentService.GetPost(channelKey, postKey, WebOdinContext, HttpContext.RequestAborted);
        }
        catch (Exception e) when (e is OdinClientException or OdinSecurityException)
        {
            // an unknown channel, or a channel or post the visitor may not see: as on the public page
            logger.LogDebug(e, "Can't read post {PostKey} on channel [{ChannelKey}]", postKey, channelKey);
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (post == null)
        {
            logger.LogInformation("No post {PostKey} on channel [{ChannelKey}]", postKey, channelKey);
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // We need the post title in the tab title xxx
        var caption = MarkdownText.ToTitle(post.Content.Caption);
        string suffix = DataOrNull(caption) ?? DataOrNull(post.ChannelName) ?? "Posts";
        var (head, _) = await BuildHeadSection(suffix: suffix, siteType: "article", post: post);

        var contentBuilder = new StringBuilder();
        await ssrService.WritePostBodyContent(channelKey, post, contentBuilder, WebOdinContext, HttpContext.RequestAborted);
        await WriteContent(head, contentBuilder.ToString());
    }

    private async Task<(string head, PersonSchema person)> BuildHeadSection(
        string suffix = LinkPreviewDefaults.DefaultTitle,
        string siteType = "profile",
        ChannelPost post = null)
    {
        var person = await profileContentService.LoadPersonSchema();
        var title = $"{person?.Name ?? WebOdinContext.Tenant} | {suffix}";
        var description = DataOrNull(person?.BioSummary) ?? DataOrNull(person?.Bio) ?? LinkPreviewDefaults.DefaultDescription;
        // the post's own image and description win over the profile's
        var image = post?.ImageUrl != null
            ? new PageImage(post.ImageUrl, post.ImageWidth, post.ImageHeight, MarkdownText.ToTitle(post.Content.Caption))
            : new PageImage(profileContentService.GetPublicImageUrl(), Alt: person?.Name);
        description = ArticleBodyRenderer.Description(post?.Content) ?? description;
        var article = ArticleSeo.From(post, person, WebOdinContext.Tenant.DomainName);

        var head = LayoutBuilder.BuildHeadContent(title, description, siteType, image, person, HttpContext, WebOdinContext, article);
        return (head.ToString(), person);
    }

    private string DataOrNull(string data)
    {
        return string.IsNullOrEmpty(data) ? null : data;
    }

    private async Task WriteContent(string head, string body)
    {
        var html = LayoutBuilder.Wrap(head, body);
        Response.ContentType = "text/html; charset=utf-8";
        await Response.WriteAsync(html);
    }
}