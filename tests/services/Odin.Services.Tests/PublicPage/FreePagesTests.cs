#nullable enable

using NUnit.Framework;
using Odin.Core;
using Odin.Services.PublicPage.FreePage;

namespace Odin.Services.Tests.PublicPage;

[TestFixture]
public class FreePagesTests
{
    private const string Id = "57d62c1a-901b-7e00-633e-833a4743c7a8";
    private const string Address = "/api/v2/drives/ec83345a-f6a7-47d4-404e-f8b0f8844caa/files/" + Id + "/payload/dflt_key";

    private static FreePageFiles? FilesOf(string json) => FreePages.FilesOf(json.ToUtf8ByteArray());

    [TestCase(Id)]
    [TestCase("57d62c1a901b7e00633e833a4743c7a8")]
    public void AFileHasTheAddressOfTheFileItsListNames(string id)
    {
        var files = FilesOf($$"""[{ "name": "images/æble 1.jpg", "fileId": "{{id}}", "type": "image/jpeg", "hash": "ab" }]""")!;
        Assert.That(files.Find("images/æble%201.jpg?v=2"), Is.EqualTo(Address));
        Assert.That(files.Find("images/cow.jpg"), Is.Null);
    }

    /// <summary>An entry without a name or an id says nothing, and the others count</summary>
    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("""{ "name": "b" }""")]
    [TestCase("""{ "name": "b", "fileId": null }""")]
    [TestCase("""{ "name": "b", "fileId": "../../../pub/image" }""")]
    [TestCase("""{ "name": "b", "fileId": "x\" onload=\"alert(1)" }""")]
    [TestCase($$"""{ "name": " ", "fileId": "{{Id}}" }""")]
    public void OnlyAnEntryWithANameAndAnIdIsAFile(string entry)
    {
        var files = FilesOf($$"""[{{entry}}, { "name": "a", "fileId": "{{Id}}" }]""")!;
        Assert.That(files.Find("a"), Is.EqualTo(Address));
        Assert.That(files.Find("b"), Is.Null);
        Assert.That(files.Find(" "), Is.Null);
    }

    [TestCase("")]
    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("\"images/cow.jpg\"")]
    [TestCase("[\"images/cow.jpg\"]")]
    [TestCase("[{ \"name\": 1 }]")]
    [TestCase("[")]
    public void WhatIsNoListIsNone(string json) => Assert.That(FilesOf(json), Is.Null);

    [Test]
    public void AnEmptyListIsOne() => Assert.That(FilesOf("[]"), Is.Not.Null);
}
