#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace Odin.Services.PublicPage.Sites;

/// <summary>A site in the block format, as far as its text goes; read by <see cref="SiteReader"/></summary>
/// <param name="Top">The blocks above every page</param>
/// <param name="Home">The address of the page at /</param>
/// <param name="Font">One of the format's own, as is <paramref name="HeadingFont"/>; null for the plain one</param>
public sealed record Site(IReadOnlyList<SiteBlock> Top, string Home, IReadOnlyList<SitePage> Pages, string? Font, string? HeadingFont)
{
    /// <summary>The page at a path such as / or /services, or null when the site has none there</summary>
    public SitePage? PageAt(string path)
    {
        var address = path.Trim('/').ToLowerInvariant();
        return Pages.FirstOrDefault(page => page.Address == (address.Length == 0 ? Home : address));
    }
}

public sealed record SitePage(string Address, string Title, IReadOnlyList<SiteBlock> Blocks);

/// <summary>A block with the settings that say what text it has; how it looks is the browser's</summary>
public sealed record SiteBlock(string Kind)
{
    /// <summary>What is written on a heading, a text (Markdown) or a button</summary>
    public string? Text { get; init; }

    /// <summary>A text from the homepage settings in place of a written one: "about"</summary>
    public string? From { get; init; }

    public string? Link { get; init; }
    public string? Level { get; init; }
    public string? Title { get; init; }
    public string? Look { get; init; }
    public int? Limit { get; init; }

    /// <summary>What a list has; null for a list of channels' things when it has every channel's</summary>
    public IReadOnlyList<string>? Include { get; init; }

    public IReadOnlyList<SiteBlock> Blocks { get; init; } = [];

    public bool Includes(string name) => Include?.Contains(name) == true;
}
