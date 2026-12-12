using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Identity;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Peer.Incoming.Drive.Transfer;

namespace Odin.Services.Tests.Peer;

// The background processor drains a drive whoever asked, so a drive waits in the queue once however often it is asked
// for: a drive whose drain keeps failing is asked for on every arrival and every query
public class PeerInboxDriveQueueTests
{
    private readonly Guid _drive = Guid.NewGuid();

    [Test]
    public void ADriveAskedForAgainWhileItWaitsIsQueuedOnce()
    {
        var queue = new PeerInboxDriveQueue(NullLogger<PeerInboxDriveQueue>.Instance);

        Assert.That(queue.Enqueue(_drive, Owner()), Is.True);
        Assert.That(queue.Enqueue(_drive, Owner()), Is.True, "the caller may drain the drive, so it counts as queued");

        Assert.That(queue.TryDequeue(out var request), Is.True);
        Assert.That(request.DriveId, Is.EqualTo(_drive));
        Assert.That(queue.TryDequeue(out _), Is.False, "the drive was queued a second time while it waited");
    }

    [Test]
    public void ADriveAskedForOnceItWasTakenIsQueuedAgain()
    {
        var queue = new PeerInboxDriveQueue(NullLogger<PeerInboxDriveQueue>.Instance);

        queue.Enqueue(_drive, Owner());
        Assert.That(queue.TryDequeue(out _), Is.True);

        // Asked for while the background drains it: what arrived meanwhile needs another drain
        queue.Enqueue(_drive, Owner());
        Assert.That(queue.TryDequeue(out var again), Is.True);
        Assert.That(again.DriveId, Is.EqualTo(_drive));
    }

    [Test]
    public void EachDriveWaitsOnItsOwn()
    {
        var queue = new PeerInboxDriveQueue(NullLogger<PeerInboxDriveQueue>.Instance);
        var other = Guid.NewGuid();

        queue.Enqueue(_drive, Owner());
        queue.Enqueue(other, Owner(other));

        Assert.That(queue.TryDequeue(out var first), Is.True);
        Assert.That(queue.TryDequeue(out var second), Is.True);
        Assert.That(new[] { first.DriveId, second.DriveId }, Is.EquivalentTo(new[] { _drive, other }));
    }

    // The owner, acting through an app with ReadWrite on the drive: who may drain its inbox
    private OdinContext Owner(Guid? drive = null)
    {
        var driveId = drive ?? _drive;
        var context = new OdinContext
        {
            Caller = new CallerContext(new OdinId("frodo.dotyou.cloud"), null, SecurityGroupType.Owner)
        };
        var grant = new DriveGrant
        {
            DriveId = driveId,
            PermissionedDrive = new PermissionedDrive
            {
                Drive = new TargetDrive { Alias = driveId, Type = Guid.NewGuid() },
                Permission = DrivePermission.ReadWrite
            }
        };
        context.SetPermissionContext(new PermissionContext(
            new Dictionary<string, PermissionGroup> { ["app"] = new(new PermissionSet(), [grant], null, null) },
            ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray()));
        return context;
    }
}
