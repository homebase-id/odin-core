#nullable enable
using System;
using System.Net.Http;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Hosting.Tests;
using Odin.Hosting.Controllers.OwnerToken.Drive;
using System.Linq;
using Odin.Hosting.Tests._Universal.ApiClient.Connections;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.Configuration;
using Odin.Hosting.Tests._Universal.ApiClient.Owner.DriveManagement;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Membership.Circles;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using System.Collections.Generic;
using Odin.Core.Identity;
using Odin.Services.Membership.Connections;
using Odin.Services.Security.ZeroKnowledge;
using Odin.Test.Helpers;
using Refit;

namespace Odin.Hosting.Tests.V2.Api;

/// <summary>
/// V1 admin operations (drives, apps, circles, YouAuth domains) routed over the in-process pipeline
/// as the logged-in owner. V2 doesn't yet expose admin endpoints for these, so test setup uses V1
/// here.
///
/// This is an <b>arrange-only</b> facade: it picks opinionated defaults and throws on failure. When
/// one of these endpoints is itself the system under test — as in the ported <c>OwnerApi</c>
/// fixtures — don't reach for a non-throwing twin here; call the Refit interface directly via
/// <see cref="OwnerSession.RefitFor{T}"/>, which hands back the raw response and lets the test
/// specify its own request.
/// </summary>
/// <remarks>
/// Split across partial-class files by concern: this file holds the constructor + tenant init +
/// drives + circles; <c>OwnerAdmin.Apps.cs</c> covers app + app-client registration;
/// <c>OwnerAdmin.YouAuth.cs</c> covers YouAuth domains + clients. Every helper throws on non-2xx
/// via <see cref="EnsureSuccess{T}"/> — setup that fails is always a broken test, never an expected
/// outcome. A helper earns its place here only when two or more fixtures need it as <i>arrange</i>;
/// a one-fixture need goes through <see cref="OwnerSession.RefitFor{T}"/>.
/// </remarks>
public sealed partial class OwnerAdmin
{
    private readonly OwnerSession _owner;
    private readonly UniversalCircleNetworkApiClient _network;

    internal OwnerAdmin(OwnerSession owner)
    {
        _owner = owner;
        _network = new UniversalCircleNetworkApiClient(owner.Identity, owner.Factory);
    }

