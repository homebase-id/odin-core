#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Services.PublicPage.Posts;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// Which of the loaded posts a block draws, as odin-js public-app site/Profile.tsx takes them, for the page's text and for
/// the data the page is drawn from
/// </summary>
internal sealed class PagePosts(IReadOnlyList<ChannelPosts> channels)
{
    /// <summary>As many of each channel, and of all of them together, as a block looks through for what it draws</summary>
    internal const int Loaded = 30;

    /// <summary>The first of a list that goes on while the visitor scrolls</summary>
    internal const int FirstOfList = 10;

    /// <summary>The first of a row that goes on while the visitor scrolls sideways: as many as fit beside each other</summary>
    internal const int FirstOfRow = 6;

    /// <summary>The posts of the block's channels, newest first: of those on the homepage, or of the one it names</summary>
    internal IEnumerable<(ChannelDefinition Channel, ChannelPost Post)> Of(SiteBlock block) => Newest(block)
        .Where(p => HasContent(p.Post) && (block.Include == null || block.Includes(p.Channel.Slug)));

    internal IEnumerable<ChannelPosts> ChannelsOf(SiteBlock block) =>
        channels.Where(c => block.Include == null || block.Includes(c.Channel.Slug));

    internal static bool HasContent(ChannelPost post) =>
        post.IsWithoutText || !string.IsNullOrWhiteSpace(post.Content.Caption) || MediaOf(post) != null;

    internal static bool HasPicture(ChannelPost post) => post.HasPicture || MediaOf(post)?.StartsWith("image", StringComparison.Ordinal) == true;

    /// <summary>
    /// The posts the page is drawn with first, as its blocks take them: how far each channel's go, for the blocks that have
    /// the posts of the homepage's channels together, and for those that have a channel's own
    /// </summary>
    /// <returns>For each channel its last such post, or null for a channel of which only is asked whether it has any</returns>
    internal (Dictionary<Guid, ChannelPost?>? Together, Dictionary<Guid, ChannelPost?> PerChannel) DrawnFirst(IEnumerable<SiteBlock> blocks)
    {
        Dictionary<Guid, ChannelPost?>? together = null;
        var perChannel = new Dictionary<Guid, ChannelPost?>();
        foreach (var block in blocks)
        {
            switch (block.Kind, block.Look)
            {
                case ("channels", _):
                    foreach (var channel in ChannelsOf(block)) perChannel.TryAdd(channel.Channel.DriveAlias, null);
                    break;

                case ("posts", "rows" or "titles"):
                    foreach (var channel in ChannelsOf(block))
                    {
                        Until(perChannel, channel, channel.Posts, HasContent, Math.Min(block.Limit ?? FirstOfRow, FirstOfRow));
                    }

                    break;

                case ("posts" or "pictures", _):
                    var (count, draws) = block switch
                    {
                        { Kind: "pictures" } => (block.Limit ?? 12, HasPicture),
                        { Look: "cards" } => (block.Limit ?? 6, HasContent),
                        _ => (Math.Min(block.Limit ?? FirstOfList, FirstOfList), (Func<ChannelPost, bool>)HasContent)
                    };
                    if (IsOfOne(block))
                    {
                        foreach (var channel in ChannelsOf(block)) Until(perChannel, channel, channel.Posts, draws, count);
                        break;
                    }

                    together ??= channels.Where(c => c.Channel.ShowOnHomePage).ToDictionary(c => c.Channel.DriveAlias, _ => (ChannelPost?)null);
                    var newest = Newest(block).ToList();
                    var until = newest.Where(p => draws(p.Post) && (block.Include == null || block.Includes(p.Channel.Slug)))
                        .Select(p => p.Post).Take(count).ToList();
                    var drawn = until.Count < count ? newest : newest.Take(newest.FindIndex(p => p.Post == until[^1]) + 1);
                    foreach (var posts in drawn.GroupBy(p => p.Channel.DriveAlias))
                    {
                        var channel = channels.First(c => c.Channel.DriveAlias == posts.Key);
                        Extend(together, channel, posts.Select(p => p.Post));
                    }

                    break;
            }
        }

        return (together, perChannel);
    }

    private static bool IsOfOne(SiteBlock block) => block.Include?.Count == 1;

    private IEnumerable<(ChannelDefinition Channel, ChannelPost Post)> Newest(SiteBlock block) => channels
        .Where(c => IsOfOne(block) ? block.Includes(c.Channel.Slug) : c.Channel.ShowOnHomePage)
        .SelectMany(c => c.Posts.Select(post => (c.Channel, Post: post)))
        .OrderByDescending(p => p.Post.PublishedDate.milliseconds).Take(Loaded);

    /// <summary>The first <paramref name="count"/> that are drawn, or all there are when there are fewer</summary>
    private static void Until(Dictionary<Guid, ChannelPost?> last, ChannelPosts channel, IReadOnlyList<ChannelPost> posts,
        Func<ChannelPost, bool> draws, int count)
    {
        var drawn = posts.Where(draws).Take(count).ToList();
        Extend(last, channel, drawn.Count < count ? posts : drawn);
    }

    private static void Extend(Dictionary<Guid, ChannelPost?> last, ChannelPosts channel, IEnumerable<ChannelPost> posts)
    {
        var drawn = posts.Append(last.GetValueOrDefault(channel.Channel.DriveAlias)).ToHashSet();
        last[channel.Channel.DriveAlias] = channel.Posts.LastOrDefault(drawn.Contains);
    }

    /// <summary>The type of the post's picture or video, as odin-js cards/parts/posts.ts postImage</summary>
    private static string? MediaOf(ChannelPost post) =>
        post.Content.PrimaryMediaFile is { Type: { } type } media && media.FileKey != "pst_links" &&
        (type is "image" or "video" || type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal))
            ? type
            : null;
}
