using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Storage;
using Odin.Hosting.Tests._Universal.ApiClient;
using Odin.Hosting.Tests._Universal.ApiClient.Owner;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests._V2.ApiClient.TestCases;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Drive;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.Tests._V2.Tests.Drive.WriteFileTests;

/// <summary>
/// A copy tells the target drive's sockets of its new file as an upload does. Here, not in the fast framework, because
/// it receives over a real WebSocket.
/// </summary>
[TestFixture]
public class CopyFileEventTests
{
    private WebScaffold _scaffold;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _scaffold = new WebScaffold(GetType().Name);
        _scaffold.RunBeforeAnyTests(testIdentities: new List<TestIdentity> { TestIdentities.Pippin });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _scaffold.RunAfterAnyTests();

    [SetUp]
    public void Setup()
    {
        _scaffold.ClearAssertLogEventsAction();
        _scaffold.ClearLogEvents();
    }

    [TearDown]
    public void TearDown() => _scaffold.AssertLogEvents();

    [Test]
    public async Task TheTargetDrivesSocketIsToldOfTheCopy()
    {
        var owner = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Pippin);
        var source = TargetDrive.NewTargetDrive();
        var target = TargetDrive.NewTargetDrive();
        await owner.DriveManager.CreateDrive(source, "Copy source", "", allowAnonymousReads: false);
        await owner.DriveManager.CreateDrive(target, "Copy target", "", allowAnonymousReads: false);
        var caller = new OwnerTestCase(target);
        await caller.Initialize(owner);
        var writer = new DriveWriterV2Client(owner.Identity.OdinId, caller.GetFactory());

        var payload = SamplePayloadDefinitions.GetPayloadDefinitionWithThumbnail1();
        payload.Iv = ByteArrayUtil.GetRndByteArray(16);
        var fileKey = KeyHeader.NewRandom16();
        var (upload, _, _, _) = await writer.CreateEncryptedFile(source.Alias, SampleMetadataData.CreateWithContent(100, "source"),
            new TransitOptions(), new UploadManifest { PayloadDescriptors = [payload.ToPayloadDescriptor()] }, [payload],
            keyHeader: fileKey);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);

        var socket = await DriveEventSocket.ConnectOwnerAsync(owner.Identity.OdinId, owner.GetTokenContext(),
            new EstablishConnectionOptions { Drives = [target], ResultShape = FileResultShape.Minimal });
        try
        {
            var copy = await writer.CopyFile(target.Alias, SampleMetadataData.CreateWithContent(100, "copy"),
                new CopyFileSourceV2 { DriveId = source.Alias, FileId = upload.Content!.FileId }, null,
                new KeyHeader { Iv = ByteArrayUtil.GetRndByteArray(16), AesKey = fileKey.AesKey });
            Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);

            var added = await socket.NextAsync(ClientNotificationType.FileAdded);
            Assert.That(added.GetProperty("fileRef").GetProperty("fileId").GetGuid(), Is.EqualTo(copy.Content!.FileId));
        }
        finally
        {
            await socket.DisconnectAsync();
        }
    }
}