    // -----------------------------------------------------------------------------------------
    // Tenant initialization (one-time per identity — creates system circles + system drives)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Runs the tenant initial-setup flow (system circles + system drives + any optional extras).
    /// Required for the peer connection-request flow to grant the <c>ConfirmedConnections</c>
    /// system circle. Idempotent on the server, so safe to call from per-fixture warm-up.
    /// </summary>
    public async Task<ApiResponse<bool>> InitializeIdentity(InitialSetupRequest? request = null)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitOwnerConfiguration>(client, ss);
        var response = await svc.InitializeIdentity(request ?? new InitialSetupRequest());
        EnsureSuccess(response, nameof(InitializeIdentity));
        return response;
    }

    // -----------------------------------------------------------------------------------------
    // Drives
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Creates a drive on the owner's identity. Defaults match the V2-test convention of
    /// anonymous-readable, non-owner-only, no subscriptions; callers typically pass these through
    /// from <see cref="DriveSpec"/>.
    /// </summary>
    public async Task<ApiResponse<bool>> CreateDrive(
        TargetDrive drive,
        string name,
        bool allowAnonymousReads = true,
        bool ownerOnly = false,
        bool allowSubscriptions = false,
        System.Collections.Generic.Dictionary<string, string>? attributes = null,
        bool allowCdn = false,
        Guid? appId = null,
        OdinSlug driveSlug = default,
        OdinSlug driveTypeSlug = default,
        DriveSharingModel sharingModel = DriveSharingModel.Collaborative,
        ZkConvertDriveRequest? zkKeys = null,
        bool blockEnumeration = false)
    {
        var response = await TryCreateDrive(drive, name, allowAnonymousReads, ownerOnly, allowSubscriptions, attributes, allowCdn,
            appId, driveSlug, driveTypeSlug, sharingModel, zkKeys, blockEnumeration);
        EnsureSuccess(response, nameof(CreateDrive));
        return response;
    }

    /// <summary>As <see cref="CreateDrive"/>, with the answer as it came: for a test that expects a refusal.</summary>
    public async Task<ApiResponse<bool>> TryCreateDrive(
        TargetDrive drive,
        string name,
        bool allowAnonymousReads = true,
        bool ownerOnly = false,
        bool allowSubscriptions = false,
        System.Collections.Generic.Dictionary<string, string>? attributes = null,
        bool allowCdn = false,
        Guid? appId = null,
        OdinSlug driveSlug = default,
        OdinSlug driveTypeSlug = default,
        DriveSharingModel sharingModel = DriveSharingModel.Collaborative,
        ZkConvertDriveRequest? zkKeys = null,
        bool blockEnumeration = false)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ss);
        var response = await svc.CreateDrive(new CreateDriveRequest
        {
            SharingModel = sharingModel,
            ZkKeys = zkKeys!,
            TargetDrive = drive,
            Name = name,
            Metadata = string.Empty,
            AllowAnonymousReads = allowAnonymousReads,
            AllowSubscriptions = allowSubscriptions,
            AllowCdn = allowCdn,
            BlockEnumeration = blockEnumeration,
            OwnerOnly = ownerOnly,
            Attributes = attributes,

            // The server requires both slugs (#1901); a test that does not care what the drive is
            // called gets a unique one.
            AppId = appId,
            DriveSlug = driveSlug.HasValue ? driveSlug : TestSlug.New(),
            DriveTypeSlug = driveTypeSlug.HasValue ? driveTypeSlug : TestSlug.DriveType,
        });
        return response;
    }

    /// <summary>
    /// Creates a drive unless the identity already has it.
    /// </summary>
    /// <remarks>
    /// A test that names a drive in its <see cref="DriveSpec"/> is stating a precondition -- "this
    /// drive exists" -- not claiming to be the one that made it.  Drives the app tree provisions are
    /// already there before the test runs, and <see cref="CreateDrive"/> answers that with
    /// <c>400 Drive by alias and type already exists</c>.  Use this for setup; use
    /// <see cref="CreateDrive"/> where creating is the thing under test.
    /// </remarks>
    public async Task EnsureDrive(
        TargetDrive drive,
        string name,
        bool allowAnonymousReads = true,
        bool ownerOnly = false,
        bool allowSubscriptions = false,
        System.Collections.Generic.Dictionary<string, string>? attributes = null)
    {
        var existing = await GetDrives();
        if (existing.Any(d => d.TargetDriveInfo == drive))
        {
            return;
        }

        await CreateDrive(drive, name, allowAnonymousReads, ownerOnly, allowSubscriptions, attributes);
    }

    /// <summary>
    /// Every drive on the identity, system drives included.
    /// </summary>
    public async Task<System.Collections.Generic.List<OwnerClientDriveData>> GetDrives()
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ss);
        var response = await svc.GetDrives(new GetDrivesRequest { PageNumber = 1, PageSize = 1000 });
        EnsureSuccess(response, nameof(GetDrives));
        return response.Content!.Results.ToList();
    }

    /// <summary>
    /// One drive's row, by target drive. Throws if it isn't there — a drive the test just created
    /// going missing is a broken test, not an expected outcome.
    /// </summary>
    public async Task<OwnerClientDriveData> GetDrive(TargetDrive drive)
    {
        var drives = await GetDrives();
        return drives.Single(d => d.TargetDriveInfo == drive);
    }

    /// <summary>
    /// Toggles whether the CDN may read a drive's payloads.
    /// </summary>
    public async Task<ApiResponse<System.Net.Http.HttpContent>> SetAllowCdn(TargetDrive drive, bool allowCdn)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ss);
        var response = await svc.SetAllowCdn(new UpdateDriveAllowCdnRequest
        {
            TargetDrive = drive,
            AllowCdn = allowCdn,
        });
        EnsureSuccess(response, nameof(SetAllowCdn));
        return response;
    }

    /// <summary>
    /// Toggles whether every payload written to a drive must carry client-computed hashes (#1895).
    /// </summary>
    public async Task<ApiResponse<System.Net.Http.HttpContent>> SetRequirePayloadHashes(TargetDrive drive, bool require)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ss);
        var response = await svc.SetRequirePayloadHashes(new UpdateDriveRequirePayloadHashesRequest
        {
            TargetDrive = drive,
            RequirePayloadHashes = require,
        });
        EnsureSuccess(response, nameof(SetRequirePayloadHashes));
        return response;
    }

    /// <summary>
    /// Toggles whether only the owner, the owner's apps and the server may list a drive.
    /// </summary>
    public async Task<ApiResponse<System.Net.Http.HttpContent>> SetBlockEnumeration(TargetDrive drive, bool blockEnumeration)
    {
        var response = await TrySetBlockEnumeration(drive, blockEnumeration);
        EnsureSuccess(response, nameof(SetBlockEnumeration));
        return response;
    }

    /// <summary>As <see cref="SetBlockEnumeration"/>, with the answer as it came: for a test that expects a refusal.</summary>
    public async Task<ApiResponse<System.Net.Http.HttpContent>> TrySetBlockEnumeration(TargetDrive drive, bool blockEnumeration)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ss);
        return await svc.SetBlockEnumeration(new UpdateDriveBlockEnumerationRequest
        {
            TargetDrive = drive,
            BlockEnumeration = blockEnumeration,
        });
    }

    /// <summary>
    /// Archives (or un-archives) a drive. An archived drive is invisible to every caller except the
    /// owner, so tests use this to produce a drive that exists but is unreadable by an app or guest.
    /// </summary>
    public async Task<ApiResponse<HttpContent>> SetArchiveFlag(TargetDrive drive, bool archived)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitDriveManagement>(client, ss);
        var response = await svc.SetArchiveDriveFlag(new UpdateDriveArchiveFlag
        {
            TargetDrive = drive,
            Archived = archived,
        });
        EnsureSuccess(response, nameof(SetArchiveFlag));
        return response;
    }

    // -----------------------------------------------------------------------------------------
    // Tenant configuration flags
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Toggles a tenant-scoped config flag (e.g. <c>DisableAutoAcceptConnectionRequests</c>).
    /// Tests flip these to put the recipient in a non-default acceptance mode and restore them
    /// in a <c>finally</c>.
    /// </summary>
    public async Task<ApiResponse<bool>> UpdateTenantSettingsFlag(
        Odin.Services.Configuration.TenantConfigFlagNames flag, string value)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<Odin.Hosting.Tests._Universal.ApiClient.Owner.Configuration.IRefitOwnerConfiguration>(client, ss);
        var response = await svc.UpdateSystemConfigFlag(
            new Odin.Services.Configuration.UpdateFlagRequest
            {
                FlagName = System.Enum.GetName(flag),
                Value = value
            });
        EnsureSuccess(response, nameof(UpdateTenantSettingsFlag));
        return response;
    }

    /// <summary>
    /// Stops the identity auto-accepting introductions, so a test can drive the connection handshake
    /// itself. Arrange-only: every fixture that needs it wants the flag set, not the response.
    /// </summary>
    public Task<ApiResponse<bool>> DisableAutoAcceptIntroductions() =>
        UpdateTenantSettingsFlag(
            Odin.Services.Configuration.TenantConfigFlagNames.DisableAutoAcceptIntroductionsForTests,
            bool.TrueString);

    // -----------------------------------------------------------------------------------------
    // Circles (delegated to the existing new-style client; works with our factory unchanged)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// The smallest grant a circle can carry: <see cref="PermissionKeys.ReadCircleMembership"/> and no
    /// drives.  For fixtures whose subject is the circle's ownership, not what it grants.
    /// </summary>
    public static PermissionSetGrantRequest ReadCircleMembershipGrant() => new()
    {
        PermissionSet = new PermissionSet(PermissionKeys.ReadCircleMembership)
    };

    /// <summary>
    /// Creates a circle that members will be granted on connection. Used by <see cref="GuestSession"/>
    /// to attach a YouAuth domain to a drive-permission grant.
    /// </summary>
    public async Task<ApiResponse<HttpContent>> CreateCircle(Guid id, string name, PermissionSetGrantRequest grant,
        Guid? appId = null, CircleGrantOn grantOn = CircleGrantOn.None, CircleDesignation designation = CircleDesignation.Personal)
    {
        // A circle cannot be handed to an app that does not exist. Fixtures name an owning app to say
        // "some app's, not the owner's", and coin the id on the spot; registering it here keeps that
        // shorthand working without every fixture having to order its setup around the rule.
        if (appId.HasValue)
        {
            await EnsureAppRegistered(appId.Value);
        }

        var response = await _network.CreateCircle(id, name, grant, appId, grantOn, designation);
        EnsureSuccess(response, nameof(CreateCircle));
        return response;
    }

    /// <summary>Creates an owner's circle, returning the response whatever it is.</summary>
    public Task<ApiResponse<HttpContent>> TryCreateCircle(Guid id, string name, PermissionSetGrantRequest grant, Guid? appId = null) =>
        _network.CreateCircle(id, name, grant, appId, CircleGrantOn.None, CircleDesignation.Personal);

    /// <summary>The connections eligible for one circle that are not in it.</summary>
    public async Task<ApiResponse<CircleEnrollmentCandidates>> GetEnrollmentCandidatesForCircle(Guid circleId)
    {
        var response = await _network.GetEnrollmentCandidatesForCircle(circleId);
        EnsureSuccess(response, nameof(GetEnrollmentCandidatesForCircle));
        return response;
    }

    /// <summary>Reads a circle definition.</summary>
    public async Task<CircleDefinition> GetCircleDefinition(Guid circleId)
    {
        var response = await _network.GetCircleDefinition(circleId);
        EnsureSuccess(response, nameof(GetCircleDefinition));
        return response.Content!;
    }

    /// <summary>Writes a circle definition back.  Does not throw, so a refusal can be asserted on.</summary>
    public Task<ApiResponse<HttpContent>> TryUpdateCircleDefinition(CircleDefinition definition)
    {
        return _network.UpdateCircleDefinition(definition);
    }

    /// <summary>Per circle owned by the app, the connections that could be added but are not.</summary>
    public async Task<ApiResponse<List<CircleEnrollmentCandidates>>> GetEnrollmentCandidates(Guid appId)
    {
        var response = await _network.GetEnrollmentCandidates(appId);
        EnsureSuccess(response, nameof(GetEnrollmentCandidates));
        return response;
    }

    /// <summary>Adds several identities to one circle, reporting what each became.</summary>
    public async Task<ApiResponse<EnrollmentResult>> GrantCircleToMany(Guid circleId, List<OdinId> odinIds)
    {
        var response = await _network.GrantCircleToMany(circleId, odinIds);
        EnsureSuccess(response, nameof(GrantCircleToMany));
        return response;
    }

    /// <summary>Moves a circle from the app that owns it to another.  Owner console only.</summary>
    public async Task<ApiResponse<HttpContent>> ReassignCircleOwningApp(Guid circleId, Guid appId)
    {
        var response = await _network.ReassignCircleOwningApp(circleId, appId);
        EnsureSuccess(response, nameof(ReassignCircleOwningApp));
        return response;
    }

    // -----------------------------------------------------------------------------------------
    // Shared throw-on-non-2xx helper used by every public method in the partial-class set.
    // -----------------------------------------------------------------------------------------

    private static void EnsureSuccess<T>(ApiResponse<T> response, string opName)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"{opName} failed: {(int)response.StatusCode} {response.StatusCode}" +
                (response.Error?.Content is { Length: > 0 } body ? $" — {body}" : ""));
        }
    }
}
