#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core.Exceptions;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Configuration.VersionUpgrade.Version22tov23;
using Odin.Services.Drives;
using Odin.Services.Membership.Circles;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Test.Helpers;

namespace Odin.Hosting.Tests.V2.AppDrives;

/// <summary>
/// The owner console creating a drive for a registered app acts as the app: the drive is on the app's grant with every
/// permission, as when the app creates it itself (<see cref="AppCreatedDriveTests"/>).  A drive made before that gets the
/// grant from the v22 → v23 upgrade.
/// </summary>
[TestFixture]
public class OwnerCreatesAsAppTests : V2Fixture
{
    private const int FileType = 3302;

    [Test]
    public async Task AFeedChannelTheOwnerMakes_FeedsOwnTokenPostsAndDeletesThere()
    {
        var owner = await LoginAsOwner();
        var channel = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        await owner.Admin.CreateDrive(channel, "custom channel", allowAnonymousReads: true, appId: FeedApp.AppId,
            driveSlug: TestSlug.New(), driveTypeSlug: FeedApp.ChannelDriveTypeSlug);

        var grant = (await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants
            .SingleOrDefault(g => g.PermissionedDrive.Drive == channel);
        Assert.That(grant?.PermissionedDrive.Permission, Is.EqualTo(DrivePermission.All), "Feed's grant on its new channel");

        // Encrypted, so the key copy on Feed's grant opens the drive
        var feed = await AppSession.ForRegisteredAppAsync(owner, FeedApp.AppId);
        var post = await UploadEncryptedAsync(feed, channel, groupId: null);
        var grouped = await UploadEncryptedAsync(feed, channel, groupId: Guid.NewGuid());

        var delete = await feed.Drives.Writer.SoftDeleteFile(channel.Alias, post.FileId);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        Assert.That(delete.Content!.LocalFileDeleted, Is.True);

        var byGroup = await feed.Drives.Writer.DeleteFilesByGroupIdList(channel.Alias, new DeleteFilesByGroupIdBatchRequestV2
        {
            Requests = [new DeleteFileByGroupIdRequestV2 { GroupId = grouped.GroupId!.Value }]
        });
        Assert.That(byGroup.StatusCode, Is.EqualTo(HttpStatusCode.OK), byGroup.Error?.Content);
        Assert.That(byGroup.Content!.Results.Single().DeleteFileResults.Select(r => r.LocalFileDeleted), Is.EqualTo(new[] { true }));

        // The owner's copy of the key is made at once, not at the next session, and the Feed circle's Read with it
        var row = await DriveRowAsync(owner, channel);
        Assert.That(row.MasterKeyEncryptedStorageKeyJson, Is.Not.Null, "the owner's copy of the drive's key");
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var feedCircle = await scope.Resolve<CircleDefinitionService>().GetCircleAsync(FeedApp.FeedCircleId);
        Assert.That(feedCircle!.DriveGrants.Where(g => g.PermissionedDrive.Drive == channel).Select(g => g.PermissionedDrive.Permission),
            Is.EqualTo(new[] { DrivePermission.Read }), "the Feed circle's Read on the channel");
    }

    [Test]
    public async Task ADriveForAnAppNotRegisteredYet_IsTheOwnersAsBefore_AndItsRegistrationGrantsWhatItAsks()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "an app's drive", allowAnonymousReads: false, appId: appId,
            driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);

        await AppSession.SetupAsync(owner, drive, DrivePermission.Read, knownAppId: appId);

        var grants = (await owner.Admin.GetRegisteredApp(appId)).Grant.DriveGrants.Where(g => g.PermissionedDrive.Drive == drive);
        Assert.That(grants.Select(g => g.PermissionedDrive.Permission), Is.EqualTo(new[] { DrivePermission.Read }));
    }

    [Test]
    public async Task TheUpgrade_PutsAnAppsOwnDriveOnItsGrant_AndLeavesOneItHoldsAGrantOn()
    {
        var owner = await LoginAsOwner();
        var appId = Guid.NewGuid();
        var ungranted = TargetDrive.NewTargetDrive();
        var readOnly = TargetDrive.NewTargetDrive();
        foreach (var drive in new[] { ungranted, readOnly })
        {
            await owner.Admin.CreateDrive(drive, "an app's drive", allowAnonymousReads: false, appId: appId,
                driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);
        }

        // Made before the app registered, as a drive the owner console made for an app before v23 is: the app owns
        // both, and its registration grants only Read on one
        var app = await AppSession.SetupAsync(owner, readOnly, DrivePermission.Read, knownAppId: appId);

        var (scope, ctx) = await MigrationContextAsync(owner);
        var migration = scope.Resolve<V22ToV23VersionMigrationService>();
        Assert.ThrowsAsync<OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "validation must not pass while an app owns a drive it holds no grant on");

        await migration.GrantAppsTheirOwnDrivesAsync(ctx, CancellationToken.None);
        await migration.GrantAppsTheirOwnDrivesAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        var grants = (await owner.Admin.GetRegisteredApp(appId)).Grant.DriveGrants;
        Assert.That(grants.Where(g => g.PermissionedDrive.Drive == ungranted).Select(g => g.PermissionedDrive.Permission),
            Is.EqualTo(new[] { DrivePermission.All }), "the drive it held no grant on, once");
        Assert.That(grants.Where(g => g.PermissionedDrive.Drive == readOnly).Select(g => g.PermissionedDrive.Permission),
            Is.EqualTo(new[] { DrivePermission.Read }), "the drive its registration grants stays as granted");

        // The key copy on the new grant opens the drive
        await UploadEncryptedAsync(app, ungranted, groupId: null);
    }

    private static async Task<(Guid FileId, Guid? GroupId)> UploadEncryptedAsync(IV2Caller caller, TargetDrive drive, Guid? groupId)
    {
        var metadata = SampleMetadataData.Create(fileType: FileType, acl: AccessControlList.Connected);
        metadata.AppData.Content = "a post";
        metadata.AppData.GroupId = groupId;
        var (upload, _, _, _) = await caller.Drives.Writer.CreateEncryptedFile(drive.Alias, metadata, new TransitOptions(),
            keyHeader: KeyHeader.NewRandom16());
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return (upload.Content!.FileId, groupId);
    }

    private async Task<DrivesRecord> DriveRowAsync(OwnerSession owner, TargetDrive drive)
    {
        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var row = await scope.Resolve<TableDrivesCached>().GetDriveDirectAsync(drive.Alias);
        Assert.That(row, Is.Not.Null, $"no row for drive {drive}");
        return row!;
    }
}
