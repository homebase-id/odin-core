#nullable enable
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using MediatR;
using NUnit.Framework;
using Odin.Core.Identity;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Connections;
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
    private readonly ConcurrentQueue<Seen> _seen = [];

    protected override string[] HostIdentities => [Identities.Frodo, Identities.Sam];

    protected override void ConfigureRootContainer(ContainerBuilder cb)
    {
        cb.RegisterInstance(_seen);
        cb.RegisterType<StateOnFinalized>().As<INotificationHandler<ConnectionFinalizedNotification>>().InstancePerDependency();
    }

    [Test]
    public async Task BothSidesAnnounceTheConnectionOnceItIsFinished()
    {
        var frodo = await LoginAsOwner(Identities.Frodo);
        var sam = await LoginAsOwner(Identities.Sam);
        var send = await frodo.Connections.SendConnectionRequest(sam.Identity);
        Assert.That(send.IsSuccessStatusCode, Is.True, $"send: {send.StatusCode}");
        _seen.Clear();

        var accept = await sam.Connections.AcceptIncomingRequestV2Async(frodo.Identity, new AcceptConnectionRequestV2());
        Assert.That(accept.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), accept.Error?.Content);

        Assert.That(_seen, Is.EquivalentTo(new[]
        {
            new Seen(sam.Identity, frodo.Identity, Connected: true, Reviewed: true, HasRequest: false, HasContact: true),
            new Seen(frodo.Identity, sam.Identity, Connected: true, Reviewed: true, HasRequest: false, HasContact: true),
        }), "each side, once, as it stood when announced");
    }

    private record Seen(OdinId Identity, OdinId Other, bool Connected, bool Reviewed, bool HasRequest, bool HasContact);

    private class StateOnFinalized(
        ConcurrentQueue<Seen> seen,
        TenantContext tenantContext,
        CircleNetworkService connections,
        CircleNetworkRequestService requests,
        Odin.Services.Drives.DriveCore.Query.DriveQuery drives) : INotificationHandler<ConnectionFinalizedNotification>
    {
        public async Task Handle(ConnectionFinalizedNotification notification, CancellationToken cancellationToken)
        {
            var other = notification.OdinId;
            var icr = await connections.GetIcrAsync(other, notification.OdinContext, overrideHack: true, tryUpgradeEncryption: false);
            var hasRequest = await requests.HasPendingOrSentRequest(other,
                OdinContextUpgrades.UsePermissions(notification.OdinContext, PermissionKeys.ReadConnectionRequests));
            var contact = await drives.GetByClientUniqueIdAsync(ContactsApp.ContactDrive.Alias,
                ContactService.ToContactUniqueId(other), confirmAMiss: true);
            seen.Enqueue(new Seen(tenantContext.HostOdinId, other, icr.IsConnected(), icr.ReviewedAt != null, hasRequest, contact != null));
        }
    }
}
