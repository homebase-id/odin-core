#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Storage.Concurrency;
using Odin.Core.Storage.Database.Identity.Connection;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.CircleMembership;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.AppDrives;
using Odin.Hosting.Tests.V2.Auth;
using Odin.Hosting.Tests.V2.DriveWrite;
using Odin.Hosting.Tests.V2.OwnerConsole;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.Ported.Transit;
using Odin.Services.Apps;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Membership.Connections.Requests;
using Odin.Services.Peer;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.Util;
using Odin.Services.Drives.FileSystem.Base.Upload;

using static Odin.Hosting.Tests.V2.ZeroKnowledge.ZkTestFiles;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A new identity's Chat drive is Private.  Setup makes no Chat drive: the owner's browser makes it with its
/// keys, and the server then makes the Chat circle and registers the Chat app, with whoever connected meanwhile in the
/// circle.  An install never creates it, and an older identity's Server Share Chat drive is never converted.  Messages
/// go both ways between a Private and a Server Share Chat drive.
/// </summary>
/// <remarks>
/// Frodo, Sam and Merry are identities made now, as the fixture's baseline leaves them.  Where a test needs an older identity,
/// it is given the Server Share Chat drive such an identity keeps (<see cref="V2Fixture.GiveTheChatDriveAnOlderIdentityHasAsync"/>).
/// </remarks>
[TestFixture]
public class ChatDrivePrivateTests : V2Fixture
{
    private const string Content = "a message";
    private const string Thumbsup = ":thumbsup:";

