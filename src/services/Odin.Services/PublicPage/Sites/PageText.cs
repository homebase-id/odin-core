#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.Seo;
using static Odin.Services.PublicPage.Posts.HtmlSafe;

namespace Odin.Services.PublicPage.Sites;

/// <summary>A channel with its newest posts, newest first</summary>
internal sealed record ChannelPosts(ChannelDefinition Channel, IReadOnlyList<ChannelPost> Posts);

/// <summary>What a page's text is made of, all of it for anyone to see</summary>
internal sealed record PageData
{
    /// <summary>The identity, shown when the profile has no name</summary>
    public required string Identity { get; init; }

    public required SiteProfile Profile { get; init; }

    /// <summary>The About text of the homepage settings: formatted, or a plain one that was saved as such</summary>
    public JsonElement? LeadText { get; init; }

    public IReadOnlyList<ChannelPosts> Channels { get; init; } = [];

    /// <summary>Empty too when the owner doesn't let anyone see them</summary>
    public IReadOnlyList<string> Connections { get; init; } = [];

    /// <summary>As <see cref="Connections"/></summary>
    public IReadOnlyList<string> Following { get; init; } = [];
}

/// <summary>
/// The text of a page as plain HTML, in the order of its blocks. All of it is also on the page the browser draws
/// (odin-js public-app site/ and templates/): a test there draws the pages of page-texts.json, whose texts a test here
/// compares with what this writes. Every value is encoded.
/// </summary>
internal sealed class PageText
{
    internal const int MaxPosts = 10;

    /// <summary>As many as the browser has before it asks for more</summary>
    internal const int LoadedPosts = 30;

    private const string WithoutText = "This old post needs to be updated. Open it to read it.";

