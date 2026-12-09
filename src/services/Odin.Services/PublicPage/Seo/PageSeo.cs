using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Web;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;
using Odin.Services.PublicPage.Posts;

namespace Odin.Services.PublicPage.Seo;

/// <summary>Article fields that feed article:* meta tags and the BlogPosting JSON-LD</summary>
public class ArticleSeo
{
    public string Headline { get; init; }
    public string Description { get; init; }
    public DateTimeOffset Published { get; init; }
    public DateTimeOffset Modified { get; init; }
    public string AuthorName { get; init; }
    public string AuthorUrl { get; init; }
    public int? WordCount { get; init; }

    /// <summary>The article fields of an article post; null for any other post</summary>
    public static ArticleSeo From(ChannelPost post, PersonSchema person, string domain)
    {
        if (post?.Content?.IsArticle != true) return null;
        return new ArticleSeo
        {
            Headline = MarkdownText.ToTitle(post.Content.Caption),
            Description = ArticleBodyRenderer.Description(post.Content),
            Published = post.PublishedDate.ToDateTimeOffset(),
            Modified = post.Modified.ToDateTimeOffset(),
            AuthorName = string.IsNullOrEmpty(person?.Name) ? domain : person.Name,
            AuthorUrl = $"https://{domain}",
            WordCount = post.Content.WordCount
        };
    }
}

public static class PageSeo
{
    public const int MaxTitleLength = 60;

    /// <summary>
    /// The title, meta description, Open Graph, Twitter card and (for articles) article:* tags plus BlogPosting JSON-LD.
    /// The title and description are cut to fit; all values are encoded here; callers pass raw strings.
    /// </summary>
    public static string BuildMetaTags(
        string title, string description, string siteName, string ogType,
        string pageUrl, string imageUrl, ArticleSeo article)
    {
        static string E(string s) => HttpUtility.HtmlEncode(s ?? "");

        title = Cut(title, MaxTitleLength);
        description = Cut(description, LinkPreviewDefaults.MaxDescriptionLength);
        var hasImage = !string.IsNullOrEmpty(imageUrl);
        var b = new StringBuilder(1024);

        b.AppendLine($"<title>{E(title)}</title>");
        b.AppendLine($"<meta name='description' content='{E(description)}'/>");

        b.AppendLine($"<meta property='og:title' content='{E(title)}'/>");
        b.AppendLine($"<meta property='og:description' content='{E(description)}'/>");
        b.AppendLine($"<meta property='og:url' content='{E(pageUrl)}'/>");
        b.AppendLine($"<meta property='og:site_name' content='{E(siteName)}'/>");
        b.AppendLine($"<meta property='og:type' content='{E(article != null ? "article" : ogType)}'/>");
        if (hasImage)
        {
            b.AppendLine($"<meta property='og:image' content='{E(imageUrl)}'/>");
        }

        b.AppendLine($"<meta name='twitter:card' content='{(hasImage ? "summary_large_image" : "summary")}'/>");
        b.AppendLine($"<meta name='twitter:title' content='{E(title)}'/>");
        b.AppendLine($"<meta name='twitter:description' content='{E(description)}'/>");
        if (hasImage)
        {
            b.AppendLine($"<meta name='twitter:image' content='{E(imageUrl)}'/>");
        }

        if (article != null)
        {
            b.AppendLine($"<meta property='article:published_time' content='{Iso(article.Published)}'/>");
            b.AppendLine($"<meta property='article:modified_time' content='{Iso(article.Modified)}'/>");
            b.AppendLine($"<meta property='article:author' content='{E(article.AuthorUrl)}'/>");
            b.AppendLine("<script type='application/ld+json'>");
            b.AppendLine(BuildBlogPostingJson(article, pageUrl, imageUrl));
            b.AppendLine("</script>");
        }

        return b.ToString();
    }

    public static string BuildBlogPostingJson(ArticleSeo a, string pageUrl, string imageUrl)
    {
        var json = new Dictionary<string, object>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "BlogPosting",
            ["headline"] = a.Headline ?? "",
            ["description"] = string.IsNullOrEmpty(a.Description) ? null : a.Description,
            ["datePublished"] = Iso(a.Published),
            ["dateModified"] = Iso(a.Modified),
            ["author"] = new Dictionary<string, string> { ["@type"] = "Person", ["name"] = a.AuthorName ?? "", ["url"] = a.AuthorUrl ?? "" },
            ["image"] = string.IsNullOrEmpty(imageUrl) ? null : imageUrl,
            ["wordCount"] = a.WordCount is > 0 ? a.WordCount : null,
            ["mainEntityOfPage"] = pageUrl
        };

        // The default encoder escapes < > & ' as \uXXXX, so the text can never contain </script>.
        return JsonSerializer.Serialize(json.Where(p => p.Value != null).ToDictionary());
    }

    /// <summary>
    /// At most maxLength characters, with an ellipsis when cut: at the last space in the second half, if there is one,
    /// and never inside a surrogate pair
    /// </summary>
    public static string Cut(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0 || text.Length <= maxLength) return text;
        var cut = text[..Math.Max(1, maxLength - 1)];
        if (char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
        var space = cut.LastIndexOf(' ');
        if (space > maxLength / 2) cut = cut[..space];
        return cut.TrimEnd() + "…";
    }

    private static string Iso(DateTimeOffset d) => $"{d.UtcDateTime:s}Z";
}
