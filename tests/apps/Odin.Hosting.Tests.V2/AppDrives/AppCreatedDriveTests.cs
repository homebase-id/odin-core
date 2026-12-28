#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Hosting.Controllers.ClientToken.Shared.Drive;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using Odin.Hosting.Tests._Universal.DriveTests;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Hosting.UnifiedV2.Drive;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Services.JobManagement;
using Odin.Services.Peer.Encryption;
using Odin.Services.Peer.Outgoing.Drive;
using Odin.Test.Helpers;
using Refit;
using Odin.Services.Apps.Platform;

namespace Odin.Hosting.Tests.V2.AppDrives;

/// <summary>The app-facing drive management route (#2248).</summary>
public interface IRefitAppDriveManagement
{
    private const string Root = UnifiedApiRouteConstants.AppDriveManagement;

    [Post(Root + "/create")]
    Task<ApiResponse<ClientDriveData>> CreateDrive([Body] CreateDriveRequest request);

    [Post(Root + "/conversion-request")]
    Task<ApiResponse<DriveConversionRequestResponse>> RequestConversion([Body] DriveConversionRequest request);

    [Post(Root + "/update-metadata")]
    Task<ApiResponse<HttpContent>> UpdateMetadata([Body] UpdateDriveDefinitionRequest request);

    [Post(Root + "/update-attributes")]
    Task<ApiResponse<HttpContent>> UpdateAttributes([Body] UpdateDriveDefinitionRequest request);

    [Post(Root + "/set-drive-read-mode")]
    Task<ApiResponse<HttpContent>> SetDriveReadMode([Body] UpdateDriveReadModeRequest request);

    [Post(Root + "/set-allow-subscriptions")]
    Task<ApiResponse<HttpContent>> SetAllowSubscriptions([Body] UpdateDriveAllowSubscriptionsRequest request);

    [Post(Root + "/drop-grants")]
    Task<ApiResponse<HttpContent>> DropGrants([Body] DropDriveGrantsRequest request);

    [Post(Root + "/restore-grants")]
    Task<ApiResponse<RestoreDriveGrantsResult>> RestoreGrants();

    [Post(Root + "/set-allow-cdn")]
    Task<ApiResponse<HttpContent>> SetAllowCdn([Body] UpdateDriveAllowCdnRequest request);

    [Post(Root + "/set-block-enumeration")]
    Task<ApiResponse<HttpContent>> SetBlockEnumeration([Body] UpdateDriveBlockEnumerationRequest request);

    [Post(Root + "/set-require-payload-hashes")]
    Task<ApiResponse<HttpContent>> SetRequirePayloadHashes([Body] UpdateDriveRequirePayloadHashesRequest request);

    [Post(Root + "/set-archive-drive")]
    Task<ApiResponse<HttpContent>> SetArchiveDriveFlag([Body] UpdateDriveArchiveFlag request);

    [Post(Root + "/empty")]
    Task<ApiResponse<HttpContent>> EmptyDrive([Body] TargetDriveRequest request);

    [Post(Root + "/delete")]
    Task<ApiResponse<HttpContent>> DeleteDrive([Body] TargetDriveRequest request);

    /// <summary>The owner console's route, which an app must not reach.</summary>
    [Post(UnifiedApiRouteConstants.DriveManagement + "/reassign-owner")]
    Task<ApiResponse<HttpContent>> ReassignDriveOwningApp([Body] SetDriveOwningAppRequest request);
}

/// <summary>
/// An app creates a drive after install and manages the drives it owns, with no owner console (#2248).  The drive's key is
/// locked with the app's key until the owner's next session makes the master-key copy from the app's grant.
/// </summary>
[TestFixture]
public class AppCreatedDriveTests : V2Fixture
{
    /// <summary>
    /// The identities stand for ones made before the Chat drive was created Private (#2418): each keeps the Server Share
    /// Chat drive setup made, with the Chat circle and the Chat app's registration.
    /// </summary>
    protected override bool IdentitiesHaveAnOlderIdentitysChatDrive => true;

    private const int FileType = 3301;