    /// <summary>The browser cuts a long text in a list too, later than this</summary>
    private const int MaxListText = 300;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex ScriptLink = new(@"^\s*(javascript|data|vbscript):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnyScheme = new(@"^([a-z][a-z\d+-]*:|/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A link in Markdown keeps its place as three characters no font or keyboard has, while the rest loses its marks
    private static readonly Regex MarkdownLink = new(@"\[([^\[\]\n]+)\]\(([^()\s]+)\)", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex PlacedLink = new("\uE000(\\d+)\uE001([^\uE000-\uE002]*)\uE002", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Places = new("\uE000\\d+\uE001|[\uE000-\uE002]", RegexOptions.CultureInvariant, RegexTimeout);

    private readonly StringBuilder _html = new();
    private readonly PageData _data;
    private readonly IReadOnlyList<MenuItem> _menu;
    private readonly Site? _site;
    private readonly List<string> _addresses;
    private bool _hasTitle;
    private int _above = 1;

    private PageText(PageOutline page, PageData data)
    {
        _data = data;
        _menu = page.Menu;
        _site = page.Site;
        _addresses = page.Site?.Pages.Select(page => page.Address).ToList() ?? [];
    }

    internal static string Write(PageOutline page, PageData data)
    {
        var text = new PageText(page, data);
        text.Blocks(page.Blocks);
        return text._html.ToString();
    }

    /// <summary>
    /// A post in a list: its title as a link, and the summary of an article; one that has no text here
    /// (<see cref="ChannelPost.IsWithoutText"/>) says so, with a link to it
    /// </summary>
    internal static void WriteListedPost(StringBuilder html, string channelSlug, ChannelPost post, int rank, bool withSummary = true)
    {
        if (!HasText(post)) return;

        var content = post.Content;
        var href = HomebaseSsrService.PostLink(channelSlug, content.UrlKey);
        if (post.IsWithoutText)
        {
            html.Append($"<article><p>{Anchor(href, WithoutText)}</p></article>\n");
            return;
        }

        html.Append($"<article><h{rank}>{Anchor(href, Cut(MarkdownText.ToTitle(content.Caption)))}</h{rank}>");
        if (withSummary && content.IsArticle && !string.IsNullOrWhiteSpace(content.Abstract))
        {
            html.Append($"<p>{Enc(Cut(content.Abstract))}</p>");
        }

        html.Append("</article>\n");
    }

    private static string Cut(string text) => PageSeo.Cut(text, MaxListText);

    private void Blocks(IEnumerable<SiteBlock> blocks)
    {
        foreach (var block in blocks) Block(block);
    }

    private void Block(SiteBlock block)
    {
        switch (block.Kind)
        {
            case "box" or "row" or "grid":
                Blocks(block.Blocks);
                break;
            case "details":
                _html.Append($"<details open><summary>{Enc(block.Title)}</summary>\n");
                Blocks(block.Blocks);
                _html.Append("</details>\n");
                break;
            case "heading":
                Heading(RankOf(block), Enc(block.Text));
                break;
            case "text":
                if (block.Text != null) Markdown(block.Text);
                else Formatted(_data.LeadText);
                break;
            case "button":
                _html.Append($"<p><a href=\"{Enc(HrefOf(block.Link!))}\">{Enc(block.Text)}</a></p>\n");
                break;
            case "menu":
                if (_menu.Count > 1)
                {
                    _html.Append($"<nav>{string.Join(" ", _menu.Select(item => $"<a href=\"{Enc(item.Href)}\">{Enc(item.Title)}</a>"))}</nav>\n");
                }

                break;
            case "name":
                // a small name is a label, not a heading
                var rank = block.Level == "small" ? 0 : RankOf(block);
                var name = _data.Profile.Name ?? _data.Identity;
                if (name.Length == 0) break;
                if (rank == 0) _html.Append($"<p>{Enc(name)}</p>\n");
                else Heading(rank, Enc(name));
                break;
            case "status":
                Paragraph(_data.Profile.Status);
                break;
            case "bio":
                if (block.Includes("summary")) Paragraph(_data.Profile.BioSummary);
                if (block.Includes("full")) Formatted(_data.Profile.Bio);
                break;
            default:
                List(block);
                break;
        }
    }

    private void List(SiteBlock block)
    {
        // as odin-js site/outline.ts: a title is a heading of the page, and what is in the list goes below it
        if (block.Title != null) _above = 2;
        var rank = _above + 1;

        var start = _html.Length;
        switch (block.Kind)
        {
            case "experience": Experience(block, rank); break;
            case "social": Socials(block); break;
            case "links": Links(block); break;
            case "posts": Posts(block, rank); break;
            case "channels": Channels(block, rank); break;
            case "pictures": Pictures(block); break;
            case "connections": Connections(block); break;
        }

        // the title goes with a list that has nothing to show
        if (block.Title != null && _html.Length > start) _html.Insert(start, $"<h2>{Enc(block.Title)}</h2>\n");
    }

    /// <summary>As odin-js site/outline.ts has them, so that no rank is skipped</summary>
    private int RankOf(SiteBlock block)
    {
        if (block.Level == "title" && !_hasTitle)
        {
            _hasTitle = true;
            _above = 1;
            return 1;
        }

        if (block.Level == "small") return _above + 1;
        _above = 2;
        return 2;
    }

    private void Heading(int rank, string html) => _html.Append($"<h{rank}>{html}</h{rank}>\n");

    private void Paragraph(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) _html.Append($"<p>{Enc(text.Trim())}</p>\n");
    }

    /// <summary>Text from the profile or the settings: rich text, or a plain one that was saved as such</summary>
    private void Formatted(JsonElement? text)
    {
        if (text is not { } stored) return;
        if (stored.ValueKind == JsonValueKind.String) Paragraph(SiteReader.StringOf(stored));
        else if (stored.ValueKind == JsonValueKind.Array)
        {
            // a text that was emptied is stored as an empty paragraph
            _html.Append(PlateRichTextParser.Parse(JsonArray.Create(stored))?.Replace("<p></p>\n", ""));
        }
    }

    private void Markdown(string markdown)
    {
        var links = new List<string>();
        string html;
        try
        {
            var placed = MarkdownLink.Replace(Places.Replace(markdown, ""), match =>
            {
                if (SiteReader.Link(match.Groups[2].Value, _addresses) is not { } link) return match.Groups[1].Value;
                links.Add(link);
                return $"\uE000{links.Count - 1}\uE001{match.Groups[1].Value}\uE002";
            });
            html = Places.Replace(PlacedLink.Replace(Enc(MarkdownText.ToPlain(placed)), match =>
                $"<a href=\"{Enc(HrefOf(links[int.Parse(match.Groups[1].Value)]))}\">{match.Groups[2].Value}</a>"), "");
        }
        catch (RegexMatchTimeoutException)
        {
            html = Enc(markdown);
        }

        foreach (var line in html.Split('\n').Where(line => line.Length > 0)) _html.Append($"<p>{line}</p>\n");
    }

    /// <summary>A link the reader let through: the home page of the site is at /</summary>
    private string HrefOf(string link) => link == $"/{_site?.Home}" ? "/" : link;

    private void Experience(SiteBlock block, int rank)
    {
        foreach (var item in Limited(_data.Profile.Experience, block))
        {
            if (!string.IsNullOrWhiteSpace(item.Title)) Heading(rank, Enc(item.Title));
            Formatted(item.Body);
            if (ProfileHref(item.Link) is { } href) _html.Append($"<p><a href=\"{Enc(href)}\">Link</a></p>\n");
        }
    }

    private void Socials(SiteBlock block) =>
        Items(Limited(_data.Profile.Socials.Where(social => social.Link != null), block)
            .Select(social => Anchor(ProfileHref(social.Link), block.Look == "icons" ? social.Network : social.User)));

    private void Links(SiteBlock block)
    {
        var all = new List<(string? Text, string? Target, double Priority)>();
        if (block.Includes("social"))
        {
            all.AddRange(_data.Profile.Socials.Select(social =>
                (social.Link == null ? $"@{social.User} ({social.Network})" : social.User, social.Link, social.Priority))!);
        }

        if (block.Includes("own"))
        {
            // a site leaves out a link that doesn't open anything, the older layouts show its text
            all.AddRange(_data.Profile.Links.Where(link => _site == null || (!string.IsNullOrWhiteSpace(link.Target) && !ScriptLink.IsMatch(link.Target)))
                .Select(link => (link.Text, link.Target, link.Priority)));
        }

        Items(Limited(all.OrderBy(link => link.Priority), block)
            .Where(link => !string.IsNullOrWhiteSpace(link.Text)).Select(link => Anchor(ProfileHref(link.Target), link.Text!)));
    }

    /// <summary>
    /// Where a link of the profile goes: http(s), mailto or a page of this identity, as the owner typed it; a site also
    /// opens one that was typed without its https
    /// </summary>
    private string? ProfileHref(string? target)
    {
        var address = target?.Trim();
        if (string.IsNullOrEmpty(address)) return null;
        if (_site != null && !AnyScheme.IsMatch(address)) address = $"https://{address}";
        return SafeUrl(address, allowMailto: true, allowRelative: address[0] == '/');
    }

    private void Posts(SiteBlock block, int rank)
    {
        switch (block.Look)
        {
            case "rows" or "titles":
                // a row for each channel; of their posts only the newest, wherever they are
                var rows = ChannelsOf(block).Select(c => (c.Channel, Posts: Limited(c.Posts.Where(HasContent), block).ToList()))
                    .Where(row => row.Posts.Count > 0).ToList();
                var newest = rows.SelectMany(row => row.Posts).Where(HasText).OrderByDescending(DateOf).Take(MaxPosts).ToHashSet();
                foreach (var (channel, posts) in rows)
                {
                    Heading(rank, Anchor(HomebaseSsrService.ChannelPath(channel.Slug), channel.Name ?? ""));
                    foreach (var post in posts.Where(newest.Contains))
                    {
                        WriteListedPost(_html, channel.Slug, post, rank + 1, withSummary: block.Look == "rows");
                    }
                }

                break;
            default:
                foreach (var (channel, post) in PostsOf(block).Take(block.Limit ?? (block.Look == "cards" ? 6 : LoadedPosts))
                             .Where(p => HasText(p.Post)).Take(MaxPosts))
                {
                    WriteListedPost(_html, channel.Slug, post, rank);
                }

                break;
        }
    }

    /// <summary>The posts of the block's channels, newest first: of those on the homepage, or of the one it names</summary>
    private IEnumerable<(ChannelDefinition Channel, ChannelPost Post)> PostsOf(SiteBlock block)
    {
        var isOne = block.Include?.Count == 1;
        return _data.Channels.Where(c => isOne ? block.Includes(c.Channel.Slug) : c.Channel.ShowOnHomePage)
            .SelectMany(c => c.Posts.Select(post => (c.Channel, Post: post)))
            .OrderByDescending(p => DateOf(p.Post)).Take(LoadedPosts)
            .Where(p => HasContent(p.Post) && (block.Include == null || block.Includes(p.Channel.Slug)));
    }

    private IEnumerable<ChannelPosts> ChannelsOf(SiteBlock block) =>
        _data.Channels.Where(c => block.Include == null || block.Includes(c.Channel.Slug));

    private static long DateOf(ChannelPost post) => post.PublishedDate.milliseconds;

    private static bool HasContent(ChannelPost post) => post.IsWithoutText || !string.IsNullOrWhiteSpace(post.Content.Caption) || MediaOf(post) != null;

    /// <summary>A post without any is only a picture, and there is none in a list's text</summary>
    private static bool HasText(ChannelPost post) => post.IsWithoutText || MarkdownText.ToTitle(post.Content.Caption).Length > 0;

    /// <summary>The type of the post's picture or video, as odin-js cards/parts/posts.ts postImage</summary>
    private static string? MediaOf(ChannelPost post) =>
        post.Content.PrimaryMediaFile is { Type: { } type } media && media.FileKey != "pst_links" &&
        (type is "image" or "video" || type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal))
            ? type
            : null;

