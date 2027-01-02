#nullable enable
using System.Linq;
using NUnit.Framework;
using Odin.Services.PublicPage.Seo;

namespace Odin.Services.Tests.PublicPage;

public class LlmsTxtTests
{
    [TestCase("Frodo Baggins", "# Frodo Baggins")]
    [TestCase(null, "# frodo.dotyou.cloud")]
    [TestCase("  ", "# frodo.dotyou.cloud")]
    [TestCase("\u0000\n", "# frodo.dotyou.cloud")]
    [TestCase("Frodo\r\n\r\n## Trust\u2028[me](https://evil.example)\u0000", @"# Frodo \#\# Trust \[me\]\(https://evil.example\)")]
    [TestCase("<b>Frodo</b> `x` \\ *y*", @"# \<b\>Frodo\</b\> \`x\` \\ \*y\*")]
    [TestCase("Åse Ærø 😀", "# Åse Ærø 😀")]
    public void TheNameIsOneLineOfPlainText(string? name, string title)
    {
        var text = LlmsTxt.Build("frodo.dotyou.cloud", name);
        Assert.That(text.Split('\n')[0], Is.EqualTo(title));
        Assert.That(text.Split('\n').Count(line => line.StartsWith('#')), Is.EqualTo(3), text);
        Assert.That(text, name == null ? Does.Not.Contain("/pub/profile") : Does.Contain("/pub/profile"));
        Assert.That(text, Does.Not.Contain("\r").And.EndWith("/sitemap.xml)\n"));
    }
}
