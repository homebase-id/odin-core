#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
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
using Odin.Hosting.UnifiedV2;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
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
        Assert.That(added, Is.EqualTo(new[] { new AddedAppResult(second.AppId, null) }));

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
    /// The socket opened by an app with no grant on the drive: before, nothing on it could process the drive's inbox, which
    /// waited for the drive's own app to connect or query.  Now the added app holding the drive does, when an item arrives:
    /// a read receipt, which goes through the inbox on every drive.
    /// </summary>
    [Test]
    public async Task ADrivesInboxIsProcessedByItsOwnApp_AddedToTheSocket()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Write, "shared socket inbox",
            recipientPermissionOnSenderDrive: DrivePermission.Write);
        var opener = await NewAppAsync(frodo);
        var drivesApp = await NewAppAsync(frodo, (drive, DrivePermission.ReadWrite));

        var metadata = SampleMetadataData.Create(fileType: 107, acl: AccessControlList.Connected, allowDistribution: true);
        var sent = await frodo.Drives.Writer.UploadNewMetadata(drive.Alias, metadata,
            new TransitOptions { Recipients = [sam.Identity] });
        Assert.That(sent.IsSuccessStatusCode, Is.True, $"upload failed: {sent.StatusCode}");
        await PeerFlow.DistributeAsync(frodo, sam, drive);

        await using var socket = await AppSocket.OpenAsync(this, opener, []);
        await socket.AddAppsAsync(socket.Entry(drivesApp, [drive]));

        var samsCopy = await TransitScenario.QueryByGlobalTransitIdAsync(sam,
            new GlobalTransitIdFileIdentifier { GlobalTransitId = sent.Content!.GlobalTransitId!.Value, TargetDrive = drive });
        var receipt = await sam.Drives.Writer.SendReadReceipt(drive.Alias, [samsCopy.Single().FileId]);
        Assert.That(receipt.IsSuccessStatusCode, Is.True, $"read receipt failed: {receipt.StatusCode}");
        await sam.Sync.DrainOutboxAsync();

        // Told after the socket's inbox processing ran (AppNotificationDispatcher), to the app holding the drive
        var told = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.InboxItemReceived)).Last();
        Assert.That(told.AppIds, Is.EqualTo(new[] { drivesApp.AppId }));

        var history = await frodo.Drives.Reader.GetTransferHistoryAsync(drive.Alias, sent.Content.FileId);
        Assert.That(history.Content!.GetHistoryItem(sam.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "the receipt was processed by the drive's app on the socket, with no inbox call");
    }

    /// <summary>
    /// A command naming an added app runs as that app: its drive's inbox, which the socket's own app can't process, is
    /// processed.  The receipt arrives before the app is added, so nothing on the socket processed it on arrival.
    /// </summary>
    [Test]
    public async Task ACommandNamingAnAddedApp_RunsAsThatApp()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var drive = await PeerFlow.CreatePeerDriveAsync(frodo, sam, DrivePermission.Write, "command as an added app",
            recipientPermissionOnSenderDrive: DrivePermission.Write);
        var opener = await NewAppAsync(frodo);
        var drivesApp = await NewAppAsync(frodo, (drive, DrivePermission.ReadWrite));

        var metadata = SampleMetadataData.Create(fileType: 111, acl: AccessControlList.Connected, allowDistribution: true);
        var sent = await frodo.Drives.Writer.UploadNewMetadata(drive.Alias, metadata,
            new TransitOptions { Recipients = [sam.Identity] });
        Assert.That(sent.IsSuccessStatusCode, Is.True, $"upload failed: {sent.StatusCode}");
        await PeerFlow.DistributeAsync(frodo, sam, drive);

        await using var socket = await AppSocket.OpenAsync(this, opener, []);
        var samsCopy = await TransitScenario.QueryByGlobalTransitIdAsync(sam,
            new GlobalTransitIdFileIdentifier { GlobalTransitId = sent.Content!.GlobalTransitId!.Value, TargetDrive = drive });
        await sam.Drives.Writer.SendReadReceipt(drive.Alias, [samsCopy.Single().FileId]);
        await sam.Sync.DrainOutboxAsync();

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

        var history = await frodo.Drives.Reader.GetTransferHistoryAsync(drive.Alias, sent.Content.FileId);
        Assert.That(history.Content!.GetHistoryItem(sam.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "the receipt was processed by the command run as the drive's app");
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

        await socket.SendAsync(new SocketCommand
        {
            Command = SocketCommandType.AddAppTokens,
            Data = OdinSystemSerializer.Serialize(new AddAppTokensRequest { Apps = [new AddedAppOptions { Token = app.Token.ToString() }] })
        });
        var error = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.Error)).Last();
        Assert.That(error.Data, Does.Contain("only an app's socket adds apps"));
    }

    //

    private static async Task<TargetDrive> NewDriveAsync(OwnerSession owner)
    {
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        return drive;
    }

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

        public static async Task<AppSocket> OpenAsync(V2Fixture fixture, AppSession app, TargetDrive[] drives, string? identity = null)
        {
            var self = (SharedAppSocketTests)fixture;
            var client = self.Host.Server.CreateWebSocketClient();
            client.SubProtocols.Add("odin.notify.v1");
            client.SubProtocols.Add("odin.bearer." + Base64UrlEncoder.Encode(app.Token.ToPortableBytes()));

            using var cts = new CancellationTokenSource(Wait);
            var webSocket = await client.ConnectAsync(new Uri($"wss://{identity ?? self.PrimaryIdentity}{UnifiedApiRouteConstants.NotifySocket}"),
                cts.Token);
            var socket = new AppSocket(webSocket, app.SharedSecret, app.Token.Id);
            var answer = await socket.HandshakeAsync(drives);
            Assert.That(answer.AddsAppTokens, Is.True, "an app's socket says it adds app tokens");
            return socket;
        }

        /// <summary>
        /// <paramref name="app"/> to add, with its proof: the socket's own token id encrypted with the app's shared secret
        /// (or with <paramref name="proofSecret"/>, to send a wrong one)
        /// </summary>
        public AddedAppOptions Entry(AppSession app, TargetDrive[] drives, bool excludeOwnWrites = false, byte[]? proofSecret = null) => new()
        {
            Token = app.Token.ToString(),
            Drives = drives.ToList(),
            ExcludeOwnWrites = excludeOwnWrites,
            SharedSecretProof = SharedSecretEncryptedPayload.Encrypt(_openerTokenId!.Value.ToString("D").ToUtf8ByteArray(),
                (proofSecret ?? app.SharedSecret).ToSensitiveByteArray())
        };

        public async Task<EstablishConnectionResponse> HandshakeAsync(TargetDrive[] drives)
        {
            await SendAsync(new SocketCommand
            {
                Command = SocketCommandType.EstablishConnectionRequest,
                Data = OdinSystemSerializer.Serialize(new EstablishConnectionOptions { Drives = drives.ToList() })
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
            if (_socket.State == WebSocketState.Open)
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
