#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Serialization;
using Odin.Hosting.Tests._Universal.ApiClient;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.Tests.V2.Ported.Transit;
using Odin.Hosting.Tests.V2.ZeroKnowledge;
using Odin.Hosting.UnifiedV2;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Apps.Platform;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Incoming.Drive.Transfer;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.Tests.V2.Notifications;

/// <summary>
/// One socket for several apps (<see cref="SocketCommandType.AddAppTokens"/>): an app's socket adds the device's other apps
/// by their tokens, each hears only what its own token may read, every message under the socket's one shared secret, and
/// each event comes once, naming the apps it is for.  Runs over TestServer's WebSocket: the real auth, routing, handshake
/// and dispatch.
/// </summary>
[TestFixture]
public class SharedAppSocketTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    [Test]
    public async Task EachDriveEventComesOnce_NamingEveryAppOnTheSocketThatHearsIt()
    {
        var owner = await LoginAsOwner();
        var shared = await NewDriveAsync(owner);
        var secondOnly = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (shared, DrivePermission.Read));
        var second = await NewAppAsync(owner, (shared, DrivePermission.Read), (secondOnly, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [shared]);
        var added = await socket.AddAppsAsync(socket.Entry(second, [shared, secondOnly]));
        Assert.That(added.Select(r => (r.AppId, r.Error)), Is.EqualTo(new (Guid?, string?)[] { (second.AppId, null) }), string.Join("; ", added));

        var onShared = await AppFileUploads.UploadEncryptedAsync(owner, shared, SampleMetadataData.Create(fileType: 101));
        var onSecondOnly = await AppFileUploads.UploadEncryptedAsync(owner, secondOnly, SampleMetadataData.Create(fileType: 102));

        var frames = await socket.FramesUntilAsync(f => f.FileId == onSecondOnly.UploadResult.File.FileId);
        var sharedEvents = frames.Where(f => f.FileId == onShared.UploadResult.File.FileId).ToList();
        Assert.That(sharedEvents.Select(f => f.AppIds), Is.EqualTo(new[] { new[] { first.AppId, second.AppId } }),
            "the event on the drive both apps hear comes once, naming both");
        Assert.That(frames.Last().AppIds, Is.EqualTo(new[] { second.AppId }), "only the second app hears its own drive");
        Assert.That(sharedEvents.Single().Notification.Header?.SharedSecretEncryptedKeyHeader, Is.Not.Null,
            "the event carries the key header, under the socket's secret");
    }

    [Test]
    public async Task ASocketThatAddsNoApp_GetsItsMessagesAsBefore()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var app = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, app, [drive]);
        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 103));

        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.Raw, Does.Not.Contain("\"appIds\""), "a socket of one app is sent no app ids");
    }

    [Test]
    public async Task ABadTokenOrADriveTheAppCantRead_IsRefusedAlone()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var other = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var notOnOther = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var wrongProof = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var noProof = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var missingDrive = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        var withoutProof = socket.Entry(noProof, [drive]);
        withoutProof.SharedSecretProof = null;
        var added = await socket.AddAppsAsync(
            new AddedAppOptions { Token = "not a token", Drives = [drive] },
            socket.Entry(notOnOther, [other]),
            socket.Entry(first, [drive]),
            // The token alone adds no app: its proof is of another secret, or missing
            socket.Entry(wrongProof, [drive], proofSecret: first.SharedSecret),
            withoutProof,
            socket.Entry(missingDrive, [null!]),
            socket.Entry(second, [drive]));

        Assert.That(added.Select(r => (r.AppId, r.Error != null)), Is.EqualTo(new (Guid?, bool)[]
        {
            // Without the proof, the answer says nothing of the token's app
            (null, true), (notOnOther.AppId, true), (first.AppId, true), (null, true), (null, true), (missingDrive.AppId, true),
            (second.AppId, false)
        }), string.Join("; ", added));

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 104));
        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.AppIds, Is.EqualTo(new[] { first.AppId, second.AppId }), "the refused apps aren't on the socket");
    }

    /// <summary>
    /// An app asked for again and refused is taken off the socket; the socket keeps naming the apps its messages are for,
    /// so its own app's events don't come back with none named.
    /// </summary>
    [Test]
    public async Task AnAppRefusedWhenAskedAgain_IsTakenOff_AndTheSocketStillNamesApps()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        await socket.AddAppsAsync(socket.Entry(second, [drive]));
        var refused = await socket.AddAppsAsync(socket.Entry(second, [drive], proofSecret: first.SharedSecret));
        Assert.That(refused.Single().Error, Is.Not.Null);

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 109));
        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.AppIds, Is.EqualTo(new[] { first.AppId }), "the refused app is off the socket, and the event still names its app");
    }

    /// <summary>One answer per app in a command: a second entry for the same token is refused and changes nothing</summary>
    [Test]
    public async Task AnAppNamedTwiceInOneCommand_IsAnsweredOnce()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var other = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        var added = await socket.AddAppsAsync(socket.Entry(second, [drive]), socket.Entry(second, [other]));
        Assert.That(added.Select(r => r.Error == null), Is.EqualTo(new[] { true, false }), string.Join("; ", added));

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 110));
        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.AppIds, Is.EqualTo(new[] { first.AppId, second.AppId }), "the second entry didn't take the app off");
    }

    [Test]
    public async Task ASocketCarriesAtMostSixteenApps()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var others = new List<AppSession>();
        for (var i = 0; i < DeviceSocket.MaxApps - 1; i++)
        {
            others.Add(await NewAppAsync(owner, (drive, DrivePermission.Read)));
        }

        var oneTooMany = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        var added = await socket.AddAppsAsync(others.Select(a => socket.Entry(a, [])).ToArray());
        Assert.That(added.Select(r => r.Error), Is.All.Null, "the socket's own app and fifteen others");

        // Added again, an app replaces its own entry rather than counting twice; one more is refused
        var again = await socket.AddAppsAsync(socket.Entry(others[0], [drive]), socket.Entry(oneTooMany, []));
        Assert.That(again.Select(r => r.Error == null), Is.EqualTo(new[] { true, false }), string.Join("; ", again));
        Assert.That(again.Last().Error, Does.Contain("at most"));
    }

    [Test]
    public async Task AnAppThatSkipsItsOwnWrites_StillHearsTheOthers()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var writer = await NewAppAsync(owner, (drive, DrivePermission.ReadWrite));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        await socket.AddAppsAsync(socket.Entry(writer, [drive], excludeOwnWrites: true));

        var writersOwn = await AppFileUploads.UploadEncryptedAsync(writer, drive, SampleMetadataData.Create(fileType: 105));
        var ownersFile = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 106));

        var frames = await socket.FramesUntilAsync(f => f.FileId == ownersFile.UploadResult.File.FileId);
        Assert.That(frames.Where(f => f.FileId == writersOwn.UploadResult.File.FileId).Select(f => f.AppIds),
            Is.EqualTo(new[] { new[] { first.AppId } }), "the writer doesn't hear its own write; the first app does");
        Assert.That(frames.Last().AppIds, Is.EqualTo(new[] { first.AppId, writer.AppId }));
    }

    /// <summary>
    /// One app reads a drive only as anyone may, without its key, and can't be given an encrypted file's key header: the
    /// app that holds the key gets the event, and the socket isn't aborted for both, whichever of them opened it.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnAppThatCantOpenAFilesKey_DoesntCostTheOthersTheEvent(bool keyHolderOpens)
    {
        var owner = await LoginAsOwner();
        var anyoneReads = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(anyoneReads, "anyone reads", allowAnonymousReads: true);
        var withoutKey = await NewAppAsync(owner);
        var keyHolder = await NewAppAsync(owner, (anyoneReads, DrivePermission.Read));
        var (opener, added) = keyHolderOpens ? (keyHolder, withoutKey) : (withoutKey, keyHolder);

        await using var socket = await AppSocket.OpenAsync(this, opener, [anyoneReads]);
        await socket.AddAppsAsync(socket.Entry(added, [anyoneReads]));

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, anyoneReads, SampleMetadataData.Create(fileType: 108));
        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.AppIds, Is.EqualTo(new[] { keyHolder.AppId }));
        Assert.That(frame.Notification.Header?.SharedSecretEncryptedKeyHeader, Is.Not.Null);
    }

    /// <summary>
    /// A friend's sealed message on the Chat drive, which the server wrote at once and hasn't made its own file yet: the
    /// Chat app's socket gets the event with the key header opened for it, under the socket's secret, as any message's.
    /// </summary>
    [Test]
    public async Task AFriendsSealedMessageOnTheChatDrive_ComesOpenedForTheChatApp()
    {
        const string content = "Sam's, sealed to Frodo's Chat drive";
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var publicKeyJwk = await ZkTestFiles.ConnectForChatAsync(sam, frodo);
        var chatApp = await AppSession.ForRegisteredAppAsync(frodo, ChatApp.AppId);
        await using var socket = await AppSocket.OpenAsync(this, chatApp, [ChatApp.ChatDrive]);
        var uniqueId = Guid.NewGuid();

        await ZkTestFiles.SendDepositAsync(sam, sam, frodo, publicKeyJwk, uniqueId, content, remoteDrive: ChatApp.ChatDrive);

        var added = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.FileAdded &&
                                                        f.Notification.Header?.FileMetadata.AppData.UniqueId == uniqueId)).Last();
        var header = added.Notification.Header!;
        Assert.That(header.SharedSecretEncryptedKeyHeader.Type, Is.EqualTo(EncryptionType.Aes), "locked with the socket's secret");
        Assert.That(ZkTestFiles.ContentWith(chatApp.SharedSecret.ToSensitiveByteArray(), header), Is.EqualTo(content));
    }

    /// <summary>
    /// The socket opened by an app with no grant on the drive: before, nothing on it could process the drive's inbox, which
    /// waited for the drive's own app to connect or query.  Now the added app holding the drive does, when an item arrives:
    /// an encrypted file whose key nobody sealed for the drive, which waits in the inbox for an app holding the drive's key.
    /// </summary>
    [Test]
    public async Task ADrivesInboxIsProcessedByItsOwnApp_AddedToTheSocket()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Write, "shared socket inbox",
            recipientPermissionOnSenderDrive: DrivePermission.Write, allowAnonymousReads: false);
        PeerFlow.SendUnsealedTo(drive);
        var opener = await NewAppAsync(frodo);
        var drivesApp = await NewAppDrainingAsync(frodo, drive);

        await using var socket = await AppSocket.OpenAsync(this, opener, []);
        await socket.AddAppsAsync(socket.Entry(drivesApp, [drive]));

        var uniqueId = await SendFileThatWaitsInTheInboxAsync(sam, frodo, drive);

        // Told after the socket's inbox processing ran (AppNotificationDispatcher), to the app holding the drive
        var told = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.InboxItemReceived)).Last();
        Assert.That(told.AppIds, Is.EqualTo(new[] { drivesApp.AppId }));

        Assert.That((await frodo.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, drive.Alias)).StatusCode, Is.EqualTo(HttpStatusCode.OK),
            "the file was written by the drive's app on the socket, with no inbox call");
    }

    /// <summary>
    /// A command naming an added app runs as that app: its drive's inbox, which the socket's own app can't process, is
    /// processed.  The file arrives before the app is added, so nothing on the socket processed it on arrival.
    /// </summary>
    /// <remarks>
    /// The socket's own app reads the drive, so it hears the arrival, which the dispatcher sends after its drain on arrival
    /// (<c>AppNotificationDispatcher.TryDrainInboxForDriveAsync</c>) has run.  Without that wait, the arrival could be
    /// handled after the app was added: that drain took the file, the command found the inbox empty, and the drive
    /// was read before the drain had written it.
    /// </remarks>
    [Test]
    public async Task ACommandNamingAnAddedApp_RunsAsThatApp()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Write, "command as an added app",
            recipientPermissionOnSenderDrive: DrivePermission.Write, allowAnonymousReads: false);
        PeerFlow.SendUnsealedTo(drive);
        var opener = await NewAppAsync(frodo, (drive, DrivePermission.Read));
        var drivesApp = await NewAppDrainingAsync(frodo, drive);

        await using var socket = await AppSocket.OpenAsync(this, opener, [drive]);
        var uniqueId = await SendFileThatWaitsInTheInboxAsync(sam, frodo, drive);
        await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.InboxItemReceived);
        Assert.That((await frodo.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, drive.Alias)).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound), "nothing processed the file on arrival: the socket's own app only reads the drive");

        await socket.AddAppsAsync(socket.Entry(drivesApp, []));
        await socket.SendAsync(new SocketCommand
        {
            Command = SocketCommandType.ProcessInbox,
            Data = OdinSystemSerializer.Serialize(new ProcessInboxRequest { TargetDrive = drive }),
            AppId = drivesApp.AppId
        });

        // A command has no answer: the ping after it is answered once it ran, as the socket runs its commands in order
        await socket.SendAsync(new SocketCommand { Command = SocketCommandType.Ping });
        await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.Pong);

        Assert.That((await frodo.Drives.Reader.GetFileHeaderByUniqueIdAsync(uniqueId, drive.Alias)).StatusCode, Is.EqualTo(HttpStatusCode.OK),
            "the file was written by the command run as the drive's app");
    }

    /// <summary>
    /// <paramref name="sender"/>'s encrypted file for <paramref name="recipient"/>'s drive, its key locked with their shared
    /// secret, not sealed (<see cref="PeerFlow.SendUnsealedTo"/>): it waits in the recipient's inbox for an app
    /// holding the drive's key.  Returns its unique id.
    /// </summary>
    private static async Task<Guid> SendFileThatWaitsInTheInboxAsync(OwnerSession sender, OwnerSession recipient, TargetDrive drive)
    {
        var uniqueId = Guid.NewGuid();
        await ZkTestFiles.UploadEncryptedForAsync(sender, recipient, drive, uniqueId, "waits for an app holding the drive's key");
        await sender.Sync.DrainOutboxAsync();
        return uniqueId;
    }

    [Test]
    public async Task AnAddedAppsMalformedCommand_FailsAlone()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (drive, DrivePermission.ReadWrite));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        await socket.AddAppsAsync(socket.Entry(second, [drive]));
        await socket.SendAsync(new SocketCommand { Command = SocketCommandType.ProcessInbox, Data = "not json", AppId = second.AppId });

        var error = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.Error)).Last();
        Assert.That(error.AppIds, Is.EqualTo(new[] { second.AppId }), "the error names the app whose command failed");

        await socket.SendAsync(new SocketCommand { Command = SocketCommandType.Ping });
        await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.Pong);
    }

    [Test]
    public async Task ACommandForAnAppNotOnTheSocket_IsRefused()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var app = await NewAppAsync(owner, (drive, DrivePermission.ReadWrite));

        await using var socket = await AppSocket.OpenAsync(this, app, [drive]);
        await socket.SendAsync(new SocketCommand
        {
            Command = SocketCommandType.ProcessInbox,
            Data = OdinSystemSerializer.Serialize(new ProcessInboxRequest { TargetDrive = drive }),
            AppId = Guid.NewGuid()
        });

        var error = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.Error)).Last();
        Assert.That(error.Data, Does.Contain("is not on this socket"));
    }

    [Test]
    public async Task TheOwnersSocket_AddsNoApps()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var app = await NewAppAsync(owner, (drive, DrivePermission.Read));

        var client = Host.Server.CreateWebSocketClient();
        client.SubProtocols.Add("odin.notify.v1");
        client.ConfigureRequest = request =>
        {
            request.Headers.Origin = $"https://{PrimaryIdentity}";
            request.Headers.Cookie = $"{OwnerAuthConstants.CookieName}={owner.Token}";
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var webSocket = await client.ConnectAsync(new Uri($"wss://{PrimaryIdentity}{UnifiedApiRouteConstants.NotifySocketOwnerCookie}"),
            cts.Token);
        await using var socket = new AppSocket(webSocket, owner.SharedSecret.GetKey());
        var answer = await socket.HandshakeAsync([]);
        Assert.That(answer.AddsAppTokens, Is.False);
        Assert.That(answer.Grants, Is.Null, "the owner's socket carries no app's grants");

        await socket.SendAsync(new SocketCommand
        {
            Command = SocketCommandType.AddAppTokens,
            Data = OdinSystemSerializer.Serialize(new AddAppTokensRequest { Apps = [new AddedAppOptions { Token = app.Token.ToString() }] })
        });
        var error = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.Error)).Last();
        Assert.That(error.Data, Does.Contain("only an app's socket adds apps"));
    }

    //
    // Each app's grants
    //

    [Test]
    public async Task TheHandshakeAndEachAddedApp_CarryTheirGrants()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var secondOnly = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (secondOnly, DrivePermission.ReadWrite));
        var owned = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(owned, "the first app's", allowAnonymousReads: false, appId: first.AppId);
        var circleId = Guid.NewGuid();
        await owner.Admin.CreateCircle(circleId, "the first app's circle",
            new PermissionSetGrantRequest { Drives = [AppCircles.On(drive, DrivePermission.Read)] }, first.AppId);

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        var own = socket.Handshake!.Grants;
        Assert.That(own?.AppId, Is.EqualTo(first.AppId), Show(socket.Handshake));
        Assert.That(own!.GrantsVersion, Is.Not.Null.And.Not.Empty, Show(own));
        Assert.That(DrivesIn(own), Does.Contain(drive.Alias.Value).And.Not.Contain(secondOnly.Alias.Value), Show(own));
        Assert.That(own.OwnedDrives?.Select(d => d.Alias.Value), Is.EqualTo(new[] { owned.Alias.Value }), Show(own));
        Assert.That(own.OwnedCircles, Is.EqualTo(new[] { circleId }), Show(own));

        var added = await socket.AddAppsAsync(socket.Entry(second, [secondOnly]));
        var theirs = added.Single().Grants;
        Assert.That(theirs?.AppId, Is.EqualTo(second.AppId), Show(added));
        Assert.That(DrivesIn(theirs), Does.Contain(secondOnly.Alias.Value).And.Not.Contain(drive.Alias.Value), Show(theirs));
        Assert.That((theirs!.OwnedDrives, theirs.OwnedCircles), Is.EqualTo((new List<TargetDrive>(), new List<Guid>())), Show(theirs));

        // The version is the grants', not the socket's: the app's next socket gets the same one
        await using var again = await AppSocket.OpenAsync(this, first, [drive]);
        Assert.That(again.Handshake!.Grants?.GrantsVersion, Is.EqualTo(own.GrantsVersion), Show(again.Handshake));
    }

    [Test]
    public async Task AKnownGrantsVersion_LeavesTheGrantsOut_WhileTheyAreTheSame()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (drive, DrivePermission.ReadWrite));

        string firstsVersion, secondsVersion;
        await using (var socket = await AppSocket.OpenAsync(this, first, [drive]))
        {
            firstsVersion = socket.Handshake!.Grants!.GrantsVersion!;
            secondsVersion = (await socket.AddAppsAsync(socket.Entry(second, [drive]))).Single().Grants!.GrantsVersion!;
        }

        await using var known = await AppSocket.OpenAsync(this, first, [drive], knownGrantsVersion: firstsVersion);
        AssertLeftOut(known.Handshake!.Grants, first.AppId, firstsVersion);
        var added = await known.AddAppsAsync(known.Entry(second, [drive], knownGrantsVersion: secondsVersion));
        AssertLeftOut(added.Single().Grants, second.AppId, secondsVersion);

        await using var stale = await AppSocket.OpenAsync(this, first, [drive], knownGrantsVersion: "not the version");
        Assert.That(stale.Handshake!.Grants?.PermissionContext, Is.Not.Null, Show(stale.Handshake));
        Assert.That(stale.Handshake.Grants!.GrantsVersion, Is.EqualTo(firstsVersion), Show(stale.Handshake));
        var addedStale = await stale.AddAppsAsync(stale.Entry(second, [drive], knownGrantsVersion: firstsVersion));
        Assert.That(addedStale.Single().Grants?.PermissionContext, Is.Not.Null, "another app's version is not this one's: " + Show(addedStale));

        static void AssertLeftOut(AppGrants? grants, Guid appId, string version)
        {
            Assert.That((grants?.AppId, grants?.GrantsVersion), Is.EqualTo(((Guid?)appId, version)), Show(grants));
            Assert.That(new object?[] { grants!.PermissionContext, grants.OwnedDrives, grants.OwnedCircles }, Is.All.Null, Show(grants));
        }
    }

    [Test]
    public async Task AChangeOfAnAddedAppsGrants_IsSent_AndItsEventsFollowIt()
    {
        var owner = await LoginAsOwner();
        var shared = await NewDriveAsync(owner);
        var dropped = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (shared, DrivePermission.Read));
        var second = await NewAppAsync(owner, (shared, DrivePermission.Read), (dropped, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [shared]);
        var before = (await socket.AddAppsAsync(socket.Entry(second, [shared, dropped]))).Single().Grants!.GrantsVersion;

        await owner.Admin.SetAppGrants(second.AppId, new PermissionSetGrantRequest { Drives = [AppCircles.On(shared, DrivePermission.Read)] });

        var changed = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That(changed.AppIds, Is.EqualTo(new[] { second.AppId }), changed.Raw);
        Assert.That(changed.Grants?.AppId, Is.EqualTo(second.AppId), changed.Data);
        Assert.That(changed.Grants!.GrantsVersion, Is.Not.Null.And.Not.EqualTo(before), changed.Data);
        Assert.That(DrivesIn(changed.Grants), Does.Contain(shared.Alias.Value).And.Not.Contain(dropped.Alias.Value), changed.Data);

        var onDropped = await AppFileUploads.UploadEncryptedAsync(owner, dropped, SampleMetadataData.Create(fileType: 112));
        var onShared = await AppFileUploads.UploadEncryptedAsync(owner, shared, SampleMetadataData.Create(fileType: 113));
        var frames = await socket.FramesUntilAsync(f => f.FileId == onShared.UploadResult.File.FileId);
        Assert.That(frames.Where(f => f.FileId == onDropped.UploadResult.File.FileId), Is.Empty,
            "the app no longer hears the drive it lost: " + Show(frames));
        Assert.That(frames.Last().AppIds, Is.EqualTo(new[] { first.AppId, second.AppId }), Show(frames));
    }

    [Test]
    public async Task AChangeOfTheOpenersGrants_IsSent_AndItsEventsFollowIt()
    {
        var owner = await LoginAsOwner();
        var shared = await NewDriveAsync(owner);
        var dropped = await NewDriveAsync(owner);
        var app = await NewAppAsync(owner, (shared, DrivePermission.Read), (dropped, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, app, [shared, dropped]);
        var before = socket.Handshake!.Grants!.GrantsVersion;

        await owner.Admin.SetAppGrants(app.AppId, new PermissionSetGrantRequest { Drives = [AppCircles.On(shared, DrivePermission.Read)] });

        var changed = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That(changed.Raw, Does.Not.Contain("\"appIds\""), "a socket of one app is sent no app ids");
        Assert.That(changed.Grants?.AppId, Is.EqualTo(app.AppId), changed.Data);
        Assert.That(changed.Grants!.GrantsVersion, Is.Not.Null.And.Not.EqualTo(before), changed.Data);
        Assert.That(DrivesIn(changed.Grants), Does.Not.Contain(dropped.Alias.Value), changed.Data);

        var onDropped = await AppFileUploads.UploadEncryptedAsync(owner, dropped, SampleMetadataData.Create(fileType: 114));
        var onShared = await AppFileUploads.UploadEncryptedAsync(owner, shared, SampleMetadataData.Create(fileType: 115));
        var frames = await socket.FramesUntilAsync(f => f.FileId == onShared.UploadResult.File.FileId);
        Assert.That(frames.Where(f => f.FileId == onDropped.UploadResult.File.FileId), Is.Empty,
            "the socket no longer hears the drive its app lost: " + Show(frames));
    }

    [Test]
    public async Task ADriveMadeTheApps_IsSentAsOwned()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var app = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, app, [drive]);
        Assert.That(socket.Handshake!.Grants!.OwnedDrives, Is.Empty, Show(socket.Handshake));

        var owned = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(owned, "now the app's", allowAnonymousReads: false, appId: app.AppId);

        var changed = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That(changed.Grants?.OwnedDrives?.Select(d => d.Alias.Value), Is.EqualTo(new[] { owned.Alias.Value }), changed.Data);
    }

    [Test]
    public async Task ARevokedAddedApp_IsTakenOff()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var second = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        await socket.AddAppsAsync(socket.Entry(second, [drive]));

        await owner.Admin.RevokeApp(second.AppId);

        var removed = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That(removed.AppIds, Is.EqualTo(new[] { second.AppId }), removed.Raw);
        Assert.That((removed.Grants?.AppId, removed.Grants?.Removed, removed.Grants?.GrantsVersion),
            Is.EqualTo(((Guid?)second.AppId, (bool?)true, (string?)null)), removed.Data);
        Assert.That(removed.Grants!.PermissionContext?.PermissionGroups, Is.Empty, removed.Data);

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 116));
        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.AppIds, Is.EqualTo(new[] { first.AppId }), "the revoked app is off the socket");
    }

    [Test]
    public async Task ARevokedOpener_IsTold_AndItsSocketClosed()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var app = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, app, [drive]);
        await owner.Admin.RevokeApp(app.AppId);

        var removed = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That((removed.Grants?.AppId, removed.Grants?.Removed), Is.EqualTo(((Guid?)app.AppId, (bool?)true)), removed.Data);
        Assert.That(await socket.ClosedAsync(), Is.EqualTo(WebSocketCloseStatus.PolicyViolation));
    }

    /// <summary>
    /// Every socket's token is checked again on a change of its app, even one that leaves the grants as they are: two
    /// devices of one app, one of them revoked, and only its socket is told and closed.
    /// </summary>
    [Test]
    public async Task ARevokedDevice_IsTakenOff_AtItsAppsNextChange_TheOtherStays()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var kept = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var revoked = await AppSession.ForRegisteredAppAsync(owner, kept.AppId);

        await using var keptSocket = await AppSocket.OpenAsync(this, kept, [drive]);
        await using var revokedSocket = await AppSocket.OpenAsync(this, revoked, [drive]);

        var revoke = await owner.RefitFor<Odin.Hosting.Tests.OwnerApi.ApiClient.Apps.IRefitOwnerAppRegistration>()
            .RevokeClient(new Odin.Hosting.Controllers.OwnerToken.AppManagement.GetAppClientRequest { AccessRegistrationId = revoked.Token.Id });
        Assert.That(revoke.IsSuccessStatusCode, Is.True, $"revoking the client: {revoke.StatusCode}");

        // The same grants again: a change of the app that changes nothing in them
        await owner.Admin.SetAppGrants(kept.AppId, new PermissionSetGrantRequest { Drives = [AppCircles.On(drive, DrivePermission.Read)] });

        var removed = (await revokedSocket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That((removed.Grants?.AppId, removed.Grants?.Removed), Is.EqualTo(((Guid?)kept.AppId, (bool?)true)), removed.Data);
        Assert.That(removed.Data, Does.Not.Contain("grantsVersion"), "a removed app has no version");
        Assert.That(await revokedSocket.ClosedAsync(), Is.EqualTo(WebSocketCloseStatus.PolicyViolation));

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 117));
        var frames = await keptSocket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId);
        Assert.That(frames.Where(f => f.Type == ClientNotificationType.AppGrantsChanged), Is.Empty,
            "the other device's grants didn't change: " + Show(frames));
    }

    /// <summary>Every app's grants list the drives anyone may read: archiving one tells an app that isn't granted it</summary>
    [Test]
    public async Task ArchivingADriveAnyoneReads_SendsEveryAppItsGrants()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var anyoneReads = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(anyoneReads, "anyone reads", allowAnonymousReads: true);
        var app = await NewAppAsync(owner, (drive, DrivePermission.Read));

        await using var socket = await AppSocket.OpenAsync(this, app, [drive]);
        Assert.That(DrivesIn(socket.Handshake!.Grants), Does.Contain(anyoneReads.Alias.Value), Show(socket.Handshake));

        await owner.Admin.SetArchiveFlag(anyoneReads, archived: true);

        var changed = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That(DrivesIn(changed.Grants), Does.Not.Contain(anyoneReads.Alias.Value).And.Contain(drive.Alias.Value), changed.Data);
    }

    /// <summary>
    /// An app that may sign reads its copy of the signing key where it reads its drive keys: with its grants, on the
    /// socket too (docs/owner-keys.md, "The signing key").
    /// </summary>
    [Test]
    public async Task AnAppsCopyOfTheSigningKey_ComesWithItsGrants_AndGoesWithThePermission()
    {
        var owner = await LoginAsOwner();
        var zkMasterKey = await ZkSigningSteps.CreateKeysAsync(owner, Auth.OwnerLogin.DefaultPassword);
        await ZkSigningSteps.StoreSigningKeyAsync(owner, zkMasterKey);
        var app = await ZkSigningSteps.NewSigningAppAsync(owner);
        var appKey = await ZkSigningSteps.GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);

        await using var socket = await AppSocket.OpenAsync(this, app, []);
        var before = socket.Handshake!.Grants!;
        Assert.That(before.PermissionContext!.ZkAppKeyEncryptedSigningPrivateKey, Is.Null, Show(before));

        await ZkSigningSteps.GiveCopyAsync(owner, app.AppId, appKey, zkMasterKey);

        var given = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        var copy = given.Grants!.PermissionContext!.ZkAppKeyEncryptedSigningPrivateKey;
        Assert.That(copy, Is.Not.Null.And.EqualTo(await ZkSigningSteps.ReadCopyAsync(app)), "the copy, as /auth/context gives it");
        Assert.That(given.Grants.GrantsVersion, Is.Not.EqualTo(before.GrantsVersion), given.Data);

        // The app's next socket gets it in the handshake
        await using (var next = await AppSocket.OpenAsync(this, app, []))
        {
            Assert.That(next.Handshake!.Grants!.PermissionContext!.ZkAppKeyEncryptedSigningPrivateKey, Is.EqualTo(copy), Show(next.Handshake));
        }

        await ZkSigningSteps.SetPermissionsAsync(owner, app.AppId, PermissionKeys.ReadConnections);

        var taken = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.AppGrantsChanged)).Last();
        Assert.That(taken.Grants!.PermissionContext!.ZkAppKeyEncryptedSigningPrivateKey, Is.Null, taken.Data);
        Assert.That(taken.Data, Does.Not.Contain("SigningPrivateKey").IgnoreCase, "left out, not sent empty");
    }

    private static IEnumerable<Guid> DrivesIn(AppGrants? grants) =>
        grants?.PermissionContext?.PermissionGroups.SelectMany(g => g.DriveGrants).Select(d => d.PermissionedDrive.Drive.Alias.Value) ?? [];

    private static string Show(object? value) => OdinSystemSerializer.Serialize(value);

    private static string Show(IEnumerable<Frame> frames) =>
        string.Join("; ", frames.Select(f => $"{f.Type} {f.FileId} [{string.Join(",", f.AppIds ?? [])}]"));

    //

    private static async Task<TargetDrive> NewDriveAsync(OwnerSession owner)
    {
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        return drive;
    }

    /// <summary>
    /// An app that reads and writes <paramref name="drive"/> and may use the owner's connections, which opening the key of
    /// a file waiting in the drive's inbox takes (it is locked with the connection's shared secret)
    /// </summary>
    private static Task<AppSession> NewAppDrainingAsync(OwnerSession owner, TargetDrive drive) =>
        AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives = [new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = DrivePermission.ReadWrite } }],
            PermissionSet = new PermissionSet(PermissionKeys.UseTransitRead)
        });

    private static Task<AppSession> NewAppAsync(OwnerSession owner, params (TargetDrive Drive, DrivePermission Permission)[] grants) =>
        AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives = grants.Select(g => new DriveGrantRequest
            {
                PermissionedDrive = new PermissionedDrive { Drive = g.Drive, Permission = g.Permission }
            }).ToList()
        });

    /// <summary>A message the socket got: its app ids, and what it decrypts to</summary>
    private sealed record Frame(string Raw, IReadOnlyList<Guid>? AppIds, ClientNotificationType Type, string? Data)
    {
        public ClientDriveNotification Notification =>
            OdinSystemSerializer.Deserialize<ClientDriveNotification>(Data ?? "{}") ?? new ClientDriveNotification();

        public Guid? FileId => Type is ClientNotificationType.FileAdded or ClientNotificationType.FileModified
            ? Notification.Header?.FileId
            : null;

        public AppGrants? Grants => Type == ClientNotificationType.AppGrantsChanged ? OdinSystemSerializer.Deserialize<AppGrants>(Data!) : null;
    }

    /// <summary>A client's socket, encrypting each command and decrypting each message with its one shared secret</summary>
    private sealed class AppSocket : IAsyncDisposable
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
        private readonly WebSocket _socket;
        private readonly SensitiveByteArray _sharedSecret;
        private readonly Channel<string> _received = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reading;
        private readonly Guid? _openerTokenId;

        public AppSocket(WebSocket socket, byte[] sharedSecret, Guid? openerTokenId = null)
        {
            _openerTokenId = openerTokenId;
            _socket = socket;
            _sharedSecret = sharedSecret.ToSensitiveByteArray();
            _reading = ReadAsync();
        }

        /// <summary>The answer to the handshake <see cref="OpenAsync"/> made</summary>
        public EstablishConnectionResponse? Handshake { get; private set; }

        public static async Task<AppSocket> OpenAsync(V2Fixture fixture, AppSession app, TargetDrive[] drives, string? identity = null,
            string? knownGrantsVersion = null)
        {
            var self = (SharedAppSocketTests)fixture;
            var client = self.Host.Server.CreateWebSocketClient();
            client.SubProtocols.Add("odin.notify.v1");
            client.SubProtocols.Add("odin.bearer." + Base64UrlEncoder.Encode(app.Token.ToPortableBytes()));

            using var cts = new CancellationTokenSource(Wait);
            var webSocket = await client.ConnectAsync(new Uri($"wss://{identity ?? self.PrimaryIdentity}{UnifiedApiRouteConstants.NotifySocket}"),
                cts.Token);
            var socket = new AppSocket(webSocket, app.SharedSecret, app.Token.Id);
            var answer = await socket.HandshakeAsync(drives, knownGrantsVersion);
            Assert.That(answer.AddsAppTokens, Is.True, "an app's socket says it adds app tokens");
            socket.Handshake = answer;
            return socket;
        }

        /// <summary>
        /// <paramref name="app"/> to add, with its proof: the socket's own token id encrypted with the app's shared secret
        /// (or with <paramref name="proofSecret"/>, to send a wrong one)
        /// </summary>
        public AddedAppOptions Entry(AppSession app, TargetDrive[] drives, bool excludeOwnWrites = false, byte[]? proofSecret = null,
            string? knownGrantsVersion = null) => new()
        {
            Token = app.Token.ToString(),
            Drives = drives.ToList(),
            ExcludeOwnWrites = excludeOwnWrites,
            KnownGrantsVersion = knownGrantsVersion,
            SharedSecretProof = SharedSecretEncryptedPayload.Encrypt(_openerTokenId!.Value.ToString("D").ToUtf8ByteArray(),
                (proofSecret ?? app.SharedSecret).ToSensitiveByteArray())
        };

        public async Task<EstablishConnectionResponse> HandshakeAsync(TargetDrive[] drives, string? knownGrantsVersion = null)
        {
            await SendAsync(new SocketCommand
            {
                Command = SocketCommandType.EstablishConnectionRequest,
                Data = OdinSystemSerializer.Serialize(new EstablishConnectionOptions
                {
                    Drives = drives.ToList(),
                    KnownGrantsVersion = knownGrantsVersion
                })
            });

            var json = Decrypt(await NextAsync());
            return OdinSystemSerializer.Deserialize<EstablishConnectionResponse>(json)!;
        }

        public async Task<List<AddedAppResult>> AddAppsAsync(params AddedAppOptions[] apps)
        {
            await SendAsync(new SocketCommand
            {
                Command = SocketCommandType.AddAppTokens,
                Data = OdinSystemSerializer.Serialize(new AddAppTokensRequest { Apps = apps.ToList() })
            });

            while (true)
            {
                var json = Decrypt(await NextAsync());
                if (OdinSystemSerializer.Deserialize<TestClientNotification>(json)!.NotificationType == ClientNotificationType.AppTokensAdded)
                {
                    return OdinSystemSerializer.Deserialize<AppTokensAddedResponse>(json)!.Apps;
                }
            }
        }

        public async Task SendAsync(SocketCommand command)
        {
            var encrypted = SharedSecretEncryptedPayload.Encrypt(OdinSystemSerializer.Serialize(command).ToUtf8ByteArray(), _sharedSecret);
            using var cts = new CancellationTokenSource(Wait);
            await _socket.SendAsync(OdinSystemSerializer.Serialize(encrypted).ToUtf8ByteArray(), WebSocketMessageType.Text, true, cts.Token);
        }

        /// <summary>Every message from now until (and with) the first that <paramref name="last"/> matches</summary>
        public async Task<List<Frame>> FramesUntilAsync(Func<Frame, bool> last)
        {
            var frames = new List<Frame>();
            while (true)
            {
                var raw = await NextAsync();
                var payload = OdinSystemSerializer.Deserialize<ClientNotificationPayload>(raw)!;
                var json = payload.IsEncrypted ? Decrypt(raw) : payload.Payload;
                var message = OdinSystemSerializer.Deserialize<TestClientNotification>(json)!;
                var frame = new Frame(raw, payload.AppIds, message.NotificationType, message.Data);
                frames.Add(frame);
                if (last(frame))
                {
                    return frames;
                }
            }
        }

        /// <summary>Waits for the server to close the socket; how it closed it</summary>
        public async Task<WebSocketCloseStatus?> ClosedAsync()
        {
            await Task.WhenAny(_reading, Task.Delay(Wait));

            // Answered at once, as a client should: the server waits for it, and logs a connection dropped without it
            if (_socket.State == WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(Wait);
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
            }

            return _socket.CloseStatus;
        }

        private string Decrypt(string raw)
        {
            var payload = OdinSystemSerializer.Deserialize<ClientNotificationPayload>(raw)!;
            Assert.That(payload.IsEncrypted, Is.True, raw);
            return SharedSecretEncryptedPayload.Decrypt(payload.Payload, _sharedSecret).ToStringFromUtf8Bytes();
        }

        private async Task<string> NextAsync()
        {
            using var cts = new CancellationTokenSource(Wait);
            return await _received.Reader.ReadAsync(cts.Token);
        }

        private async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    using var message = new System.IO.MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _socket.ReceiveAsync(buffer, _stop.Token);
                        message.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    await _received.Writer.WriteAsync(message.ToArray().ToStringFromUtf8Bytes());
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested || _socket.State != WebSocketState.Open)
            {
                // closing
            }
            finally
            {
                _received.Writer.TryComplete();
            }
        }

        public async ValueTask DisposeAsync()
        {
            // A close handshake, as a client should: the server logs a connection dropped without one as an error
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(Wait);
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
                await Task.WhenAny(_reading, Task.Delay(Wait));
            }

            await _stop.CancelAsync();
            try
            {
                await _reading;
            }
            catch (OperationCanceledException)
            {
            }

            _socket.Dispose();
        }
    }
}
