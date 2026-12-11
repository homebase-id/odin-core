using System;
using System.Collections.Generic;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Odin.Core.Serialization;
using Odin.Hosting.Tests._Universal.ApiClient.App;
using Odin.Hosting.Tests._Universal.ApiClient.Owner;
using Odin.Hosting.Tests._Universal.Peer.PeerAppNotificationsWebSocket;
using Odin.Hosting.UnifiedV2;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem.Base.Upload;
using Odin.Services.Peer.AppNotification;
using Odin.Services.Peer.Outgoing.Drive;

namespace Odin.Hosting.Tests._V2.Tests.Peer;

/// <summary>
/// Cap 4b of the chat-kmp V2 peer transport: a member receives live <c>fileAdded</c> notifications on
/// a drive hosted by another identity over the V2 peer websocket
/// (<c>/api/v2/peer/notify/ws-token</c>).
///
/// FLAGGED: this lives in the OLD WebScaffold framework (not the fast <c>Odin.Hosting.Tests.V2</c>). The fast
/// framework can open a socket within a test too (<c>Odin.Hosting.Tests.V2/ZeroKnowledge/SelectiveShareTests.PeerSocket</c>),
/// so moving this one costs only the port. The handshake/in-band-auth and assertions are ported from the battle-tested V1
/// <c>_Universal/Peer/PeerAppNotificationsWebSocket/PeerAppNotificationTests</c>; only the websocket
/// URL differs (V2 route instead of <c>/api/apps/v1/notify/peer/ws</c>).
/// </summary>
public class V2PeerAppNotificationWebSocketTests
{
    private WebScaffold _scaffold;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var folder = MethodBase.GetCurrentMethod()!.DeclaringType!.Name;
        _scaffold = new WebScaffold(folder);
        _scaffold.RunBeforeAnyTests(testIdentities: new List<TestIdentity> { TestIdentities.Frodo, TestIdentities.Samwise });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _scaffold.RunAfterAnyTests();
    }

    [SetUp]
    public void Setup()
    {
        _scaffold.ClearAssertLogEventsAction();
        _scaffold.ClearLogEvents();
    }

    [Test]
    [TestCase(null)]
    [TestCase(FileResultShape.Minimal)]
    public async Task MemberReceivesFileAddedOverV2PeerWebSocket(FileResultShape? shape)
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);

        var memberAppApi = await PrepareScenario(host, member, targetDrive);
        var listener = new PeerTestAppWebSocketListener();
        try
        {
            // Member's app requests a token to listen to the host's peer notifications.
            var tokenResponse = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(tokenResponse.IsSuccessStatusCode, "failed to get remote notification token");
            var token = tokenResponse.Content!.ToCat();

            var receivedGtid = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.NotificationReceived += n =>
            {
                if (n.NotificationType == ClientNotificationType.FileAdded)
                {
                    // A minimal socket names the file with a fileRef, a full one with the header
                    var driveNotification = OdinSystemSerializer.Deserialize<ClientDriveNotification>(n.Data);
                    receivedGtid.TrySetResult(shape == FileResultShape.Minimal
                        ? driveNotification.FileRef?.GlobalTransitId ?? Guid.Empty
                        : driveNotification.Header.FileMetadata.GlobalTransitId.GetValueOrDefault());
                }

                return Task.CompletedTask;
            };

            // Connect to the V2 peer websocket and subscribe to the community drive.
            await listener.ConnectAsync(host.Identity.OdinId, token,
                new EstablishConnectionOptions { Drives = [targetDrive], ResultShape = shape },
                UnifiedApiRouteConstants.PeerNotifySocket);

            // Member posts a message to the host's drive over peer; the host's dispatcher should push
            // a fileAdded event back over the websocket.
            var sent = await SendChatMessage("hi over v2 peer ws", member, host, targetDrive);
            var sentGtid = sent.RemoteGlobalTransitIdFileIdentifier.GlobalTransitId;

            var winner = await Task.WhenAny(receivedGtid.Task, Task.Delay(TimeSpan.FromSeconds(30)));

            ClassicAssert.IsTrue(winner == receivedGtid.Task, "did not receive a fileAdded notification over the V2 peer websocket");
            ClassicAssert.AreEqual(sentGtid, receivedGtid.Task.Result, "received notification was for a different file");
        }
        finally
        {
            // Always, as the other tests here do: a connection left behind turns the next case's connection request away,
            // so the member never joins that case's circle and its handshake is refused the drive
            await listener.DisconnectAsync();
            await Shutdown(host, member);
        }
    }

    [Test]
    public async Task APeerSocketCannotExcludeOwnWrites()
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);

        var memberAppApi = await PrepareScenario(host, member, targetDrive);
        var listener = new PeerTestAppWebSocketListener();
        try
        {
            var tokenResponse = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(tokenResponse.IsSuccessStatusCode, "failed to get remote notification token");

            // Not offered to peers: a peer's socket watches another identity's drives, where it writes nothing as a device
            var refused = Assert.ThrowsAsync<Exception>(() => listener.ConnectAsync(host.Identity.OdinId, tokenResponse.Content!.ToCat(),
                new EstablishConnectionOptions { Drives = [targetDrive], ExcludeOwnWrites = true },
                UnifiedApiRouteConstants.PeerNotifySocket));

            Assert.That(refused!.Message, Does.StartWith("Did not receive a valid handshake: Error")
                .And.Contain("excludeOwnWrites is not available"));
        }
        finally
        {
            await listener.DisconnectAsync();
            await Shutdown(host, member);
        }
    }

    [Test]
    public async Task APeerSocketGetsNoEventForAFileItsAclExcludes()
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);

        var memberAppApi = await PrepareScenario(host, member, targetDrive);
        var listener = new PeerTestAppWebSocketListener();
        try
        {
            var tokenResponse = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(tokenResponse.IsSuccessStatusCode, "failed to get remote notification token");

            var addedFileIds = new List<Guid>();
            var visibleReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid? visibleFileId = null;
            listener.NotificationReceived += n =>
            {
                if (n.NotificationType == ClientNotificationType.FileAdded)
                {
                    var fileId = OdinSystemSerializer.Deserialize<ClientDriveNotification>(n.Data).Header.FileId;
                    lock (addedFileIds)
                    {
                        addedFileIds.Add(fileId);
                    }

                    if (fileId == visibleFileId)
                    {
                        visibleReceived.TrySetResult();
                    }
                }

                return Task.CompletedTask;
            };

            await listener.ConnectAsync(host.Identity.OdinId, tokenResponse.Content!.ToCat(),
                new EstablishConnectionOptions { Drives = [targetDrive] },
                UnifiedApiRouteConstants.PeerNotifySocket);

            // The member reads the drive, but the owner-only file's ACL excludes them; the second file's does not.
            // Events go out in order, so once the second arrives the first would have too.
            var hidden = await host.DriveRedux.UploadNewMetadata(targetDrive, new UploadFileMetadata
            {
                AppData = new() { Content = "owner only" },
                AccessControlList = AccessControlList.OwnerOnly
            });
            ClassicAssert.IsTrue(hidden.IsSuccessStatusCode);

            var visible = await host.DriveRedux.UploadNewMetadata(targetDrive, new UploadFileMetadata
            {
                AppData = new() { Content = "for members" },
                AccessControlList = AccessControlList.Authenticated
            });
            ClassicAssert.IsTrue(visible.IsSuccessStatusCode);
            visibleFileId = visible.Content!.File.FileId;
            lock (addedFileIds)
            {
                if (addedFileIds.Contains(visibleFileId.Value))
                {
                    visibleReceived.TrySetResult();
                }
            }

            var winner = await Task.WhenAny(visibleReceived.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            ClassicAssert.IsTrue(winner == visibleReceived.Task, "did not receive fileAdded for the file the member may read");
            lock (addedFileIds)
            {
                CollectionAssert.DoesNotContain(addedFileIds, hidden.Content!.File.FileId,
                    "received fileAdded for a file whose ACL excludes the member");
            }
        }
        finally
        {
            await listener.DisconnectAsync();
            await Shutdown(host, member);
        }
    }

    [Test]
    public async Task AnAppThatMayOnlySendCannotFetchAPeerToken()
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);

        try
        {
            await PrepareScenarioWithCircle(host, member, targetDrive);

            var sendOnly = await member.AppManager.RegisterAppAndClient(Guid.NewGuid(), new PermissionSetGrantRequest
            {
                Drives = [],
                PermissionSet = new PermissionSet(PermissionKeys.UseTransitWrite)
            });
            var sendOnlyApi = _scaffold.CreateAppApiClientRedux(member.Identity.OdinId, sendOnly);

            var tokenResponse = await sendOnlyApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            Assert.That(tokenResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
        finally
        {
            await Shutdown(host, member);
        }
    }

    [Test]
    [TestCase(null)] // V1 route
    [TestCase(UnifiedApiRouteConstants.PeerNotifySocket)]
    public async Task ASecondSocketOnTheSameTokenConnects(string path)
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);
        var options = new EstablishConnectionOptions { Drives = [targetDrive] };

        var memberAppApi = await PrepareScenario(host, member, targetDrive);
        var first = new PeerTestAppWebSocketListener();
        var second = new PeerTestAppWebSocketListener();
        try
        {
            var tokenResponse = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(tokenResponse.IsSuccessStatusCode, "failed to get remote notification token");
            var token = tokenResponse.Content!.ToCat();

            // The token's context is cached; the first socket must not leave its auth context on the cached copy
            await first.ConnectAsync(host.Identity.OdinId, token, options, path);
            await first.DisconnectAsync();

            // A reconnect on the same token, while the cache entry is still live
            await second.ConnectAsync(host.Identity.OdinId, token, options, path);
        }
        finally
        {
            await first.DisconnectAsync();
            await second.DisconnectAsync();
            await Shutdown(host, member);
        }
    }

    [Test]
    public async Task APeerTokenEndsWithTheConnectionItWasMintedUnder()
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);
        var options = new EstablishConnectionOptions { Drives = [targetDrive] };

        var (memberAppApi, circleId) = await PrepareScenarioWithCircle(host, member, targetDrive);
        var listener = new PeerTestAppWebSocketListener();
        try
        {
            var oldToken = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(oldToken.IsSuccessStatusCode, "failed to get remote notification token");

            // Disconnect and connect again, into the same circle
            await Shutdown(host, member);
            await host.Connections.SendConnectionRequest(member.Identity.OdinId, [circleId]);
            await member.Connections.AcceptConnectionRequest(host.Identity.OdinId);

            var refusal = await listener.ConnectRefusedAsync(host.Identity.OdinId, oldToken.Content!.ToCat(), options,
                UnifiedApiRouteConstants.PeerNotifySocket);
            AssertTokenRefused(refusal, "a token from the earlier connection");

            // A token fetched under the new connection works
            var newToken = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(newToken.IsSuccessStatusCode, "failed to get remote notification token");

            var fresh = new PeerTestAppWebSocketListener();
            await fresh.ConnectAsync(host.Identity.OdinId, newToken.Content!.ToCat(), options, UnifiedApiRouteConstants.PeerNotifySocket);
            await fresh.DisconnectAsync();
        }
        finally
        {
            await listener.DisconnectAsync();
            await Shutdown(host, member);
        }
    }

    /// <summary>
    /// A client must tell a refused token (fetch a new one) from a server going away (reconnect), so the refusal is an
    /// authenticationError frame and then a PolicyViolation close, never a bare close.
    /// </summary>
    [Test]
    [TestCase(null)] // V1 route
    [TestCase(UnifiedApiRouteConstants.PeerNotifySocket)]
    public async Task ATokenTheServerNeverMadeGetsAnAuthenticationErrorAndAPolicyViolationClose(string path)
    {
        var targetDrive = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        var host = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Samwise);
        var member = _scaffold.CreateOwnerApiClientRedux(TestIdentities.Frodo);
        var options = new EstablishConnectionOptions { Drives = [targetDrive] };

        var memberAppApi = await PrepareScenario(host, member, targetDrive);
        var listener = new PeerTestAppWebSocketListener();
        try
        {
            var tokenResponse = await memberAppApi.PeerAppNotification.GetRemoteNotificationToken(
                new GetRemoteTokenRequest { Identity = host.Identity.OdinId });
            ClassicAssert.IsTrue(tokenResponse.IsSuccessStatusCode, "failed to get remote notification token");
            var unknown = tokenResponse.Content!.ToCat();
            unknown.Id = Guid.NewGuid();

            var refusal = await listener.ConnectRefusedAsync(host.Identity.OdinId, unknown, options, path);
            AssertTokenRefused(refusal, "a token the server never made");
        }
        finally
        {
            await listener.DisconnectAsync();
            await Shutdown(host, member);
        }
    }

    private static void AssertTokenRefused(RefusedHandshake refusal, string what)
    {
        Assert.That(refusal.Answer?.NotificationType, Is.EqualTo(ClientNotificationType.AuthenticationError),
            $"{what}: the first frame should be an authenticationError, not {refusal.Answer?.NotificationType.ToString() ?? "none"} " +
            $"(close: {refusal.CloseStatus} '{refusal.CloseReason}')");
        Assert.That(refusal.CloseStatus, Is.EqualTo(WebSocketCloseStatus.PolicyViolation),
            $"{what}: the close should be PolicyViolation, not {refusal.CloseStatus} '{refusal.CloseReason}'");
    }

    private async Task<AppApiClientRedux> PrepareScenario(OwnerApiClientRedux host, OwnerApiClientRedux member,
        TargetDrive groupChannelDrive)
    {
        var (app, _) = await PrepareScenarioWithCircle(host, member, groupChannelDrive);
        return app;
    }

    private async Task<(AppApiClientRedux App, Guid CircleId)> PrepareScenarioWithCircle(OwnerApiClientRedux host,
        OwnerApiClientRedux member, TargetDrive groupChannelDrive)
    {
        Dictionary<string, string> isCollaborativeChannel =
            new() { { BuiltInDriveAttributes.IsCollaborativeChannel, bool.TrueString } };

        await host.DriveManager.CreateDrive(groupChannelDrive, "A Group Channel Drive", "",
            allowAnonymousReads: false, ownerOnly: false, allowSubscriptions: false, attributes: isCollaborativeChannel);

        var memberCircleId = Guid.NewGuid();
        await host.Network.CreateCircle(memberCircleId, "group members", new PermissionSetGrantRequest
        {
            Drives = new List<DriveGrantRequest>
            {
                new()
                {
                    PermissionedDrive = new() { Drive = groupChannelDrive, Permission = DrivePermission.ReadWrite }
                }
            },
            PermissionSet = default
        });

        // Checked here, so a connection a failed test left behind fails as that, not as a refusal further on
        var request = await host.Connections.SendConnectionRequest(member.Identity.OdinId, [memberCircleId]);
        Assert.That(request.IsSuccessStatusCode, Is.True,
            $"connection request: {(int)request.StatusCode} {request.StatusCode} {request.Error?.Content}");
        var accept = await member.Connections.AcceptConnectionRequest(host.Identity.OdinId);
        Assert.That(accept.IsSuccessStatusCode, Is.True,
            $"accepting the connection request: {(int)accept.StatusCode} {accept.StatusCode} {accept.Error?.Content}");

        var communityAppId = Guid.NewGuid();
        var permissions = new PermissionSetGrantRequest
        {
            Drives = [],
            PermissionSet = new PermissionSet(PermissionKeys.UseTransitWrite, PermissionKeys.UseTransitRead)
        };

        var memberAppClientAccessToken = await member.AppManager.RegisterAppAndClient(communityAppId, permissions);
        return (_scaffold.CreateAppApiClientRedux(member.Identity.OdinId, memberAppClientAccessToken), memberCircleId);
    }

    private static async Task<TransitResult> SendChatMessage(string message, OwnerApiClientRedux sender,
        OwnerApiClientRedux recipient, TargetDrive targetDrive)
    {
        var fileMetadata = new UploadFileMetadata
        {
            AllowDistribution = true,
            IsEncrypted = true,
            AppData = new() { Content = message },
            AccessControlList = AccessControlList.Connected
        };

        var response = await sender.PeerDirect.TransferMetadata(targetDrive, fileMetadata,
            [recipient.Identity.OdinId], null);
        return response.Content;
    }

    private async Task Shutdown(OwnerApiClientRedux host, OwnerApiClientRedux member)
    {
        await _scaffold.OldOwnerApi.DisconnectIdentities(host.Identity.OdinId, member.Identity.OdinId);
    }
}
