#nullable enable
using System.Text.RegularExpressions;

namespace Odin.Services.PublicPage.Seo;

/// <summary>
/// /llms.txt: tells an AI that the website is somebody's identity, and where to check it. The format is that of
/// https://llmstxt.org. It names addresses that anyone can open, and has nothing else of the owner than the name.
/// </summary>
internal static partial class LlmsTxt
{
    /// <param name="name">Of the published profile, which always has one; null when there is no profile</param>
    internal static string Build(string domain, string? name)
    {
        var title = Plain(name ?? "");
        var profile = name == null ? "" : $"- [Profile](https://{domain}/pub/profile): name, biography and links, as JSON\n";
        return $"""
            # {(title.Length == 0 ? domain : title)}

            > The website of {domain}, a Homebase.id identity: the domain is this person's identity, with a server of its own that holds their data and their public keys.

            What is here is what they share with everyone. Most of what an identity has is private, and only for people they connect with.

            ## Who this is

            {profile}- [DID document](https://{domain}/.well-known/did.json): public keys, to check a signature; with one under keyAgreement, something can be encrypted for them too
            - [WebFinger](https://{domain}/.well-known/webfinger?resource=acct:@{domain}): the same identity for other services

            ## What they write

            - [Posts](https://{domain}/posts)
            - [RSS feed](https://{domain}/feed.xml): the latest articles
            - [All pages](https://{domain}/sitemap.xml)

            """.ReplaceLineEndings("\n");
    }

    /// <summary>One line in which every sign of Markdown is escaped, so that it can't add a heading or a link under another text</summary>
    private static string Plain(string text) => Markup().Replace(Space().Replace(text, " ").Trim(), @"\$0");

    [GeneratedRegex(@"[\s\p{Cc}]+")]
    private static partial Regex Space();

    [GeneratedRegex(@"[\\`*_#<>\[\]()!~|]")]
    private static partial Regex Markup();
}
