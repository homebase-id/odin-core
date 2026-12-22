using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Odin.Core.Time;
using Odin.Services.Drives;
using Odin.Services.PublicPage;
using Odin.Services.PublicPage.Posts;
using Odin.Services.PublicPage.PersonMetadata.SchemaDotOrg;

namespace Odin.Services.Tests.PublicPage;

public class HomebaseSsrServiceTests
{
    private static readonly Guid PostFileId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string PayloadBase = "https://frodo.test/api/guest/v1/drive/files/payload?alias=a&type=t";

    private static string Article(ChannelPost post)
    {
        var sb = new StringBuilder();
        new HomebaseSsrService(null!, null!, null!, null!, NullLogger<HomebaseSsrService>.Instance)
            .WritePostArticle("public", post, sb);
        return sb.ToString();
    }

    [Test]
    public void PostFieldsAndComments_AreEncoded()
    {
        var post = new ChannelPost
        {
            FileId = PostFileId,
            ImageUrl = "https://x.test/i.jpg?a=1&b='><script>alert(3)</script>",
            Content = new PostContent
            {
                Caption = "</h1><script>alert(1)</script>",
                Abstract = "<img src=x onerror=alert(2)>",
                Body = """[{"type":"p","children":[{"text":"body"}]}]"""
            },
            ReactionSummary = new ReactionSummary
            {
                TotalCommentCount = 1,
                Comments =
                [
                    new CommentPreview
                    {
                        OdinId = "sam.test'><script>alert(4)</script>",
                        Content = """{"body":"<script>alert(5)</script>"}""",
                        Reactions = [new ReactionContentPreview { ReactionContent = "<b>x</b>", Count = 2 }]
                    }
                ]
            }
        };

        var html = Article(post);

        Assert.That(html, Does.Not.Contain("<script>"));
        Assert.That(html, Does.Not.Contain("<img src=x"));
        Assert.That(html, Does.Not.Contain("<b>x</b>"));
        Assert.That(html, Does.Contain("<h1>&lt;/h1&gt;&lt;script&gt;alert(1)&lt;/script&gt;</h1>"));
        Assert.That(html, Does.Contain("<img src='https://x.test/i.jpg?a=1&amp;b=&#39;&gt;&lt;script&gt;alert(3)&lt;/script&gt;' width='600'/>"));
        Assert.That(html, Does.Contain("<p>&lt;img src=x onerror=alert(2)&gt;</p>"));
        Assert.That(html, Does.Contain("&lt;script&gt;alert(5)&lt;/script&gt;"));
        Assert.That(html, Does.Contain("&lt;b&gt;x&lt;/b&gt; (2)"));
        Assert.That(html, Does.Contain("<p>body</p>"));
    }

    [Test]
    public void MarkdownCaption_ShowsAsEncodedPlainTextWithLineBreaks()
    {
        var html = Article(new ChannelPost { Content = new PostContent { Caption = "# **Hi** <script>x</script>\n- two" } });

        Assert.That(html, Does.Contain("<h1>Hi &lt;script&gt;x&lt;/script&gt;<br/>two</h1>"));
        Assert.That(html, Does.Not.Contain("<script>"));
    }

    [Test]
    public void NoImageUrl_RendersNoImage()
    {
        var html = Article(new ChannelPost { Content = new PostContent { Caption = "c" } });
        Assert.That(html, Does.Not.Contain("<img"));
    }

    [Test]
    public void AComment_ShowsItsText()
    {
        var html = Article(WithComment("""{"body":"To be fair, it moved."}"""));

        Assert.That(html, Does.Contain("<a href='https://sam.dotyou.cloud'>sam.dotyou.cloud</a> : To be fair, it moved. ("));
        Assert.That(html, Does.Not.Contain("body&quot;"));
    }

    [TestCase("""{"body":"To be fair, it mo""")]
    [TestCase("To be fair, it moved.")]
    [TestCase("""{"text":"To be fair, it moved."}""")]
    [TestCase("")]
    public void ACommentWithoutReadableText_ShowsOnlyItsAuthor(string content)
    {
        var html = Article(WithComment(content));

        Assert.That(html, Does.Contain("<a href='https://sam.dotyou.cloud'>sam.dotyou.cloud</a> ("));
        Assert.That(html, Does.Not.Contain("To be fa"));
    }

