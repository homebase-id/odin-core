using System.Threading.Tasks;
using NSubstitute;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authorization.Acl;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.Management;
using Odin.Services.Peer.Encryption;

namespace Odin.Services.Tests.AppNotifications;

/// <summary>
/// A zero-knowledge drive's own file reaches only a socket holding the drive's key, as a query leaves it
/// out for anyone else (docs/zero-knowledge-drive-api-plan.md, decision 5).  The check runs before any
/// result shape is built, so a minimal socket gets no reference to it either, and building the message
/// never throws for a socket it isn't for.
/// </summary>
public class DriveEventMessageTests
{
    // The real read rule. The owner and the zero-knowledge checks it makes need none of the service's dependencies; an
    // event with no drive puts every other file on an ordinary drive, judged by its ACL as before
    private static readonly IDriveAclAuthorizationService ReadRule =
        new DriveAclAuthorizationService(null!, null!, null!, null!);

    [TestCase(EncryptionType.ZkDrive, true, true, TestName = "AZkDriveFileReachesTheOwnerConsole")]
    [TestCase(EncryptionType.ZkDrive, false, false, TestName = "AZkDriveFileDoesNotReachAnApp")]
    [TestCase(EncryptionType.Sealed, true, true, TestName = "ADepositReachesTheOwnerConsole")]
    [TestCase(EncryptionType.Sealed, false, false, TestName = "ADepositDoesNotReachAnApp")]
    [TestCase(EncryptionType.Aes, false, true, TestName = "AnyOtherFileStillReachesAnApp")]
    public async Task AZkDriveFileReachesOnlyASocketHoldingTheDriveKey(EncryptionType type, bool holdsMasterKey, bool expected)
    {
        var header = Header(type);
        var socket = Socket(holdsMasterKey);

        foreach (var (current, previous) in new (ServerFileHeader? Current, ServerFileHeader? Previous)[] { (header, null), (null, header) })
        {
            var message = new DriveEventMessage(ClientNotificationType.FileAdded, null, current, previous);
            Assert.That(await message.VisibleToAsync(socket, ReadRule), Is.EqualTo(expected));
        }
    }

    [TestCase(true, true, true, TestName = "AZkDriveFileReachesAnAppDeviceHoldingTheAppKey")]
    [TestCase(false, true, false, TestName = "AZkDriveFileDoesNotReachADeviceOfTheAppWithoutTheAppKey")]
    [TestCase(true, false, false, TestName = "AZkDriveFileDoesNotReachADeviceWhoseAppHasNoCopyForThatDrive")]
    public async Task AZkDriveFileReachesAnAppDeviceOnlyWithTheAppKeyAndACopyForItsDrive(bool deviceHoldsAppKey,
        bool appHasCopyForTheDrive, bool expected)
    {
        // docs/zero-knowledge-drive-api-plan.md, step 3: an older build of the app has no mark, and must get no event
        var driveId = System.Guid.NewGuid();
        var header = Header(EncryptionType.ZkDrive);
        header.FileMetadata.File = new Odin.Services.Drives.InternalDriveFileId(driveId, System.Guid.NewGuid());
        var copyFor = appHasCopyForTheDrive ? driveId : System.Guid.NewGuid();
        var socket = new DeviceSocket
        {
            Opener = new SocketApp(null, new OdinContext
            {
                Caller = new CallerContext(new OdinId("frodo.dotyou.cloud"), null, SecurityGroupType.Owner,
                    odinClientContext: new OdinClientContext
                    {
                        HoldsZkAppKey = deviceHoldsAppKey,
                        ZkDriveKeys = new System.Collections.Generic.Dictionary<System.Guid, ZkAppDriveKey>
                        {
                            [copyFor] = new("locked drive key", "locked write-only key")
                        }
                    })
            }, [], null)
        };

        var message = new DriveEventMessage(ClientNotificationType.FileAdded, null, header, null);
        Assert.That(await message.VisibleToAsync(socket, ReadRule), Is.EqualTo(expected));
    }

    [Test]
    public async Task TheAclStillDecides()
    {
        var message = new DriveEventMessage(ClientNotificationType.FileAdded, null, Header(EncryptionType.Aes), null);
        Assert.That(await message.VisibleToAsync(Socket(holdsMasterKey: false, SecurityGroupType.Authenticated), ReadRule), Is.False);
    }

