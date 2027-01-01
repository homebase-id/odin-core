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

    private readonly Lazy<IReadOnlyList<(ChannelPosts Channel, ChannelPost Post)>> _ofHomepage =
        new(() => Newest(channels.Where(c => c.Channel.ShowOnHomePage)));

    /// <summary>The posts the block shows first, newest first: of the channels on the homepage, or of the one it names</summary>
    internal IEnumerable<(ChannelDefinition Channel, ChannelPost Post)> Of(SiteBlock block)
    {
        var (count, draws) = FirstOf(block);
        return (IsOfOne(block) ? Newest(ChannelsOf(block)) : _ofHomepage.Value)
            .Where(p => draws(p.Post) && IsIn(block, p.Channel)).Take(count).Select(p => (p.Channel.Channel, p.Post));
    }

    internal IEnumerable<ChannelPosts> ChannelsOf(SiteBlock block) => channels.Where(channel => IsIn(block, channel));

    /// <summary>How many posts the block shows first, of each channel for rows, and which it can show</summary>
    internal static (int Count, Func<ChannelPost, bool> Draws) FirstOf(SiteBlock block) => block switch
    {
        { Kind: "pictures" } => (block.Limit ?? 12, HasPicture),
        { Look: "cards" } => (block.Limit ?? 6, HasContent),
        { Look: "rows" or "titles" } => (Math.Min(block.Limit ?? FirstOfRow, FirstOfRow), HasContent),
        _ => (Math.Min(block.Limit ?? FirstOfList, FirstOfList), IsWhole)
    };

    private static bool HasContent(ChannelPost post) =>
        post.IsWithoutText || !string.IsNullOrWhiteSpace(post.Content.Caption) || MediaOf(post) != null;

    /// <summary>A post is drawn whole with a caption, be it an empty one (odin-js site/Profile.tsx useWanted)</summary>
    private static bool IsWhole(ChannelPost post) => post.IsWithoutText || post.Content.Caption != null && HasContent(post);

    private static bool HasPicture(ChannelPost post) => post.HasPicture || MediaOf(post)?.StartsWith("image", StringComparison.Ordinal) == true;

    /// <summary>
    /// How many posts of each channel the page is drawn with first: for the blocks that have the posts of the homepage's
    /// channels together, and for those that have a channel's own. None of a channel of which only is asked whether it has any.
    /// </summary>
    internal (Dictionary<ChannelPosts, int>? Together, Dictionary<ChannelPosts, int> PerChannel) DrawnFirst(IEnumerable<SiteBlock> blocks)
    {
        Dictionary<ChannelPosts, int>? together = null;
        var perChannel = new Dictionary<ChannelPosts, int>();
        foreach (var block in blocks)
        {
            if (block.Kind == "channels")
            {
                foreach (var channel in ChannelsOf(block)) perChannel.TryAdd(channel, 0);
            }
            else if (block.Kind is "posts" or "pictures")
            {
                var (count, draws) = FirstOf(block);
                if (IsOfOne(block) || block.Look is "rows" or "titles" && block.Kind == "posts")
                {
                    foreach (var channel in ChannelsOf(block)) Extend(perChannel, channel, Until(channel.Posts, draws, count));
                    continue;
                }

                together ??= channels.Where(c => c.Channel.ShowOnHomePage).ToDictionary(c => c, _ => 0);
                var newest = _ofHomepage.Value;
                foreach (var posts in newest.Take(Until(newest, p => draws(p.Post) && IsIn(block, p.Channel), count)).GroupBy(p => p.Channel))
                {
                    var drawn = posts.Select(p => p.Post).ToHashSet();
                    // in the channel's own order, which its cursor goes by
                    Extend(together, posts.Key, Until(posts.Key.Posts, drawn.Contains, drawn.Count));
                }
            }
        }

        return (together, perChannel);

        static void Extend(Dictionary<ChannelPosts, int> counts, ChannelPosts channel, int count) =>
            counts[channel] = Math.Max(counts.GetValueOrDefault(channel), count);
    }

    /// <summary>How far to go for the first <paramref name="count"/> that are drawn: to the end when there are fewer</summary>
    private static int Until<T>(IReadOnlyList<T> posts, Func<T, bool> draws, int count)
    {
        var until = 0;
        while (until < posts.Count && count > 0)
        {
            if (draws(posts[until++])) count--;
        }

        return until;
    }

    private static bool IsOfOne(SiteBlock block) => block.Include?.Count == 1;

    private static bool IsIn(SiteBlock block, ChannelPosts channel) => block.Include == null || block.Includes(channel.Channel.Slug);

    private static IReadOnlyList<(ChannelPosts Channel, ChannelPost Post)> Newest(IEnumerable<ChannelPosts> channels) => channels
        .SelectMany(channel => channel.Posts.Select(post => (channel, post)))
        .OrderByDescending(p => p.post.PublishedDate.milliseconds).Take(Loaded).ToList();

    /// <summary>The type of the post's picture or video, as odin-js cards/parts/posts.ts postImage</summary>
    private static string? MediaOf(ChannelPost post) =>
        post.Content.PrimaryMediaFile is { Type: { } type } media && media.FileKey != "pst_links" &&
        (type is "image" or "video" || type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal))
            ? type
            : null;
}
