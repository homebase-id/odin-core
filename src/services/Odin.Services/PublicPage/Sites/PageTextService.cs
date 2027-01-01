#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Storage.Cache;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Membership.Connections;
using Odin.Services.Optimization.Cdn;
using Odin.Services.PublicPage.Posts;
using static Odin.Services.Profile.ProfilePublishService;

namespace Odin.Services.PublicPage.Sites;

/// <summary>The text of the homepage and the pages beside it, for a visitor whose browser has yet to draw them</summary>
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

    /// <param name="settings">The homepage settings</param>
    /// <param name="path">The address, without a trailing slash</param>
    /// <param name="visitor">An anonymous visitor, whoever asks</param>
    /// <returns>The text, or null at an address that has no page</returns>
    public async Task<string?> WriteAsync(PublishedSite settings, string path, IOdinContext visitor)
    {
        if (PageOutline.At(settings.Settings, settings.Site, path) is not { } page) return null;

        // The queries below are kept by the drives and tables themselves, until what they answer changes
        var showsConnections = page.Has("connections") && visitor.PermissionsContext.HasPermission(PermissionKeys.ReadConnections);
        var showsFollowing = page.Has("connections") && visitor.PermissionsContext.HasPermission(PermissionKeys.ReadWhoIFollow);
        return PageText.Write(page, new PageData
        {
            Identity = visitor.Tenant.DomainName,
            Profile = await LoadProfileAsync(),
            LeadText = settings.Settings.TryGetProperty("leadText", out var leadText) ? leadText : null,
            // whether a channel has posts is all a list of channels needs to know
            Channels = page.Has("posts", "pictures") ? await LoadPostsAsync(PageText.LoadedPosts, visitor)
                : page.Has("channels") ? await LoadPostsAsync(1, visitor)
                : [],
            Connections = showsConnections
                ? (await circleNetworkService.GetConnectedOdinIdsAsync(MaxIdentities, visitor)).Select(odinId => odinId.DomainName).ToList()
                : [],
            Following = showsFollowing
                ? (await followerService.GetIdentitiesIFollowAsync(MaxIdentities, null, visitor)).Results.ToList()
                : []
        });
    }

    /// <summary>
    /// The published profile, read again when what is published is another one: by its content, since the date it was published
    /// is a cache entry of its own, and can be newer than the content for a moment
    /// </summary>
    private async Task<SiteProfile> LoadProfileAsync()
    {
        var (_, _, bytes) = await staticFileContentService.GetStaticFileStreamAsync(StaticFileConstants.SiteDataFileName);
        if (bytes == null) return SiteProfile.Empty;

        var version = Convert.ToHexString(SHA256.HashData(bytes));
        return await cache.GetOrSetAsync($"profile:{version}", _ => Task.FromResult(SiteProfile.Read(bytes)), TimeSpan.FromHours(1),
            EntrySize.Medium);
    }

    /// <summary>As the feed: one bad channel doesn't take the others with it</summary>
    private async Task<List<ChannelPosts>> LoadPostsAsync(int maxPosts, IOdinContext visitor)
    {
        List<ChannelDefinition> channels = [];
        try
        {
            channels = await channelContentService.GetChannels(visitor);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed loading the channels for the text of a page");
        }

        var loaded = new List<ChannelPosts>();
        foreach (var channel in channels)
        {
            try
            {
                loaded.Add(new ChannelPosts(channel, await channelContentService.GetChannelPosts(channel.DriveAlias, visitor, maxPosts)));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Failed loading the posts of channel {Slug} for the text of a page", channel.Slug);
            }
        }

        return loaded;
    }
}
