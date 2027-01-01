#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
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

        if (!page.Has("posts", "channels", "pictures")) return await TextAsync([]);

        // What is kept is of the settings, the profile and the permissions as they are now: a change shows at once. Only
        // addresses that have a page get here, so there are no more of these than pages. A text without all its posts isn't
        // kept, so the next visit tries again.
        var key = $"{settings.Version:N}:{profileVersion}:{showsConnections}:{showsFollowing}:{page.Key}";
        var hasAllPosts = false;
        return await cache.GetOrSetAsync(key, async _ =>
        {
            // whether a channel has posts is all a list of channels needs to know
            (var channels, hasAllPosts) = await LoadPostsAsync(page.Has("posts", "pictures") ? PageText.LoadedPosts : 1, visitor);
            return await TextAsync(channels);
        }, PostsAreKept, SizeOf, storeIf: _ => hasAllPosts);

        async Task<string> TextAsync(List<ChannelPosts> channels) => PageText.Write(page, new PageData
        {
            Identity = visitor.Tenant.DomainName,
            Profile = profile,
            LeadText = settings.Settings.TryGetProperty("leadText", out var leadText) ? leadText : null,
            Channels = channels,
            Connections = showsConnections && page.Has("connections")
                ? (await circleNetworkService.GetConnectedOdinIdsAsync(visitor)).Select(odinId => odinId.DomainName).ToList()
                : [],
            Following = showsFollowing && page.Has("connections")
                ? (await followerService.GetIdentitiesIFollowAsync(int.MaxValue, null, visitor)).Results.ToList()
                : []
        });
    }

    /// <summary>The bytes of a text in memory</summary>
    internal static long SizeOf(string text) => text.Length * sizeof(char);

    /// <summary>Read from the published file when there is a new one; a new one has another version</summary>
    private async Task<(SiteProfile Profile, long Version)> LoadProfileAsync()
    {
        // not modified since the end of time: when it was published, without the file itself
        var (config, _, _) = await staticFileContentService.GetStaticFileStreamAsync(StaticFileConstants.SiteDataFileName, new UnixTimeUtc(long.MaxValue));
        if (config == null) return (SiteProfile.Empty, 0);

        var version = config.LastModified.milliseconds;
        var profile = await cache.GetOrSetAsync($"profile:{version}", async _ =>
        {
            var (_, _, bytes) = await staticFileContentService.GetStaticFileStreamAsync(StaticFileConstants.SiteDataFileName);
            return bytes == null ? SiteProfile.Empty : SiteProfile.Read(bytes);
        }, TimeSpan.FromHours(1), EntrySize.Medium);
        return (profile, version);
    }

    /// <summary>As the feed: one bad channel doesn't take the others with it</summary>
    private async Task<(List<ChannelPosts> Channels, bool IsComplete)> LoadPostsAsync(int maxPosts, IOdinContext visitor)
    {
        List<ChannelDefinition> channels = [];
        var isComplete = true;
        try
        {
            channels = await channelContentService.GetChannels(visitor);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed loading the channels for the text of a page");
            isComplete = false;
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
                isComplete = false;
            }
        }

        return (loaded, isComplete);
    }
}
