#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core.Storage.Cache;
using Odin.Core.Time;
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
    private const string SiteDataFileName = "sitedata.json";

    /// <summary>How long a deleted or changed post can be in the text of a list; what the browser draws is always current</summary>
    internal static readonly TimeSpan PostsAreKept = TimeSpan.FromMinutes(1);

    /// <param name="settings">The homepage settings</param>
    /// <param name="path">The address, without a trailing slash</param>
    /// <param name="visitor">An anonymous visitor, whoever asks</param>
    /// <returns>The text, or null at an address that has no page</returns>
    public async Task<string?> WriteAsync(PublishedSite settings, string path, IOdinContext visitor)
    {
        if (PageOutline.At(settings.Settings, settings.Site, path) is not { } page) return null;

        var showsConnections = visitor.PermissionsContext.HasPermission(PermissionKeys.ReadConnections);
        var showsFollowing = visitor.PermissionsContext.HasPermission(PermissionKeys.ReadWhoIFollow);
        var (profile, profileVersion) = await LoadProfileAsync();

        if (!page.Has("posts", "channels", "pictures")) return await TextAsync(_ => Task.FromResult(new List<ChannelPosts>()));

        // What is kept is of the settings, the profile and the permissions as they are now: a change shows at once. Only
        // addresses that have a page get here, so there are no more of these than pages.
        var key = $"{settings.Version:N}:{profileVersion}:{showsConnections}:{showsFollowing}:{page.Key}";
        try
        {
            return await cache.GetOrSetAsync(key, _ => TextAsync(LoadPostsAsync), PostsAreKept);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // not kept, so the next visit tries again
            logger.LogError(e, "Failed loading the posts for the text of {Path}", path);
            return await TextAsync(LoadReadablePostsAsync);
        }

        async Task<string> TextAsync(Func<IOdinContext, Task<List<ChannelPosts>>> loadPosts) => PageText.Write(page, new PageData
        {
            Identity = visitor.Tenant.DomainName,
            Profile = profile,
            LeadText = settings.Settings.TryGetProperty("leadText", out var leadText) ? leadText : null,
            Channels = await loadPosts(visitor),
            Connections = showsConnections && page.Has("connections")
                ? (await circleNetworkService.GetConnectedIdentitiesAsync(int.MaxValue, null, visitor)).Results
                .Select(connection => connection.OdinId.DomainName).ToList()
                : [],
            Following = showsFollowing && page.Has("connections")
                ? (await followerService.GetIdentitiesIFollowAsync(int.MaxValue, null, visitor)).Results.ToList()
                : []
        });
    }

    /// <summary>Read from the published file when there is a new one; a new one has another version</summary>
    private async Task<(SiteProfile Profile, long Version)> LoadProfileAsync()
    {
        // not modified since the end of time: when it was published, without the file itself
        var (config, _, _) = await staticFileContentService.GetStaticFileStreamAsync(SiteDataFileName, new UnixTimeUtc(long.MaxValue));
        if (config == null) return (SiteProfile.Empty, 0);

        var version = config.LastModified.milliseconds;
        var profile = await cache.GetOrSetAsync($"profile:{version}", async _ =>
        {
            var (_, _, bytes) = await staticFileContentService.GetStaticFileStreamAsync(SiteDataFileName);
            return bytes == null ? SiteProfile.Empty : SiteProfile.Read(bytes);
        }, TimeSpan.FromHours(1));
        return (profile, version);
    }

    private async Task<List<ChannelPosts>> LoadPostsAsync(IOdinContext visitor)
    {
        var channels = new List<ChannelPosts>();
        foreach (var channel in await channelContentService.GetChannels(visitor))
        {
            channels.Add(await LoadPostsAsync(channel, visitor));
        }

        return channels;
    }

    /// <summary>One bad channel doesn't take the others with it</summary>
    private async Task<List<ChannelPosts>> LoadReadablePostsAsync(IOdinContext visitor)
    {
        var channels = new List<ChannelPosts>();
        try
        {
            foreach (var channel in await channelContentService.GetChannels(visitor))
            {
                try
                {
                    channels.Add(await LoadPostsAsync(channel, visitor));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Text without the posts of channel {Slug}", channel.Slug);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Text without posts");
        }

        return channels;
    }

    private async Task<ChannelPosts> LoadPostsAsync(ChannelDefinition channel, IOdinContext visitor)
    {
        // by drive alias, as a slug would scan every channel drive again
        var (posts, _) = await channelContentService.GetChannelPosts(channel.DriveAlias.ToString(), visitor,
            maxPosts: PageText.LoadedPosts, includePayloadBody: false);
        return new ChannelPosts(channel, posts);
    }
}
