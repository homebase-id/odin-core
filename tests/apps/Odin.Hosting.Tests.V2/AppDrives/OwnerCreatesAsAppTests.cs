#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Exceptions;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2.Drive.Write;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Base;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Configuration.VersionUpgrade.Version22tov23;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Test.Helpers;

namespace Odin.Hosting.Tests.V2.AppDrives;

/// <summary>
/// The owner console creating a drive for a registered app acts as the app: the drive is on the app's grant with every
/// permission, as when the app creates it itself (<see cref="AppCreatedDriveTests"/>).  A Feed channel made before that
/// gets Feed's grant from the v22 → v23 upgrade.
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
        var post = await UploadEncryptedAsync(feed, channel);
        var groupId = Guid.NewGuid();
        await UploadEncryptedAsync(feed, channel, groupId);

        var delete = await feed.Drives.Writer.SoftDeleteFile(channel.Alias, post);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.OK), delete.Error?.Content);
        Assert.That(delete.Content!.LocalFileDeleted, Is.True);

        var byGroup = await feed.Drives.Writer.DeleteFilesByGroupIdList(channel.Alias, new DeleteFilesByGroupIdBatchRequestV2
        {
            Requests = [new DeleteFileByGroupIdRequestV2 { GroupId = groupId }]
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
    public async Task ADriveForARevokedApp_IsTheOwnersAsBefore()
    {
        var owner = await LoginAsOwner();
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });
        await owner.Admin.RevokeApp(app.AppId);

        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "a revoked app's drive", allowAnonymousReads: false, appId: app.AppId,
            driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);

        Assert.That((await owner.Admin.GetRegisteredApp(app.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(drive), "a revoked app couldn't make the drive itself, so the owner doesn't act as it");
    }

    [Test]
    public async Task ADriveForAnAppWhoseKeyDoesntOpen_IsTheOwnersAsBefore()
    {
        var owner = await LoginAsOwner();
        var app = await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });

        // A key store key the master key doesn't open: a damaged row
        await using (var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope())
        {
            var registration = (await scope.Resolve<AppRegistrationService>().GetAppRegistrationForKeysAsync(app.AppId))!;
            registration.AppKeyStore.MasterKeyEncryptedKeyStoreKey =
                new SymmetricKeyEncryptedAes(ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray());
            await scope.Resolve<IdentityDatabase>().AppRegistrations.UpdateAsync(AppRegistrationService.ToRecord(registration));
        }

        ExpectErrorLogEvent($"App {app.AppId}");
        var drive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(drive, "an app's drive", allowAnonymousReads: false, appId: app.AppId,
            driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);

        Assert.That((await owner.Admin.GetRegisteredApp(app.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(drive), "the drive is made, as the owner's");
    }

    [Test]
    public async Task TheUpgrade_PutsAFeedChannelMadeBeforeOnFeedsGrant_AndNoOtherAppsDrive()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);

        // As the owner console made a channel before v23: the drive alone, with no grant for Feed
        var channel = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        await scope.Resolve<DriveManager>().CreateDriveAsync(new CreateDriveRequest
        {
            Name = "custom channel", TargetDrive = channel, Metadata = "", AllowAnonymousReads = true, AppId = FeedApp.AppId,
            DriveSlug = TestSlug.New(), DriveTypeSlug = FeedApp.ChannelDriveTypeSlug
        }, ctx);

        // Another app's drive it holds no grant on: made before it registered, which may be the owner's choice
        var appId = Guid.NewGuid();
        var othersDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(othersDrive, "an app's drive", allowAnonymousReads: false, appId: appId,
            driveSlug: TestSlug.New(), driveTypeSlug: TestSlug.DriveType);
        await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() },
            knownAppId: appId);

        var migration = scope.Resolve<V22ToV23VersionMigrationService>();
        Assert.ThrowsAsync<OdinSystemException>(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "validation must not pass while Feed holds no grant on one of its channels");

        await migration.GrantFeedItsChannelsAsync(ctx, CancellationToken.None);
        await migration.GrantFeedItsChannelsAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));

        var feedGrants = (await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants;
        Assert.That(feedGrants.Where(g => g.PermissionedDrive.Drive == channel).Select(g => g.PermissionedDrive.Permission),
            Is.EqualTo(new[] { DrivePermission.All }), "Feed's grant on the channel, once");
        Assert.That((await owner.Admin.GetRegisteredApp(appId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(othersDrive), "another app's drive stays as the owner left it");

        // The key copy on the new grant opens the drive
        await UploadEncryptedAsync(await AppSession.ForRegisteredAppAsync(owner, FeedApp.AppId), channel);
    }

    [Test]
    public async Task TheUpgrade_LeavesAChannelWhoseKeyDoesntOpen_AndDoesntStopOnIt()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var channel = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        await scope.Resolve<DriveManager>().CreateDriveAsync(new CreateDriveRequest
        {
            Name = "custom channel", TargetDrive = channel, Metadata = "", AllowAnonymousReads = true, AppId = FeedApp.AppId,
            DriveSlug = TestSlug.New(), DriveTypeSlug = FeedApp.ChannelDriveTypeSlug
        }, ctx);

        // A master-key copy the master key doesn't open: a damaged row
        var db = scope.Resolve<IdentityDatabase>();
        var record = await db.DrivesCached.GetAsync(channel.Alias);
        record!.MasterKeyEncryptedStorageKeyJson = OdinSystemSerializer.Serialize(
            new SymmetricKeyEncryptedAes(ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray()));
        await db.DrivesCached.UpsertAsync(record);
        ExpectErrorLogEvent("Feed channel drive", count: 2); // the grant and the validation each meet it

        var migration = scope.Resolve<V22ToV23VersionMigrationService>();
        await migration.GrantFeedItsChannelsAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None),
            "one damaged channel mustn't hold back the steps after this one");
        Assert.That((await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(channel));
    }

    [Test]
    public async Task TheUpgrade_GrantsARevokedFeedNothing()
    {
        var owner = await LoginAsOwner();
        var (scope, ctx) = await MigrationContextAsync(owner);
        var channel = TargetDrive.NewTargetDrive(SystemDriveConstants.ChannelDriveType);
        await scope.Resolve<DriveManager>().CreateDriveAsync(new CreateDriveRequest
        {
            Name = "custom channel", TargetDrive = channel, Metadata = "", AllowAnonymousReads = true, AppId = FeedApp.AppId,
            DriveSlug = TestSlug.New(), DriveTypeSlug = FeedApp.ChannelDriveTypeSlug
        }, ctx);
        await scope.Resolve<AppRegistrationService>().MarkRevokedAsync(FeedApp.AppId);

        var migration = scope.Resolve<V22ToV23VersionMigrationService>();
        await migration.GrantFeedItsChannelsAsync(ctx, CancellationToken.None);
        Assert.DoesNotThrowAsync(() => migration.ValidateUpgradeAsync(ctx, CancellationToken.None));
        Assert.That((await owner.Admin.GetRegisteredApp(FeedApp.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive),
            Does.Not.Contain(channel), "lifting the revocation mustn't hand Feed a channel it never had while live");
    }

    private static async Task<Guid> UploadEncryptedAsync(IV2Caller caller, TargetDrive drive, Guid? groupId = null)
    {
        var metadata = SampleMetadataData.Create(fileType: FileType, acl: AccessControlList.Connected);
        metadata.AppData.Content = "a post";
        metadata.AppData.GroupId = groupId;
        return (await AppFileUploads.UploadEncryptedAsync(caller, drive, metadata, payloadData: null)).UploadResult.File.FileId;
    }
}
