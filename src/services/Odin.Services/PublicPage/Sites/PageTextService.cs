#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Storage.Cache;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Drives;
using Odin.Services.Membership.Connections;
using Odin.Services.Optimization.Cdn;
using Odin.Services.PublicPage.Posts;
using static Odin.Services.Profile.ProfilePublishService;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// The text of the homepage and the pages beside it, for a visitor whose browser has yet to draw them, and the data it then
/// draws them from: both from the same lookups
/// </summary>
public class PageTextService(
    StaticFileContentService staticFileContentService,
    HomebaseChannelContentService channelContentService,
    CircleNetworkService circleNetworkService,
    FollowerService followerService,
    ITenantLevel1Cache<PageTextService> cache,
    ILogger<PageTextService> logger)
{
    /// <summary>At most so many connections are in a text, and as many that the owner follows</summary>
    internal const int MaxIdentities = 500;

    /// <summary>As many as the page shows first (odin-js public-app Connections.tsx)</summary>
    private const int IdentitiesOnPage = 30;

    /// <summary>What the browser draws any page from: what is published of the owner</summary>
    public async Task<PageAnswers> GetAnswersAsync()
    {
        var (_, _, siteData) = await staticFileContentService.GetStaticFileStreamAsync(StaticFileConstants.SiteDataFileName);
        return new PageAnswers { SiteData = siteData };
    }

    /// <param name="settings">The homepage settings</param>
    /// <param name="path">The address, without a trailing slash</param>
    /// <param name="answers">From <see cref="GetAnswersAsync"/>; gets what the browser draws this page from besides</param>
    /// <param name="visitor">An anonymous visitor, whoever asks</param>
    /// <returns>The text, or null at an address that has no page</returns>
    public async Task<string?> WriteAsync(PublishedSite settings, string path, PageAnswers answers, IOdinContext visitor)
    {
        if (PageOutline.At(settings.Settings, settings.Site, path) is not { } page) return null;

        // The queries below are kept by the drives and tables themselves, until what they answer changes
        var profile = await LoadProfileAsync(answers.SiteData);
        // whether a channel has posts is all a list of channels needs to know
        var maxPosts = page.Has("posts", "pictures") ? PagePosts.Loaded : page.Has("channels") ? 1 : 0;
        var (channels, areAll) = maxPosts > 0 ? await LoadPostsAsync(maxPosts, visitor) : ([], true);
        var posts = new PagePosts(channels);
        if (maxPosts > 0) AnswerPosts(page, posts, channels, areAll, profile, answers);

        List<string> connections = [], following = [];
        if (page.Has("connections"))
        {
            (answers.Connections, connections) = await LoadConnectionsAsync(visitor);
            (answers.Following, following) = await LoadFollowingAsync(visitor);
        }

        return PageText.Write(page, new PageData
        {
            Identity = visitor.Tenant.DomainName,
            Profile = profile,
            LeadText = settings.Settings.TryGetProperty("leadText", out var leadText) ? leadText : null,
            Posts = posts,
            Connections = connections,
            Following = following
        });
    }

    private static void AnswerPosts(PageOutline page, PagePosts posts, List<ChannelPosts> channels, bool areAll, SiteProfile profile,
        PageAnswers answers)
    {
        // without one of its channels the list isn't that of the homepage, and the browser asks for it
        if (!areAll) return;
        var (together, perChannel) = posts.DrawnFirst(page.AllBlocks);
        if (together != null) answers.Posts = PageAnswers.CollectionOf(together.Select(Answer));
        if (perChannel.Count == 0) return;

        // the browser goes by the published list, and has to know of each channel in it whether there is anything to show
        var others = profile.Channels.Except(channels.Select(c => c.Channel.DriveAlias)).Select(id => QueryBatchResponse.FromInvalidDrive(id.ToString("N")));
        answers.ChannelPosts = PageAnswers.CollectionOf(perChannel.Select(Answer).Concat(others));

        static QueryBatchResponse Answer(KeyValuePair<ChannelPosts, int> first) =>
            first.Key.Page.AnswerUntil(first.Value == 0 ? null : first.Key.Posts[first.Value - 1]);
    }

    /// <summary>
    /// The first page of them, and all for the text. Empty too when the owner doesn't let anyone see them, which is what the
    /// browser makes of it when it asks.
    /// </summary>
    private async Task<(CursoredResult<RedactedIdentityConnectionRegistration>, List<string>)> LoadConnectionsAsync(IOdinContext visitor)
    {
        if (!visitor.PermissionsContext.HasPermission(PermissionKeys.ReadConnections))
        {
            return (new CursoredResult<RedactedIdentityConnectionRegistration> { Results = [] }, []);
        }

        var connected = await circleNetworkService.GetConnectedOdinIdsAsync(IdentitiesOnPage, visitor);
        var first = new CursoredResult<RedactedIdentityConnectionRegistration>
        {
            Cursor = connected.Cursor,
            // who they are is all the page shows of them; the rest takes two lookups for each
            Results = connected.Results.Select(odinId => new RedactedIdentityConnectionRegistration { OdinId = odinId }).ToList()
        };
        if (connected.Results.Count() == IdentitiesOnPage) connected = await circleNetworkService.GetConnectedOdinIdsAsync(MaxIdentities, visitor);
        return (first, connected.Results.Select(odinId => odinId.DomainName).ToList());
    }

    /// <summary>As <see cref="LoadConnectionsAsync"/></summary>
    private async Task<(CursoredResult<FollowEntry>, List<string>)> LoadFollowingAsync(IOdinContext visitor)
    {
        if (!visitor.PermissionsContext.HasPermission(PermissionKeys.ReadWhoIFollow))
        {
            return (new CursoredResult<FollowEntry> { Results = [] }, []);
        }

        var all = (await followerService.GetIdentitiesIFollowAsync(MaxIdentities, null, visitor)).Results.ToList();
        var first = new CursoredResult<FollowEntry>
        {
            // as the page of a query: the last of it, when there are more
            Cursor = all.Count > IdentitiesOnPage ? all[IdentitiesOnPage - 1] : null,
            // not when each was followed, which the page doesn't show and takes another lookup
            Results = all.Take(IdentitiesOnPage).Select(odinId => new FollowEntry { OdinId = odinId }).ToList()
        };
        return (first, all);
    }

    /// <summary>
    /// The published profile, read again when what is published is another one: by its content, since the date it was published
    /// is a cache entry of its own, and can be newer than the content for a moment
    /// </summary>
    private async Task<SiteProfile> LoadProfileAsync(byte[]? siteData)
    {
        if (siteData == null) return SiteProfile.Empty;

        var version = Convert.ToHexString(SHA256.HashData(siteData));
        return await cache.GetOrSetAsync($"profile:{version}", _ => Task.FromResult(SiteProfile.Read(siteData)), TimeSpan.FromHours(1),
            EntrySize.Medium);
    }

    /// <summary>As the feed: one bad channel doesn't take the others with it</summary>
    private async Task<(List<ChannelPosts> Channels, bool AreAll)> LoadPostsAsync(int maxPosts, IOdinContext visitor)
    {
        List<ChannelDefinition> channels = [];
        var areAll = true;
        try
        {
            (channels, areAll) = await channelContentService.ReadChannels(visitor);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed loading the channels for the text of a page");
            areAll = false;
        }

        var loaded = new List<ChannelPosts>();
        foreach (var channel in channels)
        {
            try
            {
                var page = await channelContentService.GetChannelPosts(channel.DriveAlias, visitor, maxPosts);
                loaded.Add(new ChannelPosts(channel, page));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Failed loading the posts of channel {Slug} for the text of a page", channel.Slug);
                areAll = false;
            }
        }

        return (loaded, areAll);
    }
}
