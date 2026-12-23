#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Storage.Database.Identity;
using Odin.Hosting.Tests.V2.Api;
using Odin.Services.Authorization.Acl;
using Odin.Services.Drives;
using Odin.Services.Drives.Shares;
using Odin.Services.Membership.Connections;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// A disconnect, from either side, withdraws the shares of the person's individual circles and deletes those circles,
/// in the background (<see cref="WithdrawDisconnectedSharesJob"/>); a group circle keeps its shares, and a block
/// touches nothing.
/// </summary>
public partial class SelectiveShareTests
{
    [TearDown]
    public void RestoreWithdrawJobSeams()
    {
        WithdrawDisconnectedSharesJob.FailAfterForTests = null;
        WithdrawDisconnectedSharesJob.BatchSize = DefaultWithdrawBatchSize;
    }

    private static readonly int DefaultWithdrawBatchSize = WithdrawDisconnectedSharesJob.BatchSize;

    [TestCase(true, TestName = "FrodosDisconnectWithdrawsSamsIndividualShares")]
    [TestCase(false, TestName = "SamsDisconnectWithdrawsSamsIndividualSharesAtFrodos")]
    public async Task ADisconnectWithdrawsTheirIndividualSharesAndKeepsTheGroups(bool frodoDisconnects)
    {
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var toSam = await s.UploadAsync(SecurityGroupType.Owner, [s.Share(Guid.Empty, DrivePermission.Read, circleId: sams)]);
        var toGroup = await s.UploadAsync(SecurityGroupType.Owner, [s.Share(Guid.Empty, DrivePermission.Read)]);
        var before = await s.HeaderAsync(toSam);

        await DisconnectAsync(frodoDisconnects ? s.Frodo : s.Sam, frodoDisconnects ? s.Sam : s.Frodo);
        Assert.That(await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Has.Count.EqualTo(1),
            "queued at Frodo's, whoever disconnected");
        Assert.That((await s.SharesAsync(toSam)).Single().Permissions, Is.EqualTo(DrivePermission.Read), "not yet: in the background");

        Assert.That(await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Is.EqualTo(2), "one decides, one withdraws");

        var withdrawn = (await s.SharesAsync(toSam)).Single();
        Assert.That((withdrawn.CircleId, withdrawn.Permissions), Is.EqualTo((sams, (DrivePermission)0)), "withdrawn: a tombstone row");
        var after = await s.HeaderAsync(toSam);
        Assert.That(after.FileMetadata.Updated.milliseconds, Is.GreaterThan(before.FileMetadata.Updated.milliseconds),
            "modified moved, so Frodo's other devices' syncs see the share go");
        Assert.That(after.FileMetadata.VersionTag, Is.EqualTo(before.FileMetadata.VersionTag), "the content didn't change");
        Assert.That(await CircleExistsAsync(s, sams), Is.False, "his individual circle is deleted");

        var group = (await s.SharesAsync(toGroup)).Single();
        Assert.That((group.CircleId, group.Permissions), Is.EqualTo((s.CircleId, DrivePermission.Read)), "the group circle keeps its share");
        Assert.That(await CircleExistsAsync(s, s.CircleId), Is.True, "and stays");
    }

    [TestCase(false, TestName = "AConnectionTheOtherSideEndedHasItsSharesWithdrawn")]
    [TestCase(true, TestName = "AConnectionTheOtherSideBlockedHasItsSharesWithdrawn")]
    public async Task AConnectionTheOtherSideDoesntTakeHasItsSharesWithdrawn(bool blocks)
    {
        // Sam disconnected, and Frodo queries him before Sam's notice comes, or Sam blocked Frodo: his answer, the same
        // for both, ends it on Frodo's side
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 1);
        var ended = blocks
            ? await s.Sam.Connections.BlockConnection(s.Frodo.Identity)
            : await s.Sam.Connections.DisconnectFrom(s.Frodo.Identity, notifyRemote: false);
        Assert.That(ended.StatusCode, Is.EqualTo(HttpStatusCode.OK), ended.Error?.Content);

