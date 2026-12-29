using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Membership.Connections.Requests;

namespace Odin.Services.Apps.Platform;

/// <summary>
/// Provisions what an identity starts with: the provisioned apps, their drives and their circles.
/// </summary>
/// <remarks>
/// Driven by <see cref="PlatformApps"/>, so the set provisioned is a projection of the tree rather than a
/// list restated here.
/// <para>
/// <b>Not only first-run.</b>  <c>TenantConfigService.EnsureInitialOwnerSetupAsync</c> calls
/// <see cref="EnsureAllAsync"/>, but the version ladder calls <see cref="EnsureDrivesAsync"/> on its own
/// -- <c>VersionUpgradeService</c> does a single up-front pass so migrations can assume every drive of an
/// installed app exists rather than each creating what it needs.  Everything here is idempotent for that reason.
/// </para>
/// <para>
/// <b>Except what the owner uninstalled</b> (#2138): every step skips an app in <see cref="UninstalledApps"/>,
/// the drives and circles it owns, and other apps' grants on those drives, so an upgrade doesn't bring it back.
/// </para>
/// </remarks>
public class Provisioner(
    ILogger<Provisioner> logger,
    IDriveManager driveManager,
    CircleDefinitionService circleDefinitionService,
    AppRegistrationService appRegistrationService,
    UninstalledApps uninstalledApps,
    CircleNetworkService circleNetworkService,
    Lazy<CircleNetworkRequestService> circleNetworkRequestService, // lazy: it needs TenantConfigService, which needs this
    DrivePurgeRegistry drivePurges,
    AppDriveService appDriveService)
{
    /// <summary>The apps whose drives an identity is given: the core and pre-installed ones.</summary>
    public static bool IsProvisioned(Guid appId) => PlatformApps.ProvisionedAppIds.Contains(appId);

    /// <summary>The owning app of every drive this provisions or grants, by alias.</summary>
    private static readonly Dictionary<Guid, Guid> OwningAppOfDrive = PlatformApps.AllDrives
        .DistinctBy(d => d.TargetDrive.Alias.Value)
        .ToDictionary(d => d.TargetDrive.Alias.Value, d => d.AppId!.Value);

    /// <summary>True when one of <paramref name="appIds"/> owns this built-in drive.</summary>
    public static bool IsOwnedByAny(TargetDrive drive, IReadOnlySet<Guid> appIds) =>
        OwningAppOfDrive.TryGetValue(drive.Alias.Value, out var appId) && appIds.Contains(appId);

    /// <summary>
    /// Everything, in the one order that works.
    /// </summary>
    /// <remarks>
    /// The order is load-bearing, and each step is why the next can succeed:
    /// <list type="number">
    /// <item><b>Drives, non-anonymous first.</b>  The order the system circles needed, when creating an
    /// anonymous-read drive granted them read on it (retired, #1809).  Harmless now, and kept.</item>
    /// <item><b>Circles after drives.</b>  A circle that enrols ambiently is checked for deposit-only
    /// grants when it is written, and that check reads the drive to see whether it allows anonymous
    /// reads.  Creating circles first meant that lookup found nothing, so a read grant on an ambient
    /// circle failed with a message blaming the grant rather than the ordering.</item>
    /// <item><b>Apps last.</b>  A registration is granted drives, and a grant cannot be issued for a
    /// drive that does not exist.</item>
    /// </list>
    /// </remarks>
    public async Task EnsureAllAsync(IOdinContext odinContext)
    {
        await EnsureDrivesAsync(odinContext);
        await EnsureCirclesAsync(odinContext);
        await EnsureAppsAsync(odinContext);
    }

    /// <summary>The built-in zero-knowledge drives the identity doesn't have yet, for the owner's browser to create.</summary>
    public async Task<List<CreateDriveRequest>> GetMissingZeroKnowledgeDrivesAsync()
    {
        // Not an uninstalled app's; and not a drive whose deletion is still running, which can't be made again under its
        // alias yet (DriveStillBeingDeleted)
        var uninstalled = await uninstalledApps.GetAsync();
        var missing = new List<CreateDriveRequest>();
        foreach (var drive in (await AbsentBrowserMadeDrivesAsync()).Where(d => !uninstalled.Contains(d.AppId!.Value)))
        {
            if (await drivePurges.GetAsync(drive.TargetDrive.Alias) is not { Kind: DrivePurgeKind.Delete })
            {
                missing.Add(drive);
            }
        }

        return missing;
    }

    private async Task<List<CreateDriveRequest>> AbsentBrowserMadeDrivesAsync()
    {
        var absent = new List<CreateDriveRequest>();
        foreach (var drive in PlatformApps.BrowserMadeDrives)
        {
            if (await driveManager.GetDriveAsync(drive.TargetDrive.Alias) == null)
            {
                absent.Add(drive);
            }
        }

        return absent;
    }

    /// <summary>
    /// The provisioned apps whose drive isn't there: those the owner uninstalled, and those whose zero-knowledge drive the
    /// browser hasn't created yet.  Their circles, registrations and grants wait, since a grant can't be issued for a drive
    /// that isn't there; a version upgrade skips them for the same reason.
    /// </summary>
    public async Task<HashSet<Guid>> AppsWithoutTheirDrivesAsync() =>
        AppsWaitingFor(await AbsentBrowserMadeDrivesAsync()).Union(await uninstalledApps.GetAsync()).ToHashSet();

    private static HashSet<Guid> AppsWaitingFor(List<CreateDriveRequest> absentBrowserMade)
    {
        // Absent, whether or not the browser may make it yet: a drive still being deleted keeps its app waiting
        var missing = absentBrowserMade.Select(d => d.TargetDrive.Alias.Value).ToHashSet();
        return PlatformApps.Provisioned
            .Where(app => app.Drives.Any(d => missing.Contains(d.TargetDrive.Alias.Value)))
            .Select(app => app.AppId)
            .ToHashSet();
    }

    /// <summary>
    /// Creates the drives of every provisioned app, but those of an app the owner uninstalled.
    /// Idempotent.
    /// </summary>
    public async Task EnsureDrivesAsync(IOdinContext odinContext)
    {
        var uninstalled = await uninstalledApps.GetAsync();
        var drives = new List<CreateDriveRequest>();
        foreach (var drive in PlatformApps.DrivesMadeAtSetup.Where(d => !uninstalled.Contains(d.AppId!.Value)))
        {
            // A drive whose deletion is still being purged can't be made again under its alias yet
            // (DriveStillBeingDeleted): a later pass makes it, once the purge is done, rather than this one failing
            if (await drivePurges.GetAsync(drive.TargetDrive.Alias) is not { Kind: DrivePurgeKind.Delete })
            {
                drives.Add(drive);
            }
        }

        // Non-anonymous first -- see EnsureAllAsync for why.
        foreach (var request in drives.OrderBy(d => d.AllowAnonymousReads))
        {
            AssertAddressed(request);

            if (await driveManager.GetDriveAsync(request.TargetDrive.Alias) != null)
            {
                continue;
            }

            // Named before and after, not just after: creating a drive publishes
            // DriveDefinitionAddedNotification, and its handlers re-grant circles to every existing
            // member.  That is the slow part, and when it stalls the only clue is which drive was
            // being created -- so the drive has to be in the log before the work starts.
            logger.LogDebug("Creating drive '{drive}' ({alias})", request.Name, request.TargetDrive.Alias);
            await driveManager.CreateDriveAsync(request, odinContext);
            logger.LogDebug("Created drive '{drive}'", request.Name);
        }
    }

    /// <summary>
    /// Creates the circles owned by every provisioned app, but one the owner uninstalled.  Idempotent.
    /// </summary>
    public async Task EnsureCirclesAsync(IOdinContext odinContext)
    {
        var skipped = await AppsWithoutTheirDrivesAsync();
        foreach (var def in PlatformApps.SeededCircles.Where(c => c.AppId is not { } appId || !skipped.Contains(appId)))
        {
            await circleDefinitionService.EnsureCircleExistsAsync(def);
        }
    }

    /// <summary>
    /// Nothing is provisioned without an address.  A drive that reaches creation with no slug gets one
    /// derived from its display name, which is how the Location app came to be registered as
    /// <c>homebase-locat</c> -- a permanent address nobody chose, because a slug is immutable once
    /// written.  Failing here is the cheaper outcome.
    /// </summary>
    private static void AssertAddressed(CreateDriveRequest request)
    {
        if (request.AppId == null)
        {
            throw new OdinSystemException($"Drive '{request.Name}' has no owning app");
        }

        if (!request.DriveSlug.HasValue || !request.DriveTypeSlug.HasValue)
        {
            throw new OdinSystemException(
                $"Drive '{request.Name}' has no slug ('{request.DriveSlug}' / " +
                $"'{request.DriveTypeSlug}'); it cannot be provisioned");
        }
    }

    /// <summary>
    /// A provisioned registration as this identity can be given it: without its grants on drives that aren't there, an
    /// uninstalled app's or a browser-made one still to come.  For a migration re-applying one.
    /// </summary>
    public async Task<AppRegistrationRequest> WithoutAbsentDrivesAsync(AppRegistrationRequest request) =>
        WithoutDrives(request, await AbsentDrivesAsync(), request.AppSlug);

    /// <summary>
    /// The aliases of the drives a provisioned registration can't be granted yet: those of an app the owner uninstalled,
    /// and the browser-made ones not made yet (<see cref="PlatformApps.BrowserMadeDrives"/>, at setup).  Issuing a grant for
    /// a drive that isn't there throws; the browser's making one gives its app its declared grants on it
    /// (<see cref="EnsureAppOfBrowserMadeDriveAsync"/>).
    /// </summary>
    private static HashSet<Guid> AbsentDrives(IReadOnlySet<Guid> uninstalled, List<CreateDriveRequest> absentBrowserMade) =>
    [
        ..OwningAppOfDrive.Where(kv => uninstalled.Contains(kv.Value)).Select(kv => kv.Key),
        ..absentBrowserMade.Select(d => d.TargetDrive.Alias.Value)
    ];

    /// <summary>
    /// The registration to make, with this slug: the constants carry no slug, so registering one as-is derives the slug
    /// from the display name.  The tree is the authority, so it is applied here.  And no grant on an
    /// <paramref name="absent"/> drive, by alias (<see cref="AbsentDrives"/>).
    /// </summary>
    /// <remarks>
    /// Copied rather than assigned: the constants are shared statics, and provisioning runs per tenant.
    /// </remarks>
    private static AppRegistrationRequest WithoutDrives(AppRegistrationRequest request, IReadOnlySet<Guid> absent,
        OdinSlug appSlug) => new()
    {
        AppId = request.AppId,
        Name = request.Name,
        AppSlug = appSlug,
        CorsHostName = request.CorsHostName,
        PermissionSet = request.PermissionSet,
        Drives = request.Drives?.Where(g => !absent.Contains(g.PermissionedDrive.Drive.Alias.Value)).ToList(),
        AuthorizedCircles = request.AuthorizedCircles,
        CircleMemberPermissionGrant = request.CircleMemberPermissionGrant == null
            ? null
            : new PermissionSetGrantRequest
            {
                PermissionSet = request.CircleMemberPermissionGrant.PermissionSet,
                Drives = request.CircleMemberPermissionGrant.Drives?
                    .Where(g => !absent.Contains(g.PermissionedDrive.Drive.Alias.Value)).ToList()
            }
    };

    /// <summary>
    /// Registers every provisioned app, but one the owner uninstalled.  Idempotent.
    /// </summary>
    public async Task EnsureAppsAsync(IOdinContext odinContext)
    {
        var uninstalled = await uninstalledApps.GetAsync();
        var absentBrowserMade = await AbsentBrowserMadeDrivesAsync();
        var skipped = AppsWaitingFor(absentBrowserMade).Union(uninstalled).ToHashSet();
        var absent = AbsentDrives(uninstalled, absentBrowserMade);
        foreach (var app in PlatformApps.Provisioned.Where(a => !skipped.Contains(a.AppId)))
        {
            await EnsureAppAsync(app, absent, odinContext);
        }
    }

    /// <summary>
    /// Gives <paramref name="appId"/>'s registration the grants its tree definition declares on
    /// <paramref name="drives"/> that it holds none on, app-level and circle-member.  A revoked app stays revoked:
    /// rewriting its grant would lift that, so it is revoked again after; and its circle members are given nothing, since
    /// that grant goes out to every member at once.
    /// </summary>
    public async Task RestoreDeclaredGrantsAsync(Guid appId, List<TargetDrive> drives, IOdinContext odinContext)
    {
        // Most apps declare nothing on these drives: no registration read for those
        if (PlatformApps.Find(appId)?.Registration is not { } request ||
            !(request.Drives ?? []).Concat(request.CircleMemberPermissionGrant?.Drives ?? [])
                .Any(g => drives.Contains(g.PermissionedDrive.Drive)))
        {
            return;
        }

        var registration = await appRegistrationService.GetAppRegistration(appId, odinContext);
        if (registration == null)
        {
            return;
        }

        var held = registration.Grant.DriveGrants.Select(g => new DriveGrantRequest { PermissionedDrive = g.PermissionedDrive })
            .ToList();
        var missing = Missing(request.Drives, held, drives);
        var memberHeld = registration.CircleMemberPermissionSetGrantRequest?.Drives?.ToList() ?? [];
        var memberMissing = registration.IsRevoked ? [] : Missing(request.CircleMemberPermissionGrant?.Drives, memberHeld, drives);
        if (missing.Count == 0 && memberMissing.Count == 0)
        {
            return;
        }

        if (missing.Count > 0)
        {
            await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
            {
                AppId = appId,
                PermissionSet = registration.Grant.PermissionSet,
                Drives = [..held, ..missing]
            }, odinContext);
        }

        if (memberMissing.Count > 0)
        {
            await appRegistrationService.UpdateAuthorizedCirclesAsync(new UpdateAuthorizedCirclesRequest
            {
                AppId = appId,
                AuthorizedCircles = registration.AuthorizedCircles ?? [],
                CircleMemberPermissionGrant = new PermissionSetGrantRequest
                {
                    PermissionSet = registration.CircleMemberPermissionSetGrantRequest?.PermissionSet ?? new PermissionSet(),
                    Drives = [..memberHeld, ..memberMissing]
                }
            }, odinContext);
        }

        if (registration.IsRevoked)
        {
            await appRegistrationService.MarkRevokedAsync(appId);
        }
    }

    /// <summary>The declared grants on <paramref name="drives"/> that <paramref name="held"/> has none for.</summary>
    private static List<DriveGrantRequest> Missing(IEnumerable<DriveGrantRequest> declared, List<DriveGrantRequest> held,
        List<TargetDrive> drives) =>
        (declared ?? [])
        .Where(g => drives.Contains(g.PermissionedDrive.Drive) && held.All(h => h.PermissionedDrive.Drive != g.PermissionedDrive.Drive))
        .ToList();

    /// <summary>
    /// The owner's browser just created <paramref name="driveId"/>: if it is a browser-made built-in drive, its app's
    /// circles and registration, which waited for it, follow once none of that app's browser-made drives is missing.
    /// Who connected while a circle granted on connect waited is enrolled in it as it is made
    /// (<see cref="EnrollConnectedAsync"/>).  Nothing for any other drive.
    /// </summary>
    /// <remarks>
    /// For the drives a password login makes for an identity that lacks them.  Not for an install: the install request
    /// creates its app's drives itself, as that app defines them (<c>AppRegistrationService.RegisterAppAsync</c>), but a
    /// core app's (<see cref="Reserved.IsCoreAppDrive"/>).
    /// </remarks>
    public async Task EnsureAppOfBrowserMadeDriveAsync(Guid driveId, IOdinContext odinContext)
    {
        var app = PlatformApps.Provisioned.SingleOrDefault(a =>
            a.Drives.Any(d => d.SharingModel.IsZeroKnowledgeDrive() && d.TargetDrive.Alias.Value == driveId));
        var uninstalled = await uninstalledApps.GetAsync();
        if (app == null || uninstalled.Contains(app.AppId))
        {
            return;
        }

        foreach (var drive in app.Drives.Where(d => d.SharingModel.IsZeroKnowledgeDrive()))
        {
            if (await driveManager.GetDriveAsync(drive.TargetDrive.Alias) == null)
            {
                return; // another of its drives is still to come
            }
        }

        var madeOnConnect = new List<CircleDefinition>();
        foreach (var def in app.Circles)
        {
            if (await circleDefinitionService.EnsureCircleExistsAsync(def) && def.GrantOn == CircleGrantOn.Connect)
            {
                madeOnConnect.Add(def);
            }
        }

        await EnsureAppAsync(app, AbsentDrives(uninstalled, await AbsentBrowserMadeDrivesAsync()), odinContext);
        await ReconcileInstalledGrantsAsync(app.AppId, odinContext);
        await EnrollConnectedAsync(madeOnConnect, odinContext);

        // Registered before its drives were made, by an upgrade that left them out: its own declared grants on them now.  On
        // all of them, not just this one: making an earlier one returned above.  No other app's definition grants a
        // browser-made drive
        var made = app.Drives.Where(d => d.SharingModel.IsZeroKnowledgeDrive()).Select(d => d.TargetDrive).ToList();
        await RestoreDeclaredGrantsAsync(app.AppId, made, odinContext);
    }

    /// <summary>
    /// Enrols every connected identity in <paramref name="madeOnConnect"/>, the circles granted on connect that were
    /// just made: a new connection is enrolled in every such circle that is there, so who connected while one waited
    /// for its app's drive would otherwise never be in it (Chat's).  By the rule a new connection follows
    /// (<c>CircleNetworkService.BackfillCircleAsync</c>): being connected is enough.  The circle is added to the sent
    /// requests still waiting too, which carry the grants of the moment they were sent
    /// (<c>CircleNetworkRequestService.AddConnectCircleToSentRequestsAsync</c>).
    /// </summary>
    /// <remarks>
    /// An identity that refuses to be enrolled (<c>CircleNetworkService.IsRefusalForOneIdentity</c>) is skipped, and
    /// stays out of the circle until someone adds them: an identity without its Chat drive is worse than one person
    /// missing from the circle.  Any other failure, a database error or a lock not given in time, fails the creation,
    /// which the next login tries again: this runs in the transaction that makes the drive, which a database error may
    /// have ended, and once the circle is made nothing enrols those passed over.  The cached contexts of those enrolled
    /// are dropped with every other once the new drive is committed (<c>OwnerAuthenticationService</c>, on
    /// <c>DriveDefinitionAddedNotification</c>).
    /// </remarks>
    private async Task EnrollConnectedAsync(List<CircleDefinition> madeOnConnect, IOdinContext odinContext)
    {
        if (madeOnConnect.Count == 0)
        {
            return;
        }

        // All of them, read before any is written
        var connected = await circleNetworkService.GetConnectedIdentitiesAsync(int.MaxValue, null, odinContext);
        foreach (var circle in madeOnConnect)
        {
            var enrolled = 0;
            foreach (var odinId in connected.Results.Select(icr => icr.OdinId))
            {
                try
                {
                    if (await circleNetworkService.BackfillCircleAsync(circle.Id, odinId, odinContext))
                    {
                        enrolled++;
                    }
                }
                catch (Exception e) when (CircleNetworkService.IsRefusalForOneIdentity(e))
                {
                    logger.LogError(e, "Enrolling {odinId} in the {circle} circle ({circleId}) failed: skipped, and the circle is made without them",
                        odinId, circle.Name, circle.Id);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Enrolling {odinId} in the {circle} circle ({circleId}) failed, and with it the creation of the drive the circle waited for",
                        odinId, circle.Name, circle.Id);
                    throw;
                }
            }

            var waiting = await circleNetworkRequestService.Value.AddConnectCircleToSentRequestsAsync(circle, odinContext);
            logger.LogInformation(
                "Enrolled {count} connected identity(s) in the {circle} circle, made after they connected, and added it to {waiting} sent request(s) still waiting",
                enrolled, circle.Name, waiting);
        }
    }

    /// <summary>
    /// For Filesync and Photos, which an owner could install before they were pre-installed (#2136): gives the app and its
    /// circles the grants on the app's own drive the tree declares, where the install left them different, and grants
    /// the circles' members again.  An older install's circle granted Write, and a drive deleted and made again took
    /// every grant on it with it.  Grants on other drives, and the app's permission keys, stay as the install made them.
    /// Nothing for any other app, or while its drive is missing: the browser's making it runs this again.
    /// </summary>
    public async Task ReconcileInstalledGrantsAsync(Guid appId, IOdinContext odinContext)
    {
        if (!PlatformApps.InstalledBeforePreinstalled(appId))
        {
            return;
        }

        var app = PlatformApps.Find(appId)!;
        var ownDrives = app.Drives.Select(d => d.TargetDrive).ToHashSet();
        foreach (var drive in ownDrives)
        {
            if (await driveManager.GetDriveAsync(drive.Alias) == null)
            {
                return;
            }
        }

        foreach (var def in app.Circles)
        {
            var circle = await circleDefinitionService.GetDeclaredCircleAsync(def);
            if (circle == null)
            {
                continue;
            }

            var held = circle.DriveGrants.ToList();
            if (SameGrants(held.Where(g => ownDrives.Contains(g.PermissionedDrive.Drive)).Select(g => g.PermissionedDrive),
                    def.DriveGrants))
            {
                continue;
            }

            logger.LogInformation("Granting the installed circle {circleId} what {app} declares", circle.Id, app.Name);
            circle.DriveGrants = held.Where(g => !ownDrives.Contains(g.PermissionedDrive.Drive)).Concat(def.DriveGrants).ToList();
            await circleNetworkService.UpdateCircleDefinitionAsync(circle, odinContext);
        }

        var declared = app.Registration!.Drives;
        var registration = await appRegistrationService.GetAppRegistration(appId, odinContext);
        if (registration == null)
        {
            return;
        }

        // The transient temp drive is one the grant adds for an app holding transit keys, not one it was asked for
        var heldDrives = registration.Grant.DriveGrants.Select(g => g.PermissionedDrive)
            .Where(d => d.Drive != SystemDriveConstants.TransientTempDrive).ToList();
        if (!SameGrants(heldDrives.Where(d => ownDrives.Contains(d.Drive)), declared))
        {
            logger.LogInformation("Granting the installed app {app} the drive it declares", app.Name);
            await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
            {
                AppId = appId,
                PermissionSet = registration.Grant.PermissionSet,
                Drives = heldDrives.Where(d => !ownDrives.Contains(d.Drive))
                    .Select(d => new DriveGrantRequest { PermissionedDrive = d })
                    .Concat(declared).ToList()
            }, odinContext);

            // Rebuilding the grant lifts a revocation; the owner's stays
            if (registration.IsRevoked)
            {
                await appRegistrationService.MarkRevokedAsync(appId);
            }
        }
    }

    private static bool SameGrants(IEnumerable<PermissionedDrive> held, IEnumerable<DriveGrantRequest> declared) =>
        held.Select(d => (d.Drive, d.Permission)).ToHashSet()
            .SetEquals(declared.Select(g => (g.PermissionedDrive.Drive, g.PermissionedDrive.Permission)));

    private async Task EnsureAppAsync(AppDefinition app, IReadOnlySet<Guid> absent, IOdinContext odinContext)
    {
        if (app.Registration is not { } request)
        {
            throw new OdinSystemException(
                $"App '{app.Name}' is provisioned but has no registration");
        }

        if (await appRegistrationService.GetAppRegistration(request.AppId, odinContext) != null)
        {
            return;
        }

        if (!app.AppSlug.HasValue)
        {
            throw new OdinSystemException(
                $"App '{app.Name}' has no slug; it cannot be registered");
        }

        logger.LogDebug("Registering provisioned app {app} as {slug}", app.Name, app.AppSlug);
        await appRegistrationService.RegisterAppAsync(WithoutDrives(request, absent, app.AppSlug), odinContext);
    }

    /// <summary>
    /// Gives each provisioned app that is registered and not revoked what its definition declares and its registration
    /// lacks: the permission keys, and its grants on the drives it owns, widened to what is declared or added where missing.  Nothing is
    /// taken away, and its circles stay as they are.
    /// </summary>
    /// <remarks>
    /// A registration is made from the definition once (<see cref="EnsureAppAsync"/>), so what a definition gains later
    /// reaches only new identities without this.
    /// </remarks>
    public async Task GrantWhatDefinitionsDeclareAsync(IOdinContext odinContext, CancellationToken cancellationToken)
    {
        odinContext.Caller.AssertHasMasterKey();
        var behind = await AppsBehindTheirDefinitionsAsync(odinContext);
        if (behind.Count == 0)
        {
            return;
        }

        foreach (var appId in behind.Select(a => a.App.AppId.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A creation adds to the same registration, read and written whole, so it is read again under the lock
            await using var appLock = await appDriveService.LockCreationsAsync(appId);
            var uninstalled = await uninstalledApps.GetAsync();
            var app = await appRegistrationService.GetAppRegistration(appId, odinContext);
            if (uninstalled.Contains(appId) || app == null) // being uninstalled since the list was made
            {
                continue;
            }

            var gap = Gap(PlatformApps.Provisioned.Single(d => d.AppId == appId), app, await DeclaredDrivesAsync());
            if (gap.IsEmpty)
            {
                continue;
            }

            // The grant is made again from the master key, which needs the master-key copy of every drive an app made,
            // those it made before the lock included
            await appDriveService.EnsureOwnerKeyCopiesAsync(odinContext);

            // UpdateAppPermissionsAsync replaces the whole grant, so the drives not widened go back in as they are.  One
            // app whose grant can't be made again (a drive whose master-key copy is missing, doesn't open or is damaged,
            // or a grant on a drive that is gone) mustn't hold back the others, nor the upgrade steps after this one: it
            // keeps what it has, and the owner can add the rest on the permission page.  Anything else, a database or
            // cache error say, fails the step, which runs again
            var widened = gap.Drives.Select(d => d.Drive).ToHashSet();
            var drives = app.Grant.DriveGrants.Select(g => g.PermissionedDrive).Where(d => !widened.Contains(d.Drive))
                .Concat(gap.Drives).ToList();
            if (await DriveWithoutMasterKeyCopyAsync(drives) is { } uncopied)
            {
                logger.LogError("Not giving {app} what its definition declares: drive {drive} has no master-key copy of its key",
                    app.Name, uncopied);
                continue;
            }

            try
            {
                await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
                {
                    AppId = appId,
                    PermissionSet = new PermissionSet(HeldKeys(app).Concat(gap.Keys)),
                    Drives = drives.Select(d => new DriveGrantRequest { PermissionedDrive = d }).ToList()
                }, odinContext);
                logger.LogInformation("Gave {app} what its definition declares: keys {keys}; drives {drives}", app.Name,
                    string.Join(", ", gap.Keys), string.Join(", ", gap.Drives.Select(d => $"{d.Drive.Alias}:{d.Permission}")));
            }
            catch (Exception e) when (e is OdinSecurityException or CryptographicException or
                                          OdinClientException { ErrorCode: OdinClientErrorCode.InvalidDrive })
            {
                logger.LogError(e, "Not giving {app} what its definition declares: its grant couldn't be made again", app.Name);
            }
        }
    }

    /// <summary>What a provisioned app's registration lacks of its definition: keys, and drive grants to widen or add.</summary>
    public sealed record DefinitionGap(RedactedAppRegistration App, List<int> Keys, List<PermissionedDrive> Drives)
    {
        public bool IsEmpty => Keys.Count == 0 && Drives.Count == 0;
    }

    /// <summary>
    /// The provisioned apps <see cref="GrantWhatDefinitionsDeclareAsync"/> would give something, and what.  Not a revoked
    /// one: rewriting its grant would lift the revocation.  Nor one without its drives (<see cref="AppsWithoutTheirDrivesAsync"/>),
    /// as for every step that touches an app's grants.  Drive grants only on drives the app owns that are there.
    /// </summary>
    public async Task<List<DefinitionGap>> AppsBehindTheirDefinitionsAsync(IOdinContext odinContext)
    {
        var uninstalled = await uninstalledApps.GetAsync();
        var absentBrowserMade = await AbsentBrowserMadeDrivesAsync();
        var withoutDrives = AppsWaitingFor(absentBrowserMade).Union(uninstalled).ToHashSet();
        var drives = await DeclaredDrivesAsync();
        return PlatformApps.Provisioned
            .Where(definition => !withoutDrives.Contains(definition.AppId))
            .Join(await appRegistrationService.GetRegisteredAppsAsync(odinContext),
                definition => definition.AppId, app => app.AppId.Value,
                (definition, app) => Gap(definition, app, drives))
            .Where(gap => !gap.IsEmpty)
            .ToList();
    }

    private async Task<HashSet<Guid>> AbsentDrivesAsync() =>
        AbsentDrives(await uninstalledApps.GetAsync(), await AbsentBrowserMadeDrivesAsync());

    // The drives the definitions grant that are there, as stored: whose app owns each, and whether it is zero knowledge
    // (an owner may have moved one, or made it private)
    private async Task<Dictionary<Guid, StorageDrive>> DeclaredDrivesAsync()
    {
        var drives = new Dictionary<Guid, StorageDrive>();
        foreach (var alias in PlatformApps.Provisioned.SelectMany(a => a.Grants).Select(g => g.Drive.Alias.Value).Distinct())
        {
            if (await driveManager.GetDriveAsync(alias) is { } drive)
            {
                drives[alias] = drive;
            }
        }

        return drives;
    }

    // The first drive whose grant would be made from the master key and has no master-key copy: rebuilding the grant
    // would throw for it
    private async Task<Guid?> DriveWithoutMasterKeyCopyAsync(IEnumerable<PermissionedDrive> drives)
    {
        foreach (var d in drives)
        {
            var drive = await driveManager.GetDriveAsync(d.Drive.Alias);
            if (drive != null && drive.GrantCarriesStorageKey(d.Permission) && drive.MasterKeyEncryptedStorageKey == null)
            {
                return drive.Id;
            }
        }

        return null;
    }

    // Nothing for a revoked app: rewriting its grant would lift the revocation.  Only on drives the app owns, as
    // restore-grants: another app's drive it may have given up itself (drop-grants), or never been given (a reinstalled
    // app's drives go to other apps only as their clients ask).  On a zero-knowledge drive no new grant and no added Read:
    // an app gets those when the owner's browser makes the drive, or asks for them, and the key only from the owner's
    // browser; the rest of a widening needs neither
    private static DefinitionGap Gap(AppDefinition definition, RedactedAppRegistration app,
        IReadOnlyDictionary<Guid, StorageDrive> declaredDrives)
    {
        if (app.IsRevoked)
        {
            return new DefinitionGap(app, [], []);
        }

        var held = app.Grant.DriveGrants.GroupBy(g => g.PermissionedDrive.Drive)
            .ToDictionary(g => g.Key, g => g.Select(d => d.PermissionedDrive).ToList());
        var drives = new List<PermissionedDrive>();
        foreach (var declared in definition.Grants)
        {
            if (!declaredDrives.TryGetValue(declared.Drive.Alias.Value, out var drive) || !CallingApp.Owns(drive.AppId, app.AppId))
            {
                continue;
            }

            var heldOnDrive = held.GetValueOrDefault(declared.Drive) ?? [];
            var heldPermission = heldOnDrive.Aggregate(DrivePermission.None, (p, d) => p | d.Permission);
            var wanted = declared.Permission;
            if (drive.IsZeroKnowledge)
            {
                wanted = heldOnDrive.Count == 0 ? DrivePermission.None
                    : wanted & ~DrivePermission.Read & ~DrivePermission.ConditionalTemporalRead | heldPermission;
            }

            if (heldPermission.WidenedTo(wanted) is { } widened)
            {
                drives.Add(new PermissionedDrive
                {
                    Drive = declared.Drive,
                    Permission = widened,
                    TemporalReadWindowSeconds = TemporalRead.WindowKept(heldOnDrive, declared.TemporalReadWindowSeconds)
                });
            }
        }

        return new DefinitionGap(app, definition.Permissions.Keys.Except(HeldKeys(app)).ToList(), drives);
    }

    private static IEnumerable<int> HeldKeys(RedactedAppRegistration app) => app.Grant.PermissionSet?.Keys ?? [];
}
