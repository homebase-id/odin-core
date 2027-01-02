#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Odin.Services.PublicPage.Sites;

/// <summary>
/// Reads a site from the homepage settings. The format, and what is dropped from it, is odin-js's (public-app
/// src/site/FORMAT.md and siteFormat.ts): what the browser leaves out is left out here too, so a rule that changes there
/// changes here. Settings that are only about the look aren't read.
/// </summary>
internal static class SiteReader
{
    private const int MaxDepth = 6;
    private const int MaxLimit = 30;

    private static readonly Regex Address = new(@"^[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PageLink = new(@"^/([a-z0-9-]*)\z", RegexOptions.CultureInvariant);
    private static readonly Regex MailLink = new(@"^mailto:[^\s]+\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex WebLink = new(@"^https?://[^\s/]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>What the browser app, the server, an app or a file has, and so isn't an address for a page</summary>
    internal static readonly HashSet<string> Reserved =
    [
        .. AppRoutes.Working,
        "api", "apps", "assets", "capi", "cards", "cdn", "config", "emoji", "ffmpeg-wasm", "fonts", "healthz",
        "homepage-templates", "icons", "owner", "pub", "ssr", "swagger", "test-shutdown"
    ];

    internal static readonly string[] Fonts = ["montserrat", "montserrat-alt", "newsreader", "caveat", "archivo-black", "space-mono"];

    private static readonly string[] Levels = ["title", "section", "small"];

    /// <summary>Of each list: its looks, the first being the default, the names it can include, and which it does by default</summary>
    private static readonly Dictionary<string, (string[] Looks, string[]? Names, string[]? Default)> Lists = new()
    {
        ["experience"] = (["cards", "list"], [], null),
        ["social"] = (["icons", "buttons"], [], null),
        ["links"] = (["buttons", "list"], ["own", "social"], ["own"]),
        ["posts"] = (["list", "rows", "cards"], null, null),
        ["channels"] = (["cards", "list", "buttons"], null, null),
        ["pictures"] = (["rows", "cards"], null, null),
        ["connections"] = (["cards"], ["connections", "following"], ["connections", "following"])
    };

    /// <summary>The site, or null when it hasn't a single page that can be used: the homepage is then the older layout</summary>
    internal static Site? Read(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return null;

        var entries = new List<(string Address, JsonElement Page)>();
        foreach (var entry in ListOf(json, "pages"))
        {
            if (entry.ValueKind == JsonValueKind.Object && String(entry, "address") is { } address && Address.IsMatch(address) &&
                !Reserved.Contains(address) && entries.All(page => page.Address != address))
            {
                entries.Add((address, entry));
            }
        }

        if (entries.Count == 0) return null;

        var addresses = entries.Select(page => page.Address).ToList();
        var style = json.TryGetProperty("style", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        var font = OneOf(Fonts, style, "font");
        return new Site(
            Blocks(json, "top", addresses, 0),
            String(json, "home") is { } home && addresses.Contains(home) ? home : addresses[0],
            entries.Select(page => new SitePage(page.Address, Words(page.Page, "title") ?? page.Address,
                Blocks(page.Page, "blocks", addresses, 0))).ToList(),
            font, OneOf(Fonts, style, "headingFont") ?? font);
    }

    /// <summary>https, http, mailto or a page of the site, as it was written; anything else is no link</summary>
    internal static string? Link(string? value, IReadOnlyCollection<string> addresses)
    {
        var link = value?.Trim();
        if (string.IsNullOrEmpty(link)) return null;

        var page = PageLink.Match(link);
        if (page.Success) return page.Groups[1].Value is var address && (address == "" || addresses.Contains(address)) ? link : null;
        if (MailLink.IsMatch(link)) return link;
        return WebLink.IsMatch(link) && Uri.TryCreate(link, UriKind.Absolute, out _) ? link : null;
    }

    private static List<SiteBlock> Blocks(JsonElement parent, string name, List<string> addresses, int depth) =>
        ListOf(parent, name).Where(entry => entry.ValueKind == JsonValueKind.Object)
            .Select(entry => Block(entry, addresses, depth)).OfType<SiteBlock>().ToList();

    private static SiteBlock? Block(JsonElement raw, List<string> addresses, int depth)
    {
        var kind = String(raw, "kind");
        switch (kind)
        {
            case "box" or "row" or "grid":
                return depth >= MaxDepth ? null : new SiteBlock(kind) { Blocks = Blocks(raw, "blocks", addresses, depth + 1) };
            case "details":
                return depth >= MaxDepth || Words(raw, "title") is not { } question
                    ? null
                    : new SiteBlock(kind) { Title = question, Blocks = Blocks(raw, "blocks", addresses, depth + 1) };
            case "heading":
                return Words(raw, "text") is { } heading
                    ? new SiteBlock(kind) { Text = heading, Level = OneOf(Levels, raw, "level") ?? "section" }
                    : null;
            case "text":
                var markdown = Words(raw, "markdown");
                return markdown != null || String(raw, "from") == "about"
                    ? new SiteBlock(kind) { Text = markdown }
                    : null;
            case "button":
                return Words(raw, "label") is { } label && Link(String(raw, "link"), addresses) is { } link
                    ? new SiteBlock(kind) { Text = label, Link = link }
                    : null;
            case "name":
                return new SiteBlock(kind) { Level = OneOf(Levels, raw, "level") ?? "title" };
            case "bio":
                return new SiteBlock(kind) { Include = Include(raw, ["summary", "full"], ["summary", "full"]) };
            case "menu" or "status":
                return new SiteBlock(kind);
            case not null when Lists.TryGetValue(kind, out var list):
                return new SiteBlock(kind)
                {
                    Look = OneOf(list.Looks, raw, "look") ?? list.Looks[0],
                    Title = Words(raw, "title"),
                    Limit = Limit(raw),
                    Include = Include(raw, list.Names, list.Default)
                };
            default:
                // the others have no text
                return null;
        }
    }

    /// <summary>Channels have no known names, so any will do</summary>
    private static List<string>? Include(JsonElement raw, string[]? names, string[]? otherwise)
    {
        var include = ListOf(raw, "include").Select(StringOf).OfType<string>()
            .Where(name => names?.Contains(name) ?? name.Length > 0).ToList();
        return include.Count > 0 ? include : otherwise?.ToList();
    }

    private static int? Limit(JsonElement raw) =>
        raw.TryGetProperty("limit", out var limit) && limit.ValueKind == JsonValueKind.Number &&
        limit.TryGetDouble(out var count) && count is >= 1 and <= MaxLimit && count == Math.Floor(count)
            ? (int)count
            : null;

    private static string? OneOf(string[] names, JsonElement raw, string name) =>
        String(raw, name) is { } value && names.Contains(value) ? value : null;

    /// <summary>Text with something in it</summary>
    private static string? Words(JsonElement raw, string name) =>
        String(raw, name)?.Trim() is { Length: > 0 } words ? words : null;

    private static IEnumerable<JsonElement> ListOf(JsonElement raw, string name) =>
        raw.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    internal static string? String(JsonElement raw, string name) =>
        raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty(name, out var value) ? StringOf(value) : null;

    /// <summary>Null for a string that is not valid UTF-16, as in <see cref="Posts.HtmlSafe"/></summary>
    internal static string? StringOf(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
