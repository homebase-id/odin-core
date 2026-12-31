using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Controllers.Base;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;

namespace Odin.Hosting.Tests.V2.DriveRead;

/// <summary>Stored content is sent so that a browser can show it but never runs anything in it.</summary>
[TestFixture]
public class StoredFileHeadersTests : V2Fixture
{
    [TestCase("image/png", false)]
    [TestCase("IMAGE/JPEG", false)]
    [TestCase("image/webp; q=1", false)]
    [TestCase("video/mp4", false)]
    [TestCase("audio/mpeg", false)]
    [TestCase("application/pdf", false)]
    [TestCase("application/json", false)]
    [TestCase("application/octet-stream", false)]
    [TestCase("image/svg+xml", true)]
    [TestCase(" Image/SVG+XML ;charset=utf-8", true)]
    [TestCase("text/html", true)]
    [TestCase("text/plain", true)]
    [TestCase("text/xml", true)]
    [TestCase("application/xhtml+xml", true)]
    [TestCase("multipart/x-mixed-replace", true)]
    [TestCase("image/png,text/html", true)]
    [TestCase("image/png; a=b,text/html", true)]
    [TestCase("", true)]
    [TestCase(null, true)]
    public void OnlyTypesKnownToBeHarmlessAreSentWithoutThePolicy(string contentType, bool policy)
    {
        Assert.That(StoredFileHeaders.MayOpenAsDocument(contentType), Is.EqualTo(policy));
    }

    [TestCase("image/svg+xml", true)]
    [TestCase("text/html", true)]
    [TestCase("image/png", false)]
    public async Task PayloadsAndThumbnailsCarryTheHeaders(string contentType, bool policy)
    {
        var spec = CallerSpec.Owner(DriveSpec.Anon());
        var (_, owner) = await SetupCallerWithOwner(spec);
        var content = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        var payload = new TestPayloadDefinition
        {
            Key = "filekey1",
            ContentType = contentType,
            Content = content,
            Thumbnails = [new ThumbnailContent { PixelWidth = 20, PixelHeight = 20, ContentType = contentType, Content = content }]
        };

        var metadata = SampleMetadataData.Create(fileType: 100, acl: AccessControlList.Anonymous);
        var manifest = new UploadManifest { PayloadDescriptors = new List<TestPayloadDefinition> { payload }.ToPayloadDescriptorList().ToList() };
        var upload = await owner.Drives.Writer.CreateNewUnencryptedFile(spec.TargetDrive.Alias, metadata, manifest, [payload]);
        Assert.That(upload.IsSuccessStatusCode, Is.True, $"upload failed: {upload.StatusCode}");
        var file = upload.Content!;

        // As a visitor reads it
        using var visitor = Host.CreateAnonymousClient(owner.Identity);
        var address = $"https://{owner.Identity}/api/v2/drives/{file.DriveId}/files/{file.FileId}/payload/{payload.Key}";
        AssertHeaders("payload", await visitor.GetAsync(address), contentType, policy);
        AssertHeaders("thumbnail", await visitor.GetAsync(address + "/thumb?width=20&height=20"), contentType, policy);
    }

    private static void AssertHeaders(string what, HttpResponseMessage response, string contentType, bool policy)
    {
        string Header(string name) => response.Headers.TryGetValues(name, out var values) ? string.Join("|", values) : null;

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), what);
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo(contentType), what);
        Assert.That(Header("X-Content-Type-Options"), Is.EqualTo("nosniff"), what);
        Assert.That(Header("Content-Security-Policy"), Is.EqualTo(policy ? StoredFileHeaders.DocumentPolicy : null), what);
    }
}
