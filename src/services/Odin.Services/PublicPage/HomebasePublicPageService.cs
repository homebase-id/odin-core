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
using Odin.Core.Exceptions;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authentication.YouAuth;
using Odin.Services.Base;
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
    LinkPreviewAuthenticationService authenticationService,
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

    public async Task WriteIndexFileAsync(string indexFilePath)
    {
        try
        {
            var request = httpContextAccessor.HttpContext.Request;
            var (state, site) = await publicSiteSwitch.GetStateAsync();

            // While the settings can't be read, any address may be a page of the site
            var mayBePage = state == PublicSiteState.Shown && (site == null || site.Site?.PageAt(request.Path.Value!) != null);
            if (!mayBePage && !AppRoutes.Has(request.Path))
            {
                // what is written is the same: the browser app shows its own not-found page
                httpContextAccessor.HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            }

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

            if (site?.FreePageFileId is { } freePageFileId && request.Path == "/" && !request.Query.ContainsKey(SignInQuery) &&
                await TryWriteFreePageAsync(freePageFileId))
            {
                return;
            }

            // the page is what anyone may see, whoever asks for it
            await WriteEnhancedIndexAsync(indexFilePath, site, await authenticationService.GetAnonymousContextAsync());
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

    private async Task WriteEnhancedIndexAsync(string indexFilePath, PublishedSite site, IOdinContext odinContext)
    {
        var isKnown = true;
        try
        {
            if (await TryWritePostPreview(indexFilePath, site, odinContext) ||
                await TryWriteChannelPreview(indexFilePath, site, odinContext))
            {
                return;
            }
        }
        catch (UnreadableChannelException e)
        {
            // that a channel can't be read is logged where it is read; this address is anyone's guess
            logger.LogDebug(e, "No channel for {Path}", httpContextAccessor.HttpContext.Request.Path);
            isKnown = false;
        }

        await WriteGenericPreview(indexFilePath, site, odinContext, isKnown);
    }

    private bool IsPostPath()
    {
        return IsPath("/posts") && AppRoutes.Has(httpContextAccessor.HttpContext.Request.Path);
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
            var (success, thisChannel, page, text) = await TryGetChannelData(odinContext);

            if (!success)
            {
                return false;
            }

            var person = await GeneratePersonSchema();
            var answers = await pageTextService.GetAnswersAsync();
            answers.Channel = thisChannel.File;
            answers.ChannelPosts = PageAnswers.CollectionOf([page.Answer()]);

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
                site,
                answers);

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
        catch (Exception e) when (e is not UnreadableChannelException)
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
                title = $"{person?.Name ?? odinId} | {DataOrNull(postContent.Channel?.Name) ?? "Posts"}";
            }

            var image = string.IsNullOrEmpty(imageUrl)
                ? ProfileImage(person)
                : new PageImage(imageUrl, postContent.ImageWidth, postContent.ImageHeight, title);

            if (string.IsNullOrEmpty(description))
            {
                description = LinkPreviewDefaults.DefaultDescription;
            }

            var text = new StringBuilder();
            var segments = context.Request.Path.Value!.TrimEnd('/').Split('/');
            // one more segment is the page of one of its pictures
            var isPicture = segments.Length > 4;
            var latest = await ssrService.WritePostBodyContent(channelKey, postContent, text, odinContext, isPicture, context.RequestAborted);

            var answers = await pageTextService.GetAnswersAsync();
            answers.Channel = postContent.Channel?.File;
            answers.Post = postContent.File;
            answers.LatestArticles = latest?.Answer();

            var content = await PrepareIndexHtml(indexFilePath, title, image,
                description,
                person,
                siteType: "article",
                robotsTag: "index, follow",
                PageTextLook.Main(text.ToString()),
                site,
                answers,
                ArticleSeo.From(postContent, person, odinId),
                // one address for a post that opens at several: by its id, by its channel's
                canonicalPath: HomebaseSsrService.PostLink(postContent.Channel?.Slug ?? channelKey, postContent.Content.UrlKey ?? segments[3]) +
                               string.Concat(segments.Skip(4).Select(segment => "/" + Uri.EscapeDataString(segment))));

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
        catch (Exception e) when (e is not UnreadableChannelException)
        {
            logger.LogError(e, "Failed to parse post");
            return false;
        }
    }

    private async Task<(bool, ChannelDefinition thisChannel, ChannelPage page, string text)>
        TryGetChannelData(IOdinContext odinContext)
    {
        if (!IsPostPath())
        {
            return (false, null, null, null);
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
                return (false, null, null, null);
            }

            var text = new StringBuilder();
            var page = await channelContentService.GetChannelPosts(thisChannel.DriveAlias, odinContext, PagePosts.FirstOfList);
            ssrService.WriteChannelPostListBody(thisChannel, text, page.Posts);

            return (true, thisChannel, page, text.ToString());
        }

        return (false, null, null, null);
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

    private async Task WriteGenericPreview(string indexFilePath, PublishedSite site, IOdinContext odinContext, bool isKnown)
    {
        var data = await PrepareGenericPreview(indexFilePath, site, odinContext, isKnown);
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
            LinkPreviewDefaults.DefaultTitle, SsrUrlHelper.CanonicalUrl(httpContextAccessor.HttpContext.Request), image: null, article: null);
        if (noIndex)
        {
            markup.Append("<meta name='robots' content='noindex, nofollow'/>\n");
        }

        var updatedContent = indexTemplate.Replace(IndexPlaceholder, markup.ToString());
        return updatedContent;
    }

    private StringBuilder PrepareHeadBuilder(string title, string description, string siteType, string siteName, string url, PageImage image,
        ArticleSeo article)
    {
        return new StringBuilder(PageSeo.BuildMetaTags(title, description, siteName, siteType, url, image, article));
    }

    /// <param name="isKnown">False when it can't be told whether there is such a page</param>
    private async Task<string> PrepareGenericPreview(string indexFilePath, PublishedSite site, IOdinContext odinContext, bool isKnown)
    {
        var context = httpContextAccessor.HttpContext;
        string odinId = context.Request.Host.Host;

        var person = await GeneratePersonSchema();

        string suffix = LinkPreviewDefaults.DefaultTitle;
        string siteType = "profile";
        // the browser app owns every other path, so it is served there too, but it isn't a page to index
        var path = SsrUrlHelper.CanonicalPath(context.Request.Path.Value);
        var page = site?.Site?.PageAt(path);
        // a post or channel that isn't a 404 is a real page that failed to render: noindex would drop it from the index
        var isFailedPost = IsPostPath() && context.Response.StatusCode != StatusCodes.Status404NotFound;
        string robotsTag = !isKnown ? null
            : isFailedPost || page != null || PageOutline.IndexedPaths(site?.Site).Contains(path, StringComparer.OrdinalIgnoreCase) ? "index, follow"
            // without the settings it may be a page of the owner's site
            : site == null ? null : "noindex, nofollow";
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

        var isHome = page != null && page.Address == site.Site.Home;
        if (page != null)
        {
            // as odin-js ActiveSite
            suffix = isHome ? LinkPreviewDefaults.DefaultTitle : page.Title;
        }

        var title = $"{person?.Name ?? odinId} | {suffix}";

        // a card, and a profile as another site shows it, aren't pages of this one: they ask for what they need
        var answers = page == null && (IsPath("/card") || IsPath("/preview")) ? null : await pageTextService.GetAnswersAsync();
        return await PrepareIndexHtml(indexFilePath, title, ProfileImage(person), description, person, siteType,
            robotsTag,
            PageTextLook.Main(await TryWriteTextAsync(site, path, answers, odinContext), page == null ? null : site.Site),
            site,
            answers,
            canonicalPath: isHome ? "/" : null);
    }

    /// <summary>Without its text the page is still the browser app's</summary>
    private async Task<string> TryWriteTextAsync(PublishedSite site, string path, PageAnswers answers, IOdinContext odinContext)
    {
        try
        {
            return site == null ? null : await pageTextService.WriteAsync(site, path, answers, odinContext);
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
        PersonSchema person, string siteType, string robotsTag, string main, PublishedSite site, PageAnswers answers,
        ArticleSeo article = null, string canonicalPath = null)
    {
        var canonicalUrl = SsrUrlHelper.CanonicalUrl(httpContextAccessor.HttpContext.Request, canonicalPath);
        var siteName = DataOrNull(person?.Name) ?? httpContextAccessor.HttpContext.Request.Host.Host;
        var builder = PrepareHeadBuilder(title, description, siteType, siteName, canonicalUrl, image, article);
        builder.Append($"<link rel='canonical' href='{HttpUtility.HtmlEncode(canonicalUrl)}' />\n");
        if (robotsTag != null)
        {
            builder.AppendLine($"<meta name='robots' content='{robotsTag}' />");
        }

        builder.Append(PrepareIdentityContent(person));
        if (site != null)
        {
            builder.Append(PageTextLook.Colors(site.Settings));
        }

        var indexTemplate = await globalCache.GetOrSetAsync(
            IndexFileKey,
            _ => LoadIndexFileTemplate(indexFilePath),
            TimeSpan.FromSeconds(30));

        if (answers != null)
        {
            var cookies = httpContextAccessor.HttpContext.Request.Cookies;
            answers.IsSignedOut = !cookies.ContainsKey(YouAuthDefaults.XTokenCookieName) && !cookies.ContainsKey(OwnerAuthConstants.CookieName);
        }

        var updatedContent = indexTemplate.Replace(IndexPlaceholder, builder.ToString())
            .Replace(TextPlaceholder, main + answers?.ToScript());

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
            // in one piece: a string is written in small ones, which compress to twice the size
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(content));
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

    /// <summary>
    /// The routes outside this service that answer with what anyone may see, and so need an anonymous visitor's permissions
    /// </summary>
    public static bool IsAllowedPath(PathString path) =>
        path.StartsWithSegments("/sitemap.xml") || path.StartsWithSegments("/feed.xml");
}
