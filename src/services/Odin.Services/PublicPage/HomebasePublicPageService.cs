using System;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Services.Authorization;
using Odin.Services.Base;
using Odin.Services.Drives.Management;
using Odin.Services.PublicPage.FreePage;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Profile;
using Odin.Services.PublicPage.Seo;
using Odin.Services.PublicPage.Sites;
using static Odin.Services.Profile.ProfilePublishService;

namespace Odin.Services.PublicPage;

public class HomebasePublicPageService(
    ISystemLevel1Cache globalCache,
    ITenantLevel1Cache<HomebasePublicPageService> tenantCache,
    HomebaseProfileContentService profileContentService,
    HomebaseChannelContentService channelContentService,
    IHttpContextAccessor httpContextAccessor,
    HomebaseSsrService ssrService,
    PublicSiteSwitch publicSiteSwitch,
    PageTextService pageTextService,
    IDriveManager driveManager,
    TenantContext tenantContext,
    FreePageStore freePageStore,
    ILogger<HomebasePublicPageService> logger)
{
    private const string IndexFileKey = "link-preview-service-index-file";
    private const string GenericLinkPreviewCacheKey = "link-preview-service-index-file";

    // odin-js AUTO_LOGON_PARAM: /?youauth-logon=<identity>, as the feed links to an identity, signs that visitor in. Only
    // the browser app can do that, so it is sent instead of a free page; the visitor comes back without the query.
    private const string SignInQuery = "youauth-logon";

    const string IndexPlaceholder = "<!-- @@identifier-content@@ -->";
    const string TextPlaceholder = "<!-- @@page-text@@ -->";

    public const string NoWebPresenceHtml =
        "<!DOCTYPE html>" +
        "<html lang='en'>" +
        "<head>" +
        "<meta charset='utf-8'/>" +
        "<meta name='viewport' content='width=device-width, initial-scale=1'/>" +
        "<meta name='robots' content='noindex, nofollow'/>" +
        "<title>Homebase ID</title>" +
        "</head>" +
        "<body><p>This is a Homebase ID.</p></body>" +
        "</html>";

    public async Task WriteIndexFileAsync(string indexFilePath, IOdinContext odinContext)
    {
        try
        {
            var (state, site) = await publicSiteSwitch.GetStateAsync();
            switch (state)
            {
                case PublicSiteState.NotAllowed:
                    await WriteAsync(NoWebPresenceHtml);
                    return;

                case PublicSiteState.Disabled:
                    // The browser app still loads: it shows its own placeholder (with login, and the owner's
                    // link to pick a theme), and serves /card and the login callback. The head carries nothing
                    // of the profile, and isn't indexed.
                    await WriteAsync(await PrepareIndex(indexFilePath, noIndex: true));
                    return;
            }

            var request = httpContextAccessor.HttpContext.Request;
            if (site?.FreePageFileId is { } freePageFileId && request.Path == "/" && !request.Query.ContainsKey(SignInQuery) &&
                await TryWriteFreePageAsync(freePageFileId))
            {
                return;
            }

            await WriteEnhancedIndexAsync(indexFilePath, site, await AnonymousContextAsync(odinContext));
        }
        catch (OperationCanceledException)
        {
            // Request aborted (client disconnected); nothing left to write.
        }
        catch (Exception e)
        {
            logger.LogDebug("Total Failure creating link-preview.  Writing plain index: {message}", e.Message);
            await WriteFallbackIndex(indexFilePath);
        }
    }

    /// <summary>The homepage as the owner made it (<see cref="FreePages"/>), when the active site is such a page</summary>
    /// <param name="fileId">The page's file, as the settings name it: the page of another site is never sent</param>
    private async Task<bool> TryWriteFreePageAsync(Guid fileId)
    {
        if (await freePageStore.GetAsync(fileId) is not { } page)
        {
            return false;
        }

        var request = httpContextAccessor.HttpContext.Request;
        var response = httpContextAccessor.HttpContext.Response;

        // Of what is sent, not of when it was published: a visitor never keeps the page of another site for this one.
        // Weak, since the answer may be compressed on its way.
        var version = new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(page.Span))}\"", isWeak: true);
        response.Headers[HeaderNames.ETag] = version.ToString();
        response.Headers[HeaderNames.ContentSecurityPolicy] =
            FreePages.ContentSecurityPolicy($"{request.Scheme}://{request.Host.ToUriComponent()}");
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";

        if (EntityTagHeaderValue.TryParseList(request.Headers[HeaderNames.IfNoneMatch], out var known) &&
            known.Any(v => v.Compare(version, useStrongComparison: false)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }

        response.ContentType = "text/html; charset=utf-8";
        await response.Body.WriteAsync(page);
        return true;
    }

    /// <summary>The page is what anyone may see, whoever asks for it</summary>
    private async Task<IOdinContext> AnonymousContextAsync(IOdinContext odinContext)
    {
        var drives = await driveManager.GetAnonymousDrivesAsync(PageOptions.All, odinContext);
        var anonymous = new OdinContext { Tenant = tenantContext.HostOdinId, Caller = AnonymousPermissions.Caller() };
        anonymous.SetPermissionContext(AnonymousPermissions.Create(drives.Results, tenantContext.Settings, useTransitRead: false));
        return anonymous;
    }

    private async Task WriteEnhancedIndexAsync(string indexFilePath, PublishedSite site, IOdinContext odinContext)
    {
        if (await TryWritePostPreview(indexFilePath, site, odinContext))
        {
            return;
        }

        if (await TryWriteChannelPreview(indexFilePath, site, odinContext))
        {
            return;
        }

        await WriteGenericPreview(indexFilePath, site, odinContext);
    }

    private bool IsPostPath()
    {
        return IsPath("/posts");
    }

    private bool IsPath(string path)
    {
        var context = httpContextAccessor.HttpContext;
        return context.Request.Path.StartsWithSegments(path);
    }

    private async Task<bool> TryWriteChannelPreview(string indexFilePath, PublishedSite site, IOdinContext odinContext)
    {
        try
        {
            var (success, thisChannel, text) = await TryGetChannelData(odinContext);

            if (!success)
            {
                return false;
            }

            var person = await GeneratePersonSchema();

            var title = thisChannel.Name;
            var description = thisChannel.Description ?? LinkPreviewDefaults.DefaultDescription;

            var content = await PrepareIndexHtml(indexFilePath,
                title,
                ProfileImage(person),
                description,
                person,
                siteType: "website",
                robotsTag: "index, follow",
                PageTextLook.Main(text),
                site);

            await WriteAsync(content);
            return true;
        }
        catch (OdinClientException oce)
        {
            logger.LogDebug(oce, "Failed to parse channel definition: {code}", oce.ErrorCode.ToString());
            return false;
        }
        catch (OperationCanceledException)
        {
            // Client disconnected (or the request was aborted) mid-render; not a failure.
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to parse channel definition");
            return false;
        }
    }

    private async Task<bool> TryWritePostPreview(string indexFilePath, PublishedSite site, IOdinContext odinContext)
    {
        try
        {
            var (success, description, imageUrl, title, channelKey, postContent) = await TryGetPostData(odinContext);

            if (!success)
            {
                return false;
            }

            var context = httpContextAccessor.HttpContext;
            string odinId = context.Request.Host.Host;
            var person = await GeneratePersonSchema();

            if (string.IsNullOrEmpty(title))
            {
                title = $"{person?.Name ?? odinId} | {DataOrNull(postContent.ChannelName) ?? "Posts"}";
            }

            var image = string.IsNullOrEmpty(imageUrl)
                ? ProfileImage(person)
                : new PageImage(imageUrl, postContent.ImageWidth, postContent.ImageHeight, title);

            if (string.IsNullOrEmpty(description))
            {
                description = LinkPreviewDefaults.DefaultDescription;
            }

            var text = new StringBuilder();
            // one more segment is the page of one of its pictures
            var isPicture = context.Request.Path.Value!.TrimEnd('/').Split('/').Length > 4;
            await ssrService.WritePostBodyContent(channelKey, postContent, text, odinContext, isPicture, context.RequestAborted);

            var content = await PrepareIndexHtml(indexFilePath, title, image,
                description,
                person,
                siteType: "article",
                robotsTag: "index, follow",
                PageTextLook.Main(text.ToString()),
                site,
                ArticleSeo.From(postContent, person, odinId));

            await WriteAsync(content);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Client disconnected (or the request was aborted) mid-render; not a failure.
            throw;
        }
        catch (Exception e) when (e is OdinClientException or OdinSecurityException)
        {
            // The post link names a channel or post that doesn't resolve: a dead link, or a scanner's /posts/.git/...
            // One the visitor may not see answers the same, so a guess can't tell that it exists.
            // Anyone can send one, and no one can act on it, so it is not an error; the page falls back (#1700)
            logger.LogDebug(e, "Failed to parse post");
            httpContextAccessor.HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return false;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to parse post");
            return false;
        }
    }

    private async Task<(bool, ChannelDefinition thisChannel, string text)>
        TryGetChannelData(IOdinContext odinContext)
    {
        if (!IsPostPath())
        {
            return (false, null, null);
        }

        var context = httpContextAccessor.HttpContext;
        string path = context.Request.Path.Value;
        var segments = path?.TrimEnd('/').Split('/');
        if (segments is { Length: 3 }) // we have the channel key
        {
            string channelKey = segments[2];
            var thisChannel = await channelContentService.GetChannel(channelKey, odinContext);
            if (thisChannel == null)
            {
                // as an unknown post: the app shell is still served
                logger.LogDebug("No channel [{ChannelKey}]", channelKey);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return (false, null, null);
            }

            // the drive's own address, so a channel has one text whichever of its addresses was asked for
            var text = await tenantCache.GetOrSetAsync($"channel:{thisChannel.DriveAlias}:{thisChannel.Slug}:{thisChannel.Name}", async _ =>
            {
                // by drive alias, as a slug would scan every channel drive again
                var (posts, _) = await channelContentService.GetChannelPosts(
                    thisChannel.DriveAlias.ToString(), odinContext, includePayloadBody: false);
                var builder = new StringBuilder();
                ssrService.WriteChannelPostListBody(thisChannel, builder, posts);
                return builder.ToString();
            }, PageTextService.PostsAreKept);

            return (true, thisChannel, text);
        }

        return (false, null, null);
    }

    private async Task<(bool success, string description, string imageUrl, string title, string channelKey, ChannelPost content)>
        TryGetPostData(IOdinContext odinContext)
    {
        var context = httpContextAccessor.HttpContext;

        // React route is
        // <Route path="posts/:channelKey/:postKey" element={<PostDetail />} />

        if (!IsPostPath())
        {
            // logger.LogDebug("Path is not a posts path; falling back");
            return (false, null, null, null, null, null);
        }

        string path = context.Request.Path.Value;
        var segments = path?.TrimEnd('/').Split('/');
        if (segments is { Length: >= 4 }) // we have channel key and post key; get the post info
        {
            // segments[0] = ""  from the leading slash
            // segments[1] = "posts"
            string channelKey = segments[2];
            string postKey = segments[3];

            var (success, title, imageUrl, description, content) = await TryParsePostFile(channelKey, postKey, odinContext,
                context.RequestAborted);
            return (success, description, imageUrl, title, channelKey, content);
        }

        return (false, null, null, null, null, null);
    }

    private async Task<(bool success, string title, string imageUrl, string description, ChannelPost channelPost)> TryParsePostFile(
        string channelKey,
        string postKey,
        IOdinContext odinContext,
        CancellationToken cancellationToken)
    {
        var post = await channelContentService.GetPost(channelKey, postKey, odinContext, cancellationToken);
        if (null == post)
        {
            // the app shell is still served, so the browser app can show its own not-found page
            logger.LogInformation("No post {PostKey} on channel [{ChannelKey}]", postKey, channelKey);
            httpContextAccessor.HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return (false, null, null, null, null);
        }

        PostContent content = post.Content;
        string imageUrl = post.ImageUrl;
        return (true, MarkdownText.ToTitle(content.Caption), imageUrl, ArticleBodyRenderer.Description(content), post);
    }

    private async Task WriteGenericPreview(string indexFilePath, PublishedSite site, IOdinContext odinContext)
    {
        var data = await PrepareGenericPreview(indexFilePath, site, odinContext);
        await WriteAsync(data);
    }

    private async Task WriteFallbackIndex(string indexFilePath)
    {
        var cache = await tenantCache.GetOrSetAsync(
            GenericLinkPreviewCacheKey,
            _ => PrepareIndex(indexFilePath),
            TimeSpan.FromSeconds(30)
        );

        await WriteAsync(cache);
    }

    private async Task<string> PrepareIndex(string indexFilePath, bool noIndex = false)
    {
        var indexTemplate = await globalCache.GetOrSetAsync(
            IndexFileKey,
            _ => LoadIndexFileTemplate(indexFilePath),
            TimeSpan.FromSeconds(30));

        if (string.IsNullOrEmpty(indexTemplate))
        {
            throw new OdinSystemException("index contents read from cache or disk is empty");
        }

        var markup = PrepareHeadBuilder(LinkPreviewDefaults.DefaultTitle, LinkPreviewDefaults.DefaultDescription, "website",
            LinkPreviewDefaults.DefaultTitle, image: null, article: null);
        if (noIndex)
        {
            markup.Append("<meta name='robots' content='noindex, nofollow'/>\n");
        }

        var updatedContent = indexTemplate.Replace(IndexPlaceholder, markup.ToString());
        return updatedContent;
    }

    private StringBuilder PrepareHeadBuilder(string title, string description, string siteType, string siteName, PageImage image,
        ArticleSeo article)
    {
        return new StringBuilder(PageSeo.BuildMetaTags(title, description, siteName, siteType,
            SsrUrlHelper.CanonicalUrl(httpContextAccessor.HttpContext.Request), image, article));
    }

    private async Task<string> PrepareGenericPreview(string indexFilePath, PublishedSite site, IOdinContext odinContext)
    {
        var context = httpContextAccessor.HttpContext;
        string odinId = context.Request.Host.Host;

        var person = await GeneratePersonSchema();

        string suffix = LinkPreviewDefaults.DefaultTitle;
        string siteType = "profile";
        // the browser app owns every other path, so it is served there too, but it isn't a page to index
        var path = SsrUrlHelper.CanonicalPath(context.Request.Path.Value);
        // a post or channel that isn't a 404 is a real page that failed to render: noindex would drop it from the index
        var isFailedPost = IsPostPath() && context.Response.StatusCode != StatusCodes.Status404NotFound;
        var sitePage = site?.Site?.PageAt(path);
        string robotsTag = isFailedPost || OlderLayouts.Paths.Contains(path, StringComparer.OrdinalIgnoreCase) ||
                           // the home page has its own address too; the one at / is the page to index
                           (sitePage != null && sitePage.Address != site.Site.Home)
            ? "index, follow"
            : "noindex, nofollow";
        var description = DataOrNull(person?.BioSummary) ?? DataOrNull(person?.Bio) ?? LinkPreviewDefaults.DefaultDescription;

        if (IsPath("/links"))
        {
            suffix = "Links";
        }

        if (IsPath("/about"))
        {
            suffix = "About";
        }

        if (IsPath("/connections"))
        {
            suffix = "Connections";
        }

        if (path.Equals("/posts", StringComparison.OrdinalIgnoreCase))
        {
            suffix = "Posts";
        }

        var title = $"{person?.Name ?? odinId} | {suffix}";

        return await PrepareIndexHtml(indexFilePath, title, ProfileImage(person), description, person, siteType,
            robotsTag,
            PageTextLook.Main(await TryWriteTextAsync(site, path, odinContext), sitePage == null ? null : site.Site),
            site);
    }

    /// <summary>Without its text the page is still the browser app's</summary>
    private async Task<string> TryWriteTextAsync(PublishedSite site, string path, IOdinContext odinContext)
    {
        try
        {
            return site == null ? null : await pageTextService.WriteAsync(site, path, odinContext);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed to write the text of {Path}", path);
            return null;
        }
    }

    private string DataOrNull(string data)
    {
        return string.IsNullOrEmpty(data) ? null : data;
    }


    private PageImage ProfileImage(PersonSchema person) => new(profileContentService.GetPublicImageUrl(), Alt: person?.Name);

    private async Task<string> PrepareIndexHtml(string indexFilePath, string title, PageImage image, string description,
        PersonSchema person, string siteType, string robotsTag, string main, PublishedSite site, ArticleSeo article = null)
    {
        var siteName = DataOrNull(person?.Name) ?? httpContextAccessor.HttpContext.Request.Host.Host;
        var builder = PrepareHeadBuilder(title, description, siteType, siteName, image, article);
        builder.Append($"<link rel='canonical' href='{HttpUtility.HtmlEncode(SsrUrlHelper.CanonicalUrl(httpContextAccessor.HttpContext.Request))}' />\n");
        builder.AppendLine($"<meta name='robots' content='{robotsTag}' />");

        builder.Append(PrepareIdentityContent(person));
        if (site != null)
        {
            builder.Append(PageTextLook.Colors(site.Settings));
        }

        var indexTemplate = await globalCache.GetOrSetAsync(
            IndexFileKey,
            _ => LoadIndexFileTemplate(indexFilePath),
            TimeSpan.FromSeconds(30));

        var updatedContent = indexTemplate.Replace(IndexPlaceholder, builder.ToString())
            .Replace(TextPlaceholder, main);

        return updatedContent;
    }

    private string PrepareIdentityContent(PersonSchema person)
    {
        StringBuilder b = new StringBuilder(500);

        var context = httpContextAccessor.HttpContext;
        string odinId = context.Request.Host.Host;

        b.Append($"<meta property='profile:first_name' content='{HttpUtility.HtmlEncode(person?.GivenName)}'/>\n");
        b.Append($"<meta property='profile:last_name' content='{HttpUtility.HtmlEncode(person?.FamilyName)}'/>\n");
        b.Append($"<meta property='profile:username' content='{HttpUtility.HtmlEncode(context.Request.Host.ToString())}'/>\n");
        b.Append($"<link rel='webfinger' href='{context.Request.Scheme}://{odinId}/.well-known/webfinger?resource=acct:@{odinId}'/>\n");
        b.Append($"<link rel='did' href='{context.Request.Scheme}://{odinId}/.well-known/did.json'/>\n");
        b.Append("<script type='application/ld+json'>\n");

        var options = new JsonSerializerOptions(OdinSystemSerializer.JsonSerializerOptions!)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        b.Append(OdinSystemSerializer.Serialize(person, options) + "\n");
        b.Append("</script>");

        return b.ToString();
    }

    private async Task<PersonSchema> GeneratePersonSchema()
    {
        return await profileContentService.LoadPersonSchema();
    }

    private async Task<string> LoadIndexFileTemplate(string path)
    {
        var content = await File.ReadAllTextAsync(path);
        return content;
    }

    private async Task WriteAsync(string content)
    {
        var context = httpContextAccessor.HttpContext;
        context.Response.ContentType = MediaTypeNames.Text.Html;
        try
        {
            await context.Response.WriteAsync(content);
        }
        catch (IOException)
        {
            // ignore - socket closed
        }
        catch (OperationCanceledException)
        {
            // ignore - cancelled
        }
    }

    private static readonly string[] AllowedPaths =
    [
        "/posts",
        "/connections",
        "/links",
        "/about",
        "/sitemap.xml",
        "/feed.xml"
    ];

    /// <summary>
    /// Static so callers can test the path without first resolving this service (its dependency graph
    /// is expensive to build, and on most requests the answer is false).
    /// </summary>
    public static bool IsAllowedPath(PathString path)
    {
        foreach (var allowed in AllowedPaths)
        {
            if (path.StartsWithSegments(allowed))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsAllowedPath()
    {
        return IsAllowedPath(httpContextAccessor.HttpContext.Request.Path);
    }
}