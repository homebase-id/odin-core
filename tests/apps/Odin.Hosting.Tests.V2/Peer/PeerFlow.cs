#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Hosting.Tests._Universal.ApiClient.Connections;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Peer.Outgoing.Drive.Transfer;

namespace Odin.Hosting.Tests.V2.Peer;

/// <summary>
/// Connect two V2 in-process identities for peer flows. <see cref="ConnectAsync"/> grants the
/// sender drive permission on the recipient's copy; pass
/// <c>recipientPermissionOnSenderDrive</c> to also grant the recipient access on the sender's copy
/// (required for callbacks like the read-receipt path, which hits <c>AssertCanWriteToDrive</c> on
/// the sender's drive when the recipient calls back).
/// </summary>
/// <remarks>
/// All HTTP between the two identities flows through the in-process
/// <see cref="TestPeerHttpClientFactory"/>.
/// </remarks>
public static class PeerFlow
{
    /// <summary>
    /// One-shot setup for peer-transfer tests: creates the drive on both sides and connects them.
    /// Returns the drive so callers can inline it.
    /// </summary>
    /// <param name="drive">
    /// The drive to create on both sides. Omit for a fresh one; pass <c>spec.TargetDrive</c> when the
    /// drive identity comes from a <see cref="CallerSpec"/>, so the caller's grant lands on the same
    /// drive the test then writes to.
    /// </param>
    public static async Task<TargetDrive> CreatePeerDriveAsync(
        OwnerSession sender,
        OwnerSession recipient,
        DrivePermission senderPermissionOnRecipientDrive,
        string label = "shared",
        DrivePermission? recipientPermissionOnSenderDrive = null,
        bool allowAnonymousReads = true,
        TargetDrive? drive = null,
        Dictionary<string, string>? attributes = null)
    {
        drive ??= TargetDrive.NewTargetDrive();
        await sender.Admin.EnsureDrive(drive, $"{sender.Identity} {label}",
            allowAnonymousReads: allowAnonymousReads, attributes: attributes);
        await recipient.Admin.EnsureDrive(drive, $"{recipient.Identity} {label}",
            allowAnonymousReads: allowAnonymousReads, attributes: attributes);
        await ConnectAsync(sender, recipient, drive, senderPermissionOnRecipientDrive,
            recipientPermissionOnSenderDrive);
        return drive;
    }

    /// <summary>
    /// Connect two identities. By default only the sender is granted, on the recipient's drive.
    /// Pass <paramref name="recipientPermissionOnSenderDrive"/> to also grant the recipient on the
    /// sender's drive — the same value for a symmetric connection, a different one where the two
    /// directions genuinely differ (the read-receipt refusal tests need Read one way, Write the other).
    /// </summary>
    public static async Task ConnectAsync(
        OwnerSession sender,
        OwnerSession recipient,
        TargetDrive sharedDrive,
        DrivePermission senderPermissionOnRecipientDrive,
        DrivePermission? recipientPermissionOnSenderDrive = null)
    {
        // Circle the recipient creates: grants the sender access on the recipient's drive.
        var recipientCircleId = Guid.NewGuid();
        await EnsureCircleAsync(recipient, recipientCircleId, $"peer-recv-{recipientCircleId:N}",
            sharedDrive, senderPermissionOnRecipientDrive);

        // Optional reverse: circle the sender creates and includes when sending the request,
        // so the recipient gets access on the sender's drive once the request lands.
        GuidId[]? senderGrantedCircles = null;
        if (recipientPermissionOnSenderDrive is { } reversePermission)
        {
            var senderCircleId = Guid.NewGuid();
            await EnsureCircleAsync(sender, senderCircleId, $"peer-send-{senderCircleId:N}",
                sharedDrive, reversePermission);
            senderGrantedCircles = new GuidId[] { senderCircleId };
        }

        var senderConnections = new UniversalCircleNetworkRequestsApiClient(sender.Identity, sender.Factory);
        var sendReq = await senderConnections.SendConnectionRequest(recipient.Identity, senderGrantedCircles);
        Assert.That(sendReq.IsSuccessStatusCode, Is.True,
            $"SendConnectionRequest from {sender.Identity} to {recipient.Identity} failed: {sendReq.StatusCode}");

        var recipientConnections = new UniversalCircleNetworkRequestsApiClient(recipient.Identity, recipient.Factory);
        var accept = await recipientConnections.AcceptConnectionRequest(sender.Identity, new GuidId[] { recipientCircleId });
        Assert.That(accept.IsSuccessStatusCode, Is.True,
            $"AcceptConnectionRequest on {recipient.Identity} failed: {accept.StatusCode}");
    }