    [Test]
    public async Task ADeleteIsJudgedByTheFileAsItWas()
    {
        // The tombstone no longer says who could read the file; the ACL it had does
        var asItWas = Header(EncryptionType.Aes, AccessControlList.OwnerOnly);
        var tombstone = Header(EncryptionType.Aes, AccessControlList.Anonymous);

        var message = new DriveEventMessage(ClientNotificationType.FileDeleted, null, tombstone, asItWas);
        Assert.That(await message.VisibleToAsync(Socket(holdsMasterKey: false, SecurityGroupType.Authenticated), ReadRule), Is.False);
    }

    [TestCase(SecurityGroupType.Owner, true, TestName = "ADriveThatBlocksEnumerationTellsTheOwnerOfAFile")]
    [TestCase(SecurityGroupType.Connected, false, TestName = "ADriveThatBlocksEnumerationTellsNoConnectionOfAFile")]
    [TestCase(SecurityGroupType.Anonymous, false, TestName = "ADriveThatBlocksEnumerationTellsNoVisitorOfAFile")]
    public async Task OnADriveThatBlocksEnumerationOnlyWhoMayListItHearsOfAFile(SecurityGroupType level, bool expected)
    {
        // Every new drop's header carries its address; telling a reader of it would hand out what only its link should
        var drive = new StorageDrive(null!, new StorageDriveData
        {
            TargetDriveInfo = TargetDrive.NewTargetDrive(),
            AllowAnonymousReads = true,
            BlockEnumeration = true
        });
        var message = new DriveEventMessage(ClientNotificationType.FileAdded, drive,
            Header(EncryptionType.Aes, AccessControlList.Anonymous), null);
        Assert.That(await message.VisibleToAsync(Socket(holdsMasterKey: level == SecurityGroupType.Owner, level), ReadRule),
            Is.EqualTo(expected));
    }

    [TestCase(true, TestName = "AV2MinimalSocketGetsVersionUpdatedWhenAV1OneIsServedFirst")]
    [TestCase(false, TestName = "AV1MinimalSocketGetsNoVersionUpdatedWhenAV2OneIsServedFirst")]
    public async Task OneEventsMinimalMessageAnswersEachSocketsApiVersion(bool v1First)
    {
        // The message is built once per event for the minimal sockets: once for the V2 ones and once for the rest
        var header = Header(EncryptionType.Aes);
        header.FileMetadata = new FileMetadata { IsEncrypted = true, VersionTagModified = new Odin.Core.Time.UnixTimeUtc(4242) };
        var message = new DriveEventMessage(ClientNotificationType.FileAdded, null, header, null);
        var (v1, v2) = (MinimalSocket(apiVersion: 1), MinimalSocket(apiVersion: 2));

        string?[] json = v1First
            ? [await message.MessageForAsync(v1, ReadRule), await message.MessageForAsync(v2, ReadRule)]
            : [null, await message.MessageForAsync(v2, ReadRule)];
        json[0] ??= await message.MessageForAsync(v1, ReadRule);

        Assert.That(json[0], Does.Not.Contain("versionUpdated"), "the V1 socket's message");
        Assert.That(json[1], Does.Contain("versionUpdated"), "the V2 socket's message");
    }

    private static DeviceSocket MinimalSocket(int apiVersion)
    {
        var socket = Socket(holdsMasterKey: true);
        socket.ResultShape = FileResultShape.Minimal;
        socket.DeviceOdinContext!.SetPermissionContext(new PermissionContext([],
            new SensitiveByteArray(ByteArrayUtil.GetRndByteArray(16))));
        socket.DeviceOdinContext.SetApiVersion(apiVersion);
        return socket;
    }

    private static ServerFileHeader Header(EncryptionType type, AccessControlList? acl = null) => new()
    {
        EncryptedKeyHeader = new EncryptedKeyHeader
        {
            EncryptionVersion = 1,
            Type = type,
            Iv = ByteArrayUtil.GetRndByteArray(16),
            EncryptedAesKey = ByteArrayUtil.GetRndByteArray(48)
        },
        FileMetadata = new FileMetadata { IsEncrypted = true },
        ServerMetadata = new ServerMetadata { AccessControlList = acl ?? AccessControlList.OwnerOnly }
    };

    private static DeviceSocket Socket(bool holdsMasterKey, SecurityGroupType level = SecurityGroupType.Owner)
    {
        var masterKey = holdsMasterKey ? ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray() : null;
        return new DeviceSocket
        {
            Opener = new SocketApp(null, new OdinContext
            {
                Caller = new CallerContext(new OdinId("frodo.dotyou.cloud"), masterKey, level)
            }, [], null)
        };
    }
}
