#nullable enable
using System;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps.Platform;
using Odin.Services.Drives;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.Encryption;

namespace Odin.Hosting.Tests.V2.DriveWrite;

/// <summary>A copy's <see cref="CopyFileRequestV2.SourceToken"/> is found only among this identity's apps</summary>
[TestFixture]
public class CopyFileSourceTokenAcrossIdentitiesTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task ASourceTokenOfAnotherIdentityIsRefused()
    {
        // Sam's app may read his Chat drive, whose alias is Frodo's too; refused before the source is read
        var owner = await LoginAsOwner(Identities.Frodo);
        var target = await ZkTestFiles.CreateServerShareDriveAsync(owner);
        var samsApp = await AppSession.SetupAsync(await LoginAsOwner(Identities.Sam), ChatApp.ChatDrive, DrivePermission.Read);

        var copy = await owner.Drives.Writer.CopyFile(target.Alias, SampleMetadataData.CreateWithContent(fileType: 100, "a copy"),
            new CopyFileSourceV2 { DriveId = ChatApp.ChatDrive.Alias, FileId = Guid.NewGuid() },
            [new PayloadCopy { SourcePayloadKey = "photo_pic", TargetPayloadKey = "photo_pic" }],
            KeyHeader.NewRandom16(), sourceToken: samsApp.Token.ToPortableBytes64());

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), copy.Error?.Content);
        Assert.That(copy.Error!.Content, Does.Contain("Invalid token"));
    }
}