    /// <summary>
    /// Connect two identities with <b>no circles and no shared drive</b> — just the request/accept
    /// handshake, which grants the builtin <c>ConfirmedConnections</c> circle on its own.
    /// </summary>
    /// <remarks>
    /// Distinct from the <paramref name="a"/>/<paramref name="b"/>-plus-drive overloads above, none of
    /// which can serve a caller that wants the bare handshake: they all mint a circle over a drive.
    /// Callers that need only the connection — the Shamir shard flows, whose write grant rides
    /// <c>ConfirmedConnections</c> — get it here instead of open-coding the two calls.
    /// <para>
    /// Asserts the exact <see cref="HttpStatusCode.OK"/> its one caller asserted, rather than this
    /// class's usual <c>IsSuccessStatusCode</c>; this is a move of that caller's code, not a rewrite
    /// of what it checks.
    /// </para>
    /// </remarks>
    public static async Task ConnectAsync(OwnerSession a, OwnerSession b)
    {
        var send = await a.Connections.SendConnectionRequest(b.Identity);
        Assert.That(send.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var accept = await b.Connections.AcceptConnectionRequest(a.Identity);
        Assert.That(accept.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>
    /// Connects the two with no drive, and only then grants each <paramref name="permission"/> on the other's
    /// <paramref name="drive"/>.  Each server's keys file of the other was written as they connected, so it doesn't list
    /// the drive until it is fetched again.
    /// </summary>
    public static async Task ConnectThenGrantAsync(OwnerSession a, OwnerSession b, TargetDrive drive, DrivePermission permission)
    {
        await ConnectAsync(a, b);
        foreach (var (owner, other) in new[] { (a, b), (b, a) })
        {
            var circleId = Guid.NewGuid();
            await EnsureCircleAsync(owner, circleId, $"peer-later-{circleId:N}", drive, permission);
            var grant = await owner.Connections.GrantCircle(circleId, other.Identity);
            Assert.That(grant.IsSuccessStatusCode, Is.True, $"GrantCircle on {owner.Identity} failed: {grant.StatusCode}");
        }
    }

    /// <summary>
    /// From here on an encrypted file sent to <paramref name="drive"/> isn't sealed by its sender's server, as servers sent
    /// files before they sealed them: it waits in the recipient's inbox for a key holder.  For tests of what an inbox
    /// still holding such files does; nothing a server sends today gets there.
    /// </summary>
    public static void SendUnsealedTo(TargetDrive drive) =>
        PeerOutgoingTransferService.UnsealedDrivesForTests[drive.Alias] = true;

    /// <summary>
    /// The counterpart to <see cref="ConnectAsync(OwnerSession, OwnerSession)"/>: severs both sides.
    /// <c>DisconnectFrom</c> is one-sided by default, so each identity has to sever its own.
    /// </summary>
    public static async Task DisconnectAsync(OwnerSession a, OwnerSession b)
    {
        var aSide = await a.Connections.DisconnectFrom(b.Identity);
        Assert.That(aSide.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var bSide = await b.Connections.DisconnectFrom(a.Identity);
        Assert.That(bSide.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>
    /// Connect every pair in <paramref name="identities"/> over one shared drive — the V2 equivalent of
    /// V1's <c>ScenarioBootstrapper.CreateConnectedHobbits</c>. Each identity creates the drive and one
    /// circle granting <paramref name="permission"/> on it, and grants that circle to every peer.
    /// </summary>
    /// <remarks>
    /// This is the mesh shape, distinct from <see cref="ConnectAsync"/>'s pairwise-with-fresh-circles:
    /// here each identity holds <em>one</em> circle it grants to all the others, which is what the
    /// scenarios that need four mutually-connected identities assume.
    /// <para>
    /// Deliberately does not register apps. V1's helper did, and carried the tokens on a
    /// <c>TestAppContext</c>, but no consumer reads them — every call is made as the owner — and app
    /// registration inside a peer-connect helper is the wrong composition. A fixture that needs the app
    /// registers it itself.
    /// </para>
    /// </remarks>
    public static async Task ConnectAllAsync(
        IReadOnlyList<OwnerSession> identities,
        TargetDrive sharedDrive,
        DrivePermission permission = DrivePermission.ReadWrite,
        bool allowAnonymousReads = false)
    {
        var circleIds = new Dictionary<string, Guid>();

        foreach (var identity in identities)
        {
            await identity.Admin.EnsureDrive(sharedDrive, $"{identity.Identity} shared",
                allowAnonymousReads: allowAnonymousReads);

            var circleId = Guid.NewGuid();
            await identity.Admin.CreateCircle(circleId, $"peer-mesh-{circleId:N}",
                TestUtils.CreatePermissionGrantRequest(sharedDrive, permission));
            circleIds[identity.Identity] = circleId;
        }

        for (var i = 0; i < identities.Count; i++)
        {
            for (var j = i + 1; j < identities.Count; j++)
            {
                var sender = identities[i];
                var recipient = identities[j];

                var sendReq = await sender.Connections.SendConnectionRequest(
                    recipient.Identity, [(GuidId)circleIds[sender.Identity]]);
                Assert.That(sendReq.IsSuccessStatusCode, Is.True,
                    $"SendConnectionRequest from {sender.Identity} to {recipient.Identity} failed: {sendReq.StatusCode}");

                var accept = await recipient.Connections.AcceptConnectionRequest(
                    sender.Identity, [(GuidId)circleIds[recipient.Identity]]);
                Assert.That(accept.IsSuccessStatusCode, Is.True,
                    $"AcceptConnectionRequest on {recipient.Identity} failed: {accept.StatusCode}");
            }
        }
    }

    /// <summary>
    /// Deliver what the sender has queued: drain the sender's outbox, then process each recipient's
    /// inbox for <paramref name="drive"/>. The universal peer-delivery idiom — the fast host registers
    /// the outbox background service but never starts it, so nothing moves without this.
    /// </summary>
    public static async Task DistributeAsync(
        OwnerSession sender, IEnumerable<OwnerSession> recipients, TargetDrive drive)
    {
        await sender.Sync.DrainOutboxAsync();
        foreach (var recipient in recipients)
        {
            await recipient.Sync.ProcessInboxAsync(drive);
        }
    }

    /// <inheritdoc cref="DistributeAsync(OwnerSession, IEnumerable{OwnerSession}, TargetDrive)"/>
    public static Task DistributeAsync(OwnerSession sender, OwnerSession recipient, TargetDrive drive) =>
        DistributeAsync(sender, [recipient], drive);

    private static async Task EnsureCircleAsync(
        OwnerSession owner, Guid circleId, string name, TargetDrive drive, DrivePermission permission)
    {
        var grant = TestUtils.CreatePermissionGrantRequest(drive, permission);
        var resp = await owner.Admin.CreateCircle(circleId, name, grant);
        Assert.That(resp.IsSuccessStatusCode, Is.True,
            $"CreateCircle on {owner.Identity} failed: {resp.StatusCode}");
    }
}
