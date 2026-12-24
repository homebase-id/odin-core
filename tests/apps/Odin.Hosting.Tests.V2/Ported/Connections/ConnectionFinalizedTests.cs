#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using MediatR;
using NUnit.Framework;
using Odin.Core.Identity;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.Tests.V2.Peer;
using Odin.Services.AppNotifications.SystemNotifications;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Contacts;
using Odin.Services.Membership.Connections;
using Odin.Services.Membership.Connections.Requests;

namespace Odin.Hosting.Tests.V2.Ported.Connections;

/// <summary>
/// A new connection is announced (<see cref="ConnectionFinalizedNotification"/>, which the owner's open apps get over
/// their sockets) once it is finished, so an app that reads on being told doesn't see it half made.
/// </summary>
/// <remarks>
/// The state is read by a handler of its own, inside the publish, so what it sees is what was written before the
/// announcement, whatever the timing.
/// </remarks>
[TestFixture]
public class ConnectionFinalizedTests : V2Fixture
{
    private readonly Probe _probe = new();

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    protected override void ConfigureRootContainer(ContainerBuilder cb)
    {
        cb.RegisterInstance(_probe);
        cb.RegisterType<StateOnFinalized>().As<INotificationHandler<ConnectionFinalizedNotification>>().InstancePerDependency();
    }

    [SetUp]
    public void ResetProbe()
    {
        _probe.Seen.Clear();
        _probe.Throw = false;
    }

    [Test]
    public async Task BothSidesAnnounceTheConnectionOnceItIsFinished()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);

        await PeerFlow.ConnectAsync(frodo, sam);

        Assert.That(_probe.Seen, Is.EquivalentTo(new[]
        {
            new Seen(sam.Identity, frodo.Identity, Connected: true, Reviewed: true, HasRequest: false, HasContact: true),
            new Seen(frodo.Identity, sam.Identity, Connected: true, Reviewed: true, HasRequest: false, HasContact: true),
        }), "each side, once, as it stood when announced");
    }

    [Test]
    public async Task AFailedAnnouncementLeavesBothSidesConnected()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        _probe.Throw = true;
        ExpectErrorLogEvent("Announcing the new connection to", count: 2);

        await PeerFlow.ConnectAsync(frodo, sam);

        foreach (var (self, other) in new[] { (frodo, sam), (sam, frodo) })
        {
            var icr = await self.Connections.GetConnectionInfo(other.Identity);
            Assert.That(icr.Content?.Status, Is.EqualTo(ConnectionStatus.Connected), $"{self.Identity}'s side");
        }
    }

    private class Probe
    {
        public ConcurrentQueue<Seen> Seen { get; } = [];

        /// <summary>The handler throws, on both sides.</summary>
        public bool Throw { get; set; }
    }

    private record Seen(OdinId Identity, OdinId Other, bool Connected, bool Reviewed, bool HasRequest, bool HasContact);

    private class StateOnFinalized(
        Probe probe,
        TenantContext tenantContext,
        CircleNetworkService connections,
        CircleNetworkRequestService requests,
        Odin.Services.Drives.DriveCore.Query.DriveQuery drives) : INotificationHandler<ConnectionFinalizedNotification>
    {
        public async Task Handle(ConnectionFinalizedNotification notification, CancellationToken cancellationToken)
        {
            if (probe.Throw)
            {
                throw new InvalidOperationException("Thrown by the test's handler");
            }

            var other = notification.OdinId;
            var icr = await connections.GetIcrAsync(other, notification.OdinContext, overrideHack: true, tryUpgradeEncryption: false);
            var hasRequest = await requests.HasPendingOrSentRequest(other,
                OdinContextUpgrades.UsePermissions(notification.OdinContext, PermissionKeys.ReadConnectionRequests));
            var contact = await drives.GetByClientUniqueIdAsync(ContactsApp.ContactDrive.Alias,
                ContactService.ToContactUniqueId(other));
            probe.Seen.Enqueue(new Seen(tenantContext.HostOdinId, other, icr.IsConnected(), icr.IsReviewed(), hasRequest, contact != null));
        }
    }
}