    /// <summary>
    /// Jobs live in the system database, which the per-test reset leaves alone: the purge an empty or delete queues
    /// would otherwise turn up in another fixture.
    /// </summary>
    [TearDown]
    public async Task ClearJobs()
    {
        var registryId = Host.GetTenantScope(PrimaryIdentity).Resolve<TenantContext>().DotYouRegistryId;
        await Host.Server.Services.GetRequiredService<IJobManager>().DeleteJobsByIdentityIdAsync(registryId);
    }

    [Test]
    public async Task AnAppGivesUpItsGrantOnADriveItDoesntOwn_NotOnItsOwn()
    {
        var owner = await LoginAsOwner();
        var others = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(others, "another's drive", allowAnonymousReads: false);
        // With a transit key, so its grant holds the transient drive its peer sends go through
        var app = await AppSession.SetupAsync(owner, others, DrivePermission.ReadWrite, [PermissionKeys.UseTransitWrite]);
        var api = app.RefitFor<IRefitAppDriveManagement>();
        var own = TargetDrive.NewTargetDrive();
        var create = await api.CreateDrive(Request(own, TestSlug.New()));
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), create.Error?.Content);
        async Task<List<Guid>> GrantedAsync() =>
            (await owner.Admin.GetRegisteredApp(app.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive.Alias.Value).ToList();
        Assert.That(await GrantedAsync(), Does.Contain(others.Alias.Value), "arrange");
        var fileId = await UploadEncryptedAsync(app, others, "on another's drive");

        var drop = await api.DropGrants(new DropDriveGrantsRequest { DriveIds = [others.Alias.Value] });
        Assert.That(drop.StatusCode, Is.EqualTo(HttpStatusCode.OK), drop.Error?.Content);
        Assert.That(await GrantedAsync(), Does.Not.Contain(others.Alias.Value), "the grant is still there");
        Assert.That(await GrantedAsync(), Does.Contain(own.Alias.Value), "its own drive went too");
        var read = await app.Drives.Reader.GetFileHeaderAsync(others.Alias, fileId);
        Assert.That(read.IsSuccessStatusCode, Is.False, "the app's own token still reads the drive it gave up");

        var again = await api.DropGrants(new DropDriveGrantsRequest { DriveIds = [others.Alias.Value] });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a grant already gone is skipped");

        // Its own drive and the transient drive are skipped, not refused: the rest of a list still goes
        var ownDrop = await api.DropGrants(new DropDriveGrantsRequest
            { DriveIds = [own.Alias.Value, SystemDriveConstants.TransientTempDrive.Alias.Value] });
        Assert.That(ownDrop.StatusCode, Is.EqualTo(HttpStatusCode.OK), ownDrop.Error?.Content);
        Assert.That(await GrantedAsync(), Does.Contain(own.Alias.Value), "dropped the app's own drive");
        Assert.That(await GrantedAsync(), Does.Contain(SystemDriveConstants.TransientTempDrive.Alias.Value), "dropped the transient drive");

        var byOwner = await owner.RefitFor<IRefitAppDriveManagement>().DropGrants(new DropDriveGrantsRequest { DriveIds = [own.Alias.Value] });
        Assert.That(byOwner.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "the owner's token is no app");
    }

    /// <summary>A drive one of the app's own circles grants keeps the app's grant, so the app can still change that circle.</summary>
    [Test]
    public async Task AnAppKeepsItsGrantOnADriveItsOwnCircleGrants()
    {
        var owner = await LoginAsOwner();
        var (app, _, drive) = await AppCircles.AppWithItsOwnCircleAsync(owner);

        var drop = await app.RefitFor<IRefitAppDriveManagement>().DropGrants(new DropDriveGrantsRequest { DriveIds = [drive.Alias.Value] });
        Assert.That(drop.StatusCode, Is.EqualTo(HttpStatusCode.OK), drop.Error?.Content);
        Assert.That((await owner.Admin.GetRegisteredApp(app.AppId)).Grant.DriveGrants.Select(g => g.PermissionedDrive.Drive.Alias.Value),
            Does.Contain(drive.Alias.Value), "dropped a drive its own circle grants");
    }

    [Test]
    public async Task AnAppCreatesADriveAndUsesItAndTheOwnersNextSessionMakesTheMasterKeyCopy()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);

        var drive = TargetDrive.NewTargetDrive();
        var slug = TestSlug.New();
        var create = await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(drive, slug));
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), create.Error?.Content);
        Assert.That(create.Content!.AppId, Is.EqualTo(app.AppId), "the drive is the app's");
        Assert.That(create.Content.DriveSlug, Is.EqualTo(slug));

        // No owner request has run since: the key is only on the app's grant
        Assert.That((await DriveRowAsync(owner, drive)).MasterKeyEncryptedStorageKeyJson, Is.Null,
            "the app made a master-key copy it has no key for");

        // The app writes and reads an encrypted file: the server opens the drive's key from the app's grant
        const string content = "the app's own secret";
        var fileId = await UploadEncryptedAsync(app, drive, content);
        Assert.That(await ReadContentAsync(app, drive, fileId), Is.EqualTo(content));

        // The owner's next request makes the master-key copy, and the owner reads the file through it
        var ownerView = await owner.Admin.GetDrive(drive);
        Assert.That(ownerView.AppId, Is.EqualTo(app.AppId));
        Assert.That((await DriveRowAsync(owner, drive)).MasterKeyEncryptedStorageKeyJson, Is.Not.Null,
            "the owner's session made no master-key copy");
        Assert.That(await ReadContentAsync(owner, drive, fileId), Is.EqualTo(content));

        // A master-key path: re-minting the app's grant takes the drive's key from the master-key copy
        await owner.RefitFor<IRefitOwnerAppRegistration>().UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = app.AppId,
            PermissionSet = new PermissionSet(),
            Drives = [new DriveGrantRequest { PermissionedDrive = new PermissionedDrive { Drive = drive, Permission = DrivePermission.ReadWrite } }]
        });
        Assert.That(await ReadContentAsync(app, drive, fileId), Is.EqualTo(content), "the re-minted grant doesn't open the drive");

        // The owner may take the grant away, as on any drive; the drive's key is not on the grant alone
        await owner.RefitFor<IRefitOwnerAppRegistration>().UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = app.AppId,
            PermissionSet = new PermissionSet(),
            Drives = []
        });
        var refused = await app.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId);
        Assert.That(refused.IsSuccessStatusCode, Is.False, "the app reads a drive it is no longer granted");
        Assert.That(await ReadContentAsync(owner, drive, fileId), Is.EqualTo(content));
    }

    [Test]
    public async Task TheCatchUpMakesTheCopyFromTheDrivesAppCopyEvenAfterTheGrantIsGone()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        // Built first: building an owner context runs the catch-up itself
        var (scope, context) = await MigrationContextAsync(owner);

        var drive = TargetDrive.NewTargetDrive();
        Assert.That((await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(drive, TestSlug.New()))).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await DriveRowAsync(owner, drive)).MasterKeyEncryptedStorageKeyJson, Is.Null, "arrange: the copy is there already");
        const string content = "made before the owner's copy";
        var fileId = await UploadEncryptedAsync(app, drive, content);

        // Straight through the services, as uninstall runs the catch-up before the app's key goes.  The owner takes the
        // app's grant away first: the drive keeps its own copy of the key, so the catch-up still finds it.
        await using (var child = scope.BeginLifetimeScope())
        {
            await child.Resolve<AppRegistrationService>().UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
            {
                AppId = app.AppId,
                PermissionSet = new PermissionSet(),
                Drives = []
            }, context);

            Assert.That(await child.Resolve<AppDriveService>().EnsureOwnerKeyCopiesAsync(context), Is.EqualTo(1));
            Assert.That(await child.Resolve<AppDriveService>().EnsureOwnerKeyCopiesAsync(context), Is.EqualTo(0),
                "a second run made the copy again");
        }

        Assert.That((await DriveRowAsync(owner, drive)).MasterKeyEncryptedStorageKeyJson, Is.Not.Null);
        Assert.That(await ReadContentAsync(owner, drive, fileId), Is.EqualTo(content));
    }

    [Test]
    public async Task UninstallingTheAppAfterItCreatedADriveRemovesBoth()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        var drive = TargetDrive.NewTargetDrive();
        Assert.That((await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(drive, TestSlug.New()))).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));

        var uninstall = await owner.RefitFor<IRefitOwnerAppRegistration>().Uninstall(new UninstallAppRequest
        {
            AppId = app.AppId,
            DeleteOwnedCirclesAndDrives = true
        });
        Assert.That(uninstall.StatusCode, Is.EqualTo(HttpStatusCode.OK), uninstall.Error?.Content);
        Assert.That((await owner.Admin.GetDrives()).Any(d => d.TargetDriveInfo == drive), Is.False, "the app's drive outlived it");
    }

    [Test]
    public async Task AnAppMayChooseTheSettingsTheOwnerConsoleMayAtCreation()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        var drive = TargetDrive.NewTargetDrive();
        var request = Request(drive, TestSlug.New());
        request.AllowAnonymousReads = true;
        request.AllowSubscriptions = true;
        request.AllowCdn = true;

        var create = await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(request);
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.OK), create.Error?.Content);

        var stored = await owner.Admin.GetDrive(drive);
        Assert.That((stored.AllowAnonymousReads, stored.AllowSubscriptions, stored.AllowCdn), Is.EqualTo((true, true, true)));

        // The owner console's rules hold: owner-only and anonymous together are refused
        var conflicting = Request(TargetDrive.NewTargetDrive(), TestSlug.New());
        conflicting.OwnerOnly = true;
        conflicting.AllowAnonymousReads = true;
        Assert.That((await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(conflicting)).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task CreationIsRefusedForAnotherAppATakenSlugZeroKnowledgeAndTheOwnerConsole()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        var other = await BareAppAsync(owner);
        var appDrives = app.RefitFor<IRefitAppDriveManagement>();

        // For another app
        var forOther = Request(TargetDrive.NewTargetDrive(), TestSlug.New());
        forOther.AppId = other.AppId;
        Assert.That((await appDrives.CreateDrive(forOther)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        // A slug the app already holds; another app's is free to take
        var slug = TestSlug.New();
        Assert.That((await appDrives.CreateDrive(Request(TargetDrive.NewTargetDrive(), slug))).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await appDrives.CreateDrive(Request(TargetDrive.NewTargetDrive(), slug))).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await other.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(TargetDrive.NewTargetDrive(), slug))).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));

        // Zero knowledge, whose only copy the owner's browser makes
        var zeroKnowledge = Request(TargetDrive.NewTargetDrive(), TestSlug.New());
        zeroKnowledge.SharingModel = DriveSharingModel.Private;
        Assert.That((await appDrives.CreateDrive(zeroKnowledge)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // A system drive the owner's browser hasn't made yet (a new identity's Vault)
        var vault = Request(VaultApp.VaultDrive, TestSlug.New());
        Assert.That((await appDrives.CreateDrive(vault)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        // A well-known app's drive, before that app is installed
        var community = Request(CommunityApp.CommunityDrive, TestSlug.New());
        Assert.That((await appDrives.CreateDrive(community)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        // The owner console has its own route
        Assert.That((await owner.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(TargetDrive.NewTargetDrive(), TestSlug.New()))).StatusCode,
            Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task AnAppChangesEverySettingOfADriveItOwnsThenEmptiesAndDeletesIt()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        var drives = app.RefitFor<IRefitAppDriveManagement>();
        var drive = TargetDrive.NewTargetDrive();
        var slug = TestSlug.New();
        Assert.That((await drives.CreateDrive(Request(drive, slug))).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        AssertOk(await drives.UpdateMetadata(new UpdateDriveDefinitionRequest { TargetDrive = drive, Metadata = "new metadata" }));
        AssertOk(await drives.UpdateAttributes(new UpdateDriveDefinitionRequest
            { TargetDrive = drive, Attributes = new Dictionary<string, string> { { "colour", "green" } } }));
        AssertOk(await drives.SetDriveReadMode(new UpdateDriveReadModeRequest { TargetDrive = drive, AllowAnonymousReads = true }));
        AssertOk(await drives.SetAllowSubscriptions(new UpdateDriveAllowSubscriptionsRequest { TargetDrive = drive, AllowSubscriptions = true }));
        AssertOk(await drives.SetAllowCdn(new UpdateDriveAllowCdnRequest { TargetDrive = drive, AllowCdn = true }));
        AssertOk(await drives.SetRequirePayloadHashes(new UpdateDriveRequirePayloadHashesRequest { TargetDrive = drive, RequirePayloadHashes = true }));
        AssertOk(await drives.SetAllowSubscriptions(new UpdateDriveAllowSubscriptionsRequest { TargetDrive = drive, AllowSubscriptions = false }));
        AssertOk(await drives.SetBlockEnumeration(new UpdateDriveBlockEnumerationRequest { TargetDrive = drive, BlockEnumeration = true }));

        var stored = await owner.Admin.GetDrive(drive);
        Assert.That(stored.Metadata, Is.EqualTo("new metadata"));
        Assert.That((stored.AllowAnonymousReads, stored.AllowCdn, stored.RequirePayloadHashes, stored.BlockEnumeration, stored.AllowSubscriptions),
            Is.EqualTo((true, true, true, true, false)));
        Assert.That((await owner.Admin.GetAppDrive(app.AppId, slug.ToString())).Attributes["colour"], Is.EqualTo("green"));

        // Archived first, as for the owner console
        Assert.That((await drives.EmptyDrive(new TargetDriveRequest { TargetDrive = drive })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertOk(await drives.SetArchiveDriveFlag(new UpdateDriveArchiveFlag { TargetDrive = drive, Archived = true }));
        Assert.That((await owner.Admin.GetDrive(drive)).IsArchived, Is.True);

        Assert.That((await drives.EmptyDrive(new TargetDriveRequest { TargetDrive = drive })).StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That((await drives.DeleteDrive(new TargetDriveRequest { TargetDrive = drive })).StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That((await owner.Admin.GetDrives()).Any(d => d.TargetDriveInfo == drive), Is.False, "the drive is still there");
    }

    [Test]
    public async Task AnAppCannotChangeAnotherAppsDriveAnOwnerDriveOrASystemDriveNorMoveADrive()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        var other = await BareAppAsync(owner);
        var drives = app.RefitFor<IRefitAppDriveManagement>();

        var othersDrive = TargetDrive.NewTargetDrive();
        Assert.That((await other.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(othersDrive, TestSlug.New()))).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        var ownerDrive = TargetDrive.NewTargetDrive();
        await owner.Admin.CreateDrive(ownerDrive, "the owner's", allowAnonymousReads: false);

        foreach (var drive in new[] { othersDrive, ownerDrive })
        {
            Assert.That((await drives.UpdateMetadata(new UpdateDriveDefinitionRequest { TargetDrive = drive, Metadata = "x" })).StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden), $"metadata of {drive}");
            Assert.That((await drives.SetDriveReadMode(new UpdateDriveReadModeRequest { TargetDrive = drive, AllowAnonymousReads = true })).StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden), $"read mode of {drive}");
            Assert.That((await drives.SetArchiveDriveFlag(new UpdateDriveArchiveFlag { TargetDrive = drive, Archived = true })).StatusCode,
                Is.EqualTo(HttpStatusCode.Forbidden), $"archiving {drive}");
        }

        // The owner archives its drive, and the app still can't delete it
        await owner.Admin.SetArchiveFlag(ownerDrive, true);
        Assert.That((await drives.DeleteDrive(new TargetDriveRequest { TargetDrive = ownerDrive })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await owner.Admin.GetDrives()).Any(d => d.TargetDriveInfo == ownerDrive), Is.True);

        // A system drive, though the Chat app owns the Chat drive
        var chat = await AppSession.ForRegisteredAppAsync(owner, ChatApp.AppId);
        Assert.That((await chat.RefitFor<IRefitAppDriveManagement>().UpdateMetadata(
                new UpdateDriveDefinitionRequest { TargetDrive = ChatApp.ChatDrive, Metadata = "x" })).StatusCode,
            Is.EqualTo(HttpStatusCode.Forbidden));

        // Moving a drive to another app stays the owner console's
        var ownDrive = TargetDrive.NewTargetDrive();
        Assert.That((await drives.CreateDrive(Request(ownDrive, TestSlug.New()))).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var move = await drives.ReassignDriveOwningApp(new SetDriveOwningAppRequest
        {
            TargetDrive = ownDrive, AppId = other.AppId, DriveSlug = TestSlug.New(), DriveTypeSlug = TestSlug.DriveType
        });
        Assert.That(move.IsSuccessStatusCode, Is.False, "an app moved its drive to another app");
        Assert.That((await owner.Admin.GetDrive(ownDrive)).AppId, Is.EqualTo(app.AppId));
    }

    /// <summary>
    /// Only the drive's own app gets a ticket; the owner's browser converts an app's drive only with one, for that drive
    /// and model, and the ticket is used up.  The server keeps no copy of the converted drive's key: not the master-key
    /// copy, and not the one locked with the app's key store key that the drive was created with (#2248).
    /// </summary>
    [Test]
    public async Task AnAppAsksToConvertOnlyItsOwnDriveAndTheTicketHoldsForThatDriveAndModelOnly()
    {
        var (owner, zkMasterKey) = await ZeroKnowledgeFrodoAsync();
        var app = await BareAppAsync(owner);
        var other = await BareAppAsync(owner);
        var drive = TargetDrive.NewTargetDrive();
        var othersDrive = TargetDrive.NewTargetDrive();
        await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(drive, TestSlug.New()));
        await other.RefitFor<IRefitAppDriveManagement>().CreateDrive(Request(othersDrive, TestSlug.New()));

        // Just made, before any owner session: the app may ask, as the ticket's link is what brings the owner
        var ticket = await TicketAsync(app, drive, DriveSharingModel.Private);
        await owner.Admin.GetDrive(drive);
        Assert.That((await DriveRowAsync(owner, drive)).MasterKeyEncryptedStorageKeyJson, Is.Not.Null,
            "the owner's session made the master-key copy, which the conversion needs");
        var client = ZeroKnowledge.ZkOwnerSteps.Client(owner);

        var refused = await app.RefitFor<IRefitAppDriveManagement>().RequestConversion(
            new DriveConversionRequest { DriveId = othersDrive.Alias.Value, SharingModel = DriveSharingModel.Private });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "another app's drive");
        var missing = await app.RefitFor<IRefitAppDriveManagement>().RequestConversion(
            new DriveConversionRequest { DriveId = Guid.NewGuid(), SharingModel = DriveSharingModel.Private });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a drive that doesn't exist is answered as another's");

        var withoutTicket = await client.GetDriveKeyForConversion(drive.Alias.Value);
        Assert.That(withoutTicket.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "an app's drive without its app's ticket");

        var forAnother = await client.GetDriveKeyForConversion(othersDrive.Alias.Value, ticket);
        Assert.That(forAnother.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the ticket names another drive");

        // One ticket a drive: asking again replaces the first
        var first = ticket;
        ticket = await TicketAsync(app, drive, DriveSharingModel.Private);
        Assert.That((await client.GetDriveKeyForConversion(drive.Alias.Value, first)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
            "a newer ticket replaced it");

        var (asSelectiveShare, _) = await ZeroKnowledge.ZkAppSteps.MakeConversionAsync(owner, zkMasterKey,
            driveId: drive.Alias.Value, sharingModel: DriveSharingModel.SelectiveShare, ticket: ticket);
        Assert.That((await client.ConvertDrive(asSelectiveShare)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
            "the ticket asks for Private");

        await ZeroKnowledge.ZkAppSteps.ConvertDriveAsync(owner, zkMasterKey, drive.Alias.Value, DriveSharingModel.Private, ticket);
        Assert.That((await client.GetDriveKeyForConversion(drive.Alias.Value, ticket)).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest), "converted");
        await using (var tenant = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope())
        {
            var kept = await tenant.Resolve<ITenantLevel2Cache<ZkDriveConversionService>>().TryGetAsync<DriveConversionTicket>(drive.Alias.Value.ToString());
            Assert.That(kept.HasValue, Is.False, "the conversion removed its ticket");
        }

        await using var scope = Host.GetTenantScope(owner.Identity.DomainName).BeginLifetimeScope();
        var converted = (await scope.Resolve<IDriveManager>().GetDriveAsync(drive.Alias))!;
        Assert.That((converted.IsZeroKnowledge, converted.MasterKeyEncryptedStorageKey, converted.AppKeyEncryptedStorageKey),
            Is.EqualTo((true, (object?)null, (object?)null)), "a converted drive the server could still open");
    }

    /// <summary>A ticket is refused for a model the drive can't take: no owner-only drive becomes Private Share.</summary>
    [Test]
    public async Task AnAppIsRefusedATicketForAModelItsDriveCantTake()
    {
        var owner = await LoginAsOwner();
        var app = await BareAppAsync(owner);
        var drive = TargetDrive.NewTargetDrive();
        var request = Request(drive, TestSlug.New());
        request.OwnerOnly = true;
        Assert.That((await app.RefitFor<IRefitAppDriveManagement>().CreateDrive(request)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var refused = await app.RefitFor<IRefitAppDriveManagement>().RequestConversion(
            new DriveConversionRequest { DriveId = drive.Alias.Value, SharingModel = DriveSharingModel.SelectiveShare });
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), refused.Error?.Content);
        Assert.That((await app.RefitFor<IRefitAppDriveManagement>().RequestConversion(
            new DriveConversionRequest { DriveId = drive.Alias.Value, SharingModel = DriveSharingModel.Private })).StatusCode,
            Is.EqualTo(HttpStatusCode.OK), "Private fits an owner-only drive");
    }

    private static async Task<Guid> TicketAsync(AppSession app, TargetDrive drive, DriveSharingModel model)
    {
        var response = await app.RefitFor<IRefitAppDriveManagement>().RequestConversion(
            new DriveConversionRequest { DriveId = drive.Alias.Value, SharingModel = model });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!.Ticket;
    }

    private static async Task<AppSession> BareAppAsync(OwnerSession owner) =>
        await AppSession.SetupAsync(owner, new PermissionSetGrantRequest { Drives = [], PermissionSet = new PermissionSet() });

    private static CreateDriveRequest Request(TargetDrive drive, OdinSlug slug) => new()
    {
        TargetDrive = drive,
        Name = "an app's drive",
        Metadata = string.Empty,
        DriveSlug = slug,
        DriveTypeSlug = TestSlug.DriveType
    };

    private static void AssertOk(ApiResponse<HttpContent> response) =>
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);

    private static async Task<Guid> UploadEncryptedAsync(IV2Caller caller, TargetDrive drive, string content)
    {
        var metadata = SampleMetadataData.Create(fileType: FileType, acl: AccessControlList.OwnerOnly);
        metadata.AppData.Content = content;
        var (upload, _, _, _) = await caller.Drives.Writer.CreateEncryptedFile(drive.Alias, metadata, new TransitOptions(),
            keyHeader: KeyHeader.NewRandom16());
        Assert.That(upload.StatusCode, Is.EqualTo(HttpStatusCode.OK), upload.Error?.Content);
        return upload.Content!.FileId;
    }

    private static async Task<string> ReadContentAsync(IV2Caller caller, TargetDrive drive, Guid fileId)
    {
        var header = await caller.Drives.Reader.GetFileHeaderAsync(drive.Alias, fileId);
        Assert.That(header.StatusCode, Is.EqualTo(HttpStatusCode.OK), header.Error?.Content);
        var sharedSecret = caller.Drives.Reader.GetSharedSecret();
        return header.Content!.SharedSecretEncryptedKeyHeader.DecryptAesToKeyHeader(ref sharedSecret)
            .Decrypt(header.Content.FileMetadata.AppData.Content.FromBase64()).ToStringFromUtf8Bytes();
    }
}
