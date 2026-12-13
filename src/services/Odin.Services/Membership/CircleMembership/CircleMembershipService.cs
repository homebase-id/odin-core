using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.Util;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Authorization.Apps;
using Odin.Services.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections;
using Odin.Services.Membership.Connections.Requests;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Membership.CircleMembership;

/// <summary>
/// Manages circle definitions and their membership.
/// Note, the list of domains in a circle is a cache, the source of truth is with
/// the IdentityConnectionRegistration or YouAuthDomainRegistration.
/// </summary>
public class CircleMembershipService(
    CircleDefinitionService circleDefinitionService,
    ExchangeGrantService exchangeGrantService,
    ILogger<CircleMembershipService> logger,
    IMediator mediator,
    IdentityDatabase db,
    TenantContext tenantContext)
{
    public async Task Temp_ReconcileCircleAndAppGrants()
    {
        await using var tx = await db.BeginStackedTransactionAsync();

        logger.LogInformation("Migrating Circle Grants");

        var allCircleMembers = await db.CircleMemberCached.GetAllCirclesAsync();
        foreach (var cmr in allCircleMembers)
        {
            var storageData = CircleMemberStorageData.From(cmr);

            //convert the driveId to the alias
            var updatedDriveIdList = storageData.CircleGrant.KeyStoreKeyEncryptedDriveGrants.Select(g => new DriveGrant
            {
                DriveId = g.PermissionedDrive.Drive.Alias,
                PermissionedDrive = g.PermissionedDrive, // keep for now
                KeyStoreKeyEncryptedStorageKey = g.KeyStoreKeyEncryptedStorageKey
            });
            
            storageData.CircleGrant.KeyStoreKeyEncryptedDriveGrants = updatedDriveIdList.ToList();
            cmr.data = OdinSystemSerializer.Serialize(storageData).ToUtf8ByteArray();
            await db.CircleMemberCached.UpsertAsync(cmr);
        }

        logger.LogInformation("Migrating App Grants");
        var allAppGrants = await db.AppGrantsCached.GetAllAsync();
        foreach (var appGrant in allAppGrants)
        {
            var storageData = OdinSystemSerializer.Deserialize<AppCircleGrant>(appGrant.data.ToStringFromUtf8Bytes());
            
            var updatedAppGrantDriveIdList = storageData.KeyStoreKeyEncryptedDriveGrants.Select(g => new DriveGrant
            {
                DriveId = g.PermissionedDrive.Drive.Alias,
                PermissionedDrive = g.PermissionedDrive, // keep for now
                KeyStoreKeyEncryptedStorageKey = g.KeyStoreKeyEncryptedStorageKey
            });
            
            storageData.KeyStoreKeyEncryptedDriveGrants= updatedAppGrantDriveIdList.ToList();
            appGrant.data = OdinSystemSerializer.Serialize(storageData).ToUtf8ByteArray();

            await db.AppGrantsCached.UpsertAsync(appGrant);
        }

        tx.Commit();
    }
    
    
    /// <summary>
    /// Removes a drive from every circle definition, circle-member grant (identity or YouAuth domain) and app grant.
    /// These rows are where connections hold their circle and app grants, so this covers them too.  For the owner console,
    /// or the app that owns the drive deleting it (DriveDeletionService checks which first, #2248).
    /// </summary>
    public async Task RemoveDriveFromAllGrantsAsync(Guid driveId, IOdinContext odinContext)
    {
        odinContext.Caller.AssertCallerIsOwner();

        await using var tx = await db.BeginStackedTransactionAsync();

        foreach (var circle in await circleDefinitionService.GetCirclesAsync())
        {
            var kept = circle.DriveGrants?.Where(g => g.PermissionedDrive.Drive.Alias != driveId).ToList();
            if (kept != null && kept.Count != circle.DriveGrants!.Count())
            {
                // Unvalidated: a circle that granted only this drive is left granting nothing, which a definition
                // may not be created as, but which keeps its members until the owner edits or deletes it.
                circle.DriveGrants = kept;
                await circleDefinitionService.UpdateAsync(circle, skipValidation: true);
            }
        }

        await UpdateMemberAndAppDriveGrantsAsync(grants => grants?.RemoveAll(g => g.DriveId == driveId) > 0);

        tx.Commit();
    }

    /// <summary>
    /// Takes a drive's storage key off every circle-member grant (identity or YouAuth domain) and app grant, keeping the
    /// permission: the drive went zero knowledge and kept its key (docs/zero-knowledge-drive-api-plan.md, 3.3).  Circle
    /// definitions hold requests, not keys.
    /// </summary>
    public async Task RemoveStorageKeyFromAllGrantsAsync(Guid driveId, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        await using var tx = await db.BeginStackedTransactionAsync();
        await UpdateMemberAndAppDriveGrantsAsync(grants => DriveGrant.RemoveStorageKey(grants, driveId));
        tx.Commit();
    }

    /// <summary>
    /// Applies <paramref name="update"/> to the drive grants of every circle-member grant (identity or YouAuth domain)
    /// and app grant, saving each row it changed.  The caller holds the transaction.
    /// </summary>
    private async Task UpdateMemberAndAppDriveGrantsAsync(Func<List<DriveGrant>, bool> update)
    {
        foreach (var member in await db.CircleMemberCached.GetAllCirclesAsync())
        {
            var storageData = CircleMemberStorageData.From(member);
            if (update(storageData.CircleGrant?.KeyStoreKeyEncryptedDriveGrants))
            {
                member.data = OdinSystemSerializer.Serialize(storageData).ToUtf8ByteArray();
                await db.CircleMemberCached.UpsertAsync(member);
            }
        }

        foreach (var appGrant in await db.AppGrantsCached.GetAllAsync())
        {
            var grant = OdinSystemSerializer.Deserialize<AppCircleGrant>(appGrant.data.ToStringFromUtf8Bytes());
            if (update(grant.KeyStoreKeyEncryptedDriveGrants))
            {
                appGrant.data = OdinSystemSerializer.Serialize(grant).ToUtf8ByteArray();
                await db.AppGrantsCached.UpsertAsync(appGrant);
            }
        }
    }

    /// <summary>
    /// Deletes a domain's membership rows of one type only, so signing in through YouAuth doesn't delete the
    /// identity's circles: <see cref="ReconcileMemberCirclesAsync"/> with no grants.
    /// </summary>
    public Task DeleteMemberFromAllCirclesAsync(AsciiDomainName domainName, DomainType domainType) =>
        ReconcileMemberCirclesAsync(domainName, domainType, new Dictionary<Guid, CircleGrant>());

    /// <summary>
    /// Makes a domain's membership rows of one type match its circle grants: rows of circles no longer granted
    /// are deleted, the rest written with the current grant when it differs from the row's.  A kept row keeps
    /// the member's sealed share key (docs/selective-share-plan.md), which a delete and re-insert would take.  A
    /// circle whose row for this name is held by the other domain type is left alone.
    /// </summary>
    public async Task ReconcileMemberCirclesAsync(AsciiDomainName domainName, DomainType domainType,
        IReadOnlyDictionary<Guid, CircleGrant> circleGrants)
    {
        var memberId = OdinId.ToHashId(domainName);

        await using var tx = await db.BeginStackedTransactionAsync();
        // Each row of this name: its own type's to keep or delete, the other type's to leave alone
        var existing = new Dictionary<Guid, (bool OwnType, byte[] Data)>();
        foreach (var row in await db.CircleMemberCached.GetMemberCirclesAndDataAsync(memberId))
        {
            var ownType = CircleMemberStorageData.From(row).DomainType == domainType;
            existing[row.circleId] = (ownType, row.data);
            if (ownType && !circleGrants.ContainsKey(row.circleId))
            {
                await db.CircleMemberCached.DeleteAsync(row.circleId, memberId);
            }
        }

        foreach (var (circleId, circleGrant) in circleGrants)
        {
            var record = ToMemberRecord(circleId, domainName, circleGrant, domainType);

            // Most saves change nothing here, since the grants were read from these same rows
            if (existing.TryGetValue(circleId, out var row) && (!row.OwnType || row.Data.SequenceEqual(record.data)))
            {
                continue;
            }

            if (!existing.ContainsKey(circleId))
            {
                await AssertCircleTakesMemberAsync(circleId, memberId);
            }

            await db.CircleMemberCached.UpsertAsync(record);
        }

        tx.Commit();
    }

    /// <summary>
    /// Deletes every membership row of a circle, whoever holds it.  For a circle being deleted outright,
    /// once the records that are the source of truth no longer name it.
    /// </summary>
    public async Task DeleteAllMembersOfCircleAsync(Guid circleId)
    {
        var rows = await db.CircleMemberCached.GetCircleMembersAsync(circleId);
        if (rows.Count > 0)
        {
            await db.CircleMemberCached.RemoveCircleMembersAsync(circleId, rows.Select(r => r.memberId).ToList());
        }
    }

    public async Task<IEnumerable<CircleGrant>> GetCirclesGrantsByDomainAsync(AsciiDomainName domainName, DomainType domainType)
    {
        var records =
            await db.CircleMemberCached.GetMemberCirclesAndDataAsync(OdinId.ToHashId(domainName));
        var circleMemberRecords = records.Select(CircleMemberStorageData.From);
        return circleMemberRecords.Where(r => r.DomainType == domainType).Select(r => r.CircleGrant);
    }

    public async Task<List<CircleDomainResult>> GetDomainsInCircleAsync(GuidId circleId, IOdinContext odinContext, bool overrideHack = false)
    {
        //TODO: need to figure out how to enforce this even when the call is
        //coming from EstablishConnection (i.e. we need some form of pre-authorized token)
        if (!overrideHack)
        {
            await AssertCallerMayReadMembersAsync(circleId, odinContext);
        }

        var memberBytesList = await db.CircleMemberCached.GetCircleMembersAsync(circleId);
        var result = memberBytesList.Select(item =>
        {
            var data = CircleMemberStorageData.From(item);
            return new CircleDomainResult()
            {
                DomainType = data.DomainType,
                Domain = data.DomainName,
                CircleGrant = data.CircleGrant.Redacted()
            };
        }).ToList();

        return result;
    }

    /// <summary>
    /// Who may see who is in a circle: an app holding <c>ReadCircleMembership</c>, any circle; otherwise the owner,
    /// or the app that owns the circle, which may always see who is in its own circles.
    /// </summary>
    /// <remarks>
    /// An app without the key is refused (403) for a circle that doesn't exist too, so the answer
    /// doesn't tell it which circle ids exist (<see cref="GetCircleCallerMayManageAsync"/>).
    /// </remarks>
    public async Task AssertCallerMayReadMembersAsync(GuidId circleId, IOdinContext odinContext)
    {
        if (odinContext.PermissionsContext.HasPermission(PermissionKeys.ReadCircleMembership))
        {
            return;
        }

        await GetCircleCallerMayManageAsync(circleId, "list the members of", odinContext);
    }

    public async Task AddCircleMemberAsync(Guid circleId, AsciiDomainName domainName, CircleGrant circleGrant, DomainType domainType)
    {
        var record = ToMemberRecord(circleId, domainName, circleGrant, domainType);
        await AssertCircleTakesMemberAsync(circleId, record.memberId);
        await db.CircleMemberCached.UpsertAsync(record);
    }

    /// <summary>
    /// Every path that adds a member writes their row here, in the transaction of the change, so a refusal undoes it.  An
    /// individual circle takes one member (docs/file-access.md, "Sharing with one person").
    /// </summary>
    private async Task AssertCircleTakesMemberAsync(Guid circleId, Guid memberId)
    {
        if ((await db.CircleCached.GetAsync(circleId))?.Designation == (int)CircleDesignation.Individual)
        {
            await circleDefinitionService.AssertIndividualHasOneMemberAsync(circleId, memberId);
        }
    }

    private static CircleMemberRecord ToMemberRecord(Guid circleId, AsciiDomainName domainName, CircleGrant circleGrant,
        DomainType domainType) => new()
    {
        circleId = circleId,
        memberId = OdinId.ToHashId(domainName),
        data = OdinSystemSerializer.Serialize(new CircleMemberStorageData
        {
            DomainType = domainType,
            DomainName = domainName,
            CircleGrant = circleGrant
        }).ToUtf8ByteArray()
    };

    // Grants

    public async Task<CircleGrant> CreateCircleGrantAsync(SensitiveByteArray keyStoreKey, CircleDefinition def,
        IStorageKeySource storageKeySource,
        IOdinContext odinContext)
    {
        if (null == def)
        {
            throw new OdinSystemException("Invalid circle definition");
        }

        //map the exchange grant to a structure that matches ICR
        //(the KeyStore wrapper is discarded, so no master key wrap is needed here)
        var grant = await exchangeGrantService.CreateExchangeGrantAsync(keyStoreKey, def.Permissions, def.DriveGrants,
            storageKeySource, masterKey: null, icrKey: null);
        return new CircleGrant()
        {
            CircleId = def.Id,
            KeyStoreKeyEncryptedDriveGrants = grant.DriveGrants,
            PermissionSet = grant.PermissionSet
        };
    }

    public async Task<Dictionary<Guid, CircleGrant>> CreateCircleGrantListAsync(
        SensitiveByteArray keyStoreKey,
        List<GuidId> circleIds,
        IStorageKeySource storageKeySource,
        IOdinContext odinContext)
    {
        var deduplicated = circleIds.Distinct().ToList();

        if (deduplicated.Count() != circleIds.Count())
        {
            logger.LogError("CreateCircleGrantList had duplicate entries. [{circleIds}]", string.Join(",", circleIds));
        }

        var circleGrants = new Dictionary<Guid, CircleGrant>();

        foreach (var id in deduplicated)
        {
            var def = await GetCircleAsync(id, odinContext);

            if (def == null)
            {
                throw new OdinSystemException($"Missing circle Id {id}");
            }

            var cg = await this.CreateCircleGrantAsync(keyStoreKey, def, storageKeySource, null);


            if (!circleGrants.TryAdd(id.Value, cg))
            {
                logger.LogError("CreateCircleGrantList attempted to insert duplicate key [{keyValue}]", id.Value);
            }
        }

        return circleGrants;
    }

    public async Task<(Dictionary<Guid, KeyStore> exchangeGrants, List<GuidId> enabledCircles)> MapCircleGrantsToExchangeGrantsAsync(
        AsciiDomainName domainName,
        List<CircleGrant> circleGrants,
        IOdinContext odinContext)
    {
        //TODO: this code needs to be refactored to avoid all the mapping

        // Map CircleGrants to Exchange Grants
        // Note: remember that all connected users are added to a system
        // circle; this circle has grants to all drives marked allowAnonymous == true

        var grants = new Dictionary<Guid, KeyStore>();
        var enabledCircles = new List<GuidId>();
        foreach (var cg in circleGrants)
        {
            var (enabled, exists) = await CircleIsEnabledAsync(cg.CircleId);             
            if (enabled)
            {
                enabledCircles.Add(cg.CircleId);
                grants.Add(cg.CircleId, new KeyStore()
                {
                    Created = 0,
                    Modified = 0,
                    IsRevoked = false, //TODO

                    DriveGrants = cg.KeyStoreKeyEncryptedDriveGrants,
                    KeyStoreKeyEncryptedIcrKey = null, //not required since this is not being created for the owner
                    MasterKeyEncryptedKeyStoreKey = null, //not required since this is not being created for the owner
                    PermissionSet = cg.PermissionSet
                });
            }
            else
            {
                if (!exists)
                {
                    logger.LogInformation("Caller [{callingIdentity}] has been granted circleId:[{circleId}], which no longer exists",
                        odinContext.Caller.OdinId, cg.CircleId);
                }
            }
        }

        if (logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var grant in grants.Values)
            {
                var redacted = grant.Redacted();
                var dg = redacted.DriveGrants == null ? "none" : string.Join("|", redacted.DriveGrants);
                logger.LogDebug("domain name (caller) {callingIdentity} granted drives: [{g}]", domainName, dg);
            }
        }

        return (grants, enabledCircles);
    }

    // Definitions

    /// <summary>
    /// Creates a circle definition
    /// </summary>
    public async Task CreateCircleDefinitionAsync(CreateCircleRequest request, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();
        await circleDefinitionService.CreateAsync(request);

        await mediator.Publish(new CircleDefinitionChangedNotification
        {
            OdinContext = odinContext,
            CircleId = request.Id,
            Change = CircleDefinitionChangeType.Created,
        });
    }

    /// <summary>
    /// The circle a slug already names answers a create for it only when it is the kind asked for: a slug's ordinary
    /// circle answering a request for an individual one would share "with one person" with all of its members, and a
    /// hand-filled one answering for one every connection joins would leave the sharers it is for outside.
    /// </summary>
    private static CircleDefinition SameKind(CircleDefinition existing, CreateAppCircleRequest request) =>
        existing.Designation == request.Designation && existing.GrantOn == request.GrantOn
            ? existing
            : throw new OdinClientException($"Slug {request.Slug} names a {existing.Designation} circle enrolling {existing.GrantOn}, " +
                                            $"not a {request.Designation} one enrolling {request.GrantOn}", OdinClientErrorCode.CircleSlugTaken);

    /// <summary>
    /// Creates a circle owned by the calling app, and returns the id the server picked for it.
    /// </summary>
    /// <remarks>
    /// No permission key: an app is the owner acting, and the circle is its own.  What it may put on the circle is
    /// bounded by what it already has, so creating one is never a way to hand out more -- drive access only as far as
    /// it holds it itself, and on a drive it does not own only Read with the storage key
    /// (<see cref="CircleDefinitionService.AssertAppMayGrantDrivesAsync"/>); permission keys only ones it holds -- and
    /// the circle is granted by hand (<see cref="CircleGrantOn.None"/>), or to every connection as it connects
    /// (<see cref="CircleGrantOn.Connect"/>), held to the deposit-only rule.  The id is the server's, so a
    /// deleted circle's id, which leftover deposits and enrollments may still name, is never reused.
    /// <para>
    /// Idempotent on <see cref="CreateAppCircleRequest.Slug"/> (#1939): a circle the app already holds under that
    /// slug is returned as it is, so every device of the app can run the same setup.  Looked up before the checks
    /// on what the circle grants -- returning a circle the app already owns hands out nothing new.  Two devices
    /// racing for one slug both pass the lookup; the unique index stops the second insert, which then re-reads.
    /// </para>
    /// </remarks>
    public async Task<Guid> CreateAppCircleAsync(CreateAppCircleRequest request, IOdinContext odinContext)
    {
        odinContext.Caller.AssertCallerIsOwner();

        // The owner console's circles are the owner's; its token must not create them as an app.
        var appId = odinContext.Caller.OdinClientContext?.AppId?.Value;
        if (appId == null || OwnerConsoleApp.IsOwnerConsole(appId))
        {
            throw new OdinSecurityException("Only an app can create a circle it owns");
        }

        request.AssertKind(odinContext.PermissionsContext.HasPermission(PermissionKeys.ReadConnections));
        if (request.Id.HasValue)
        {
            throw new OdinClientException("An app names a circle's id at its install only; here it finds its circle by slug",
                OdinClientErrorCode.ArgumentError);
        }

        if (request.Slug.HasValue)
        {
            var existing = await circleDefinitionService.GetCircleByAppSlugAsync(appId.Value, request.Slug);
            if (existing != null)
            {
                return SameKind(existing, request).Id;
            }
        }

        await AssertAppMayGrantAsync(appId.Value, request.Permissions, request.DriveGrants, odinContext);

        var create = CreateCircleRequest.ForApp(appId.Value, request);
        try
        {
            await circleDefinitionService.CreateAsync(create);
        }
        catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.CircleSlugTaken &&
                                            request.Slug.HasValue)
        {
            // Another device made it between the lookup and here: it is the circle this call asked for.
            var winner = await circleDefinitionService.GetCircleByAppSlugAsync(appId.Value, request.Slug);
            if (winner == null)
            {
                throw;
            }

            return SameKind(winner, request).Id;
        }

        await mediator.Publish(new CircleDefinitionChangedNotification
        {
            OdinContext = odinContext,
            CircleId = create.Id,
            Change = CircleDefinitionChangeType.Created,
        });

        return create.Id;
    }

    /// <summary>
    /// Gets a list of all circle definitions
    /// </summary>
    public async Task<IEnumerable<CircleDefinition>> GetCircleDefinitions(IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadCircleMembership);
        var circles = await circleDefinitionService.GetCirclesAsync();

        // Null AppId means the owner's own circle. An app cannot enrol anyone into one
        // (CircleNetworkService.EnrollInCircleInternalAsync), so offering it would only be a choice that
        // fails; the owner console is scoped to no app and keeps seeing everything.  Behind a tenant flag
        // (off by default) because it also changes what every existing app screen that lists circles sees.
        if ((tenantContext.Settings?.HideOwnerCirclesFromApps ?? false) &&
            odinContext.Caller.OdinClientContext?.AppId != null)
        {
            circles = circles.Where(c => !OwnerConsoleApp.IsOwnerConsole(c.AppId)).ToList();
        }

        return circles;
    }

    public async Task<CircleDefinition> GetCircleAsync(GuidId circleId, IOdinContext odinContext)
    {
        odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadCircleMembership);
        return await circleDefinitionService.GetCircleAsync(circleId);
    }

    public async Task AssertValidDriveGrantsAsync(IEnumerable<DriveGrantRequest> driveGrants)
    {
        await circleDefinitionService.AssertValidDriveGrantsAsync(driveGrants);
    }

    /// <summary>
    /// What an app may put on a circle of its own, created or updated: permission keys it holds, and drive access as
    /// <see cref="CircleDefinitionService.AssertAppMayGrantDrivesAsync"/> bounds it.
    /// </summary>
    private async Task AssertAppMayGrantAsync(Guid appId, PermissionSet permissions, IEnumerable<DriveGrantRequest> driveGrants,
        IOdinContext odinContext)
    {
        var notHeld = (permissions?.Keys ?? [])
            .Where(key => !odinContext.PermissionsContext.HasPermission(key))
            .ToList();
        if (notHeld.Count > 0)
        {
            throw new OdinSecurityException(
                $"App {appId} cannot grant permission keys it does not hold: {string.Join(", ", notHeld)}");
        }

        await circleDefinitionService.AssertAppMayGrantDrivesAsync(driveGrants, appId, odinContext);
    }

    /// <summary>
    /// Throws unless this caller may write <paramref name="update"/> over the circle it names: the owner console any
    /// circle; an app only one it owns (#2243), and only with what it could create one with
    /// (<see cref="CreateAppCircleAsync"/>).
    /// </summary>
    /// <remarks>
    /// Bounded when the definition is written, as at creation, for the confused-deputy reason
    /// (docs/security-model.md, "No confused deputy"): the owner's next grant mints whatever the definition says with
    /// the master key in scope.  The whole definition is bounded, not only what changes: the app re-grants every
    /// member out of what it holds, so a circle the owner adopted into the app
    /// (<c>CircleNetworkService.SetCircleOwningAppAsync</c>) granting more than the app holds stays the owner's to
    /// change, even to rename.
    /// <para>
    /// Its kind changes only between kinds an app can create, so an adopted circle keeps one the owner chose (Recovery
    /// enrols at the review so nobody unvetted joins it), and a circle the app tree declares keeps the tree's.
    /// </para>
    /// </remarks>
    public async Task AssertCallerMayUpdateAsync(CircleDefinition update, IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(update, nameof(update));
        if (odinContext.Caller.HasMasterKey)
        {
            return;
        }

        // The circle names the calling app once this returns
        var existing = CircleDefinitionService.FromRecord(await GetCircleCallerMayManageAsync(update.Id, "update", odinContext));

        if (existing.Designation != update.Designation || existing.GrantOn != update.GrantOn)
        {
            // Each half only when it changes: an unchanged Connect needs no ReadConnections to keep.  A kind the owner
            // gave a circle adopted into the app stays the owner's; the kind of a circle the platform declares for the
            // app is the app's own, as of any circle it made
            if (existing.Designation != update.Designation)
            {
                if (!existing.IsTreeDeclared)
                {
                    CreateAppCircleRequest.AssertDesignation(existing.Designation);
                }

                CreateAppCircleRequest.AssertDesignation(update.Designation);
            }

            if (existing.GrantOn != update.GrantOn)
            {
                if (!existing.IsTreeDeclared)
                {
                    CreateAppCircleRequest.AssertGrantOn(existing.GrantOn, readsConnections: true);
                }

                CreateAppCircleRequest.AssertGrantOn(update.GrantOn,
                    odinContext.PermissionsContext.HasPermission(PermissionKeys.ReadConnections));
            }
        }

        await AssertAppMayGrantAsync(existing.AppId!.Value, update.Permissions, update.DriveGrants, odinContext);
    }

    /// <summary>
    /// Deletes a circle even though it has members: every member row goes -- identity and YouAuth domain --
    /// and then the definition. Grants a member holds through the circle on its connection record are the
    /// caller's to remove first (<c>CircleNetworkService.RemoveAppFromAllConnectionsAsync</c>).  Part of
    /// uninstalling <paramref name="uninstallingAppId"/>, which may take its own declared circles
    /// (<see cref="CircleDefinitionService.AssertDeletableAsync(GuidId, Guid?)"/>).
    /// </summary>
    public async Task DeleteCircleAndMembersAsync(GuidId circleId, Guid uninstallingAppId, IOdinContext odinContext)
    {
        odinContext.Caller.AssertHasMasterKey();

        await using var tx = await db.BeginStackedTransactionAsync();
        await DeleteAllMembersOfCircleAsync(circleId);
        await circleDefinitionService.DeleteAsync(circleId, uninstallingAppId);
        tx.Commit();
    }

    /// <summary>
    /// Deletes a circle that has no members.
    /// </summary>
    /// <remarks>
    /// The owner console may delete any circle but a system app's declared one; an app only one it owns, its declared
    /// ones included.  See <see cref="AssertCallerMayManageCircleAsync"/> and
    /// <see cref="CircleDefinitionService.AssertDeletableAsync(GuidId, Guid?)"/>.
    /// </remarks>
    public async Task DeleteAsync(GuidId circleId, IOdinContext odinContext)
    {
        await AssertCallerMayManageCircleAsync(circleId, "delete", odinContext);
        await circleDefinitionService.DeleteAsync(circleId, DeletingAppId(circleId, odinContext));
    }

    // Null for the owner; else the app asking, which AssertCallerMayManageCircleAsync has checked owns the circle
    private static Guid? DeletingAppId(GuidId circleId, IOdinContext odinContext) =>
        odinContext.Caller.HasMasterKey ? null : CallingAppId(circleId, "delete", odinContext);

    /// <summary>
    /// Throws unless this caller may delete this circle once it has no members -- the question to ask
    /// before stripping its members, which <see cref="DeleteAsync"/> only answers after.
    /// </summary>
    public async Task AssertCallerMayDeleteAsync(GuidId circleId, IOdinContext odinContext)
    {
        await AssertCallerMayManageCircleAsync(circleId, "delete", odinContext);
        await circleDefinitionService.AssertDeletableAsync(circleId, DeletingAppId(circleId, odinContext));
    }

    /// <summary>
    /// Drops these domains' membership rows for one circle.  For a YouAuth domain the row is the grant
    /// itself -- <c>YouAuthDomainRegistrationService.SaveRegistrationAsync</c> moves grants into the
    /// rows and keeps no copy -- so this is the whole of revoking it.
    /// </summary>
    public async Task RemoveCircleMembersAsync(GuidId circleId, IEnumerable<AsciiDomainName> domainNames)
    {
        var memberIds = domainNames.Select(d => OdinId.ToHashId(d)).ToList();
        if (memberIds.Count > 0)
        {
            await db.CircleMemberCached.RemoveCircleMembersAsync(circleId, memberIds);
        }
    }

    /// <summary>
    /// Disables a circle without removing it.  The grants provided by the circle will not be available to the members
    /// </summary>
    /// <remarks>
    /// The owner console may disable any circle; an app only one it owns.  See
    /// <see cref="AssertCallerMayManageCircleAsync"/>.
    /// </remarks>
    public Task DisableCircleAsync(GuidId circleId, IOdinContext odinContext) =>
        SetDisabledAsync(circleId, true, odinContext);

    /// <summary>
    /// Enables a circle
    /// </summary>
    public Task EnableCircleAsync(GuidId circleId, IOdinContext odinContext) =>
        SetDisabledAsync(circleId, false, odinContext);

    private async Task SetDisabledAsync(GuidId circleId, bool disabled, IOdinContext odinContext)
    {
        await AssertCallerMayManageCircleAsync(circleId, disabled ? "disable" : "enable", odinContext);
        await circleDefinitionService.SetDisabledAsync(circleId, disabled);

        await mediator.Publish(new CircleDefinitionChangedNotification
        {
            OdinContext = odinContext,
            CircleId = circleId.Value,
            Change = disabled ? CircleDefinitionChangeType.Disabled : CircleDefinitionChangeType.Enabled,
        });
    }

    /// <summary>
    /// Who may enable, disable or delete a circle: the owner console (master key) any circle; otherwise the
    /// owner acting through an app, and only on a circle that app owns.
    /// </summary>
    /// <remarks>
    /// No permission key: an app is the owner acting, and owning the circle is the whole of its
    /// authority over it.  An owner-console circle (no AppId, or the owner console's) is never an
    /// app's.
    /// </remarks>
    private async Task AssertCallerMayManageCircleAsync(GuidId circleId, string action, IOdinContext odinContext)
    {
        if (odinContext.Caller.HasMasterKey)
        {
            return;
        }

        var callerAppId = CallingAppId(circleId, action, odinContext);

        var circle = await circleDefinitionService.GetCircleAsync(circleId);
        if (null == circle)
        {
            throw new OdinClientException($"Circle {circleId} does not exist", OdinClientErrorCode.CircleNotFound);
        }

        AssertCircleIsTheApps(circleId, circle.AppId, callerAppId, action);
    }

    /// <summary>
    /// <see cref="AssertCallerMayManageCircleAsync"/>'s rule, returning the circle, for the newer paths (member
    /// lists, Selective Share's keys) that don't tell an app which circle ids exist.
    /// </summary>
    /// <remarks>
    /// An app gets the same 403 for a circle that doesn't exist as for one it doesn't own; only the owner console
    /// is told a circle doesn't exist.
    /// </remarks>
    internal async Task<CircleRecord> GetCircleCallerMayManageAsync(GuidId circleId, string action, IOdinContext odinContext)
    {
        OdinValidationUtils.AssertNotNull(circleId, nameof(circleId));
        var circle = await db.CircleCached.GetAsync(circleId);
        if (odinContext.Caller.HasMasterKey)
        {
            return circle ?? throw new OdinClientException($"Circle {circleId} does not exist", OdinClientErrorCode.CircleNotFound);
        }

        var callerAppId = CallingAppId(circleId, action, odinContext);
        if (circle == null)
        {
            throw new OdinSecurityException($"App {callerAppId} cannot {action} circle {circleId}");
        }

        AssertCircleIsTheApps(circleId, circle.AppId, callerAppId, action);
        return circle;
    }

    private static Guid CallingAppId(GuidId circleId, string action, IOdinContext odinContext) =>
        CallingApp.Id(odinContext, $"Caller cannot {action} circle {circleId}; it is not an app");

    internal static void AssertCircleIsTheApps(GuidId circleId, Guid? circleAppId, Guid callerAppId, string action)
    {
        // The caller is already known to be an app (no master key); an owner circle is never an app's (CallingApp.Owns)
        if (!CallingApp.Owns(circleAppId, callerAppId))
        {
            throw new OdinSecurityException(
                $"App {callerAppId} cannot {action} circle {circleId}; it belongs to {circleAppId?.ToString() ?? "the owner"}");
        }
    }

    private async Task<(bool enabled, bool exists)> CircleIsEnabledAsync(GuidId circleId)
    {
        var circle = await circleDefinitionService.GetCircleAsync(circleId);
        var exists = circle != null;
        var enabled = exists && !circle.Disabled;
        return (enabled, exists);
    }
}