    private static ChannelPost WithComment(string content) => new()
    {
        Content = new PostContent { Caption = "c" },
        ReactionSummary = new ReactionSummary
        {
            TotalCommentCount = 1,
            Comments = [new CommentPreview { OdinId = "sam.dotyou.cloud", Content = content }]
        }
    };

    [Test]
    public void NoAbstract_WritesNoEmptyParagraph()
    {
        var html = Article(new ChannelPost { Content = new PostContent { Caption = "c" } });
        Assert.That(html, Does.Not.Contain("<p></p>"));
    }

    [Test]
    public void Date_IsInvariantIso_AndFallsBackToCreated()
    {
        var created = new UnixTimeUtc(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero));
        var html = Article(new ChannelPost { Created = created, Content = new PostContent { Caption = "c" } });
        Assert.That(html, Does.Contain("<p><time datetime='2026-03-01T10:00:00Z'>2026-03-01</time></p>"));
    }

    [Test]
    public void PayloadUrl_EscapesTheKey_UsesAGuidFileId_AndNeedsABase()
    {
        var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var post = new ChannelPost { FileId = PostFileId, PayloadUrlBase = PayloadBase };
        Assert.That(post.PayloadUrl("a b&c"), Is.EqualTo($"{PayloadBase}&fileId={PostFileId}&key=a%20b%26c"));
        Assert.That(post.PayloadUrl("k", other.ToString()), Is.EqualTo($"{PayloadBase}&fileId={other}&key=k"));
        Assert.That(post.PayloadUrl("k", "not-a-guid"), Is.EqualTo($"{PayloadBase}&fileId={PostFileId}&key=k"));
        Assert.That(new ChannelPost { FileId = PostFileId }.PayloadUrl("k"), Is.Null);
    }

    // #2010: every value the profile pages and post links interpolate is encoded, and client-written URLs and slugs
    // can't leave their attribute

    [Test]
    public void TheProfileHeader_IsEncoded()
    {
        var sb = new StringBuilder();
        HomebaseSsrService.WriteProfileHeader(sb, new PersonSchema
        {
            Name = "<script>alert(1)</script>", Status = "a & b", BioSummary = "'><img src=x>"
        });

        var html = sb.ToString();
        Assert.That(html, Does.Not.Contain("<script>"));
        Assert.That(html, Does.Not.Contain("<img"));
        Assert.That(html, Does.Contain("<h1>&lt;script&gt;alert(1)&lt;/script&gt;</h1>"));
        Assert.That(html, Does.Contain("<h2>a &amp; b</h2>"));
    }

    [Test]
    public void ALink_ToHttps_IsEncoded_AndAnyOtherSchemeIsTextOnly()
    {
        Assert.That(HomebaseSsrService.Link("https://x.test/?a=1&b='x", "site"),
            Is.EqualTo("<a href='https://x.test/?a=1&amp;b=&#39;x'>site</a>"));
        Assert.That(HomebaseSsrService.Link("javascript:alert(1)", "<b>me</b>"), Is.EqualTo("&lt;b&gt;me&lt;/b&gt;"));
        Assert.That(HomebaseSsrService.Link("mailto:me@x.test", "mail"), Is.EqualTo("<a href='mailto:me@x.test'>mail</a>"));
    }

    [Test]
    public void APostLink_EscapesTheSlugAsAPathSegment()
    {
        var link = HomebaseSsrService.PostLink("public", "a'b\"><script>/../x");
        Assert.That(link, Does.Not.Contain("'").And.Not.Contain("\"").And.Not.Contain("<").And.Not.Contain("/../"));
        Assert.That(HomebaseSsrService.PostLink("public", ".."), Does.EndWith("/public/%2E%2E"), "a dot-segment would resolve upwards");

        var sb = new StringBuilder();
        new HomebaseSsrService(null!, null!, null!, null!, NullLogger<HomebaseSsrService>.Instance).WriteChannelPostListBody(
            "public", new ChannelDefinition(), sb, [new ChannelPost { Content = new PostContent { Caption = "t", Slug = "x'><script>" } }]);
        Assert.That(sb.ToString(), Does.Not.Contain("<script>").And.Not.Contain("x'>"));
    }
}