        var call = await s.Frodo.Drives.Peer.GetFileHeaderAsync(s.Sam.Identity, MeshDrive.Alias, Guid.NewGuid());
        Assert.That((await s.Frodo.Connections.GetConnectionInfo(s.Sam.Identity)).Content?.Status,
            Is.Not.EqualTo(ConnectionStatus.Connected), $"arrange: Sam's answer ({call.StatusCode}) ended it at Frodo's");

        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);
        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0));
        Assert.That(await CircleExistsAsync(s, sams), Is.False);
    }

    [Test]
    public async Task AWithdrawalCutShortIsFinishedByItsRetry()
    {
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 3);

        await DisconnectAsync(s.Frodo, s.Sam);
        // Two shares a run, and the first run to withdraw fails once it has withdrawn them
        WithdrawDisconnectedSharesJob.BatchSize = 2;
        WithdrawDisconnectedSharesJob.FailAfterForTests = 2;
        ExpectErrorLogEvent("Withdrawing the shares of");
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId, maxRuns: 2);

        var cutShort = await PermissionsAsync(s, files);
        Assert.That(cutShort.Count(p => p == 0), Is.EqualTo(2), $"two withdrawn before the failure: {string.Join(", ", cutShort)}");
        Assert.That(await CircleExistsAsync(s, sams), Is.True, "the circle waits for its last share");
        Assert.That(await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Has.Count.EqualTo(1), "queued to retry");
        var withdrawnFirst = files.Where((_, i) => cutShort[i] == 0).ToList();
        var updatedFirst = new List<long>();
        foreach (var fileId in withdrawnFirst)
        {
            updatedFirst.Add((await s.HeaderAsync(fileId)).FileMetadata.Updated.milliseconds);
        }

        WithdrawDisconnectedSharesJob.FailAfterForTests = null;
        Assert.That(await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Is.EqualTo(1), "the retry finishes");

        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0), "every share withdrawn");
        Assert.That(await CircleExistsAsync(s, sams), Is.False);
        for (var i = 0; i < withdrawnFirst.Count; i++)
        {
            Assert.That((await s.HeaderAsync(withdrawnFirst[i])).FileMetadata.Updated.milliseconds, Is.EqualTo(updatedFirst[i]),
                "a share withdrawn before the failure isn't written again");
        }
    }

    [Test]
    public async Task AWithdrawalTakesABatchARun()
    {
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 3);

        await DisconnectAsync(s.Frodo, s.Sam);
        WithdrawDisconnectedSharesJob.BatchSize = 2;
        Assert.That(await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Is.EqualTo(3), "one decides, then 3 shares, 2 a run");

        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0));
        Assert.That(await CircleExistsAsync(s, sams), Is.False, "deleted once its last share is withdrawn");
    }

    [Test]
    public async Task AMemberBackOnceTheWithdrawalBeganHasAllTheirOldSharesWithdrawn()
    {
        // All or none of the shares from before the disconnect, and none of those since he is back
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 3);

        await DisconnectAsync(s.Frodo, s.Sam);
        WithdrawDisconnectedSharesJob.BatchSize = 2;
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId, maxRuns: 2);
        Assert.That((await PermissionsAsync(s, files)).Count(p => p == 0), Is.EqualTo(2), "arrange: the first batch");

        await ReconnectSamAsync(s, sams);
        await AppCircles.AddMemberAsync(s.App, s.CircleId, Identities.Sam);
        var since = await SharedWithAsync(s, sams, 1);
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);

        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0), "the last one too");
        Assert.That(await PermissionsAsync(s, since), Is.All.EqualTo(DrivePermission.Read), "shared since he is back");
        Assert.That(await CircleExistsAsync(s, sams), Is.True, "kept: he is in it");
    }

    [Test]
    public async Task ACircleTheJobIsDoneWithKeepsItsNewShares()
    {
        // Two circles of Sam's, a batch each: he is back in the first once its withdrawal began, and gets a new share
        // before the job finishes the second
        var s = await ArrangeAsync();
        var circles = new[] { await IndividualCircleAsync(s, Identities.Sam), await IndividualCircleAsync(s, Identities.Sam) };
        var files = new[] { await SharedWithAsync(s, circles[0], 2), await SharedWithAsync(s, circles[1], 2) };

        await DisconnectAsync(s.Frodo, s.Sam);
        WithdrawDisconnectedSharesJob.BatchSize = 2;
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId, maxRuns: 2);
        var first = (await PermissionsAsync(s, files[0])).All(p => p == 0) ? 0 : 1;
        Assert.That(await PermissionsAsync(s, files[first]), Is.All.EqualTo((DrivePermission)0), "arrange: one circle's batch");
        Assert.That(await PermissionsAsync(s, files[1 - first]), Is.All.EqualTo(DrivePermission.Read), "arrange: the other not begun");

        await ReconnectSamAsync(s, circles[first]);
        await AppCircles.AddMemberAsync(s.App, s.CircleId, Identities.Sam);
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId, maxRuns: 1);
        Assert.That(await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Has.Count.EqualTo(1), "arrange: a run left");

        var shared = (await SharedWithAsync(s, circles[first], 1)).Single();
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);

        Assert.That((await s.SharesAsync(shared)).Single().Permissions, Is.EqualTo(DrivePermission.Read), "shared since he is back");
        Assert.That(await CircleExistsAsync(s, circles[first]), Is.True, "he is in it");
        Assert.That(await PermissionsAsync(s, files[1 - first]), Is.All.EqualTo((DrivePermission)0), "the other finished");
        Assert.That(await CircleExistsAsync(s, circles[1 - first]), Is.False);
    }

    [Test]
    public async Task NoShareOutlivesItsCircle()
    {
        // Shared after the first disconnect, while Sam was back; he is gone again when the first one's job withdraws
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 1);

        await DisconnectAsync(s.Frodo, s.Sam);
        var firstJob = (await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId)).Single();
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId, maxRuns: 1);

        await ReconnectSamAsync(s, sams);
        await AppCircles.AddMemberAsync(s.App, s.CircleId, Identities.Sam);
        files.AddRange(await SharedWithAsync(s, sams, 1));
        await DisconnectAsync(s.Frodo, s.Sam);

        // The first job alone, as when it gets there first
        var secondJob = (await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId)).Single(id => id != firstJob);
        Assert.That(await Jobs.DeleteJobByIdAsync(secondJob), Is.True);
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);

        Assert.That(await CircleExistsAsync(s, sams), Is.False);
        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0), "none left live with a deleted circle");
    }

    [Test]
    public async Task ACircleAlreadyDeletedStillHasItsSharesWithdrawn()
    {
        // The owner's client deleted Sam's empty circle before the job ran
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 1);

        await DisconnectAsync(s.Frodo, s.Sam);
        await using (var scope = Host.GetTenantScope(s.Frodo.Identity.DomainName).BeginLifetimeScope())
        {
            await scope.Resolve<IdentityDatabase>().CircleCached.DeleteAsync(sams);
        }

        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);
        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0));
        Assert.That(await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Is.Empty, "done, not retrying");
    }

    [Test]
    public async Task AnArchivedDrivesSharesAreWithdrawnToo()
    {
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var files = await SharedWithAsync(s, sams, 1);
        await s.Frodo.Admin.SetArchiveFlag(s.Drive, archived: true);

        await DisconnectAsync(s.Frodo, s.Sam);
        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);

        await s.Frodo.Admin.SetArchiveFlag(s.Drive, archived: false);
        Assert.That(await PermissionsAsync(s, files), Is.All.EqualTo((DrivePermission)0), "not live again once unarchived");
        Assert.That(await CircleExistsAsync(s, sams), Is.False);
    }

    [Test]
    public async Task ACircleWithItsMemberBackKeepsItsShares()
    {
        // Sam reconnected and was added back before the job ran: his shares are live again, not the job's to withdraw
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var toSam = await s.UploadAsync(SecurityGroupType.Owner, [s.Share(Guid.Empty, DrivePermission.Read, circleId: sams)]);

        await DisconnectAsync(s.Frodo, s.Sam);
        await ReconnectSamAsync(s, sams);

        await RunJobsAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId);

        Assert.That((await s.SharesAsync(toSam)).Single().Permissions, Is.EqualTo(DrivePermission.Read), "his share stays");
        Assert.That(await CircleExistsAsync(s, sams), Is.True);
    }

    [Test]
    public async Task AnAnswerThatComesAfterABlockLeavesTheBlock()
    {
        // Frodo's query was under way when he blocked Sam; Sam's answer, that he doesn't take the connection, comes after
        var s = await ArrangeAsync();
        await IndividualCircleAsync(s, Identities.Sam);
        var block = await s.Frodo.Connections.BlockConnection(s.Sam.Identity);
        Assert.That(block.StatusCode, Is.EqualTo(HttpStatusCode.OK), block.Error?.Content);

        await using (var scope = Host.GetTenantScope(s.Frodo.Identity.DomainName).BeginLifetimeScope())
        {
            await scope.Resolve<CircleNetworkService>().RevokeConnectionAsync(s.Sam.Identity, await BuildOwnerContextAsync(scope, s.Frodo));
        }

        Assert.That((await s.Frodo.Connections.GetConnectionInfo(s.Sam.Identity)).Content?.Status, Is.EqualTo(ConnectionStatus.Blocked));
        Assert.That(await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Is.Empty, "nothing queued");
    }

    [Test]
    public async Task ABlockWithdrawsNothing()
    {
        // Kept on purpose, so an unblock restores it
        var s = await ArrangeAsync();
        var sams = await IndividualCircleAsync(s, Identities.Sam);
        var toSam = await s.UploadAsync(SecurityGroupType.Owner, [s.Share(Guid.Empty, DrivePermission.Read, circleId: sams)]);

        var block = await s.Frodo.Connections.BlockConnection(s.Sam.Identity);
        Assert.That(block.StatusCode, Is.EqualTo(HttpStatusCode.OK), block.Error?.Content);

        Assert.That(await JobsOfAsync(s.Frodo, WithdrawDisconnectedSharesJob.JobTypeId), Is.Empty, "nothing queued");
        Assert.That((await s.SharesAsync(toSam)).Single().Permissions, Is.EqualTo(DrivePermission.Read));
        Assert.That(await CircleExistsAsync(s, sams), Is.True);
    }

    /// <summary><paramref name="from"/> disconnects, telling <paramref name="to"/>, whose side the notification then ends.</summary>
    private static async Task DisconnectAsync(OwnerSession from, OwnerSession to)
    {
        var disconnect = await from.Connections.DisconnectFrom(to.Identity, notifyRemote: true);
        Assert.That(disconnect.StatusCode, Is.EqualTo(HttpStatusCode.OK), disconnect.Error?.Content);
        await from.Sync.DrainOutboxAsync();
        Assert.That((await to.Connections.GetConnectionInfo(from.Identity)).Content?.Status, Is.Not.EqualTo(ConnectionStatus.Connected),
            "both sides disconnected");
    }

    private static async Task<List<Guid>> SharedWithAsync(Arranged s, Guid circleId, int count)
    {
        var files = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            files.Add(await s.UploadAsync(SecurityGroupType.Owner, [s.Share(Guid.Empty, DrivePermission.Read, circleId: circleId)]));
        }

        return files;
    }

    /// <summary>Sam connects again, and the app adds him back to his individual circle.</summary>
    private static async Task ReconnectSamAsync(Arranged s, Guid sams)
    {
        await s.Frodo.Connections.SendConnectionRequest(s.Sam.Identity, []);
        await s.Sam.Connections.AcceptConnectionRequest(s.Frodo.Identity);
        await ReviewSamAsync(s);
        await AppCircles.AddMemberAsync(s.App, sams, Identities.Sam);
    }

    private static async Task<List<DrivePermission>> PermissionsAsync(Arranged s, List<Guid> files)
    {
        var permissions = new List<DrivePermission>();
        foreach (var fileId in files)
        {
            permissions.Add((await s.SharesAsync(fileId)).Single().Permissions);
        }

        return permissions;
    }

    private async Task<bool> CircleExistsAsync(Arranged s, Guid circleId)
    {
        await using var scope = Host.GetTenantScope(s.Frodo.Identity.DomainName).BeginLifetimeScope();
        return await scope.Resolve<IdentityDatabase>().CircleCached.GetAsync(circleId) != null;
    }
}
