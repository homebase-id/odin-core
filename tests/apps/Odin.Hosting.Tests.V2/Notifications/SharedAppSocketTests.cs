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
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Hosting.UnifiedV2;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Query;
using Odin.Hosting.UnifiedV2.Drive.Read;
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
        var added = await socket.AddAppsAsync(new AddedAppOptions { Token = second.Token.ToString(), Drives = [shared, secondOnly] });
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

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        var added = await socket.AddAppsAsync(
            new AddedAppOptions { Token = "not a token", Drives = [drive] },
            new AddedAppOptions { Token = notOnOther.Token.ToString(), Drives = [other] },
            new AddedAppOptions { Token = first.Token.ToString(), Drives = [drive] },
            new AddedAppOptions { Token = second.Token.ToString(), Drives = [drive] });

        Assert.That(added.Select(r => (r.AppId, r.Error != null)), Is.EqualTo(new (Guid?, bool)[]
        {
            (null, true), (notOnOther.AppId, true), (first.AppId, true), (second.AppId, false)
        }), string.Join("; ", added));

        var uploaded = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 104));
        var frame = (await socket.FramesUntilAsync(f => f.FileId == uploaded.UploadResult.File.FileId)).Last();
        Assert.That(frame.AppIds, Is.EqualTo(new[] { first.AppId, second.AppId }), "the refused app isn't on the socket");
    }

    [Test]
    public async Task ASocketCarriesAtMostSixteenApps()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var others = new List<RegisteredApp>();
        for (var i = 0; i < DeviceSocket.MaxApps; i++)
        {
            others.Add(await NewAppAsync(owner, (drive, DrivePermission.Read)));
        }

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        var added = await socket.AddAppsAsync(others.Select(a => new AddedAppOptions { Token = a.Token.ToString() }).ToArray());

        Assert.That(added.Take(DeviceSocket.MaxApps - 1).Select(r => r.Error), Is.All.Null);
        Assert.That(added.Last().Error, Does.Contain("at most"));

        // Added again, an app replaces its own entry rather than counting twice
        var again = await socket.AddAppsAsync(new AddedAppOptions { Token = others[0].Token.ToString(), Drives = [drive] });
        Assert.That(again.Single().Error, Is.Null);
    }

    [Test]
    public async Task AnAppThatSkipsItsOwnWrites_StillHearsTheOthers()
    {
        var owner = await LoginAsOwner();
        var drive = await NewDriveAsync(owner);
        var first = await NewAppAsync(owner, (drive, DrivePermission.Read));
        var writer = await NewAppAsync(owner, (drive, DrivePermission.ReadWrite));

        await using var socket = await AppSocket.OpenAsync(this, first, [drive]);
        await socket.AddAppsAsync(new AddedAppOptions { Token = writer.Token.ToString(), Drives = [drive], ExcludeOwnWrites = true });

        var writersOwn = await AppFileUploads.UploadEncryptedAsync(writer.Session(owner), drive, SampleMetadataData.Create(fileType: 105));
        var ownersFile = await AppFileUploads.UploadEncryptedAsync(owner, drive, SampleMetadataData.Create(fileType: 106));

        var frames = await socket.FramesUntilAsync(f => f.FileId == ownersFile.UploadResult.File.FileId);
        Assert.That(frames.Where(f => f.FileId == writersOwn.UploadResult.File.FileId).Select(f => f.AppIds),
            Is.EqualTo(new[] { new[] { first.AppId } }), "the writer doesn't hear its own write; the first app does");
        Assert.That(frames.Last().AppIds, Is.EqualTo(new[] { first.AppId, writer.AppId }));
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
        await frodo.Sync.DrainOutboxAsync();
        await sam.Sync.ProcessInboxAsync(drive);

        await using var socket = await AppSocket.OpenAsync(this, opener, []);
        await socket.AddAppsAsync(new AddedAppOptions { Token = drivesApp.Token.ToString(), Drives = [drive] });

        var samsCopy = await sam.Drives.Reader.GetBatchAsync(drive.Alias, new QueryBatchRequest
        {
            QueryParams = new FileQueryParamsV1 { GlobalTransitId = [sent.Content!.GlobalTransitId!.Value] },
            ResultOptionsRequest = new QueryBatchResultOptionsRequest { MaxRecords = 1 }
        });
        var receipt = await sam.Drives.Writer.SendReadReceipt(drive.Alias, [samsCopy.Content!.SearchResults.Single().FileId]);
        Assert.That(receipt.IsSuccessStatusCode, Is.True, $"read receipt failed: {receipt.StatusCode}");
        await sam.Sync.DrainOutboxAsync();

        // Told after the socket's inbox processing ran (AppNotificationDispatcher), to the app holding the drive
        var told = (await socket.FramesUntilAsync(f => f.Type == ClientNotificationType.InboxItemReceived)).Last();
        Assert.That(told.AppIds, Is.EqualTo(new[] { drivesApp.AppId }));

        var history = await frodo.Drives.Reader.GetTransferHistoryAsync(drive.Alias, sent.Content.FileId);
        Assert.That(history.Content!.GetHistoryItem(sam.Identity)?.ReadByRecipientTimestamp, Is.Not.Null,
            "the receipt was processed by the drive's app on the socket, with no inbox call");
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

    private sealed record RegisteredApp(Guid AppId, ClientAuthenticationToken Token, byte[] SharedSecret)
    {
        public AppSession Session(OwnerSession owner) => AppSession.FromToken(owner, AppId, Token, SharedSecret);
    }

    private static async Task<TargetDrive> NewDriveAsync(OwnerSession owner)
    {
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a drive", allowAnonymousReads: false);
        return drive;
    }

    private static async Task<RegisteredApp> NewAppAsync(OwnerSession owner, params (TargetDrive Drive, DrivePermission Permission)[] grants)
    {
        var appId = Guid.NewGuid();
        await owner.Admin.RegisterApp(appId, new PermissionSetGrantRequest
        {
            Drives = grants.Select(g => new DriveGrantRequest
            {
                PermissionedDrive = new PermissionedDrive { Drive = g.Drive, Permission = g.Permission }
            }).ToList()
        });
        var (token, sharedSecret) = await owner.Admin.RegisterAppClient(appId);
        return new RegisteredApp(appId, token, sharedSecret);
    }

    /// <summary>A message the socket got: its app ids, and what it decrypts to</summary>
    private sealed record Frame(string Raw, IReadOnlyList<Guid>? AppIds, ClientNotificationType Type, string? Data)
    {
        public ClientDriveNotification Notification =>
            OdinSystemSerializer.Deserialize<ClientDriveNotification>(Data ?? "{}") ?? new ClientDriveNotification();

        public Guid? FileId => Type is ClientNotificationType.FileAdded or ClientNotificationType.FileModified
            ? Notification.Header?.FileId
            : null;
    }

    private sealed class Message
    {
        public ClientNotificationType NotificationType { get; set; }
        public string? Data { get; set; }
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

        public AppSocket(WebSocket socket, byte[] sharedSecret)
        {
            _socket = socket;
            _sharedSecret = sharedSecret.ToSensitiveByteArray();
            _reading = ReadAsync();
        }

        public static async Task<AppSocket> OpenAsync(V2Fixture fixture, RegisteredApp app, TargetDrive[] drives, string? identity = null)
        {
            var self = (SharedAppSocketTests)fixture;
            var client = self.Host.Server.CreateWebSocketClient();
            client.SubProtocols.Add("odin.notify.v1");
            client.SubProtocols.Add("odin.bearer." + Convert.ToBase64String(app.Token.ToPortableBytes())
                .TrimEnd('=').Replace('+', '-').Replace('/', '_'));

            using var cts = new CancellationTokenSource(Wait);
            var webSocket = await client.ConnectAsync(new Uri($"wss://{identity ?? self.PrimaryIdentity}{UnifiedApiRouteConstants.NotifySocket}"),
                cts.Token);
            var socket = new AppSocket(webSocket, app.SharedSecret);
            var answer = await socket.HandshakeAsync(drives);
            Assert.That(answer.AddsAppTokens, Is.True, "an app's socket says it adds app tokens");
            return socket;
        }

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
                if (OdinSystemSerializer.Deserialize<Message>(json)!.NotificationType == ClientNotificationType.AppTokensAdded)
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
                var message = OdinSystemSerializer.Deserialize<Message>(json)!;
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