    private void Channels(SiteBlock block, int rank)
    {
        var shown = Limited(ChannelsOf(block).Where(c => c.Posts.Count > 0).Select(c => c.Channel), block).ToList();

        // every channel as a list is to choose from, next to posts; with one channel there is no choice
        if (block is { Look: "list", Include: null, Limit: null } && shown.Count < 2) return;

        foreach (var channel in shown)
        {
            var link = Anchor(HomebaseSsrService.ChannelPath(channel.Slug), channel.Name ?? "");
            if (block.Look == "buttons")
            {
                _html.Append($"<p>{link}</p>\n");
                continue;
            }

            Heading(rank, link);
            Paragraph(channel.Description);
        }
    }

    private void Pictures(SiteBlock block) =>
        Items(PostsOf(block).Where(p => MediaOf(p.Post)?.StartsWith("image", StringComparison.Ordinal) == true)
            .Take(block.Limit ?? 12).Where(p => HasText(p.Post)).Take(MaxPosts)
            .Select(p => Anchor(HomebaseSsrService.PostLink(p.Channel.Slug, p.Post.Content.UrlKey), MarkdownText.ToTitle(p.Post.Content.Caption))));

    private void Connections(SiteBlock block)
    {
        Identities("Connections", block.Includes("connections") ? _data.Connections : []);
        Identities("Following", block.Includes("following") ? _data.Following : []);

        void Identities(string title, IReadOnlyList<string> identities)
        {
            if (identities.Count == 0) return;
            Heading(2, title);
            Items(Limited(identities, block).Select(identity => Anchor($"https://{identity}/", identity)));
        }
    }

    private static IEnumerable<T> Limited<T>(IEnumerable<T> items, SiteBlock block) => block.Limit is { } limit ? items.Take(limit) : items;

    private static string Anchor(string? href, string text) => href == null ? Enc(text) : $"<a href=\"{Enc(href)}\">{Enc(text)}</a>";

    private void Items(IEnumerable<string> items)
    {
        var list = string.Concat(items.Select(item => $"<li>{item}</li>"));
        if (list.Length > 0) _html.Append($"<ul>{list}</ul>\n");
    }
}