    private static readonly TargetDrive Chat = ChatApp.ChatDrive;
    private static readonly CreateDriveRequest ChatDefinition = PlatformApps.DriveDefinition(ChatApp.ChatDrive);

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam, Identities.Merry];

    private readonly NodeLockThatCanFail _nodeLock = new();

    protected override void ConfigureRootContainer(ContainerBuilder cb) => cb.RegisterInstance(_nodeLock).As<INodeLock>().SingleInstance();

    [SetUp]
    public void EveryLockCanBeTaken() => _nodeLock.FailFor = null;

    [Test]
    public async Task ANewIdentityHasNoChatDriveUntilItsBrowserMakesItPrivateAndThenChatIsRegisteredWithItsCircle()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);

        // After setup: no Chat drive, no Chat registration, no Chat circle.  Its other two drives are there, Server Share
        var atSetup = await frodo.Admin.GetDrives();
        Assert.That(atSetup.Select(d => d.TargetDriveInfo), Has.None.EqualTo(Chat), "setup makes no Chat drive");
        Assert.That(atSetup.Where(d => d.TargetDriveInfo == ChatApp.StickerDrive || d.TargetDriveInfo == ChatApp.ListsDrive)
                .Select(d => d.SharingModel),
            Is.EqualTo(new[] { DriveSharingModel.Collaborative, DriveSharingModel.Collaborative }),
            "the Sticker and Lists drives are made at setup, Server Share");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.False, "Chat's registration waits for its drive");
        Assert.That(await CircleIdsAsync(frodo), Has.None.EqualTo(ChatApp.ChatCircle.Id), "and so does its circle");

        // The owner's browser is told to make it, Private
        var (zkMasterKey, _, _) = await ZkOwnerSteps.MakeZeroKnowledgeAsync(frodo, OwnerLogin.DefaultPassword);
        var missing = await ZkOwnerSteps.Client(frodo).GetMissingDrives();
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.OK), missing.Error?.Content);
        Assert.That(missing.Content!.Where(d => d.TargetDrive == Chat).Select(d => (d.SharingModel, d.AppId, d.DriveSlug)),
            Is.EqualTo(new[] { (DriveSharingModel.Private, (Guid?)ChatApp.AppId, ChatDefinition.DriveSlug) }),
            "missing-drives lists the Chat drive as Private");

        var made = await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        var drive = await frodo.Admin.GetDrive(Chat);
        Assert.That((drive.SharingModel, drive.AppId, drive.ZkMasterKeyEncryptedStorageKey != null, drive.WriteOnlyPublicKeyJwk),
            Is.EqualTo((DriveSharingModel.Private, (Guid?)ChatApp.AppId, true, made[Chat.Alias].WriteOnlyPublicKeyJwk)),
            "the drive the browser made: Private, Chat's, with the browser's keys");
        Assert.That((await ZkOwnerSteps.Client(frodo).GetMissingDrives()).Content!.Select(d => d.TargetDrive), Has.None.EqualTo(Chat));

        // The server registered Chat with what its definition declares, and made its circle
        var chat = await frodo.Admin.GetRegisteredApp(ChatApp.AppId);
        Assert.That(chat.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)),
            Is.SupersetOf(ChatApp.Definition.Grants.Select(g => (g.Drive, g.Permission))), "the grants its definition declares");
        Assert.That(chat.Grant.PermissionSet.Keys, Is.SupersetOf(ChatApp.Definition.Permissions.Keys), "and its permission keys");
        Assert.That(chat.CircleMemberPermissionSetGrantRequest.Drives.Select(d => (d.PermissionedDrive.Drive, d.PermissionedDrive.Permission)),
            Is.EquivalentTo(new[] { (Chat, DrivePermission.Write | DrivePermission.React) }), "Chat's circle members get the Chat drive alone");

        var circle = await frodo.Admin.GetCircleDefinition(ChatApp.ChatCircle.Id);
        Assert.That((circle.AppId, circle.GrantOn), Is.EqualTo(((Guid?)ChatApp.AppId, CircleGrantOn.Connect)), "the Chat circle, granted on connect");
        Assert.That(circle.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)),
            Is.EqualTo(new[] { (Chat, DrivePermission.Write | DrivePermission.React) }), "which lets a connection deposit and react");
    }

    [Test]
    public async Task WhoConnectedBeforeTheChatDriveWasMadeIsInTheChatCircleOnceItIsMadeAndCanDepositAMessage()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        await GiveTheChatDriveAnOlderIdentityHasAsync(sam); // an older identity, with a Chat drive of his own to send from

        // They connect while Frodo's Chat circle is still to come: nothing enrols Sam in it
        await PeerFlow.ConnectAsync(sam, frodo);
        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Has.None.EqualTo(ChatApp.ChatCircle.Id.Value),
            "precondition: there is no Chat circle to be in yet");

        var keys = (await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey))[Chat.Alias];

        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value),
            "Sam, connected before the circle was made, is in it once it is");

        // So Sam's client may fetch the drive's public key and deposit a message, which Frodo's device opens
        var key = await PeerDrivePublicKeyAsync(sam, frodo.Identity, ChatApp.Definition.AppSlug, ChatDefinition.DriveSlug);
        Assert.That((key.SharingModel, key.IsZeroKnowledge, key.CallerMayWrite, key.PublicKeyJwk),
            Is.EqualTo((DriveSharingModel.Private, true, true, keys.WriteOnlyPublicKeyJwk)), "the Chat drive is Private, and Sam may write to it");
        var uniqueId = Guid.NewGuid();
        await SendDepositAsync(sam, sam, frodo, key.PublicKeyJwk, uniqueId, Content, remoteDrive: Chat);

        var received = await HeaderByUniqueIdAsync(frodo, uniqueId, Chat);
        Assert.That((received.FileMetadata.SenderOdinId, received.SharedSecretEncryptedKeyHeader.Type),
            Is.EqualTo((sam.Identity.DomainName, EncryptionType.Sealed)), "stored as Sam's deposit");
        Assert.That(ZkBrowser.OpenDeposit(received, keys.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo(Content));

        // A message from Sam's own Chat drive arrives the same: his server asks Frodo's for its keys again, as its keys
        // file of Frodo is from before the drive was made, and seals the message's key to the drive
        var fromSamsDrive = Guid.NewGuid();
        await UploadEncryptedForAsync(sam, frodo, Chat, fromSamsDrive, "from Sam's Chat drive");
        await sam.Sync.DrainOutboxAsync();
        Assert.That(ZkBrowser.OpenDeposit(await HeaderByUniqueIdAsync(frodo, fromSamsDrive, Chat), keys.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(),
            Is.EqualTo("from Sam's Chat drive"));
    }

    [Test]
    public async Task WhoWasSentARequestBeforeTheChatDriveWasMadeAndAcceptsAfterIsInTheChatCircleAndCanDepositAMessage()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);

        // Frodo sends first: his request carries the grants of that moment, when there was no Chat circle to grant
        var sent = await frodo.Connections.SendConnectionRequest(sam.Identity);
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.OK), sent.Error?.Content);

        var keys = (await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey))[Chat.Alias];

        // Sam accepts after the drive, and its circle, were made
        var accepted = await sam.Connections.AcceptConnectionRequest(frodo.Identity);
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.OK), accepted.Error?.Content);
        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value),
            "the circle was added to the request that waited, so Sam is in it");

        await AssertMayDepositAsync(sam, frodo, keys);
    }

    [Test]
    public async Task WhoAnAppSentARequestBeforeTheChatDriveWasMadeAndAcceptsAfterIsInTheChatCircleAndCanDepositAMessage()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        await sam.Admin.UpdateTenantSettingsFlag(TenantConfigFlagNames.DisableAutoAcceptConnectionRequests, "true");

        // An app of Frodo's sends: without the owner there is no master key, so the request holds no copy of its peer key
        var app = await AppSession.SetupAsync(frodo,
            new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet(TestAppPermissions.AllButSigning) });
        var sent = await new V2ConnectionRequestsClient(app.Identity, app.Factory).AutoConnectAsync(new ConnectionRequestHeader
        {
            Recipient = sam.Identity, Message = "from an app", ContactData = new ContactRequestData { Name = "Frodo" }, CircleIds = []
        });
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.OK), sent.Error?.Content);
        Assert.That(sent.Content!.Outcome, Is.EqualTo(AutoConnectOutcome.PendingManualApproval), sent.Content.Detail);
        var waiting = (await SentRequestAsync(frodo, sam.Identity)).Request;
        Assert.That(waiting.PendingPeerKeyStore.MasterKeyEncryptedPeerKey, Is.Null, "the request waits with no key of the owner's");

        var keys = (await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey))[Chat.Alias];

        var accepted = await sam.Connections.AcceptConnectionRequest(frodo.Identity);
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.OK), accepted.Error?.Content);
        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value),
            "the circle was added to the app's request too, so Sam is in it");
        await AssertMayDepositAsync(sam, frodo, keys);
    }

    [Test]
    public async Task ADatabaseErrorWhileEnrollingFailsTheDrivesCreationAndTheNextLoginMakesIt()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(sam, frodo);
        var route = frodo.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>();

        // A connection's row can't be written: a database error, which isn't a refusal for that one identity
        await ExecuteSqlAsync(frodo,
            "CREATE TRIGGER no_connection_writes BEFORE UPDATE ON Connections BEGIN SELECT RAISE(ABORT, 'no writes'); END;");
        const string databaseError = "ExecuteReaderAsync failed";
        ExpectErrorLogEvent($"\"{databaseError}\"");
        ExpectEnrollingFailed(sam);

        var failed = await route.CreateDrive(AppInstalls.OwnDrive(ChatDefinition, zkMasterKey));

        // The write's own error: skipped, it left a transaction that fails at its commit with "No transaction available"
        Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError), "the creation fails, not skipping Sam");
        Assert.That(failed.Error!.Content, Does.Contain(databaseError));
        Assert.That((await frodo.Admin.GetDrives()).Select(d => d.TargetDriveInfo), Has.None.EqualTo(Chat), "no drive is left");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.False, "nor Chat registered");
        Assert.That(await CircleIdsAsync(frodo), Has.None.EqualTo(ChatApp.ChatCircle.Id), "nor its circle made");

        // The next login tries again, and with the database well, Sam is enrolled
        await ExecuteSqlAsync(frodo, "DROP TRIGGER no_connection_writes;");
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        Assert.That((await frodo.Admin.GetDrive(Chat)).SharingModel, Is.EqualTo(DriveSharingModel.Private));
        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value));
    }

    [Test]
    public async Task AFaultThatIsNotOneIdentitysRefusalFailsTheDrivesCreationAndTheNextLoginMakesIt()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        await PeerFlow.ConnectAsync(sam, frodo);
        var route = frodo.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>();

        // The lock a connection is saved under can't be taken, as on a host whose Redis doesn't answer in time: a fault of
        // the moment, which says nothing about Sam
        _nodeLock.FailFor = $"CircleNetworkService:{frodo.Identity.DomainName}";
        ExpectErrorLogEvent($"\"{NodeLockThatCanFail.Message}\"");
        ExpectEnrollingFailed(sam);

        var failed = await route.CreateDrive(AppInstalls.OwnDrive(ChatDefinition, zkMasterKey));

        Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError), "the creation fails, not skipping Sam");
        Assert.That(failed.Error!.Content, Does.Contain(NodeLockThatCanFail.Message));
        Assert.That((await frodo.Admin.GetDrives()).Select(d => d.TargetDriveInfo), Has.None.EqualTo(Chat), "no drive is left");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.False, "nor Chat registered");
        Assert.That(await CircleIdsAsync(frodo), Has.None.EqualTo(ChatApp.ChatCircle.Id), "nor its circle made");

        // The next login tries again, and Sam is enrolled
        _nodeLock.FailFor = null;
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        Assert.That((await frodo.Admin.GetDrive(Chat)).SharingModel, Is.EqualTo(DriveSharingModel.Private));
        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value));
    }

    [Test]
    public async Task AConnectionThatCannotBeEnrolledIsSkippedAndTheChatDriveIsStillMade()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        var merry = await LoginAsOwner(Identities.Merry);
        await PeerFlow.ConnectAsync(sam, frodo);
        await PeerFlow.ConnectAsync(merry, frodo);

        // Merry's connection is in a bad state: her Peer Key can't be reached, so minting a grant for her throws
        var storage = Host.GetTenantScope(frodo.Identity.DomainName).Resolve<CircleNetworkStorage>();
        var broken = await storage.GetAsync(merry.Identity);
        broken!.PeerKeyStore.MasterKeyEncryptedPeerKey = null!;
        broken.TempWeakKeyStoreKey = null;
        await storage.UpsertAsync(broken);
        ExpectEnrollingFailed(merry);

        // The drive is made all the same, with Chat and its circle: one person missing from the circle is the lesser harm
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        Assert.That((await frodo.Admin.GetDrive(Chat)).SharingModel, Is.EqualTo(DriveSharingModel.Private), "the Chat drive is made");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.True, "and Chat registered");
        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value),
            "the healthy connection is enrolled");
        Assert.That(await CirclesGrantedAsync(frodo, merry.Identity), Has.None.EqualTo(ChatApp.ChatCircle.Id.Value),
            "the one that can't be is skipped, and said so in the log");
    }

    [Test]
    public async Task ASentRequestThatCannotTakeTheChatCircleIsSkippedAndTheChatDriveIsStillMade()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        var merry = await LoginAsOwner(Identities.Merry);
        foreach (var recipient in new[] { merry, sam })
        {
            var sent = await frodo.Connections.SendConnectionRequest(recipient.Identity);
            Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.OK), sent.Error?.Content);
        }

        // The request to Merry is in a bad state: its peer key is locked with another key than Frodo's master key
        var (record, request) = await SentRequestAsync(frodo, merry.Identity);
        request.PendingPeerKeyStore.MasterKeyEncryptedPeerKey = new SymmetricKeyEncryptedAes(ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray());
        record.data = OdinSystemSerializer.Serialize(request).ToUtf8ByteArray();
        await Host.GetTenantScope(frodo.Identity.DomainName).Resolve<TableKeyThreeValueCached>().UpdateAsync(record);
        ExpectErrorLogEvent($"Adding the \"{ChatApp.ChatCircle.Name}\" circle (");

        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);

        Assert.That((await frodo.Admin.GetDrive(Chat)).SharingModel, Is.EqualTo(DriveSharingModel.Private), "the Chat drive is made");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.True, "and Chat registered");
        foreach (var recipient in new[] { merry, sam })
        {
            var accepted = await recipient.Connections.AcceptConnectionRequest(frodo.Identity);
            Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.OK), accepted.Error?.Content);
        }

        Assert.That(await CirclesGrantedAsync(frodo, sam.Identity), Does.Contain(ChatApp.ChatCircle.Id.Value),
            "the healthy request got the circle");
        Assert.That(await CirclesGrantedAsync(frodo, merry.Identity), Has.None.EqualTo(ChatApp.ChatCircle.Id.Value),
            "the one that refused it is skipped, and said so in the log");
    }

    [Test]
    public async Task TheOwnersCreateDriveRouteMakesTheChatDriveOnlyPrivateWithTheBrowsersKeys()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var route = frodo.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>();

        // Another model than the server defines for it: none named, which is Server Share, and Private Share with keys
        var privateShare = AppInstalls.OwnDrive(ChatDefinition, zkMasterKey);
        privateShare.SharingModel = DriveSharingModel.SelectiveShare;
        foreach (var (request, how) in new[] { (OlderIdentityDrives.ServerShare(ChatDefinition), "with no sharing model"), (privateShare, "Private Share") })
        {
            await AssertRefusedAndNothingMadeAsync(frodo, await route.CreateDrive(request), how);
        }

        // As the server defines it, with the keys the owner's browser made: the drive, then Chat and its circle
        var asDefined = AppInstalls.OwnDrive(ChatDefinition, zkMasterKey);
        var made = await route.CreateDrive(asDefined);

        Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.OK), made.Error?.Content);
        var drive = await frodo.Admin.GetDrive(Chat);
        Assert.That((drive.SharingModel, drive.WriteOnlyPublicKeyJwk), Is.EqualTo((DriveSharingModel.Private, asDefined.ZkKeys.WriteOnlyPublicKeyJwk)),
            "Private, with the browser's keys");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.True, "and the server registered Chat");
        Assert.That(await CircleIdsAsync(frodo), Does.Contain(ChatApp.ChatCircle.Id), "with its circle");
    }

    [Test]
    public async Task TheOwnersCreateDriveRouteMakesTheChatDriveAsTheServerDefinesItWhateverElseTheRequestGives()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var keys = ZkBrowser.MakeDriveKeys(Chat.Alias, zkMasterKey);

        // Private, with the browser's keys; the rest is the request's own: another type, owner, slugs, name and OwnerOnly
        var made = await frodo.RefitFor<V2OwnerConsoleRoutesTests.IOwnerConsoleRoutes>().CreateDrive(new CreateDriveRequest
        {
            TargetDrive = new TargetDrive { Alias = Chat.Alias, Type = Guid.NewGuid() },
            Name = "Not the Chat drive", Metadata = "", AppId = Guid.NewGuid(),
            DriveSlug = (OdinSlug)"not-chat", DriveTypeSlug = (OdinSlug)"other-type",
            OwnerOnly = true, SharingModel = DriveSharingModel.Private, ZkKeys = keys.Request
        });

        Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.OK), made.Error?.Content);
        var drive = (await frodo.Admin.GetDrives()).Single(d => d.TargetDriveInfo.Alias == Chat.Alias);
        Assert.That((drive.TargetDriveInfo, drive.Name, drive.AppId, drive.DriveSlug, drive.DriveTypeSlug, drive.OwnerOnly),
            Is.EqualTo((Chat, ChatDefinition.Name, (Guid?)ChatApp.AppId, ChatDefinition.DriveSlug, ChatDefinition.DriveTypeSlug, ChatDefinition.OwnerOnly)),
            "the drive is the server's definition, whatever the request said");
        Assert.That((drive.SharingModel, drive.WriteOnlyPublicKeyJwk), Is.EqualTo((DriveSharingModel.Private, keys.WriteOnlyPublicKeyJwk)),
            "with only the keys taken from the request");
        Assert.That(await frodo.Admin.IsAppRegistered(ChatApp.AppId), Is.True, "and Chat follows, with its circle");
        Assert.That(await CircleIdsAsync(frodo), Does.Contain(ChatApp.ChatCircle.Id));
    }

    [Test]
    public async Task AnInstallNamingTheMissingChatDriveIsRefusedWhateverSharingModelItGives()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();

        // As a Chat build in the stores sends it, with no sharing model; and as one that knows the drive is Private would
        foreach (var (chatDrive, how) in new[]
                 {
                     (OlderIdentityDrives.ServerShare(ChatDefinition), "with no sharing model"),
                     (AppInstalls.OwnDrive(ChatDefinition, zkMasterKey), "Private, with keys from the browser")
                 })
        {
            await AssertRefusedAndNothingMadeAsync(frodo, await InstallChatAsync(frodo, chatDrive), how);
        }

        // The owner's browser makes it, at this login; the server registers Chat with it, so the same request is
        // answered as for any app already there
        await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        Assert.That((await frodo.Admin.GetDrive(Chat)).SharingModel, Is.EqualTo(DriveSharingModel.Private));
        var again = await InstallChatAsync(frodo, OlderIdentityDrives.ServerShare(ChatDefinition));
        Assert.That(again.ErrorCode(), Is.EqualTo(OdinClientErrorCode.AppAlreadyRegistered), again.Error?.Content);
        Assert.That((await frodo.Admin.GetDrive(Chat)).SharingModel, Is.EqualTo(DriveSharingModel.Private), "and the drive stays as it is");
    }

    [Test]
    public async Task TheSameInstallIsAcceptedOnceTheChatDriveIsThereAndLeavesTheDriveAsItIs()
    {
        // The drive as the server made it at an older identity's setup, before its app was registered
        var frodo = await LoginAsOwner(Identities.Frodo);
        var (scope, odinContext) = await MigrationContextAsync(frodo);
        await scope.Resolve<IDriveManager>().CreateDriveAsync(OlderIdentityDrives.ServerShare(ChatDefinition), odinContext);
        var before = await frodo.Admin.GetDrive(Chat);

        var install = await InstallChatAsync(frodo, OlderIdentityDrives.ServerShare(ChatDefinition));

        Assert.That(install.StatusCode, Is.EqualTo(HttpStatusCode.OK), install.Error?.Content);
        var chat = await frodo.Admin.GetRegisteredApp(ChatApp.AppId);
        Assert.That(chat.Grant.DriveGrants.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)),
            Does.Contain((Chat, DrivePermission.ReadWrite)), "registered as the request says, granted the drive that was there");
        var after = await frodo.Admin.GetDrive(Chat);
        Assert.That((after.SharingModel, after.WriteOnlyPublicKeyJwk), Is.EqualTo((DriveSharingModel.Collaborative, before.WriteOnlyPublicKeyJwk)),
            "the drive is left as it was");
    }

    [Test]
    public async Task AnOlderIdentitysServerShareChatDriveIsNotConvertedWithATicketOrWithout()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        await GiveTheChatDriveAnOlderIdentityHasAsync(frodo);
        var client = ZkOwnerSteps.Client(frodo);
        var chatId = Chat.Alias.Value;

        // With a ticket: the drive's own app is given none
        var chat = await AppSession.ForRegisteredAppAsync(frodo, ChatApp.AppId);
        var asked = await chat.RefitFor<IRefitAppDriveManagement>().RequestConversion(
            new DriveConversionRequest { DriveId = chatId, SharingModel = DriveSharingModel.Private });
        Assert.That((asked.StatusCode, asked.ErrorCode()), Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.DriveCannotBeConverted)),
            $"Chat asks for a ticket: {asked.Error?.Content}");

        // Without one, or with one the server doesn't hold, though the definition is Private: the key isn't handed out
        // and the conversion is refused
        foreach (var ticket in new Guid?[] { null, Guid.NewGuid() })
        {
            var key = await client.GetDriveKeyForConversion(chatId, ticket);
            Assert.That((key.StatusCode, key.ErrorCode()), Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.DriveCannotBeConverted)),
                $"the key, ticket {ticket}: {key.Error?.Content}");

            var driveKey = ByteArrayUtil.GetRndByteArray(16);
            var writeOnly = ZkBrowser.MakeKeyPair();
            var convert = await client.ConvertDrive(new ZkConvertDriveKeepingKeyRequest
            {
                DriveId = chatId,
                SharingModel = DriveSharingModel.Private,
                ZkMasterKeyEncryptedStorageKey = ZkBrowser.Lock(driveKey, zkMasterKey),
                WriteOnlyPublicKeyJwk = writeOnly.PublicKeyJwk,
                ZkStorageKeyEncryptedWriteOnlyPrivateKey = ZkBrowser.Lock(writeOnly.PrivateKeyPkcs8, driveKey),
                Ticket = ticket
            });
            Assert.That((convert.StatusCode, convert.ErrorCode()), Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.DriveCannotBeConverted)),
                $"the conversion, ticket {ticket}: {convert.Error?.Content}");
        }

        var drive = await frodo.Admin.GetDrive(Chat);
        Assert.That((drive.SharingModel, drive.ZkMasterKeyEncryptedStorageKey), Is.EqualTo((DriveSharingModel.Collaborative, (string?)null)),
            "still Server Share");
    }

    [Test]
    public async Task AServerShareSendersServerSealsAMessageForAPrivateChatDriveAndTheChatAppsDeviceOpensIt()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();

        // Sam's client seals nothing: his server does, for Frodo's Chat drive
        var sent = await UploadEncryptedForAsync(a.Sam, a.Frodo, Chat, uniqueId, Content);
        Assert.That(sent.RecipientStatus[a.Frodo.Identity.DomainName], Is.EqualTo(TransferStatus.Enqueued));
        await a.Sam.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(a.Frodo, Chat), Is.EqualTo(0), "a Private drive has no inbox: written at once");
        var (device, appKey) = await ZkAppSteps.SignInAsync(a.Frodo, ChatApp.AppId, a.ZkMasterKey);
        Assert.That(ZkBrowser.Open((await ZkAppSteps.GrantOnAsync(device, Chat)).ZkAppKeyEncryptedStorageKey!, appKey),
            Is.EqualTo(a.FrodosKeys.DriveKey), "the Chat app's device holds the drive's key");
        var received = await HeaderByUniqueIdAsync(device, uniqueId, Chat);
        Assert.That((received.FileMetadata.SenderOdinId, received.SharedSecretEncryptedKeyHeader.Type),
            Is.EqualTo((a.Sam.Identity.DomainName, EncryptionType.Sealed)), "a deposit, stored as it came");
        Assert.That(ZkBrowser.OpenDeposit(received, a.FrodosKeys.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo(Content));
    }

    [Test]
    public async Task AServerShareSendersClientSealsAMessageForAPrivateChatDriveAndTheChatAppsDeviceOpensIt()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();

        // Sam's client fetched the key of Frodo's Chat drive and seals the message's key to it
        var (upload, _, _, _) = await a.Sam.Drives.Writer.CreateEncryptedFile(Chat.Alias, SendableMetadata(uniqueId, Content),
            SealedFor(a.Frodo, fileKey, a.FrodosPublicKeyJwk), keyHeader: fileKey);
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await a.Sam.Sync.DrainOutboxAsync();

        var (device, _) = await ZkAppSteps.SignInAsync(a.Frodo, ChatApp.AppId, a.ZkMasterKey);
        var received = await HeaderByUniqueIdAsync(device, uniqueId, Chat);
        Assert.That(received.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Sealed), "a deposit, stored as it came");
        Assert.That(ZkBrowser.OpenDeposit(received, a.FrodosKeys.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(), Is.EqualTo(Content));
    }

    [Test]
    public async Task APrivateChatDrivesDeviceSealsAMessageForAServerShareChatDriveAndTheChatAppReadsItAsAnyMessage()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();

        // Frodo's Chat device holds his drive's key: it locks the message with it, and seals its key to Sam's Chat drive
        var (device, _) = await ZkAppSteps.SignInAsync(a.Frodo, ChatApp.AppId, a.ZkMasterKey);
        var (upload, _, _, _) = await device.Drives.Writer.CreateEncryptedFile(Chat.Alias, SendableMetadata(uniqueId, Content),
            SealedFor(a.Sam, fileKey, a.SamsPublicKeyJwk), keyHeader: fileKey, lockedKeyHeader: ZkBrowser.LockFileKey(fileKey, a.FrodosKeys.DriveKey));
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        await a.Frodo.Sync.DrainOutboxAsync();

        Assert.That(await InboxCountAsync(a.Sam, Chat), Is.EqualTo(0), "written at once, not queued for a key holder");
        var samsChat = await AppSession.ForRegisteredAppAsync(a.Sam, ChatApp.AppId);
        var query = await samsChat.Drives.Reader.GetBatchAsync(Chat.Alias, QueryFor(uniqueId));
        Assert.That(query.StatusCode, Is.EqualTo(HttpStatusCode.OK), query.Error?.Content);
        var read = query.Content!.SearchResults.Single();
        Assert.That((read.FileMetadata.SenderOdinId, read.SharedSecretEncryptedKeyHeader.Type),
            Is.EqualTo((a.Frodo.Identity.DomainName, EncryptionType.Aes)), "Sam's server made it its own file, locked with the app's shared secret");
        Assert.That(ContentWith(samsChat.SharedSecret.ToSensitiveByteArray(), read), Is.EqualTo(Content));
    }

    [Test]
    public async Task AReadReceiptForADepositOnAPrivateChatDriveReachesItsSender()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var sent = await UploadEncryptedForAsync(a.Sam, a.Frodo, Chat, uniqueId, Content);
        await a.Sam.Sync.DrainOutboxAsync();
        var frodosCopy = await HeaderByUniqueIdAsync(a.Frodo, uniqueId, Chat);

        var receipt = await a.Frodo.Drives.Writer.SendReadReceipt(Chat.Alias, [frodosCopy.FileId]);
        Assert.That(receipt.StatusCode, Is.EqualTo(HttpStatusCode.OK), receipt.Error?.Content);
        await a.Frodo.Sync.DrainOutboxAsync();

        var history = await a.Sam.Drives.Reader.GetTransferHistoryAsync(Chat.Alias, sent.FileId);
        Assert.That(history.StatusCode, Is.EqualTo(HttpStatusCode.OK), history.Error?.Content);
        Assert.That(history.Content!.GetHistoryItem(a.Frodo.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "Sam's message says Frodo read it");
    }

    [Test]
    public async Task APeersReactionUpdateAndDeleteOfTheirDepositLandOnAPrivateChatDrive()
    {
        var a = await ArrangeAsync();
        var uniqueId = Guid.NewGuid();
        var fileKey = KeyHeader.NewRandom16();
        var sent = await UploadEncryptedForAsync(a.Sam, a.Frodo, Chat, uniqueId, Content, fileKey);
        await a.Sam.Sync.DrainOutboxAsync();
        var frodosCopy = await HeaderByUniqueIdAsync(a.Frodo, uniqueId, Chat);

        // A reaction, which the Chat circle's React lets Sam send
        await PeerReactions.AddReactionAsync(a.Sam, a.Frodo.Identity,
            new GlobalTransitIdFileIdentifier { GlobalTransitId = frodosCopy.FileMetadata.GlobalTransitId!.Value, TargetDrive = Chat }, Thumbsup);
        var reacted = await HeaderByUniqueIdAsync(a.Frodo, uniqueId, Chat);
        Assert.That(reacted.FileMetadata.ReactionPreview?.Reactions.Values.Select(r => (r.ReactionContent, r.Count)),
            Is.EqualTo(new[] { (Thumbsup, 1) }), "the reaction, applied with no inbox to drain");

        // His edit of the message, sealed again by his server
        var newKey = WithNewIv(fileKey);
        var samsSecret = a.Sam.SharedSecret;
        var update = await UpdateAsync(a.Sam, sent.FileId, uniqueId, newKey,
            EncryptedKeyHeader.EncryptKeyHeaderAes(newKey, newKey.Iv, ref samsSecret), sent.NewVersionTag, [a.Frodo.Identity], Chat);
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK), update.Error?.Content);
        await a.Sam.Sync.DrainOutboxAsync();
        var updated = await HeaderByUniqueIdAsync(a.Frodo, uniqueId, Chat);
        Assert.That((updated.FileId, ZkBrowser.OpenDeposit(updated, a.FrodosKeys.WriteOnlyPrivateKey).ToStringFromUtf8Bytes()),
            Is.EqualTo((frodosCopy.FileId, "updated")), "the update, over the same copy");

        // And his delete of it
        var delete = await a.Sam.Drives.Writer.SoftDeleteFile(Chat.Alias, sent.FileId, [a.Frodo.Identity.DomainName]);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        await a.Sam.Sync.DrainOutboxAsync();
        Assert.That((await a.Frodo.Drives.Reader.GetFileHeaderAsync(Chat.Alias, frodosCopy.FileId)).Content?.FileState,
            Is.EqualTo(FileState.Deleted), "the delete, at once");
    }

    [Test]
    public async Task ADepositOnAPrivateChatDriveSendsItsPushNotification()
    {
        var a = await ArrangeAsync();
        var notification = new AppNotificationOptions
        {
            AppId = ChatApp.AppId,
            TypeId = Guid.NewGuid(),
            TagId = Guid.NewGuid(),
            UnEncryptedMessage = "Sam sent you a message"
        };

        await SendDepositAsync(a.Sam, a.Sam, a.Frodo, a.FrodosPublicKeyJwk, Guid.NewGuid(), Content, remoteDrive: Chat,
            notification: notification);

        var list = await a.Frodo.V1.Notifications.GetList(1000);
        Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.OK), list.Error?.Content);
        Assert.That(list.Content!.Results.Where(n => n.Options.TagId == notification.TagId)
                .Select(n => (n.SenderId, n.Options.AppId, n.Options.TypeId)),
            Is.EqualTo(new[] { ((string)a.Sam.Identity, ChatApp.AppId, notification.TypeId) }), "Frodo is told once, of Sam's message");
    }

    /// <summary>
    /// A photo in a chat is copied into Photos on the server from a Private Chat drive too, one he sent himself (locked with
    /// the drive's key) and one he received (sealed): the Photos app copies it, with the Chat app's token to read the source.
    /// </summary>
    [Test]
    public async Task APhotoOnAPrivateChatDriveIsCopiedIntoPhotos([Values] bool received)
    {
        var a = await ArrangeAsync();
        var (chat, _) = await ZkAppSteps.SignInAsync(a.Frodo, ChatApp.AppId, a.ZkMasterKey);
        var (photos, _) = await ZkAppSteps.SignInAsync(a.Frodo, PhotosApp.AppId, a.ZkMasterKey);
        var uniqueId = Guid.NewGuid();
        var photo = CopyMomentsIntoPhotosTests.Photo();
        var fileKey = KeyHeader.NewRandom16();
        if (received)
        {
            await SendDepositAsync(a.Sam, a.Sam, a.Frodo, a.FrodosPublicKeyJwk, uniqueId, Content, photo, Chat, fileKey: fileKey);
        }
        else
        {
            var (upload, _, _, _) = await chat.Drives.Writer.CreateEncryptedFile(Chat.Alias, Metadata(uniqueId, Content), new TransitOptions(),
                new UploadManifest { PayloadDescriptors = [photo.ToPayloadDescriptor()] }, [photo], keyHeader: fileKey,
                lockedKeyHeader: ZkBrowser.LockFileKey(fileKey, a.FrodosKeys.DriveKey));
            Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        }

        // The Chat app reads the photo's file key on the device; the server never has it
        var read = await chat.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, Chat.Alias);
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), read.Error?.Content);
        var stored = read.Content!.SharedSecretEncryptedKeyHeader;
        Assert.That(stored.Type, Is.EqualTo(received ? EncryptionType.Sealed : EncryptionType.ZkDrive));
        var sourceKey = received
            ? ZkBrowser.OpenDepositFileKey(read.Content, a.FrodosKeys.WriteOnlyPrivateKey)
            : ZkBrowser.OpenFileKey(stored, a.FrodosKeys.DriveKey);

        var moment = new CopyMomentsIntoPhotosTests.Moment(read.Content.FileId, fileKey, [photo]);
        var copy = await CopyMomentsIntoPhotosTests.CopyAsync(photos, moment, a.PhotosKey, sourceKey, CopyMomentsIntoPhotosTests.TokenOf(chat));

        Assert.That(copy.StatusCode, Is.EqualTo(HttpStatusCode.OK), copy.Error?.Content);
        await CopyMomentsIntoPhotosTests.AssertOpensAsCopyAsync(photos, copy.Content!.FileId, moment, a.PhotosKey);
    }

    // ---------------------------------------------------------------------------------------------

    /// <param name="Frodo">An identity made now: his browser made his Chat drive, Private</param>
    /// <param name="Sam">An older identity: his Chat drive is the Server Share one setup made</param>
    private sealed record Arranged(OwnerSession Frodo, OwnerSession Sam, byte[] ZkMasterKey, ZkBrowser.DriveKeys FrodosKeys,
        string FrodosPublicKeyJwk, string SamsPublicKeyJwk, byte[] PhotosKey);

    /// <summary>
    /// Frodo with a Private Chat drive and Sam with a Server Share one, connected with no circle of the test's: each is in
    /// the other's Chat circle, granted on connect, which is what lets them write to each other's Chat drive.  With each
    /// drive's write-only public key, as the other's client fetches it.
    /// </summary>
    private async Task<Arranged> ArrangeAsync()
    {
        var (frodo, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var sam = await LoginAsOwner(Identities.Sam);
        var made = await ZkOwnerSteps.CreateMissingDrivesAsync(frodo, zkMasterKey);
        var frodosKeys = made[Chat.Alias];
        await GiveTheChatDriveAnOlderIdentityHasAsync(sam);
        await PeerFlow.ConnectAsync(sam, frodo);

        var frodos = await PeerDrivePublicKeyAsync(sam, frodo.Identity, ChatApp.Definition.AppSlug, ChatDefinition.DriveSlug);
        Assert.That((frodos.SharingModel, frodos.CallerMayWrite, frodos.PublicKeyJwk),
            Is.EqualTo((DriveSharingModel.Private, true, frodosKeys.WriteOnlyPublicKeyJwk)), "Frodo's Chat drive is Private, and Sam may write to it");
        var sams = await PeerDrivePublicKeyAsync(frodo, sam.Identity, ChatApp.Definition.AppSlug, ChatDefinition.DriveSlug);
        Assert.That((sams.SharingModel, sams.CallerMayWrite), Is.EqualTo((DriveSharingModel.Collaborative, true)),
            "Sam's Chat drive is Server Share, and Frodo may write to it");
        return new Arranged(frodo, sam, zkMasterKey, frodosKeys, frodos.PublicKeyJwk, sams.PublicKeyJwk,
            made[PhotosApp.PhotosDrive.Alias].DriveKey);
    }

    /// <summary>A send to <paramref name="recipient"/> with <paramref name="fileKey"/> sealed to their Chat drive's public key by the sending client.</summary>
    private static TransitOptions SealedFor(OwnerSession recipient, KeyHeader fileKey, string publicKeyJwk) => new()
    {
        Recipients = [recipient.Identity.DomainName],
        RecipientKeyHeaders = new() { [recipient.Identity.DomainName] = EncryptedKeyHeader.SealedTo(fileKey, publicKeyJwk) }
    };

    /// <summary><paramref name="refused"/> was refused as a core app's drive, and left no Chat drive and no Chat registration behind.</summary>
    private static async Task AssertRefusedAndNothingMadeAsync(OwnerSession owner, Refit.IApiResponse refused, string how)
    {
        Assert.That((refused.StatusCode, refused.ErrorCode()), Is.EqualTo((HttpStatusCode.BadRequest, OdinClientErrorCode.InvalidDrive)),
            $"{how}: {refused.Error?.Content}");
        Assert.That(refused.Error!.Content, Does.Contain("core app"), $"{how}: refused as a core app's drive");
        Assert.That((await owner.Admin.GetDrives()).Select(d => d.TargetDriveInfo), Has.None.EqualTo(Chat), $"{how}: no drive was made");
        Assert.That(await owner.Admin.IsAppRegistered(ChatApp.AppId), Is.False, $"{how}: nor Chat registered");
    }

    /// <summary>
    /// Chat's install, as the owner console sends an app's sign-in request on: the grants and keys Chat asks for, its
    /// circle, and the drives it owns, with <paramref name="chatDrive"/> for the Chat drive.
    /// </summary>
    private static Task<Refit.ApiResponse<RedactedAppRegistration>> InstallChatAsync(OwnerSession owner, CreateDriveRequest chatDrive)
    {
        var registration = ChatApp.Definition.Registration!;
        return owner.Admin.TryRegisterApp(ChatApp.AppId,
            new PermissionSetGrantRequest { Drives = registration.Drives, PermissionSet = registration.PermissionSet },
            circleMemberGrantRequest: registration.CircleMemberPermissionGrant,
            appSlug: ChatApp.Definition.AppSlug,
            ownDrives:
            [
                chatDrive,
                ..ChatApp.Definition.Drives.Where(d => d.TargetDrive != Chat).Select(d => AppInstalls.OwnDrive(d))
            ],
            circles: AppInstalls.CirclesOf(ChatApp.AppId));
    }

    /// <summary>The host's node lock, which a test can make fail for one key as a Redis lock does when it isn't given in time.</summary>
    private sealed class NodeLockThatCanFail : INodeLock
    {
        public const string Message = "the lock was not given in time";

        private readonly NodeLock _locks = new();

        public string? FailFor { get; set; }

        public Task<IAsyncDisposable> LockAsync(NodeLockKey key, TimeSpan? timeout = null, TimeSpan? forcedRelease = null,
            System.Threading.CancellationToken cancellationToken = default) =>
            key == FailFor ? throw new RedisLockException(Message) : _locks.LockAsync(key, timeout, forcedRelease, cancellationToken);
    }

    /// <summary>Runs <paramref name="sql"/> on <paramref name="owner"/>'s identity database: for a fault no request can make.</summary>
    private async Task ExecuteSqlAsync(OwnerSession owner, string sql)
    {
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        await using var connection = await scope.Resolve<ScopedIdentityConnectionFactory>().CreateScopedConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<GuidId>> CircleIdsAsync(OwnerSession owner)
    {
        var circles = await owner.RefitFor<IRefitOwnerCircleDefinition>().GetCircleDefinitions();
        Assert.That(circles.StatusCode, Is.EqualTo(HttpStatusCode.OK), circles.Error?.Content);
        return circles.Content!.Select(c => c.Id).ToList();
    }

    /// <summary>The server says in its log that <paramref name="peer"/> could not be enrolled in the Chat circle, whether it skips them or fails.</summary>
    private void ExpectEnrollingFailed(OwnerSession peer) =>
        ExpectErrorLogEvent($"Enrolling \"{peer.Identity.DomainName}\" in the \"{ChatApp.ChatCircle.Name}\" circle");

    /// <summary><paramref name="sender"/> may write to <paramref name="recipient"/>'s Chat drive, and a message deposited there opens.</summary>
    private async Task AssertMayDepositAsync(OwnerSession sender, OwnerSession recipient, ZkBrowser.DriveKeys keys)
    {
        var key = await PeerDrivePublicKeyAsync(sender, recipient.Identity, ChatApp.Definition.AppSlug, ChatDefinition.DriveSlug);
        Assert.That(key.CallerMayWrite, Is.True, "the sender may write to the Chat drive");
        var uniqueId = Guid.NewGuid();
        await SendDepositAsync(sender, sender, recipient, key.PublicKeyJwk, uniqueId, Content, remoteDrive: Chat);
        Assert.That(ZkBrowser.OpenDeposit(await HeaderByUniqueIdAsync(recipient, uniqueId, Chat), keys.WriteOnlyPrivateKey).ToStringFromUtf8Bytes(),
            Is.EqualTo(Content));
    }

    /// <summary>The request <paramref name="owner"/> sent <paramref name="recipient"/>, as it is stored while it waits, with its row.</summary>
    private async Task<(KeyThreeValueRecord Record, ConnectionRequest Request)> SentRequestAsync(OwnerSession owner, OdinId recipient)
    {
        // CircleNetworkRequestService's data type for the sent requests
        var sentRequests = Guid.Parse("32130ad3-d8aa-445a-a932-162cb4d499b4").ToByteArray();
        var table = Host.GetTenantScope(owner.Identity.DomainName).Resolve<TableKeyThreeValueCached>();
        return (await table.GetByKeyTwoThreeAsync(GuidId.Empty, sentRequests))
            .Select(r => (r, OdinSystemSerializer.Deserialize<ConnectionRequest>(r.data.ToStringFromUtf8Bytes())!))
            .Single(r => r.Item2.Recipient == recipient);
    }

    /// <summary>The circles <paramref name="owner"/> has granted <paramref name="peer"/>.</summary>
    private static async Task<List<Guid>> CirclesGrantedAsync(OwnerSession owner, OdinId peer)
    {
        var info = await owner.Connections.GetConnectionInfo(peer);
        Assert.That(info.StatusCode, Is.EqualTo(HttpStatusCode.OK), info.Error?.Content);
        return info.Content!.AccessGrant.CircleGrants.Select(g => g.CircleId.Value).ToList();
    }
}
