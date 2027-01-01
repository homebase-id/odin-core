using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Concurrency;
using Odin.Core.Storage.Database.Identity;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.AppNotifications.SystemNotifications;
using Odin.Services.Apps;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Drives.Shares;
using Odin.Services.EncryptionKeyService;
using Odin.Services.JobManagement;
using Odin.Services.Mediator;
using Odin.Services.Membership.CircleMembership;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections.Requests;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Odin.Services.Util;
using Odin.Services.Apps.Platform;
using Permissions_PermissionSet = Odin.Services.Authorization.Permissions.PermissionSet;

namespace Odin.Services.Membership.Connections
{
    /// <summary>
    /// Establishes connections between individuals
    /// </summary>
    public class CircleNetworkService(
        ILogger<CircleNetworkService> logger,
        INodeLock nodeLock,
        ExchangeGrantService exchangeGrantService,
        TenantContext tenantContext,
        IAppRegistrationService appRegistrationService,
        CircleMembershipService circleMembershipService,
        IMediator mediator,
        CircleDefinitionService circleDefinitionService,
        IDriveManager driveManager,
        PublicPrivateKeyService publicPrivateKeyService,
        CircleNetworkStorage circleNetworkStorage,
        PeerOutbox peerOutbox,
        OdinContextCache odinContextCache,
        IdentityDatabase db,
        IJobManager jobManager)
        : INotificationHandler<AppRegistrationChangedNotification>
    {
        /// <summary>
        /// Creates a <see cref="PermissionContext"/> for the specified caller based on their access
        /// </summary>
        public async Task<(PermissionContext permissionContext, List<GuidId> circleIds, IdentityConnectionRegistration icr)> CreateTransitPermissionContextAsync(
            OdinId odinId,
            ClientAuthenticationToken remoteIcrToken,
            IOdinContext odinContext)
        {
            logger.LogDebug("Creating transit permission context for [{odinId}]", odinId);

            var icr = await this.GetIcrAsync(odinId, remoteIcrToken);

            if (!icr.PeerKeyStore?.IsValid() ?? false)
            {
                logger.LogDebug("Creating transit permission context for [{odinId}] - Failed due to invalid access grant", odinId);
                throw new OdinSecurityException("Invalid token")
                {
                    IsRemoteIcrIssue = true
                };
            }

            if (!icr.IsConnected())
            {
                logger.LogDebug("Creating transit permission context for [{odinId}] - Failed due to invalid connection", odinId);
                throw new OdinSecurityException("Invalid connection")
                {
                    IsRemoteIcrIssue = true
                };
            }

            // the peer's token has the key store key in scope - convert any pending
            // deposited grants so they apply to this very request
            if (await TryConvertDepositedGrantsAtPeerAuthAsync(icr, icr.PeerKeyStore!.PeerClientKey, remoteIcrToken, odinContext))
            {
                // saving clears the in-memory grant collections (they live in sibling tables);
                // re-fetch so this request's permission context sees the converted grants
                icr = await this.GetIcrAsync(odinId, remoteIcrToken);
                if (!IsLiveConnection(icr))
                {
                    // disconnected or blocked while the conversion waited its turn
                    throw new OdinSecurityException("Invalid connection")
                    {
                        IsRemoteIcrIssue = true
                    };
                }
            }

            var (permissionContext, enabledCircles) = await CreatePermissionContextInternalAsync(
                icr: icr,
                authToken: remoteIcrToken,
                accessReg: icr.PeerKeyStore!.PeerClientKey,
                applyAppCircleGrants: true,
                odinContext);

            return (permissionContext, enabledCircles, icr);
        }

        /// <summary>
        /// Tries to create caller and permission context for the given OdinId if is connected
        /// </summary>
        public async Task<IOdinContext> TryCreateConnectedYouAuthContextAsync(OdinId odinId, ClientAuthenticationToken authToken,
            ServerHalfOfClientKey accessReg,
            IOdinContext odinContext)
        {
            logger.LogDebug("TryCreateConnectedYouAuthContext for {id}", odinId);

            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);

            // Only return the permissions if the identity is connected.
            if (IsLiveConnection(icr))
            {
                var (permissionContext, enabledCircles) = await CreatePermissionContextInternalAsync(
                    icr: icr,
                    authToken: authToken,
                    accessReg: accessReg,
                    applyAppCircleGrants: false,
                    odinContext: odinContext);


                var transientTempDrive = SystemDriveConstants.TransientTempDrive;
                var transientTempDriveGrant = new DriveGrant()
                {
                    DriveId = transientTempDrive.Alias,
                    PermissionedDrive = new()
                    {
                        Drive = transientTempDrive,
                        Permission = DrivePermission.Write
                    },
                    KeyStoreKeyEncryptedStorageKey = null
                };

                permissionContext.PermissionGroups.Add(
                    "grant_transient_temp_drive_to_connected_youauth_identity",
                    new PermissionGroup(
                        new PermissionSet(new[] { PermissionKeys.UseTransitWrite, PermissionKeys.ReadConnections }),
                        new List<DriveGrant>() { transientTempDriveGrant }, null, null));


                var context = new OdinContext { Caller = ConnectedCaller(icr, enabledCircles, ClientTokenType.Other) };
                context.SetPermissionContext(permissionContext);
                return context;
            }

            return null;
        }

        /// <summary>
        /// The context a connected identity's peer-notification token reads with on this identity's own routes, straight
        /// from their device: Read on each zero-knowledge drive their connection reaches through peer (app circles
        /// included, as on the relay through their own server), and nothing else -- no other drive, no key, no
        /// permission.  The server holds no key to those drives, so it hands out a client-locked file as stored, which
        /// only the member's share key opens; a file kept there unencrypted, and every file's metadata, it reads as the
        /// relay would.  On any other drive the server would decrypt files for the caller, so those stay behind the
        /// relay.  Null when they aren't connected.  Building it converts the connection's pending deposited grants
        /// (a write to the connection), as peer auth does (<see cref="TryConvertDepositedGrantsAtPeerAuthAsync"/>), so
        /// this very read sees the circle.
        /// </summary>
        public async Task<IOdinContext> TryCreatePeerSubscriberReadContextAsync(OdinId odinId, ClientAuthenticationToken authToken,
            ServerHalfOfClientKey accessReg, IOdinContext odinContext)
        {
            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
            if (!IsLiveConnection(icr))
            {
                return null;
            }

            // The token's own half of its key opens the shared secret: what proves it is the token the subscriber was given
            var (keyStoreKey, sharedSecret) = accessReg.DecryptUsingClientAuthenticationToken(authToken);
            keyStoreKey?.Wipe();

            // The token opens the connection's key store key too, so an app's deposit for this member converts here,
            // as on the relay, and this very read sees the circle
            if (await TryConvertDepositedGrantsAtPeerAuthAsync(icr, accessReg, authToken, odinContext))
            {
                icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
                if (!IsLiveConnection(icr))
                {
                    return null;
                }
            }

            var (connectionGrants, enabledCircles) = await ConnectionGrantsAsync(icr, applyAppCircleGrants: true, odinContext);
            var readable = connectionGrants.Values
                .SelectMany(k => k.DriveGrants ?? [])
                .Where(g => g.PermissionedDrive.Permission.HasFlag(DrivePermission.Read))
                .Select(g => g.DriveId)
                .Distinct();

            var grants = new List<DriveGrant>();
            foreach (var driveId in readable)
            {
                var drive = await driveManager.GetDriveAsync(driveId);
                if (drive?.IsZeroKnowledge == true)
                {
                    grants.Add(new DriveGrant
                    {
                        DriveId = drive.Id,
                        PermissionedDrive = new PermissionedDrive { Drive = drive.TargetDriveInfo, Permission = DrivePermission.Read },
                        KeyStoreKeyEncryptedStorageKey = null
                    });
                }
            }

            var context = new OdinContext { Caller = ConnectedCaller(icr, enabledCircles, ClientTokenType.PeerNotificationSubscriber) };
            context.SetPermissionContext(new PermissionContext(
                new Dictionary<string, PermissionGroup>
                {
                    ["peer_subscriber_zero_knowledge_reads"] = new(new Permissions_PermissionSet(), grants, keyStoreKey: null, encryptedIcrKey: null)
                },
                sharedSecretKey: sharedSecret));
            return context;
        }

        /// <summary>Connected, so not blocked, with peer keys still valid: a connection whose callers get its circles' grants.</summary>
        private static bool IsLiveConnection(IdentityConnectionRegistration icr) =>
            icr.IsConnected() && (icr.PeerKeyStore?.IsValid() ?? false);

        /// <summary>A connection's caller, in its enabled circles.</summary>
        private static CallerContext ConnectedCaller(IdentityConnectionRegistration icr, List<GuidId> enabledCircles,
            ClientTokenType tokenType) =>
            new(odinId: icr.OdinId, masterKey: null, securityLevel: SecurityGroupType.Connected, circleIds: enabledCircles,
                tokenType: tokenType)
            {
                IsReviewed = icr.ReviewedAt != null
            };

        /// <summary>
        /// Disconnects you from the specified <see cref="OdinId"/>.
        /// </summary>
        /// <param name="notifyRemote">
        /// When true (the default), the remote identity is notified (best-effort, via the outbox) so
        /// it severs its side of the connection as well. When false, the disconnect is one-sided and
        /// the remote identity keeps its record until it independently reconciles the asymmetry.
        /// </param>
        public async Task<bool> DisconnectAsync(OdinId odinId, IOdinContext odinContext, bool notifyRemote = true)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ManageContacts);

            // A blocked record is not disconnectable, and used to answer 200 having done nothing: the
            // guard below skips its whole body for any status but Connected, and the false it returns
            // was thrown away by the V2 controller. Say so instead. Blocking keeps the connection on
            // purpose, so the way out is RemoveBlockedConnectionAsync, not this.
            var icr = await GetIcrAsync(odinId, odinContext, overrideHack: true, tryUpgradeEncryption: false);
            if (icr.Status == ConnectionStatus.Blocked)
            {
                throw new OdinClientException(
                    "The identity is blocked; unblock it to disconnect, or remove the blocked connection",
                    OdinClientErrorCode.BlockedConnection);
            }

            return await DisconnectInternalAsync(odinId, notifyRemote, odinContext, icr);
        }

        /// <summary>
        /// Handles an inbound notification that the caller has severed their connection with us; we
        /// sever ours in return.  Invoked from the peer perimeter, where the caller's identity has
        /// already been verified, so this does not require the owner's <see cref="PermissionKeys.ManageContacts"/>.
        /// </summary>
        public async Task ReceiveRemoteDisconnectAsync(IOdinContext odinContext)
        {
            // Guard against a stale notification tearing down a re-established connection.
            // The caller's identity is proven by certificate, but their *connection* is proven by an
            // access token that matches our current AccessRegistration. If the connection was severed
            // and later re-established, a break-connection still pending in the caller's outbox carries
            // the old token; that no longer validates, so the perimeter downgrades the caller below
            // Connected. Requiring a connected caller here ensures we only honor a disconnect for the
            // connection instance the caller actually still shares with us.
            odinContext.Caller.AssertCallerIsConnected();
            var caller = odinContext.GetCallerOdinIdOrFail();

            // notifyRemote:false -- the caller initiated this; echoing the notification back would loop.
            await DisconnectInternalAsync(caller, notifyRemote: false, odinContext);
        }

        /// <remarks>
        /// Returns false rather than throwing for a record that is not Connected, which is what the
        /// inbound peer path needs: a blocked identity telling us they disconnected must get a 200 and
        /// keep our block. Refusing it would make their outbox retry a notification that is working as
        /// intended, and an error distinguishable from success would tell them they are blocked.
        /// <see cref="DisconnectAsync"/> is where the owner gets told.
        /// </remarks>
        private async Task<bool> DisconnectInternalAsync(OdinId odinId, bool notifyRemote, IOdinContext odinContext,
            IdentityConnectionRegistration icr = null)
        {
            // overrideHack/no-upgrade: the inbound-peer path runs under a context without ReadConnections,
            // and we're about to delete the record anyway, so skip the permission check and token upgrade.
            // The owner path has already read the record to check for a block, and passes it in.
            var info = icr ?? await this.GetIcrAsync(odinId, odinContext, overrideHack: true, tryUpgradeEncryption: false);
            if (info is { Status: ConnectionStatus.Connected })
            {
                // Capture the access token to the remote identity BEFORE deleting the connection record,
                // so the outbox worker can still authenticate to them once the local record is gone.
                ClientAccessToken remoteToken = null;
                if (notifyRemote)
                {
                    try
                    {
                        remoteToken = info.EncryptedClientAccessToken?.Decrypt(odinContext.PermissionsContext.GetIcrKey());
                    }
                    catch (Exception e)
                    {
                        logger.LogDebug(e, "Could not resolve access token for [{odinId}] while disconnecting; " +
                                           "the remote identity will not be notified to disconnect in return.", odinId);
                    }
                }

                await DeleteConnectionAsync(info);

                if (notifyRemote && remoteToken != null)
                {
                    await EnqueueBreakConnectionNotificationAsync(odinId, remoteToken);
                }

                await PublishConnectionSeveredAsync(odinId, odinContext);

                return true;
            }

            return false;
        }

        /// <summary>
        /// Deletes the connection, and has the shares of the individual circles it was in withdrawn in the background
        /// (<see cref="WithdrawDisconnectedSharesJob"/>).  <paramref name="icr"/> is as read before the delete, which takes
        /// the person out of every circle.
        /// </summary>
        private async Task DeleteConnectionAsync(IdentityConnectionRegistration icr)
        {
            await circleNetworkStorage.DeleteAsync(icr.OdinId);

            try
            {
                await WithdrawDisconnectedSharesJob.ScheduleAsync(jobManager, db, tenantContext, icr.OdinId,
                    icr.PeerKeyStore?.CircleGrants.Keys.ToList() ?? []);
            }
            catch (Exception e)
            {
                // The connection is gone either way; their shares stay until the owner's client withdraws them
                logger.LogError(e, "Could not queue the withdrawal of [{odinId}]'s individual shares after the disconnect", icr.OdinId);
            }
        }

        /// <summary>
        /// Announces that a connection is gone -- the pair every severance publishes.
        /// </summary>
        /// <remarks>
        /// Two notifications because they reach different places: the deleted one resets the auth caches
        /// and drops introductions, the changed one is the websocket push to connected clients. Kept
        /// together so a severance cannot publish half of it.
        /// </remarks>
        private async Task PublishConnectionSeveredAsync(OdinId odinId, IOdinContext odinContext)
        {
            await mediator.Publish(new ConnectionDeletedNotification
            {
                OdinContext = odinContext,
                OdinId = odinId,
            });

            await mediator.Publish(new ConnectionChangedNotification
            {
                OdinContext = odinContext,
                OdinId = odinId,
                Change = ConnectionChangeType.Disconnected,
            });
        }

        /// <summary>
        /// Queues a best-effort, retried notification telling the remote identity that we have
        /// disconnected, so they disconnect from us in return.
        /// </summary>
        private async Task EnqueueBreakConnectionNotificationAsync(OdinId recipient, ClientAccessToken remoteToken)
        {
            var item = new OutboxFileItem
            {
                Recipient = recipient,
                Priority = 50, //super high priority to ensure these are sent quickly
                Type = OutboxItemType.BreakConnectionRequest,
                AttemptCount = 0,
                File = RecipientNoticeKey.For(OutboxItemType.BreakConnectionRequest, recipient),
                DependencyFileId = default,
                State = new OutboxItemState
                {
                    TransferInstructionSet = null,
                    OriginalTransitOptions = null,
                    EncryptedClientAuthToken = remoteToken.ToPortableBytes(),
                    Data = Array.Empty<byte>()
                },
            };

            await peerOutbox.RemoveIntroductionNoticesAsync(recipient);
            await peerOutbox.AddItemAsync(item, useUpsert: true);
        }

        /// <summary>
        /// Blocks the specified <see cref="OdinId"/> from your network
        /// </summary>
        public async Task<bool> BlockAsync(OdinId odinId, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ManageContacts);

            var info = await this.GetIcrAsync(odinId, odinContext);

            // NOTE: blocking intentionally retains the AccessGrant rather than destroying it.
            // A blocked identity is already denied everywhere because every auth path gates on
            // connection status, not merely on token/grant validity: peer/transit via
            // CreateTransitPermissionContextAsync's IsConnected() check, guest/YouAuth via
            // TryCreateConnectedYouAuthContextAsync and a peer's device reading directly via
            // TryCreatePeerSubscriberReadContextAsync (both IsLiveConnection), and
            // HomeAuthenticatorService's isConnected gate. Keeping the grant intact is what lets
            // UnblockAsync restore the prior connection without a fresh connection request; revoking
            // it here would force unblock to always fall through to ConnectionStatus.None.

            if (info.Status == ConnectionStatus.Connected)
            {
                info.Status = ConnectionStatus.Blocked;
                info.LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await this.SaveIcrAsync(info, odinContext);

                await mediator.Publish(new ConnectionBlockedNotification
                {
                    OdinContext = odinContext,
                    OdinId = odinId,
                });

                await mediator.Publish(new ConnectionChangedNotification
                {
                    OdinContext = odinContext,
                    OdinId = odinId,
                    Change = ConnectionChangeType.Blocked,
                });

                return true;
            }

            if (info.Status == ConnectionStatus.Blocked || info.Status == ConnectionStatus.None)
            {
                info.Status = ConnectionStatus.Blocked;
                info.Created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                info.LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await this.SaveIcrAsync(info, odinContext);

                await mediator.Publish(new ConnectionBlockedNotification
                {
                    OdinContext = odinContext,
                    OdinId = odinId,
                });

                await mediator.Publish(new ConnectionChangedNotification
                {
                    OdinContext = odinContext,
                    OdinId = odinId,
                    Change = ConnectionChangeType.Blocked,
                });

                return true;
            }

            return false;
        }

        /// <summary>
        /// Gets profiles that have been marked as <see cref="ConnectionStatus.Blocked"/>
        /// </summary>
        public async Task<CursoredResult<IdentityConnectionRegistration>> GetBlockedProfilesAsync(int count, string cursor,
            IOdinContext odinContext)
        {
            return await GetConnectionsInternalAsync(count, cursor, ConnectionStatus.Blocked, odinContext);
        }

        /// <summary>
        /// Returns a list of identities which are connected to this DI
        /// </summary>
        public async Task<CursoredResult<IdentityConnectionRegistration>> GetConnectedIdentitiesAsync(int count, string cursor,
            IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnections);
            return await GetConnectionsInternalAsync(count, cursor, ConnectionStatus.Connected, odinContext);
        }

        /// <summary>The identities of <see cref="GetConnectedIdentitiesAsync"/>, for who needs no more of them</summary>
        public async Task<CursoredResult<OdinId>> GetConnectedOdinIdsAsync(int count, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnections);
            var (identities, cursor) = await circleNetworkStorage.GetIdentitiesAsync(count, ConnectionStatus.Connected);
            return new CursoredResult<OdinId> { Cursor = cursor, Results = identities };
        }

        /// <summary>
        /// Unblocks the specified <see cref="OdinId"/> from your network
        /// </summary>
        public async Task<bool> UnblockAsync(OdinId odinId, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ManageContacts);

            var info = await this.GetIcrAsync(odinId, odinContext);
            if (info.Status == ConnectionStatus.Blocked)
            {
                bool isValid = info.PeerKeyStore?.IsValid() ?? false;

                info.Status = isValid ? ConnectionStatus.Connected : ConnectionStatus.None;
                await this.SaveIcrAsync(info, odinContext);

                await mediator.Publish(new ConnectionChangedNotification
                {
                    OdinContext = odinContext,
                    OdinId = odinId,
                    Change = ConnectionChangeType.Unblocked,
                });

                return true;
            }

            return false;
        }

        /// <summary>
        /// Severs a blocked connection for good: the grant, circle grants and access token are
        /// destroyed, and a bare blocked record is left behind so the identity stays blocked and stays
        /// visible to unblock.
        /// </summary>
        /// <remarks>
        /// <see cref="BlockAsync"/> is "not now" and keeps the grant for the reason its own NOTE gives.
        /// This is "done": nothing is left to restore, so unblocking afterwards lands on
        /// <see cref="ConnectionStatus.None"/> and the identity must ask for a connection again.
        /// <para>
        /// The record survives because the record is the block -- the guards that refuse a blocked
        /// identity read status off it -- and because it is what the owner unblocks later.
        /// </para>
        /// <para>
        /// The remote identity is not notified: telling them the connection was severed says something
        /// about their standing here that a block exists not to say.
        /// </para>
        /// </remarks>
        public async Task RemoveBlockedConnectionAsync(OdinId odinId, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ManageContacts);

            // No token upgrade: it would re-encrypt an access token this method is about to destroy,
            // which is the reason DisconnectInternalAsync skips it too.
            var info = await this.GetIcrAsync(odinId, odinContext, tryUpgradeEncryption: false);
            if (info.Status != ConnectionStatus.Blocked)
            {
                throw new OdinClientException("The identity is not blocked; block it before removing it",
                    OdinClientErrorCode.IdentityIsNotBlocked);
            }

            // Clear the grant on the record rather than replacing the record. Writing it is the teardown:
            // UpsertAsync clears circle memberships and app grants before writing and re-adds only what
            // the record carries, which is now nothing. One write, under the lock every other ICR write
            // takes -- deleting first would repeat that work in a second transaction and leave the
            // identity briefly unblocked in between, which is the one thing this must not do.
            //
            // What survives is deliberate: the contact card, because the blocked list shows it so the
            // owner can tell who they blocked, and where the connection came from, because that stays
            // true after it is severed.
            info.PeerKeyStore = null;
            info.EncryptedClientAccessToken = null;
            info.TemporaryWeakClientAccessToken = null;
            info.TempWeakKeyStoreKey = null;
            info.VerificationHash = null;
            info.Status = ConnectionStatus.Blocked;

            await SaveIcrAsync(info, odinContext);

            // Deleted for the internal teardown -- auth caches and introductions. Changed as Blocked
            // rather than Disconnected because that is the state the client should now render: reporting
            // a disconnect would invite it to drop the identity from the blocked list it still belongs in.
            await mediator.Publish(new ConnectionDeletedNotification
            {
                OdinContext = odinContext,
                OdinId = odinId,
            });

            await mediator.Publish(new ConnectionChangedNotification
            {
                OdinContext = odinContext,
                OdinId = odinId,
                Change = ConnectionChangeType.Blocked,
            });
        }

        /// <summary>
        /// Gets the current connection info
        /// </summary>
        /// <returns></returns>
        public async Task<IdentityConnectionRegistration> GetIcrAsync(OdinId odinId, IOdinContext odinContext,
            bool overrideHack = false,
            bool tryUpgradeEncryption = true)
        {
            //TODO: need to cache here?
            //HACK: DOING THIS WHILE DESIGNING x-token - REMOVE THIS
            if (!overrideHack)
            {
                odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnections);
            }

            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);

            // Only upgrades when the caller holds the ICR key; see UpgradeTokenEncryptionIfNeededAsync.
            if (tryUpgradeEncryption)
            {
                await this.UpgradeTokenEncryptionIfNeededAsync(icr, odinContext);
                icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
            }

            return icr;
        }

        /// <summary>
        /// Gets the connection info if the specified <param name="remoteClientAuthenticationToken">x-token half key</param> is valid
        /// </summary>
        public async Task<IdentityConnectionRegistration> GetIcrAsync(
            OdinId odinId,
            ClientAuthenticationToken remoteClientAuthenticationToken)
        {
            var connection = await GetIdentityConnectionRegistrationInternalAsync(odinId);

            if (connection?.PeerKeyStore?.PeerClientKey == null)
            {
                throw new OdinSecurityException("Unauthorized Action") { IsRemoteIcrIssue = true };
            }

            connection.PeerKeyStore.PeerClientKey.AssertValidRemoteKey(remoteClientAuthenticationToken.AccessTokenHalfKey);

            return connection;
        }


        /// <summary>
        /// Determines if the specified odinId is connected
        /// </summary>
        public async Task<bool> IsConnectedAsync(OdinId odinId, IOdinContext odinContext)
        {
            //allow the caller to see if s/he is connected, otherwise
            if (odinContext.Caller.OdinId != odinId)
            {
                odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnections);
            }

            var info = await this.GetIcrAsync(odinId, odinContext);
            return info.Status == ConnectionStatus.Connected;
        }

        /// <summary>
        /// Whether <paramref name="odinId"/> is a connection holding Read on <paramref name="driveId"/> with its
        /// storage key, through any circle (or an app's grant for one) -- i.e. could decrypt what is on it.
        /// </summary>
        /// <remarks>
        /// What decides who an encrypted feed post is distributed to: its payloads are fetched from this
        /// identity later, and that needs the key.  It replaced membership of the retired Confirmed
        /// Connections circle, which every connection had and which carried keyed Read on every anonymous
        /// drive.
        /// </remarks>
        public async Task<bool> CanDecryptDriveAsync(OdinId odinId, Guid driveId)
        {
            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
            if (icr == null || !icr.IsConnected() || icr.PeerKeyStore == null)
            {
                return false;
            }

            foreach (var (circleId, driveGrants) in DriveGrantsByCircle(icr))
            {
                if ((driveGrants ?? []).Any(g => g.DriveId == driveId && g.IsKeyedRead) &&
                    await circleDefinitionService.IsEnabledAsync(circleId))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// What <paramref name="odinId"/>'s enabled circles but <paramref name="exceptCircleId"/> grant on the drive,
        /// their apps' grants through those circles included: what their permission context holds there.  The ceiling
        /// of a share with their individual circle (docs/file-access.md, "Sharing with one person").
        /// </summary>
        public async Task<DrivePermission> DrivePermissionAsync(OdinId odinId, Guid driveId, Guid exceptCircleId)
        {
            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
            if (icr == null || !icr.IsConnected() || icr.PeerKeyStore == null)
            {
                return 0;
            }

            DrivePermission granted = 0;
            foreach (var (circleId, driveGrants) in DriveGrantsByCircle(icr))
            {
                var bits = (driveGrants ?? []).Where(g => g.DriveId == driveId)
                    .Aggregate((DrivePermission)0, (b, g) => b | g.PermissionedDrive.Permission);
                if (bits != 0 && circleId != exceptCircleId && await circleDefinitionService.IsEnabledAsync(circleId))
                {
                    granted |= bits;
                }
            }

            return granted;
        }

        // Only grants from enabled circles count, as in the permission context the connection actually gets, so callers
        // ask IsEnabledAsync of each
        private static IEnumerable<(Guid CircleId, List<DriveGrant> DriveGrants)> DriveGrantsByCircle(IdentityConnectionRegistration icr) =>
            icr.PeerKeyStore.CircleGrants.Values.Select(cg => (cg.CircleId.Value, cg.KeyStoreKeyEncryptedDriveGrants))
                .Concat(icr.PeerKeyStore.AppGrants.Values.SelectMany(a => a.Values)
                    .Select(ag => (ag.CircleId.Value, ag.KeyStoreKeyEncryptedDriveGrants)));

        public async Task<IEnumerable<OdinId>> GetCircleMembersAsync(GuidId circleId, IOdinContext odinContext)
        {
            var result = (await circleMembershipService.GetDomainsInCircleAsync(circleId, odinContext))
                .Where(d => d.DomainType == DomainType.Identity)
                .Select(m => new OdinId(m.Domain));
            return result;
        }

        /// <summary>
        /// Fills in the circle and app names on each connection's awaiting-app entries, so a client can
        /// say which app is being waited on rather than only that something is.
        /// </summary>
        /// <remarks>
        /// Resolved on read rather than stored at enqueue time, so a circle or app renamed since the
        /// review reads as it is called now.  Lookups are memoised across the whole batch, so a list of
        /// connections all waiting on the same app costs one lookup, not one per connection -- and a
        /// connection with nothing awaiting costs none at all, which is nearly all of them.
        /// <para>
        /// A name that cannot be resolved is left null rather than failing the read: a circle or app
        /// deleted while an entry waited is a real state, and the entry still needs to be reportable so
        /// the owner can see something is stuck.
        /// </para>
        /// </remarks>
        public async Task PopulateAwaitingAppNamesAsync(
            IEnumerable<RedactedIdentityConnectionRegistration> connections,
            IOdinContext odinContext)
        {
            var circles = new Dictionary<Guid, CircleDefinition>();
            var appNames = new Dictionary<Guid, string>();

            foreach (var connection in connections ?? [])
            {
                foreach (var awaiting in connection?.AccessGrant?.AwaitingApps ?? [])
                {
                    if (!circles.TryGetValue(awaiting.CircleId, out var circle))
                    {
                        circle = await circleDefinitionService.GetCircleAsync(awaiting.CircleId);
                        circles[awaiting.CircleId] = circle;
                    }

                    awaiting.CircleName = circle?.Name;

                    // Who it waits on comes from the circle, not from the entry's copy. The copy is
                    // taken when the entry is queued, so a circle adopted or moved since then leaves it
                    // naming the previous owner -- and this is the value the connection screen renders
                    // as "waiting on X". Overwritten rather than trusted, for the same reason
                    // ProcessPendingEnrollmentsForAppAsync stopped filtering on it: the definition is
                    // loaded here anyway.
                    awaiting.AppId = circle?.AppId;

                    // An owner-console circle waits on the owner, not on an app, so there is no app name
                    // to render beside it.
                    if (OwnerConsoleApp.IsOwnerConsole(awaiting.AppId))
                    {
                        continue;
                    }

                    if (!appNames.TryGetValue(awaiting.AppId.Value, out var appName))
                    {
                        appName = (await appRegistrationService.GetAppRegistration(awaiting.AppId.Value, odinContext))?.Name;
                        appNames[awaiting.AppId.Value] = appName;
                    }

                    awaiting.AppName = appName;
                }
            }
        }

        /// <summary>
        /// Identities whose grant for <paramref name="circleId"/> is deposited but not yet converted --
        /// asked for, not yet in effect.
        /// </summary>
        /// <remarks>
        /// Reported beside <see cref="GetCircleMembersAsync"/> rather than folded into it: a pending
        /// identity is not a member, and saying otherwise would claim access that does not exist yet.
        /// <para>
        /// This scans connections, where the member list is one indexed read.  Deposits live inside each
        /// connection's own key store and nothing indexes circle to deposit, so there is no cheaper
        /// answer; the set is small and shrinks on its own as deposits convert.  Prefer
        /// <see cref="GetAllPendingCircleMembersAsync"/> when asking about more than one circle -- it
        /// makes the same single pass and groups the answer.
        /// </para>
        /// </remarks>
        public async Task<List<PendingCircleMember>> GetPendingCircleMembersAsync(GuidId circleId, IOdinContext odinContext)
        {
            await circleMembershipService.AssertCallerMayReadMembersAsync(circleId, odinContext);
            var all = await CollectPendingCircleMembersAsync(odinContext);
            return all.TryGetValue(circleId.Value, out var members) ? members : [];
        }

        /// <summary>
        /// Every pending circle membership across all connections, keyed by circle id.  One pass, so a
        /// caller listing many circles does not scan once per circle.
        /// </summary>
        public async Task<Dictionary<Guid, List<PendingCircleMember>>> GetAllPendingCircleMembersAsync(IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadCircleMembership);
            return await CollectPendingCircleMembersAsync(odinContext);
        }

        private async Task<Dictionary<Guid, List<PendingCircleMember>>> CollectPendingCircleMembersAsync(IOdinContext odinContext)
        {
            var pending = new Dictionary<Guid, List<PendingCircleMember>>();

            string cursor = null;
            do
            {
                var page = await GetConnectionsInternalAsync(int.MaxValue, cursor, ConnectionStatus.Connected, odinContext);
                cursor = page.Cursor;

                foreach (var icr in page.Results)
                {
                    foreach (var deposit in icr.PeerKeyStore?.PendingDeposits ?? [])
                    {
                        if (!pending.TryGetValue(deposit.CircleId.Value, out var members))
                        {
                            members = [];
                            pending[deposit.CircleId.Value] = members;
                        }

                        members.Add(new PendingCircleMember
                        {
                            OdinId = icr.OdinId,
                            Deposited = deposit.Deposited,
                            DepositingAppId = deposit.DepositingAppId
                        });
                    }
                }
            } while (!string.IsNullOrEmpty(cursor));

            return pending;
        }

        /// <summary>
        /// Throws an exception if the odinId is blocked.
        /// </summary>
        /// <param name="odinId"></param>
        /// <param name="odinContext"></param>
        /// <returns></returns>
        public async Task AssertConnectionIsNoneOrValidAsync(OdinId odinId, IOdinContext odinContext)
        {
            var info = await this.GetIcrAsync(odinId, odinContext);
            this.AssertConnectionIsNoneOrValid(info);
        }

        /// <summary>
        /// Adds the specified odinId to your network
        /// </summary>
        /// <returns></returns>
        public async Task ConnectAsync(string odinIdentity, PeerKeyStore accessGrant,
            (EncryptedClientAccessToken EncryptedCat, (EccEncryptedPayload Token, EccEncryptedPayload KeyStoreKey) Temp) keys,
            ContactRequestData contactData,
            ConnectionRequestOrigin connectionRequestOrigin,
            OdinId? introducerOdinId,
            byte[] verificationHash,
            IOdinContext odinContext)
        {
            //TODO: need to add security that this method can be called

            var odinId = (OdinId)odinIdentity;

            //TODO: need to scan the YouAuthServiceClassic to see if this user has a HomeAppIdentityRegistration

            // Add the record to the list of connections
            var newConnection = new IdentityConnectionRegistration()
            {
                OdinId = odinId,
                Status = ConnectionStatus.Connected,
                Created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                LastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                OriginalContactData = contactData,
                PeerKeyStore = accessGrant,
                EncryptedClientAccessToken = keys.EncryptedCat, //may come in as NULL; meaning this cannot be used until we have the ICR key
                TemporaryWeakClientAccessToken = keys.Temp.Token,
                TempWeakKeyStoreKey = keys.Temp.KeyStoreKey,
                ConnectionRequestOrigin = connectionRequestOrigin,
                IntroducerOdinId = introducerOdinId,
                VerificationHash = verificationHash
            };

            await this.SaveIcrAsync(newConnection, odinContext);
        }

        /// <summary>
        /// Tells the rest of the identity that the connection to <paramref name="odinId"/> is in place. Separate from
        /// <see cref="ConnectAsync"/> so a caller announces it only once the other side has confirmed and what an app
        /// reads on being told (the review, the requests, the contact if this side writes one) is written.
        /// </summary>
        /// <remarks>
        /// A failure is logged, not thrown: both sides hold the connection by now. Thrown to the accepting side, it would
        /// undo its half, and with the sent request gone the accept couldn't be retried (#1778).
        /// </remarks>
        public async Task AnnounceConnectionFinalizedAsync(OdinId odinId, IOdinContext odinContext)
        {
            try
            {
                await mediator.Publish(new ConnectionFinalizedNotification()
                {
                    OdinId = odinId,
                    OdinContext = odinContext,
                });
            }
            catch (Exception e)
            {
                logger.LogError(e, "Announcing the new connection to {odinId} failed", odinId);
            }
        }

        /// <summary>
        /// Puts back a connection record exactly as it was read by <see cref="GetIcrAsync(OdinId, IOdinContext, bool, bool)"/>,
        /// undoing an unannounced <see cref="ConnectAsync"/>. A record read as <see cref="ConnectionStatus.None"/> is deleted.
        /// </summary>
        public async Task RestoreIcrAsync(IdentityConnectionRegistration previous, IOdinContext odinContext)
        {
            await this.SaveIcrAsync(previous, odinContext);
        }

        /// <summary>
        /// Enrolls <paramref name="odinId"/> in a circle, minting the grant or depositing it when the
        /// caller holds no master key.  Idempotent: an existing membership is a no-op rather than an error.
        /// </summary>
        /// <remarks>
        /// The connection review relies on that: it enrolls the circles the owner checked in one act, over a
        /// contact who may already hold some of them (docs/connection-defaults.md, "On verify").  This method
        /// performs no permission check; the caller owns that.
        /// <para>
        /// <paramref name="ownerReview"/> marks the enrollment as the owner's own choice (a review, or a
        /// pending enrollment one recorded): a circle out of this caller's reach is queued rather than
        /// refused, and a keyless circle is minted without asking whether this caller holds what it grants
        /// (<see cref="IsOutOfReachAsync"/>).
        /// </para>
        /// </remarks>
        private async Task EnrollInCircleInternalAsync(GuidId circleId, OdinId odinId, IOdinContext odinContext,
            bool ownerReview = false)
        {
            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

            if (icr == null || !icr.IsConnected())
            {
                throw new OdinSecurityException($"{odinId} must have valid connection to be added to a circle");
            }

            if (icr.PeerKeyStore.CircleGrants.ContainsKey(circleId))
            {
                return;
            }

            // The plain definition, not CircleMembershipService.GetCircleAsync: that one asks for
            // ReadCircleMembership, which made an app need a key to enrol into a circle it owns.  Who may
            // act on the circle is the callers' check (AssertCallerMayActOnCircle, AssertAppMayEnroll).
            var circleDefinition = await circleDefinitionService.GetCircleAsync(circleId);

            AssertAppMayEnroll(circleDefinition, odinId, odinContext);

            if (ownerReview && await IsOutOfReachAsync(circleDefinition, odinContext))
            {
                EnqueuePendingEnrollment(icr, circleDefinition, odinContext);
                await this.SaveIcrAsync(icr, odinContext);
                return;
            }

            if (odinContext.Caller.HasMasterKey)
            {
                // The store may have been created without the owner online (e.g. an app accepted the
                // connection request), in which case the Peer Key is only held as the temp weak key.
                // Re-mint it under the master key before we try to decrypt it.
                if (await UpgradeMasterKeyStoreKeyEncryptionIfNeededInternalAsync(icr, odinContext))
                {
                    // refetch the record since the above method just writes to db
                    icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
                }

                if (icr.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
                {
                    throw new OdinSystemException(
                        $"Cannot grant circle to {odinId}; the peer key store still requires master key encryption upgrade");
                }

                var masterKey = odinContext.Caller.GetMasterKey();
                var keyStoreKey = icr.PeerKeyStore.MasterKeyEncryptedPeerKey.DecryptKeyClone(masterKey);
                var storageKeySource = new MasterKeyStorageKeySource(masterKey);

                // The owner touch provisions the write-only keypair on stores created before it
                // existed and converts anything apps have deposited in the meantime.
                icr.PeerKeyStore.WriteOnlyKeyPair ??= PeerKeyStoreWriteOnlyKey.CreateKeyPair(keyStoreKey);
                var convertedCircleIds = await ConvertDepositedGrantsAsync(icr.PeerKeyStore, keyStoreKey, odinContext);

                if (!icr.PeerKeyStore.CircleGrants.ContainsKey(circleId))
                {
                    var circleGrant =
                        await circleMembershipService.CreateCircleGrantAsync(keyStoreKey, circleDefinition, storageKeySource, odinContext);
                    icr.PeerKeyStore.CircleGrants.Add(circleGrant.CircleId, circleGrant);
                }

                // Check the apps.  If a circle being granted is authorized by an app
                // ensure the new member gets the permissions given by the app
                await FanOutAppCircleGrantsAsync(icr, keyStoreKey, convertedCircleIds.Append(circleId.Value).Distinct(),
                    storageKeySource, odinContext);

                keyStoreKey.Wipe();
            }
            else if (!await RequiresPeerKeyAsync(circleDefinition))
            {
                // Nothing in this grant is sealed to anything, so the Peer Key the caller cannot reach is
                // not needed: a write/react grant is a plaintext {driveId, permission} record. Depositing
                // it would seal nothing, convert to the same record, and leave the member out of the
                // circle until something else happened to touch the connection.
                //
                // The deposit path's write-side scope check has to come along, though. CreateDriveGrant
                // makes no such check -- for the owner it is redundant -- so without this an app could
                // grant write on a drive it cannot write to itself.
                //
                // Except in the owner's review: there the app is carrying out the owner's choice, not
                // making one, and the circle definition is already the authority on what it grants (see
                // IsOutOfReachAsync).
                if (!ownerReview)
                {
                    AssertCallerHoldsGrantedDrivePermissions(circleDefinition, odinContext);
                }

                var circleGrant = await circleMembershipService.CreateCircleGrantAsync(
                    keyStoreKey: null,
                    circleDefinition,
                    new PermissionContextStorageKeySource(odinContext),
                    odinContext);

                icr.PeerKeyStore.CircleGrants.Add(circleGrant.CircleId, circleGrant);

                // Same tradeoff, and the same reasoning, as the peer-CAT conversion path: no master key
                // here, so an app-authorized circle that wants Read comes out keyless and self-heals when
                // ReconcileAuthorizedCircles next runs for that app.
                await FanOutAppCircleGrantsAsync(icr, keyStoreKey: null, [circleId.Value],
                    NoStorageKeySource.Instance, odinContext);
            }
            else
            {
                // Blocker #3: the caller (an app) has no path to this connection's key store key
                // and must not be handed one. It deposits the grant via the store's write-only
                // public key instead; the deposit converts to a normal circle grant the next time
                // the key store key is in scope (peer CAT auth, the member's direct read with their
                // peer-notification token, or the owner's next grant touch).
                if (icr.PeerKeyStore.DepositedGrants.Any(d => d.CircleId == circleId))
                {
                    return;
                }

                var deposit = await CreateDepositedGrantAsync(icr.PeerKeyStore, circleDefinition, odinContext);
                icr.PeerKeyStore.DepositedGrants.Add(deposit);
            }

            // A review that parked this circle earlier left an entry behind; it is done now, so it must not
            // go on showing the contact as "Waiting on" an app.
            icr.PeerKeyStore.PendingEnrollments?.RemoveAll(p => p.CircleId == circleId);

            await this.SaveIcrAsync(icr, odinContext);

            await mediator.Publish(new ConnectionChangedNotification
            {
                OdinContext = odinContext,
                OdinId = odinId,
                CircleId = circleId.Value,
                Change = ConnectionChangeType.CircleGranted,
            });
        }

        /// <summary>
        /// Removes drives and permissions of the specified circle from the odinId
        /// </summary>
        /// <remarks>
        /// The owner console may remove anyone from any circle, including one whose definition is
        /// gone (the migrations clean up orphaned grants this way).  An app may remove members from a
        /// circle it owns, or from others as <see cref="GetCircleCallerMayChangeMembersOfAsync"/> allows.
        /// </remarks>
        public async Task RevokeCircleAccessAsync(GuidId circleId, OdinId odinId, IOdinContext odinContext)
        {
            if (!odinContext.Caller.HasMasterKey)
            {
                await GetCircleCallerMayChangeMembersOfAsync(circleId, "remove identities from", odinContext);
            }

            await RevokeCircleAccessInternalAsync(circleId, odinId, odinContext);

            // Peer permission contexts are cached by token; without this a removed member keeps what the circle
            // gave them until their cached context expires.
            await odinContextCache.ResetAsync();
        }

        private async Task RevokeCircleAccessInternalAsync(GuidId circleId, OdinId odinId, IOdinContext odinContext)
        {
            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
            if (icr?.PeerKeyStore == null)
            {
                // Nothing to save, so nothing rewrites the membership rows -- drop this one directly, or
                // it outlives the grant and blocks deleting the circle.
                await circleMembershipService.RemoveCircleMembersAsync(circleId, [odinId]);
                return;
            }

            StripCircle(icr.PeerKeyStore, circleId);
            await this.SaveIcrAsync(icr, odinContext);

            await mediator.Publish(new ConnectionChangedNotification
            {
                OdinContext = odinContext,
                OdinId = odinId,
                CircleId = circleId.Value,
                Change = ConnectionChangeType.CircleRevoked,
            });
        }

        public async Task<Dictionary<Guid, Dictionary<Guid, AppCircleGrant>>> CreateAppCircleGrantList(
            SensitiveByteArray keyStoreKey,
            List<GuidId> circleIds,
            IStorageKeySource storageKeySource,
            IOdinContext odinContext)
        {
            var appGrants = new Dictionary<Guid, Dictionary<Guid, AppCircleGrant>>();

            foreach (var circleId in circleIds)
            {
                var appsThatGrantThisCircle = await appRegistrationService.GetAppsGrantingCircleAsync(circleId, odinContext);

                foreach (var app in appsThatGrantThisCircle)
                {
                    var appKey = app.AppId.Value;
                    var appCircleGrant = await this.CreateAppCircleGrantAsync(app, keyStoreKey, circleId, storageKeySource);

                    if (!appGrants.TryGetValue(appKey, out var appCircleGrantsDictionary))
                    {
                        appCircleGrantsDictionary = new Dictionary<Guid, AppCircleGrant>();
                    }

                    appCircleGrantsDictionary[circleId.Value] = appCircleGrant;
                    appGrants[appKey] = appCircleGrantsDictionary;
                }
            }

            return appGrants;
        }


        /// <summary>
        /// Updates a <see cref="CircleDefinition"/> and applies permission and drive changes to all existing circle members
        /// </summary>
        /// <remarks>
        /// The owner console may update any circle; an app only one it owns, within what it holds
        /// (<see cref="CircleMembershipService.AssertCallerMayUpdateAsync"/>, #2243).  Without the master key each
        /// member is re-granted without their Peer Key (<see cref="RegrantWithoutPeerKeyAsync"/>).
        /// </remarks>
        public async Task UpdateCircleDefinitionAsync(CircleDefinition circleDef, IOdinContext odinContext)
        {
            await circleMembershipService.AssertCallerMayUpdateAsync(circleDef, odinContext);
            await circleMembershipService.AssertValidDriveGrantsAsync(circleDef.DriveGrants);
            await circleDefinitionService.AssertIndividualRulesKeptAsync(circleDef);

            var masterKey = odinContext.Caller.HasMasterKey ? odinContext.Caller.GetMasterKey() : null;

            // Asked before any member is touched: a key the app cannot source would otherwise fail the update part
            // way through its members.
            if (masterKey == null && !await CallerCanGrantCircleAsync(circleDef, odinContext))
            {
                throw new OdinSecurityException(
                    $"Circle {circleDef.Id} grants drive access the calling app cannot hand on to its members");
            }

            // The same for every member, so resolved once
            var grantedDrives = new List<(PermissionedDrive Granted, StorageDrive Drive)>();
            if (masterKey == null)
            {
                foreach (var req in circleDef.DriveGrants ?? [])
                {
                    grantedDrives.Add((req.PermissionedDrive, await driveManager.GetDriveAsync(req.PermissionedDrive.Drive.Alias, true)));
                }
            }

            // One update of a circle at a time: each re-grants from its own definition, so two at once could leave
            // members on one and the stored definition on the other
            await using (await nodeLock.LockAsync(CircleLockKey(odinContext, circleDef.Id)))
            {
                // Written before any member is re-granted: refused, it has changed nothing, and a re-grant converting while
                // the loop below runs (ConvertDepositedGrantsAsync) mints from the stored definition, so it has to be this one.
                await circleDefinitionService.UpdateAsync(circleDef);

                try
                {
                    var members = (await GetCircleMembersAsync(circleDef.Id, odinContext)).ToList();

                    // Per-member, and named: saving an ICR publishes notifications, and on an identity whose
                    // peers are unreachable those can block.  Without a line per member a stall here looks like
                    // the whole call hanging, when what matters is whether it is stuck on one member or slowly
                    // grinding through many.
                    logger.LogDebug("UpdateCircleDefinition '{circle}': re-granting {count} member(s)",
                        circleDef.Name, members.Count);

                    var swCircle = System.Diagnostics.Stopwatch.StartNew();
                    var memberIndex = 0;

                    // List<OdinId> invalidMembers = new List<OdinId>();
                    foreach (var odinId in members)
                    {
                        memberIndex++;
                        logger.LogDebug("UpdateCircleDefinition '{circle}': member {index}/{count} {odinId}",
                            circleDef.Name, memberIndex, members.Count, odinId);

                        // Read, change and save under the lock a peer call converting this member's deposits takes, or
                        // whichever saves second overwrites the other's change.  An app's update only: the owner's runs in
                        // the migrations too, inside a transaction a peer call holding this lock could be waiting on.
                        await using (masterKey == null ? await nodeLock.LockAsync(ConnectionLockKey(odinContext, odinId)) : null)
                        {
                            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
                            if (icr?.PeerKeyStore == null)
                            {
                                // A membership row that outlived its connection: nothing to re-grant, and failing here would leave
                                // the members before it re-granted and the definition unchanged.
                                logger.LogError("UpdateCircleDefinition '{circle}': member {odinId} has no connection to re-grant",
                                    circleDef.Name, odinId);
                                continue;
                            }

                            var circleKey = circleDef.Id;
                            var hasCg = icr.PeerKeyStore.CircleGrants.Remove(circleKey, out var previousGrant);

                            if (icr.IsConnected() && hasCg)
                            {
                                if (masterKey == null)
                                {
                                    await RegrantWithoutPeerKeyAsync(icr, previousGrant, circleDef, grantedDrives, odinContext);
                                }
                                else
                                {
                                    if (await UpgradeTokenEncryptionIfNeededAsync(icr, odinContext))
                                    {
                                        // It wrote the stored record, not this copy, which saving would put back
                                        icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
                                    }

                                    if (await UpgradeMasterKeyStoreKeyEncryptionIfNeededInternalAsync(icr, odinContext))
                                    {
                                        // refetch the record since the above method just writes to db
                                        icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

                                        if (icr.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
                                        {
                                            logger.LogError("After Refetch ICR for {identity} STILL Requires MasterKey Encryption Upgrade; " +
                                                            "something is wrong for sure", icr.OdinId);
                                        }
                                    }

                                    if (icr.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
                                    {
                                        logger.LogError("ICR for {identity} still Requires MasterKey Encryption Upgrade - skipping", icr.OdinId);
                                        continue;
                                    }

                                    // On the copy being saved, after any refetch: the grant minted here is whole and current, and a
                                    // re-grant an app deposited earlier would only convert an older definition over it.
                                    icr.PeerKeyStore.DepositedGrants?.RemoveAll(d => d.CircleId == circleKey);

                                    // Re-create the circle grant so
                                    var keyStoreKey = icr.PeerKeyStore.MasterKeyEncryptedPeerKey.DecryptKeyClone(masterKey);
                                    icr.PeerKeyStore.CircleGrants[circleKey] =
                                        await circleMembershipService.CreateCircleGrantAsync(keyStoreKey, circleDef,
                                            new MasterKeyStorageKeySource(masterKey), odinContext);
                                    keyStoreKey.Wipe();
                                }
                            }
                            else
                            {
                                //It should not occur that a circle has a member
                                //who is not connected but let's capture i
                                // invalidMembers.Add(odinId);
                            }

                            await this.SaveIcrAsync(icr, odinContext);
                        }
                    }

                    logger.LogDebug("UpdateCircleDefinition '{circle}': {count} member(s) re-granted in {elapsed}ms",
                        circleDef.Name, memberIndex, swCircle.ElapsedMilliseconds);

                    if (masterKey == null)
                    {
                        await RedepositPendingMembersAsync(circleDef, odinContext);
                    }
                }
                finally
                {
                    // Once the definition is written, whatever members were re-granted.  Peer contexts are cached by
                    // token, so without the reset a member keeps the grants from before the update until theirs
                    // expires; after the commit, since a migration runs this inside its transaction and a context
                    // rebuilt before then would cache the old grants.
                    await using (var tx = await db.BeginStackedTransactionAsync())
                    {
                        tx.AddPostCommitAction(() => odinContextCache.ResetAsync());
                        tx.AddPostCommitAction(() => mediator.Publish(new CircleDefinitionChangedNotification
                        {
                            OdinContext = odinContext,
                            CircleId = circleDef.Id.Value,
                            Change = CircleDefinitionChangeType.Updated,
                        }));
                        tx.Commit();
                    }
                }
            }

            //TODO: determine how to handle invalidMembers - do we return to the UI?  do we remove from all circles?
        }

        /// <summary>
        /// Re-grants a member a circle whose definition changed, for a caller (an app) holding neither the master key
        /// nor the member's Peer Key, which unlocks that peer's whole store and is never handed to an app
        /// (docs/app-circle-membership-plan.md).
        /// </summary>
        /// <remarks>
        /// The grant is rebuilt drive by drive.  One with no key material (write, react, or anything on a
        /// zero-knowledge drive) is a plaintext record and is written as is.  A keyed Read the member already held
        /// keeps the storage key it held, under the Peer Key, with the new permission: the key is the drive's,
        /// whatever the permission, so nothing new is handed on -- which is all widening Read to Read+React+Comment
        /// needs.  A keyed Read the member did not hold yet needs a key only a Peer-Key holder can write, so the grant
        /// goes without it for now and a <see cref="DepositedGrant.Regrant"/> deposit carries it, converting over this
        /// grant the next time the Peer Key is in scope (<see cref="ConvertDepositedGrantsAsync"/>), as an app's
        /// <c>circles/add</c> does.  A drive the circle no longer grants is simply not carried over.
        /// </remarks>
        private async Task RegrantWithoutPeerKeyAsync(IdentityConnectionRegistration icr, CircleGrant previous,
            CircleDefinition circleDef, List<(PermissionedDrive Granted, StorageDrive Drive)> grantedDrives, IOdinContext odinContext)
        {
            var store = icr.PeerKeyStore;

            // An earlier re-grant still waiting would convert an older definition over this one
            store.DepositedGrants?.RemoveAll(d => d.CircleId == circleDef.Id);

            var driveGrants = new List<DriveGrant>();
            var needsNewKey = false;

            foreach (var (granted, drive) in grantedDrives)
            {
                var permission = granted.Permission;

                SymmetricKeyEncryptedAes storageKey = null;
                if (drive.GrantCarriesStorageKey(permission))
                {
                    storageKey = previous.KeyStoreKeyEncryptedDriveGrants?
                        .FirstOrDefault(g => g.DriveId == drive.Id && g.KeyStoreKeyEncryptedStorageKey != null)?
                        .KeyStoreKeyEncryptedStorageKey.Clone();

                    // Without a key for now, as a keyless source mints it, so whatever else the member holds on the
                    // drive (Write, say) carries on until the deposit converts
                    needsNewKey |= storageKey == null;
                }

                driveGrants.Add(new DriveGrant
                {
                    DriveId = drive.Id,
                    KeyStoreKeyEncryptedStorageKey = storageKey,
                    PermissionedDrive = new PermissionedDrive
                    {
                        Drive = drive.TargetDriveInfo,
                        Permission = permission,
                        TemporalReadWindowSeconds = granted.TemporalReadWindowSeconds
                    }
                });
            }

            store.CircleGrants[circleDef.Id] = new CircleGrant
            {
                CircleId = circleDef.Id,
                KeyStoreKeyEncryptedDriveGrants = driveGrants,
                PermissionSet = circleDef.Permissions
            };

            if (!needsNewKey)
            {
                return;
            }

            if (store.WriteOnlyKeyPair == null)
            {
                // A store from before deposits existed, untouched by the owner since: it can't take one.  The member
                // keeps everything but the new keyed Read, which the owner's next update of the circle mints.
                logger.LogWarning("Circle {circleId} updated without the storage key of a new Read grant for {odinId}: " +
                                  "the connection has no write-only key to deposit it to yet", circleDef.Id, icr.OdinId);
                return;
            }

            var deposit = await CreateDepositedGrantAsync(store, circleDef, odinContext);
            deposit.Regrant = true;
            (store.DepositedGrants ??= []).Add(deposit);
        }

        /// <summary>
        /// Re-deposits, for the definition as it is now, the circle for every connection whose add is still a deposit
        /// waiting to convert.  They aren't members yet, so the update's member loop doesn't reach them, and their
        /// deposit carries only the keys of the drives the circle granted when it was made: converted after an update
        /// that added a keyed Read, it would mint that Read without a key.
        /// </summary>
        private async Task RedepositPendingMembersAsync(CircleDefinition circleDef, IOdinContext odinContext)
        {
            var pending = new List<OdinId>();
            string cursor = null;
            do
            {
                var page = await GetConnectionsInternalAsync(int.MaxValue, cursor, ConnectionStatus.Connected, odinContext);
                cursor = page.Cursor;
                pending.AddRange(page.Results
                    .Where(icr => icr.PeerKeyStore?.PendingDeposits.Any(d => d.CircleId == circleDef.Id) ?? false)
                    .Select(icr => icr.OdinId));
            } while (!string.IsNullOrEmpty(cursor));

            foreach (var odinId in pending)
            {
                await using (await nodeLock.LockAsync(ConnectionLockKey(odinContext, odinId)))
                {
                    // Read again under the lock: a peer call may have converted it meanwhile
                    var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
                    var store = icr?.PeerKeyStore;
                    if (store?.WriteOnlyKeyPair == null || !store.PendingDeposits.Any(d => d.CircleId == circleDef.Id))
                    {
                        continue;
                    }

                    store.DepositedGrants.RemoveAll(d => d.CircleId == circleDef.Id);
                    store.DepositedGrants.Add(await CreateDepositedGrantAsync(store, circleDef, odinContext));
                    await SaveIcrAsync(icr, odinContext);
                }
            }
        }

        /// <summary>
        /// Hands one of the owner's own circles to an app that exists, so its enrollments have someone to
        /// claim them.
        /// </summary>
        /// <remarks>
        /// A circle the owner made in the console belongs to the owner console, and one predating that
        /// rule names no app at all; both read as "the owner's own".  That is the right default and wrong
        /// for the ones that were always meant to be an app's: an app is refused them
        /// (<see cref="EnrollInCircleInternalAsync"/>) and never offered them
        /// (<c>CircleMembershipService.GetCircleDefinitions</c>), so nothing an app does can ever involve
        /// them.  Adoption is how the owner corrects that.
        /// <para>
        /// Owner console only, and deliberately not <c>OwnerOrApp</c>.  An app is the owner acting, so
        /// were this open to apps any app could hand itself a circle and quietly widen its own reach --
        /// which is the exact thing the ban on reassignment through a PUT exists to prevent.  The check
        /// is on which app is acting rather than on who the caller is, since only the former separates
        /// the console from an app.
        /// </para>
        /// <para>
        /// No re-granting, unlike <see cref="UpdateCircleDefinitionAsync"/>: ownership names who may
        /// administer the circle and complete its enrollments, and touches neither its drive grants nor
        /// its permissions, so no member's access changes and no grant has to be reminted.
        /// </para>
        /// </remarks>
        public async Task SetCircleOwningAppAsync(GuidId circleId, Guid appId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsOwner();

            if (odinContext.Caller.OdinClientContext?.AppId != null)
            {
                throw new OdinSecurityException(
                    $"An app cannot set the owning app of circle {circleId}; only the owner console can");
            }

            OdinValidationUtils.AssertNotEmptyGuid(appId, nameof(appId));

            // Checked before the write rather than trusted: an AppId naming no app would leave the
            // circle in the one state adoption exists to escape -- owned by something that can never
            // come back for it, and no longer adoptable, since a second call is refused.
            var app = await appRegistrationService.GetRegisteredAppOrThrowAsync(appId, odinContext);

            var circle = await circleDefinitionService.GetCircleAsync(circleId);
            if (circle == null)
            {
                throw new OdinClientException($"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }

            await using var tx = await db.BeginStackedTransactionAsync();

            await circleDefinitionService.SetOwningAppAsync(circleId, appId);

            // Ownership and the ability to act on it, together or not at all: a half-applied adoption
            // is an app named on a circle it cannot grant, which is the state this exists to prevent.
            var granted = await GrantAppTheCirclesDrivesAsync(appId, circle, odinContext);

            // Entries queued while the circle was the owner's name the owner console (or, before it was
            // stamped, nobody). The circle is an app's now, so they are the app's to complete.
            var entriesRepointed = await RepointPendingEnrollmentsAsync(circleId, appId, odinContext);

            tx.AddPostCommitAction(() => mediator.Publish(new CircleDefinitionChangedNotification
            {
                OdinContext = odinContext,
                CircleId = circleId.Value,
                Change = CircleDefinitionChangeType.Updated,
            }));
            tx.Commit();

            logger.LogInformation(
                "Circle {circleId} adopted by app {appName} ({appId}); {granted} drive grant(s) added, " +
                "{entriesRepointed} pending enrollment(s) re-pointed",
                circleId, app.Name, appId, granted.Count, entriesRepointed);
        }


        /// <summary>
        /// Gives the app the drive access the circle's own grants require, so that owning the circle
        /// means being able to grant it.
        /// </summary>
        /// <remarks>
        /// Naming an app as owner does not let it do the job.  Completing an enrollment mints a circle
        /// grant, which escrows each drive's storage key for the member, and a key cannot be escrowed
        /// by someone who cannot obtain it -- so an app without read on the circle's drives owns a
        /// circle it can never act on, and every enrollment sits in the queue until the owner sweeps
        /// it.  The master key is in scope here (this runs owner-console-only), which is precisely
        /// what makes the escrow possible, so this is the one moment where the gap can be closed.
        /// <para>
        /// The circle states its own requirements: each of its drive grants names a drive and a
        /// permission, and that tuple is exactly what <see cref="CallerCanGrantCircleAsync"/> checks
        /// later.  Copying it satisfies both of that method's branches by construction -- Read brings
        /// the storage key, anything else needs only the matching permission -- so nothing here is a
        /// heuristic about what the app "probably" needs.
        /// </para>
        /// <para>
        /// A union, never a replacement.  <c>UpdateAppPermissionsAsync</c> rebuilds the whole key
        /// store from the drive list it is handed, so sending only the circle's drives would silently
        /// revoke every other grant the app holds.  Permissions are OR'd per drive for the same
        /// reason: an app holding Write on a drive whose circle grants Read must end with both.
        /// </para>
        /// <para>
        /// Returns the drives whose access actually changed, so a caller can report what it did.  An
        /// app that already had everything is left completely alone -- no rewrite, no cache reset.
        /// </para>
        /// </remarks>
        private async Task<List<PermissionedDrive>> GrantAppTheCirclesDrivesAsync(Guid appId,
            CircleDefinition circleDefinition, IOdinContext odinContext)
        {
            var required = (circleDefinition.DriveGrants ?? []).ToList();
            if (required.Count == 0)
            {
                return [];
            }

            var app = await appRegistrationService.GetRegisteredAppOrThrowAsync(appId, odinContext);

            // Keyed on the drive, so the union is per drive rather than per grant.
            var merged = new Dictionary<TargetDrive, DrivePermission>();
            foreach (var existing in app.Grant?.DriveGrants ?? [])
            {
                merged[existing.PermissionedDrive.Drive] = existing.PermissionedDrive.Permission;
            }

            var changed = new List<PermissionedDrive>();
            foreach (var req in required)
            {
                var drive = req.PermissionedDrive.Drive;
                var wanted = req.PermissionedDrive.Permission;

                var current = merged.TryGetValue(drive, out var p) ? p : DrivePermission.None;
                if ((current & wanted) == wanted)
                {
                    continue;
                }

                merged[drive] = current | wanted;
                changed.Add(new PermissionedDrive { Drive = drive, Permission = merged[drive] });
            }

            if (changed.Count == 0)
            {
                return [];
            }

            await appRegistrationService.UpdateAppPermissionsAsync(new UpdateAppPermissionsRequest
            {
                AppId = appId,
                // Untouched: this is about drive access, and rewriting the permission set from a
                // redacted copy risks dropping a key the app was granted elsewhere.
                PermissionSet = app.Grant?.PermissionSet ?? new PermissionSet(),
                Drives = merged.Select(kv => new DriveGrantRequest
                {
                    PermissionedDrive = new PermissionedDrive { Drive = kv.Key, Permission = kv.Value }
                }).ToList()
            }, odinContext);

            logger.LogInformation(
                "Granted app {appId} access to {count} drive(s) so it can grant circle {circleId}: {drives}",
                appId, changed.Count, circleDefinition.Id, string.Join(", ", changed.Select(d => d.ToString())));

            return changed;
        }

        /// <summary>
        /// Whether this connection could be added to this circle right now.
        /// </summary>
        /// <remarks>
        /// One predicate, shared by the read that offers the work and the write that does it, so the
        /// two cannot disagree about who qualifies -- a count that offers people the enrol call then
        /// refuses is worse than no count.
        /// <para>
        /// <see cref="CircleGrantOn"/> is the app's own declaration of when it wants members, so it
        /// decides.  <c>Review</c> means the owner vetting the contact is the qualifying event, so a
        /// review is required.  <c>Connect</c> means connection establishment is, and every existing
        /// connection already passed that.  <c>OwnFlowConnect</c> is excluded outright: "never
        /// ambiently" is exactly what a bulk add would be.  <c>None</c> is manual by definition.
        /// </para>
        /// <para>
        /// Being unreviewed is expressed by <c>ReviewedAt</c> and nothing else.  An earlier version
        /// excluded members of the Auto Connections system circle outright, which was redundant for a
        /// Review circle -- the review check below already covers them -- and wrong for a Connect one,
        /// where connecting is the qualifying act and no review is implied.  It also keyed on a circle
        /// that is being retired, and missed a connection whose review had been cleared.
        /// </para>
        /// <para>
        /// Anything already granted, deposited or queued for this circle is excluded for the plainer
        /// reason that the work is already done or under way.
        /// </para>
        /// </remarks>
        private static bool IsEnrollmentCandidate(IdentityConnectionRegistration icr, CircleDefinition circle)
        {
            if (circle.GrantOn != CircleGrantOn.Review && circle.GrantOn != CircleGrantOn.Connect)
            {
                return false;
            }

            if (icr.PeerKeyStore == null || HoldsOrAwaits(icr.PeerKeyStore, circle.Id))
            {
                return false;
            }

            return circle.GrantOn != CircleGrantOn.Review || icr.IsReviewed();
        }

        /// <summary>
        /// Whether <paramref name="circleId"/> is already granted, deposited or queued in this store: the
        /// work is done or under way either way.
        /// </summary>
        private static bool HoldsOrAwaits(PeerKeyStore store, Guid circleId)
        {
            return store.CircleGrants.ContainsKey(circleId) ||
                   (store.DepositedGrants ?? []).Any(d => d.CircleId == circleId) ||
                   (store.PendingEnrollments ?? []).Any(p => p.CircleId == circleId);
        }

        /// <summary>
        /// Whether <paramref name="e"/> is a refusal to give one identity a circle, which says something of that identity
        /// and nothing of the next: it isn't validly connected (<see cref="OdinSecurityException"/>), a key of its
        /// connection doesn't open (<see cref="CryptographicException"/>), or its key store still awaits its master-key
        /// copy (a plain <see cref="OdinSystemException"/>).  Anything else is a fault of the moment, such as a database
        /// error or a lock not given in time, both of which are kinds of <see cref="OdinSystemException"/>: skipping
        /// over one would skip everyone after it too.
        /// </summary>
        internal static bool IsRefusalForOneIdentity(Exception e) =>
            e is OdinSecurityException or CryptographicException || e.GetType() == typeof(OdinSystemException);

        /// <summary>
        /// Backfills an existing connection into a circle granted on connect or on review, if it qualifies:
        /// connected, reviewed when the circle is a Review one, and not already holding it.  Says whether it
        /// granted, so its caller can count what it did.  For a migration, and for the circles the server makes
        /// for an app that waited for its drive (<c>Provisioner.EnrollConnectedAsync</c>).
        /// </summary>
        /// <remarks>
        /// The same rule <see cref="IsEnrollmentCandidate"/> applies.  A Connect circle is safe for anyone
        /// connected because the deposit-only invariant means it grants nothing being unreviewed should
        /// withhold; a Review circle needs the review, checked here rather than trusted from the caller, and
        /// never stamped -- a migration must not invent a review to make its own work possible.  Any other
        /// circle is refused, so this cannot slip a manual circle past that rule.
        /// </remarks>
        internal async Task<bool> BackfillCircleAsync(GuidId circleId, OdinId odinId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var circle = await circleDefinitionService.GetCircleAsync(circleId);
            if (circle == null)
            {
                throw new OdinClientException($"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }

            if (circle.GrantOn is not (CircleGrantOn.Connect or CircleGrantOn.Review))
            {
                throw new OdinSystemException(
                    $"Circle {circleId} is {circle.GrantOn}; only a Connect or Review circle may be backfilled");
            }

            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
            if (icr == null || !icr.IsConnected() ||
                (circle.GrantOn == CircleGrantOn.Review && !icr.IsReviewed()))
            {
                return false;
            }

            // Already there: additive and re-runnable, the way the v15->v16 stamp is.
            if (icr.PeerKeyStore?.CircleGrants.ContainsKey(circleId) ?? false)
            {
                return false;
            }

            await EnrollInCircleInternalAsync(circleId, odinId, odinContext);
            return true;
        }

        /// <summary>
        /// Which app the caller may ask about, and refuses if it is not this one.
        /// </summary>
        /// <remarks>
        /// The owner console is no app in particular and may ask about any.  An app may ask only
        /// about itself: the candidate list is drawn from every connection on the identity, so
        /// answering app A's question about app B's circles would tell A which of the owner's
        /// contacts were reviewed for a circle that is none of its business.
        /// </remarks>
        private static void AssertCallerMayAskAboutApp(Guid appId, IOdinContext odinContext)
        {
            var callerAppId = odinContext.Caller.OdinClientContext?.AppId?.Value;
            if (callerAppId != null && callerAppId != appId)
            {
                throw new OdinSecurityException(
                    $"An app may only ask about its own circles; caller is {callerAppId}, asked about {appId}");
            }
        }

        /// <summary>
        /// Refuses an app acting on a circle that is not its own.
        /// </summary>
        /// <remarks>
        /// Two cases, one rule.  An owner-console circle is the owner's own and no app's business
        /// (<c>CircleMembershipService.GetCircleDefinitions</c> does not even show it to them); any other
        /// circle belongs to an app, and only that app may act on it.  <paramref name="verb"/> is what
        /// the caller was trying to do, so the refusal says which call was refused.
        /// </remarks>
        private static void AssertCallerMayActOnCircle(CircleDefinition circle, string verb,
            IOdinContext odinContext)
        {
            if (!OwnerConsoleApp.IsOwnerConsole(circle.AppId))
            {
                AssertCallerMayAskAboutApp(circle.AppId.Value, odinContext);
                return;
            }

            if (odinContext.Caller.OdinClientContext?.AppId != null)
            {
                throw new OdinSecurityException(
                    $"An app cannot {verb} circle {circle.Id}; it belongs to the owner, not to an app");
            }
        }

        /// <summary>
        /// Per circle owned by <paramref name="appId"/>, the connections that could be added to it.
        /// </summary>
        /// <remarks>
        /// Computed here rather than left to the client, which could derive the same answer from the
        /// connection list it already receives -- but only by paging the whole list to produce a
        /// number, on a page that is mostly not about this.  One pass over connections answers for
        /// every circle at once.
        /// <para>
        /// Circles with nothing to offer are omitted, so an empty list means "nothing to do" without
        /// the caller inspecting counts.
        /// </para>
        /// </remarks>
        public async Task<List<CircleEnrollmentCandidates>> GetEnrollmentCandidatesForAppAsync(Guid appId,
            IOdinContext odinContext)
        {
            // Callable by the owning app as well as the console. The eligibility rule is subtle
            // enough -- GrantOn semantics, auto-connected exclusion, entries already deposited or
            // queued -- that every app reimplementing it from the connection list would drift from
            // this one. Answering here keeps a single definition of who qualifies.
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnections);
            AssertCallerMayAskAboutApp(appId, odinContext);

            var circles = (await circleDefinitionService.GetCirclesAsync())
                .Where(c => c.AppId == appId)
                .ToList();

            return await GetEnrollmentCandidatesAsync(circles, odinContext);
        }

        /// <summary>
        /// The connections that could be added to one circle but are not in it.
        /// </summary>
        /// <remarks>
        /// The per-app query cannot answer for a circle that belongs to no app, and an owner's own
        /// circle carries a <see cref="CircleGrantOn"/> like any other -- so without this, changing
        /// that rule would produce a backlog nothing could report.
        /// <para>
        /// An app may ask only about a circle it owns.  A circle owned by no app is the owner's, and
        /// only the owner may ask about it: the answer is drawn from every connection on the
        /// identity.
        /// </para>
        /// </remarks>
        public async Task<CircleEnrollmentCandidates> GetEnrollmentCandidatesForCircleAsync(GuidId circleId,
            IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnections);

            var circle = await GetCircleCallerMayActOnAsync(circleId, "ask about", odinContext);

            var result = await GetEnrollmentCandidatesAsync([circle], odinContext);

            // Never null, unlike the per-app list which omits empty circles: a caller asking about one
            // named circle wants "none" as an answer, not an absence to interpret.
            return result.FirstOrDefault() ?? new CircleEnrollmentCandidates
            {
                CircleId = circle.Id.Value,
                CircleName = circle.Name,
                GrantOn = circle.GrantOn,
                Candidates = []
            };
        }

        /// <summary>
        /// One pass over connections, answering for every circle handed in.
        /// </summary>
        private async Task<List<CircleEnrollmentCandidates>> GetEnrollmentCandidatesAsync(
            List<CircleDefinition> circles, IOdinContext odinContext)
        {
            if (circles.Count == 0)
            {
                return [];
            }

            var byCircle = circles.ToDictionary(c => c.Id.Value, _ => new List<EnrollmentCandidate>());

            string cursor = null;
            do
            {
                var page = await GetConnectionsInternalAsync(int.MaxValue, cursor, ConnectionStatus.Connected,
                    odinContext);
                cursor = page.Cursor;

                foreach (var icr in page.Results)
                {
                    foreach (var circle in circles.Where(circle => IsEnrollmentCandidate(icr, circle)))
                    {
                        // The review date travels with the name: it is what qualifies them, and an
                        // owner approving access deserves to see the basis rather than take it on
                        // trust. Null on a Connect circle, where connecting is the qualifying act.
                        byCircle[circle.Id.Value].Add(new EnrollmentCandidate
                        {
                            OdinId = icr.OdinId,
                            ReviewedAt = circle.GrantOn == CircleGrantOn.Review ? icr.ReviewedAt : null
                        });
                    }
                }
            } while (!string.IsNullOrEmpty(cursor));

            return circles
                .Where(c => byCircle[c.Id.Value].Count > 0)
                .Select(c => new CircleEnrollmentCandidates
                {
                    CircleId = c.Id.Value,
                    CircleName = c.Name,
                    GrantOn = c.GrantOn,
                    Candidates = byCircle[c.Id.Value]
                })
                .ToList();
        }

        /// <summary>
        /// Adds several identities to one circle, reporting what each became.
        /// </summary>
        /// <remarks>
        /// A loop the caller could have written, kept server-side for two reasons: fourteen round
        /// trips to add fourteen contacts is the wrong shape, and a per-identity failure should not
        /// abort the rest -- someone who stopped qualifying since the page was drawn is a skip, not
        /// an error for everybody behind them.
        /// <para>
        /// Eligibility is re-checked per identity (<see cref="ExplicitEnrollmentRefusal"/>).  The list
        /// arrives from a client holding a view that may be seconds old, and acting on it unchecked
        /// would be trusting the client about who belongs in a circle.  The check is wider than the
        /// offer's: a person named explicitly may also go into a manually managed circle, if reviewed.
        /// </para>
        /// </remarks>
        public async Task<EnrollmentResult> EnrollManyInCircleAsync(GuidId circleId, List<OdinId> odinIds,
            IOdinContext odinContext)
        {
            var circle = await GetCircleCallerMayChangeMembersOfAsync(circleId, "enrol identities into", odinContext);

            var result = new EnrollmentResult();

            // A skip says why, as the single add's refusal would: no code means it already holds or awaits the
            // circle.  Only a skip carries a code.
            void Record(OdinId odinId, EnrollmentOutcomeKind kind, OdinClientErrorCode? errorCode = null)
            {
                switch (kind)
                {
                    case EnrollmentOutcomeKind.Enrolled:
                        result.Enrolled++;
                        break;
                    case EnrollmentOutcomeKind.Deposited:
                        result.Deposited++;
                        break;
                    default:
                        result.Skipped++;
                        break;
                }

                result.Outcomes.Add(new EnrollmentOutcome
                {
                    OdinId = odinId, Kind = kind, ErrorCode = kind == EnrollmentOutcomeKind.Skipped ? errorCode : null
                });
            }

            foreach (var odinId in odinIds ?? [])
            {
                var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);

                var refusal = ExplicitEnrollmentRefusal(icr, odinId, circle);
                if (refusal != null || IsAlreadyEnrolled(icr, circle))
                {
                    Record(odinId, EnrollmentOutcomeKind.Skipped, refusal?.ErrorCode);
                    continue;
                }

                try
                {
                    await EnrollInCircleInternalAsync(circle.Id, odinId, odinContext);
                }
                catch (Exception e)
                {
                    // One contact's bad state is not the rest of the list's problem.  A refusal with a code is an
                    // expected answer, told in the outcome; anything else is worth the stack.
                    var errorCode = ErrorCodeOf(e);
                    if (errorCode == OdinClientErrorCode.UnhandledScenario)
                    {
                        logger.LogWarning(e, "Could not enrol {odinId} in circle {circleId} during a bulk add",
                            odinId, circleId);
                    }
                    else
                    {
                        logger.LogInformation("Did not enrol {odinId} in circle {circleId} during a bulk add: {errorCode} ({message})",
                            odinId, circleId, errorCode, e.Message);
                    }

                    Record(odinId, EnrollmentOutcomeKind.Skipped, errorCode);
                    continue;
                }

                // Read back rather than assume: with the master key this mints a grant outright, but
                // the branch that decides lives in EnrollInCircleInternalAsync and the point of
                // reporting separately is to not restate its rules from memory here.
                var after = await GetIdentityConnectionRegistrationInternalAsync(odinId);
                if (after?.PeerKeyStore?.CircleGrants.ContainsKey(circleId) ?? false)
                {
                    Record(odinId, EnrollmentOutcomeKind.Enrolled);
                }
                else if (after?.PeerKeyStore?.DepositedGrants.Any(d => d.CircleId == circleId) ?? false)
                {
                    Record(odinId, EnrollmentOutcomeKind.Deposited);
                }
                else
                {
                    logger.LogWarning("Enrolling {odinId} in circle {circleId} during a bulk add neither granted nor deposited",
                        odinId, circleId);
                    Record(odinId, EnrollmentOutcomeKind.Skipped, OdinClientErrorCode.UnhandledScenario);
                }
            }

            logger.LogInformation(
                "Bulk enrolment into circle {circleId}: {enrolled} enrolled, {deposited} deposited, {skipped} skipped",
                circleId, result.Enrolled, result.Deposited, result.Skipped);

            // Once for the whole batch, as on a single add (EnrollInCircleAsync).
            if (result.Enrolled + result.Deposited > 0)
            {
                await odinContextCache.ResetAsync();
            }

            return result;
        }

        /// <summary>
        /// Puts one explicitly named contact into a circle, by the same rules as
        /// <see cref="EnrollManyInCircleAsync"/>, and says why when it cannot.
        /// </summary>
        /// <remarks>
        /// Serves <c>POST /api/v2/connections/circles/add</c>, which installed mobile apps still call.  Unlike
        /// the bulk add it does not swallow a refusal: one person, one answer, and the app shows the reason
        /// (a 400's title) or acts on its code (<see cref="OdinClientErrorCode.CannotSourceDriveStorageKeyForGrant"/>).
        /// Someone already in the circle is a no-op.
        /// </remarks>
        public async Task EnrollInCircleAsync(GuidId circleId, OdinId odinId, IOdinContext odinContext)
        {
            var circle = await GetCircleCallerMayChangeMembersOfAsync(circleId, "enrol identities into", odinContext);
            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);

            var refusal = ExplicitEnrollmentRefusal(icr, odinId, circle);
            if (refusal != null)
            {
                throw refusal;
            }

            if (IsAlreadyEnrolled(icr, circle))
            {
                return;
            }

            await EnrollInCircleInternalAsync(circle.Id, odinId, odinContext);

            // As on revoke: a member whose permission context is cached would otherwise not see the new circle --
            // nor, for an app's add, convert its deposit at their next call -- until that context expires.
            await odinContextCache.ResetAsync();
        }

        /// <summary>
        /// The circle an owner-side caller adds to or removes from: what <see cref="GetCircleCallerMayActOnAsync"/>
        /// allows -- the owner console any circle, an app one it owns, owning it being its authority -- or any
        /// circle for a caller holding <see cref="PermissionKeys.ManageCircleMembership"/>.
        /// </summary>
        /// <remarks>
        /// The key is how an app changes the members of circles it does not own, which ownership alone refuses
        /// in three places: a built-in circle not yet stamped with its app (an identity the upgrade has not
        /// reached), another app's circle (Chat adding to Friends or Emergency Location Access), and the
        /// owner's own circles.  New third-party registrations are not offered 51, but Chat keeps it by
        /// default for the second case, on an older identity whose Chat still holds those circles' drives.  Reads ("ask about") stay ownership-only.
        /// </remarks>
        private async Task<CircleDefinition> GetCircleCallerMayChangeMembersOfAsync(GuidId circleId, string verb,
            IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsOwner();
            return await GetCircleCallerMayActOnAsync(circleId, verb, odinContext,
                anyCircle: odinContext.PermissionsContext.HasPermission(PermissionKeys.ManageCircleMembership));
        }

        /// <summary>
        /// The circle, once <see cref="AssertCallerMayActOnCircle"/> has let the caller <paramref name="verb"/> it,
        /// or unchecked when <paramref name="anyCircle"/>.
        /// </summary>
        private async Task<CircleDefinition> GetCircleCallerMayActOnAsync(GuidId circleId, string verb, IOdinContext odinContext,
            bool anyCircle = false)
        {
            var circle = await circleDefinitionService.GetCircleAsync(circleId);
            if (circle == null)
            {
                throw new OdinClientException($"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }

            if (!anyCircle)
            {
                AssertCallerMayActOnCircle(circle, verb, odinContext);
            }

            return circle;
        }

        /// <summary>
        /// Why a contact someone named may not go into this circle, or null when they may.
        /// </summary>
        /// <remarks>
        /// Wider than <see cref="IsEnrollmentCandidate"/>, which decides what to <i>offer</i>: a person named
        /// explicitly may go into a manually managed circle too.  But membership of a manual or
        /// review-granted circle implies review (see <see cref="ClearReviewAsync"/>), so an unreviewed
        /// contact is refused there; a circle granted on connect needs only the connection.
        /// </remarks>
        private static OdinClientException ExplicitEnrollmentRefusal(IdentityConnectionRegistration icr, OdinId odinId,
            CircleDefinition circle)
        {
            if (icr == null || !icr.IsConnected())
            {
                return new OdinClientException($"{odinId} is not connected", OdinClientErrorCode.NotAConnectedIdentity);
            }

            var needsReview = circle.GrantOn is CircleGrantOn.Review or CircleGrantOn.None;
            if (needsReview && !icr.IsReviewed())
            {
                return new OdinClientException($"Review {odinId} before adding them to {circle.Name}",
                    OdinClientErrorCode.ContactNotReviewed);
            }

            return null;
        }

        private static bool IsAlreadyEnrolled(IdentityConnectionRegistration icr, CircleDefinition circle)
        {
            return icr.PeerKeyStore != null && HoldsOrAwaits(icr.PeerKeyStore, circle.Id);
        }

        /// <summary>
        /// The code a single add would answer <paramref name="e"/> with: a refusal's own (a 400's or, for a grant the
        /// caller can't source, a 403's), else <see cref="OdinClientErrorCode.UnhandledScenario"/>.
        /// </summary>
        private static OdinClientErrorCode ErrorCodeOf(Exception e) => e switch
        {
            OdinClientException { ErrorCode: not OdinClientErrorCode.NoErrorCode } refusal => refusal.ErrorCode,
            OdinSecurityException { ErrorCode: not OdinClientErrorCode.NoErrorCode } forbidden => forbidden.ErrorCode,
            _ => OdinClientErrorCode.UnhandledScenario
        };

        /// <summary>
        /// Moves a circle from the app that owns it to another.  The escape hatch out of
        /// <see cref="SetCircleOwningAppAsync"/>'s one-way rule.
        /// </summary>
        /// <remarks>
        /// Master key required, not merely owner: an app is the owner acting, and no app should be
        /// able to move a circle -- least of all to itself.  Requiring the key is the sharpest way to
        /// say "owner console only" for an operation with no undo but doing it again.
        /// <para>
        /// The queue rewrite is the whole reason this is not just a definition write.
        /// <c>PendingEnrollment.OwningAppId</c> is denormalised from the definition, and
        /// <see cref="ProcessPendingEnrollmentsForAppAsync"/> filters on that copy -- so an entry left
        /// pointing at the previous app is looked at only by the previous app, which can no longer
        /// source the circle's drive keys and therefore skips it. Nobody else ever sees it. Left
        /// alone, moving a circle silently strands every enrollment queued against it.
        /// </para>
        /// <para>
        /// Both writes are one transaction. Half of this is worse than none: the definition moved
        /// with the copies left behind is exactly the stranded state, and the copies moved without
        /// the definition points them at an app the circle does not belong to.
        /// </para>
        /// </remarks>
        public async Task<int> ReassignCircleOwningAppAsync(GuidId circleId, Guid appId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            OdinValidationUtils.AssertNotEmptyGuid(appId, nameof(appId));

            var app = await appRegistrationService.GetRegisteredAppOrThrowAsync(appId, odinContext);

            var circle = await circleDefinitionService.GetCircleAsync(circleId);
            if (circle == null)
            {
                throw new OdinClientException($"Circle {circleId} does not exist",
                    OdinClientErrorCode.CircleNotFound);
            }

            var previousAppId = circle.AppId;

            await using var tx = await db.BeginStackedTransactionAsync();

            await circleDefinitionService.ReassignOwningAppAsync(circleId, appId);

            // The app receiving it needs the same access adoption grants. The app losing it keeps
            // what it has: it may well need those drives for reasons that have nothing to do with
            // this circle, and guessing which grants existed only to serve it would be exactly that.
            await GrantAppTheCirclesDrivesAsync(appId, circle, odinContext);

            var entriesRepointed = await RepointPendingEnrollmentsAsync(circleId, appId, odinContext);

            tx.AddPostCommitAction(() => mediator.Publish(new CircleDefinitionChangedNotification
            {
                OdinContext = odinContext,
                CircleId = circleId.Value,
                Change = CircleDefinitionChangeType.Updated,
            }));
            // The circle's notification names only its new app
            if (previousAppId is { } previous && !OwnerConsoleApp.IsOwnerConsole(previous))
            {
                tx.AddPostCommitAction(() => mediator.Publish(new AppGrantsMayHaveChangedNotification
                {
                    OdinContext = odinContext,
                    AppId = previous
                }));
            }
            tx.Commit();

            logger.LogInformation(
                "Circle {circleId} moved from app {previousAppId} to {appName} ({appId}); " +
                "{entriesRepointed} pending enrollment(s) re-pointed",
                circleId, previousAppId, app.Name, appId, entriesRepointed);

            return entriesRepointed;
        }

        /// <summary>
        /// Points every queued enrollment for a circle at the app that now owns it.
        /// </summary>
        /// <remarks>
        /// <c>PendingEnrollment.OwningAppId</c> is a copy of the definition's, and
        /// <see cref="ProcessPendingEnrollmentsForAppAsync"/> filters on the copy -- so an entry left
        /// naming the previous owner is looked at only by the previous owner, who no longer has the
        /// circle and skips it.  Nobody else ever sees it.  Both moves an owner can make need this: an
        /// adoption out of the owner console, and a move between two apps.
        /// <para>
        /// Caller's transaction, deliberately.  Half of either operation -- the definition moved with the
        /// copies left behind -- is the stranded state this exists to prevent.
        /// </para>
        /// </remarks>
        private async Task<int> RepointPendingEnrollmentsAsync(GuidId circleId, Guid appId, IOdinContext odinContext)
        {
            var entriesRepointed = 0;
            string cursor = null;
            do
            {
                var page = await GetConnectionsInternalAsync(int.MaxValue, cursor, ConnectionStatus.Connected,
                    odinContext);
                cursor = page.Cursor;

                foreach (var icr in page.Results)
                {
                    if (!(icr.PeerKeyStore?.HasPendingEnrollments ?? false))
                    {
                        continue;
                    }

                    var stale = icr.PeerKeyStore.PendingEnrollments
                        .Where(p => p.CircleId == circleId && p.OwningAppId != appId)
                        .ToList();

                    if (stale.Count == 0)
                    {
                        continue;
                    }

                    foreach (var entry in stale)
                    {
                        entry.OwningAppId = appId;
                        entriesRepointed++;
                    }

                    await SaveIcrAsync(icr, odinContext);
                }
            } while (!string.IsNullOrEmpty(cursor));

            return entriesRepointed;
        }

        /// <summary>
        /// Takes a circle out of a store entirely: its grant, its app grants, and any deposit or queued
        /// enrollment that would otherwise put it back.  Returns how many entries went.
        /// </summary>
        private static int StripCircle(PeerKeyStore store, Guid circleId)
        {
            var removed = store.CircleGrants.Remove(circleId) ? 1 : 0;
            foreach (var appCircleGrants in store.AppGrants.Values)
            {
                removed += appCircleGrants.Remove(circleId) ? 1 : 0;
            }

            removed += store.DepositedGrants?.RemoveAll(d => d.CircleId == circleId) ?? 0;
            removed += store.PendingEnrollments?.RemoveAll(p => p.CircleId == circleId) ?? 0;
            return removed;
        }

        /// <summary>
        /// Strips the given circles from every connection record, whatever its status: the circle grant, the
        /// app grants issued through it, and any deposit or pending enrollment naming it.  For circles being
        /// deleted outright.  Returns the number of records changed.
        /// </summary>
        public async Task<int> RemoveCirclesFromAllConnectionsAsync(IReadOnlyCollection<Guid> circleIds,
            IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            var changed = 0;
            foreach (var status in new[] { ConnectionStatus.Connected, ConnectionStatus.Blocked, ConnectionStatus.None })
            {
                string cursor = null;
                do
                {
                    var page = await GetConnectionsInternalAsync(int.MaxValue, cursor, status, odinContext);
                    cursor = page.Cursor;

                    foreach (var icr in page.Results)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var store = icr.PeerKeyStore;
                        if (store == null)
                        {
                            continue;
                        }

                        var removed = 0;
                        foreach (var circleId in circleIds)
                        {
                            removed += StripCircle(store, circleId);
                        }

                        foreach (var emptied in store.AppGrants.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList())
                        {
                            store.AppGrants.Remove(emptied);
                        }

                        if (removed == 0)
                        {
                            continue;
                        }

                        // UpsertAsync rewrites the circle-member and app-grant rows from the record.
                        await SaveIcrAsync(icr, odinContext);
                        changed++;
                    }
                } while (!string.IsNullOrEmpty(cursor));
            }

            await odinContextCache.ResetAsync();
            return changed;
        }

        public async Task<List<OdinId>> GetInvalidMembersOfCircleDefinition(CircleDefinition circleDef, IOdinContext odinContext)
        {
            await circleMembershipService.AssertValidDriveGrantsAsync(circleDef.DriveGrants);

            var members = await GetCircleMembersAsync(circleDef.Id, odinContext);

            var invalid = new List<OdinId>();
            foreach (var odinId in members)
            {
                var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
                var hasCg = icr.PeerKeyStore.CircleGrants.TryGetValue(circleDef.Id, out _);

                if (icr.IsConnected() && !hasCg)
                {
                    invalid.Add(icr.OdinId);
                }
            }

            return invalid;
        }

        /// <summary>
        /// Deletes a circle.  Refused while it has members unless <paramref name="removeMembers"/>, which
        /// first revokes the circle from every member, identity and YouAuth domain alike.
        /// </summary>
        public async Task DeleteCircleDefinitionAsync(GuidId circleId, IOdinContext odinContext, bool removeMembers = false)
        {
            if (removeMembers)
            {
                await RemoveAllCircleMembersAsync(circleId, odinContext);
            }

            await circleMembershipService.DeleteAsync(circleId, odinContext);

            await mediator.Publish(new CircleDefinitionChangedNotification
            {
                OdinContext = odinContext,
                CircleId = circleId.Value,
                Change = CircleDefinitionChangeType.Deleted,
            });
        }

        /// <remarks>
        /// Asks whether the circle may be deleted before touching anyone, so a refused delete never
        /// leaves the circle stripped of its members.  Deleting authorizes the revokes: the caller may
        /// delete this circle, so needs no <see cref="PermissionKeys.ManageCircleMembership"/> as well.
        /// <para>
        /// Not one transaction -- each identity's revoke takes the connection lock and saves its ICR.  A
        /// failure part-way leaves some members removed and the circle in place; running it again
        /// finishes the job.
        /// </para>
        /// </remarks>
        private async Task RemoveAllCircleMembersAsync(GuidId circleId, IOdinContext odinContext)
        {
            await circleMembershipService.AssertCallerMayDeleteAsync(circleId, odinContext);

            var members = await circleMembershipService.GetDomainsInCircleAsync(circleId, odinContext, overrideHack: true);
            foreach (var member in members.Where(m => m.DomainType == DomainType.Identity))
            {
                await RevokeCircleAccessInternalAsync(circleId, new OdinId(member.Domain), odinContext);
            }

            await circleMembershipService.RemoveCircleMembersAsync(circleId,
                members.Where(m => m.DomainType == DomainType.YouAuth).Select(m => m.Domain));

            if (members.Count > 0)
            {
                await odinContextCache.ResetAsync();
            }
        }

        public async Task Handle(AppRegistrationChangedNotification notification, CancellationToken cancellationToken)
        {
            var odinContext = notification.OdinContext;
            await this.ReconcileAuthorizedCircles(notification.OldAppRegistration?.Redacted(), notification.NewAppRegistration.Redacted(),
                odinContext);
        }

        /// <summary>
        /// Drops a connection the other side no longer knows, as its answer to a call of ours says: they disconnected, and
        /// their notice of it hasn't come (<see cref="ReceiveRemoteDisconnectAsync"/>), or won't.  They may have blocked us
        /// instead: their answer is the same, so as not to tell.
        /// </summary>
        public async Task RevokeConnectionAsync(OdinId odinId, IOdinContext odinContext)
        {
            // The answer may come after the owner blocked them, and a block is the owner's to end
            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);
            if (icr.Status != ConnectionStatus.Connected)
            {
                return;
            }

            await Benchmark.MillisecondsAsync(logger, "RevokeConnectionAsync:DeleteAsync",
                async () => { await DeleteConnectionAsync(icr); });

            await Benchmark.MillisecondsAsync(logger, "RevokeConnectionAsync:Publish", async () =>
            {
                await mediator.Publish(new ConnectionDeletedNotification()
                {
                    OdinId = odinId,
                    OdinContext = odinContext,
                });
            });
        }

        public async Task<IcrTroubleshootingInfo> GetTroubleshootingInfoAsync(OdinId odinId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var info = new IcrTroubleshootingInfo();
            var circleDefinitions = (await circleDefinitionService.GetCirclesAsync()).ToList();
            var icr = await GetIdentityConnectionRegistrationInternalAsync(odinId);

            info.Icr = icr.Redacted();

            ArgumentNullException.ThrowIfNull(icr);
            ArgumentNullException.ThrowIfNull(icr.PeerKeyStore);
            ArgumentNullException.ThrowIfNull(icr.PeerKeyStore.CircleGrants);

            // Get all circles on identity
            foreach (var definition in circleDefinitions)
            {
                ArgumentNullException.ThrowIfNull(definition);

                var isCircleMember = icr.PeerKeyStore.CircleGrants.TryGetValue(definition.Id, out var circleGrant);
                var hasCircleGrant = circleGrant != null;

                var summary = isCircleMember ? "Identity is in this circle" : "Identity is not a member of this circle";
                var actualPermissionKeys = circleGrant?.PermissionSet?.Redacted() ?? new RedactedPermissionSet() { Keys = [] };
                // A circle that grants only drives has no permission set at all
                var expectedPermissionKeys = definition.Permissions?.Redacted() ?? new RedactedPermissionSet() { Keys = [] };
                var permissionKeysMatch = expectedPermissionKeys.Keys.Order().SequenceEqual(actualPermissionKeys.Keys.Order());

                var ci = new CircleInfo()
                {
                    CircleDefinitionId = definition.Id,
                    CircleDefinitionName = definition.Name,
                    CircleDefinitionDriveGrantCount = definition.DriveGrants?.Count() ?? 0,
                    Analysis = new CircleAnalysis()
                    {
                        IsCircleMember = isCircleMember,
                        Summary = summary,
                        PermissionKeysAreValid = permissionKeysMatch,
                        ExpectedPermissionKeys = expectedPermissionKeys,
                        ActualPermissionKeys = actualPermissionKeys,
                        DriveGrantAnalysis = new List<DriveGrantInfo>(),
                    }
                };

                if (isCircleMember && definition.DriveGrants != null && hasCircleGrant)
                {
                    foreach (var expectedDriveGrant in definition.DriveGrants)
                    {
                        var driveId = expectedDriveGrant.PermissionedDrive.Drive.Alias;
                        var driveInfo = await driveManager.GetDriveAsync(driveId);

                        var grantedDrive = circleGrant.KeyStoreKeyEncryptedDriveGrants.SingleOrDefault(dg =>
                            dg.PermissionedDrive == expectedDriveGrant.PermissionedDrive);

                        //you must have drive-read permission to get the Key Store Key
                        // you can have write permission w/o having the storage key
                        var driveIsGranted = grantedDrive != null;
                        var encryptedKeyLength = grantedDrive?.KeyStoreKeyEncryptedStorageKey?.KeyEncrypted?.Length ?? 0;

                        var expectedDrivePermission = expectedDriveGrant.PermissionedDrive.Permission;
                        var actualDrivePermission = grantedDrive?.PermissionedDrive.Permission ?? DrivePermission.None;

                        var drivePermissionIsValid = expectedDrivePermission == actualDrivePermission;
                        var hasValidEncryptionKey = true;
                        if (expectedDrivePermission.HasFlag(DrivePermission.Read))
                        {
                            hasValidEncryptionKey = encryptedKeyLength > 0;
                        }

                        var isValid = driveIsGranted && drivePermissionIsValid && hasValidEncryptionKey;
                        var dgi = new DriveGrantInfo()
                        {
                            DriveName = driveInfo.Name,
                            TargetDrive = driveInfo.TargetDriveInfo,
                            DrivePermissionIsValid = drivePermissionIsValid,
                            HasValidEncryptionKey = hasValidEncryptionKey,
                            DriveGrantIsValid = isValid,
                            DriveIsGranted = driveIsGranted,
                            ExpectedDrivePermission = expectedDrivePermission,
                            ActualDrivePermission = actualDrivePermission,
                            EncryptedKeyLength = encryptedKeyLength
                        };

                        ci.Analysis.DriveGrantAnalysis.Add(dgi);
                    }
                }

                info.Circles.Add(ci);
            }

            return info;
        }

        public async Task ReconcileAuthorizedCircles(RedactedAppRegistration oldAppRegistration, RedactedAppRegistration newAppRegistration,
            IOdinContext odinContext)
        {
            var masterKey = odinContext.Caller.GetMasterKey();
            var appKey = newAppRegistration.AppId.Value;

            await using var tx = await db.BeginStackedTransactionAsync();

            if (null != oldAppRegistration)
            {
                var circlesToRevoke = oldAppRegistration.AuthorizedCircles.Except(newAppRegistration.AuthorizedCircles);
                //TODO: spin thru circles to revoke an update members

                foreach (var circleId in circlesToRevoke)
                {
                    //get all circle members and update their grants
                    var members = await this.GetCircleMembersAsync(circleId, odinContext);

                    foreach (var odinId in members)
                    {
                        // A member may hold no grant for the app, e.g. after an earlier reconcile failed or skipped
                        // it (#2000), or have no connection record at all (a membership row it outlived): nothing to
                        // take away then
                        var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
                        if (icr.PeerKeyStore?.AppGrants.TryGetValue(appKey, out var appCircleGrants) == true &&
                            appCircleGrants?.Remove(circleId) == true)
                        {
                            await this.SaveIcrAsync(icr, odinContext);
                        }
                    }
                }
            }

            foreach (var circleId in newAppRegistration.AuthorizedCircles ?? new List<Guid>())
            {
                //get all circle members and update their grants
                var members = await this.GetCircleMembersAsync(circleId, odinContext);

                foreach (var odinId in members)
                {
                    var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

                    // A membership row the connection record no longer backs has nothing to grant to. Skipped: the
                    // save and this reconcile now roll back together (#2000), so failing here would block every
                    // change of the app's circles, the V19ToV20 upgrade's included
                    if (icr.PeerKeyStore == null)
                    {
                        logger.LogWarning("ReconcileAuthorizedCircles: {identity} is in circle {circleId} but has no " +
                                          "connection record; skipping its app grant", odinId, circleId);
                        continue;
                    }

                    // The same upgrades UpdateCircleDefinitionAsync runs before re-granting (#2000). Both write the
                    // stored record, not this copy, so refetch after either: saving the stale copy below would put
                    // the weak token back.  A token that can't be opened is left as it is, as the reconcile did
                    // before it upgraded tokens, instead of failing every member and the app's update with it.  The
                    // same key failures the key store key upgrade tolerates, and a malformed token's (ByteArrayUtil.Split
                    // throws ArgumentException); deliberately no catch-all: a database or programming fault stays one
                    // (and on Postgres would abort the shared transaction anyway)
                    bool tokenUpgraded;
                    try
                    {
                        tokenUpgraded = await UpgradeTokenEncryptionIfNeededAsync(icr, odinContext);
                    }
                    catch (Exception e) when (e is OdinSecurityException or CryptographicException or ArgumentException)
                    {
                        logger.LogWarning(e, "ReconcileAuthorizedCircles: could not upgrade the token of {identity}; " +
                                             "left as it is", odinId);
                        tokenUpgraded = false;
                    }

                    if (await UpgradeMasterKeyStoreKeyEncryptionIfNeededInternalAsync(icr, odinContext) || tokenUpgraded)
                    {
                        icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);
                    }

                    // No Peer Key to mint under -- e.g. its temp weak copy was sealed to a key this identity
                    // has since rotated away.  Skipped, as UpdateCircleDefinitionAsync skips it, rather than
                    // failing every other member and app with it (the v0 -> v1 upgrade included).
                    if (icr.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
                    {
                        logger.LogWarning("ReconcileAuthorizedCircles: ICR for {identity} still requires the master key " +
                                          "encryption upgrade; skipping its app grant for circle {circleId}", icr.OdinId, circleId);
                        continue;
                    }

                    if (!icr.PeerKeyStore.AppGrants.TryGetValue(appKey, out var appCircleGrantDictionary))
                    {
                        appCircleGrantDictionary = new Dictionary<Guid, AppCircleGrant>();
                    }

                    // A peer key the master key doesn't open is skipped like one that still needs its upgrade: the
                    // save and this reconcile roll back together (#2000), so failing here would block every change of
                    // the app's circles for one member's record, the V19ToV20 upgrade's included.  Its grant for the
                    // circle goes: one minted under the app's previous grant must not outlive a narrowed one
                    SensitiveByteArray keyStoreKey;
                    try
                    {
                        keyStoreKey = icr.PeerKeyStore.MasterKeyEncryptedPeerKey.DecryptKeyClone(masterKey);
                    }
                    catch (Exception e) when (e is OdinSecurityException or CryptographicException)
                    {
                        var hadGrant = appCircleGrantDictionary.Remove(circleId);
                        logger.LogWarning(e, "ReconcileAuthorizedCircles: the peer key of {identity} can't be opened; " +
                                             "skipping its app grant for circle {circleId}{removed}", odinId, circleId,
                            hadGrant ? ", and removing the one it held" : "");
                        if (hadGrant)
                        {
                            icr.PeerKeyStore.AppGrants[appKey] = appCircleGrantDictionary;
                            await this.SaveIcrAsync(icr, odinContext);
                        }

                        continue;
                    }

                    try
                    {
                        var appCircleGrant = await this.CreateAppCircleGrantAsync(newAppRegistration, keyStoreKey, circleId,
                            new MasterKeyStorageKeySource(masterKey));
                        appCircleGrantDictionary[appCircleGrant.CircleId] = appCircleGrant;
                    }
                    finally
                    {
                        keyStoreKey.Wipe();
                    }

                    icr.PeerKeyStore.AppGrants[appKey] = appCircleGrantDictionary;
                    await this.SaveIcrAsync(icr, odinContext);
                }
            }
            //

            tx.Commit();
        }

        public async Task<VerifyConnectionResponse> GetCallerVerificationHashAsync(IOdinContext odinContext)
        {
            if (!odinContext.Caller.IsConnected)
            {
                logger.LogDebug("Verification Connection Code - not connected, " +
                                "returning null hash.(AuthContext:{ac})",
                    odinContext.AuthContext);

                return new VerifyConnectionResponse
                {
                    IsConnected = false,
                    Hash = null
                };
            }

            // Look up the verification hash on the caller's icr.
            // Skip the lazy encryption upgrade: this is a peer-context call (caller is the
            // remote identity, not the owner) and the upgrade path requires our own ICR key
            // which is not in scope here. Reading the verification hash does not need the
            // encrypted CAT — only the hash byte field — so the upgrade is unnecessary.
            // The upgrade will happen the next time the owner reads the ICR.
            var callerIcr = await this.GetIcrAsync(odinContext.GetCallerOdinIdOrFail(), odinContext,
                overrideHack: true, tryUpgradeEncryption: false);

            if (callerIcr.VerificationHash.IsNullOrEmpty())
            {
                throw new OdinSecurityException("Cannot verify caller");
            }

            var result = new VerifyConnectionResponse()
            {
                IsConnected = callerIcr.IsConnected(),
                Hash = callerIcr.VerificationHash
            };

            return result;
        }

        /// <summary>
        /// Records the owner's review of a connection: enrolls the circles the owner chose and stamps
        /// <see cref="IdentityConnectionRegistration.ReviewedAt"/>, as one act.
        /// </summary>
        /// <remarks>
        /// docs/connection-defaults.md, "On verify".  Nothing is removed -- whatever the connection already
        /// holds from auto-connect stays -- and the stamp is set once: a later review may enroll more
        /// circles but never moves the original timestamp, which is the date clients show the relationship
        /// from.
        /// </remarks>
        public async Task MarkReviewedAsync(OdinId odinId, IEnumerable<GuidId> circleIds, IOdinContext odinContext)
        {
            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

            if (icr == null || !icr.IsConnected())
            {
                throw new OdinClientException("Cannot review an identity that is not connected",
                    OdinClientErrorCode.IdentityMustBeConnected);
            }

            // What was already waiting before this review, so only what it adds gets announced.
            var alreadyQueued = (icr.PeerKeyStore?.PendingEnrollments ?? [])
                .Select(p => p.CircleId.Value)
                .ToList();

            await using var tx = await db.BeginStackedTransactionAsync();

            if (odinContext.Caller.HasMasterKey)
            {
                // The owner is present, so take the opportunity to re-mint whatever an app had to leave
                // weakly encrypted when it accepted on their behalf.
                await UpgradeTokenEncryptionIfNeededAsync(icr, odinContext);
                await UpgradeMasterKeyStoreKeyEncryptionIfNeededInternalAsync(icr, odinContext);
            }

            foreach (var circleId in circleIds ?? [])
            {
                // The review is the owner's act, and they may well have chosen circles belonging to apps
                // this client cannot serve. Those are recorded rather than refused -- rejecting the whole
                // review because one app's toggle was out of reach would lose the rest of their choices
                // along with it.
                await EnrollInCircleInternalAsync(circleId, odinId, odinContext, ownerReview: true);
            }

            // Stamped last: enrollment rewrites the whole row, so a stamp written before it would be
            // carried forward from a stale in-memory copy and lost.
            await StampReviewedIfUnsetAsync(odinId);

            // After the commit, never before: an app told to come and do work that a rollback then erased
            // would arrive to find nothing, and the queue is what makes this safe to send late.
            tx.AddPostCommitAction(() => PublishPendingEnrollmentNotificationsAsync(odinId, alreadyQueued, odinContext));

            // Peer contexts are cached for an hour keyed on the caller's token; without this the contact
            // keeps running under their pre-review grants long after the owner acted.
            tx.AddPostCommitAction(() => odinContextCache.ResetAsync());
            tx.Commit();
        }

        /// <summary>
        /// Stamps the review on a connection unless it already carries one.
        /// </summary>
        /// <remarks>
        /// Set-once by design: a second review may enroll more circles, but the timestamp keeps saying when
        /// the owner first vouched for this contact.
        /// <para>
        /// Makes no permission check of its own, and neither do its callers: the review endpoints and the
        /// accept of an incoming connection request are both reached only by the owner or an app, gated at
        /// the route, and both are the owner's own act -- the accept being the review happening at accept
        /// time (docs/connection-defaults.md, "On verify").
        /// </para>
        /// </remarks>
        public async Task StampReviewedIfUnsetAsync(OdinId odinId)
        {
            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

            if (icr == null || !icr.IsConnected() || icr.ReviewedAt != null)
            {
                return;
            }

            await circleNetworkStorage.UpdateReviewedAtAsync(odinId, icr.Status, UnixTimeUtc.Now());
        }

        /// <summary>
        /// Tells each app that a review has left it enrollments only it can complete.
        /// </summary>
        /// <remarks>
        /// Read back from the committed record rather than from what the loop believed it wrote, and
        /// filtered to what this review actually added, so a second review of the same contact does not
        /// re-announce work an app has already been told about. An owner-console circle is skipped; it
        /// waits for the owner regardless.
        /// </remarks>
        public async Task PublishPendingEnrollmentNotificationsAsync(OdinId odinId, List<Guid> alreadyQueued,
            IOdinContext odinContext)
        {
            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

            foreach (var entry in icr?.PeerKeyStore?.PendingEnrollments ?? [])
            {
                if (OwnerConsoleApp.IsOwnerConsole(entry.OwningAppId) || alreadyQueued.Contains(entry.CircleId.Value))
                {
                    continue;
                }

                await mediator.Publish(new PendingEnrollmentsAwaitingNotification
                {
                    OdinContext = odinContext,
                    TargetAppId = entry.OwningAppId.Value,
                    OdinId = odinId,
                    CircleId = entry.CircleId.Value
                });
            }
        }

        /// <summary>
        /// Clears the owner's review of a connection ("un-review"), returning it to New.
        /// </summary>
        /// <remarks>
        /// Rejected while the contact holds a personal-circle membership that a review is what grants:
        /// docs/connection-defaults.md -- "circleIdList ACLs check membership, not tier, so membership must
        /// imply review".
        /// <para>
        /// Ambient circles are deliberately excluded from that check, because counting them would make the
        /// clear unreachable rather than safe: a <see cref="CircleGrantOn.Connect"/> circle is by definition
        /// granted without any review, and every shipped one is also <see cref="CircleDesignation.Personal"/>
        /// (see <c>ChatApp.ChatCircle</c>), so every auto-connection would be permanently un-clearable.
        /// </para>
        /// <para>
        /// Nothing is revoked here.  Clearing the stamp only withdraws the owner's vouching; to take
        /// capability away, revoke the circles.
        /// </para>
        /// </remarks>
        public async Task ClearReviewAsync(OdinId odinId, IOdinContext odinContext)
        {
            var icr = await this.GetIdentityConnectionRegistrationInternalAsync(odinId);

            if (icr == null)
            {
                throw new OdinClientException($"No connection found for {odinId}", OdinClientErrorCode.NotAConnectedIdentity);
            }

            if (icr.ReviewedAt == null)
            {
                return;
            }

            var memberships = (icr.PeerKeyStore?.CircleGrants?.Keys ?? (ICollection<Guid>)Array.Empty<Guid>())
                .Concat(icr.PeerKeyStore?.DepositedGrants?.Select(d => d.CircleId.Value) ?? [])
                .Distinct();

            var blocking = new List<BlockingCircle>();

            foreach (var circleId in memberships)
            {
                var definition = await circleDefinitionService.GetCircleAsync(circleId);
                if (definition is { Designation: CircleDesignation.Personal, GrantOn: not CircleGrantOn.Connect })
                {
                    blocking.Add(new BlockingCircle { CircleId = definition.Id, Name = definition.Name });
                }
            }

            // Every offender, not the first one found: the caller has to remove the contact from all of
            // them before the clear can succeed, so reporting one at a time makes them discover the rest
            // one rejected action at a time.  Ids as well as names, so the client can link to each circle
            // rather than resolve a name that is not unique anyway.
            if (blocking.Count > 0)
            {
                throw new OdinClientException(
                    $"Cannot clear the review for {odinId} while they are a member of the personal circle(s) " +
                    $"{string.Join(", ", blocking.Select(c => $"'{c.Name}'"))}; remove them from those first",
                    OdinClientErrorCode.CannotClearReviewWhilePersonalCircleMember)
                {
                    Extensions = new Dictionary<string, object> { ["blockingCircles"] = blocking }
                };
            }

            await circleNetworkStorage.UpdateReviewedAtAsync(odinId, icr.Status, null);

            await odinContextCache.ResetAsync();
        }

        public async Task<bool> ClearVerificationHashAsync(OdinId odinId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            var icr = await this.GetIcrAsync(odinId, odinContext);

            if (!icr.VerificationHash.IsNullOrEmpty())
            {
                await circleNetworkStorage.UpdateVerificationHashAsync(icr.OdinId, icr.Status, []);
                logger.LogDebug("Hash was cleared for identity [{identity}]", icr.OdinId);
                return true;
            }

            return false;
        }


        public async Task<bool> UpdateVerificationHashAsync(OdinId odinId, Guid randomCode, SensitiveByteArray sharedSecret,
            IOdinContext odinContext)
        {
            if (!odinContext.Caller.IsOwner)
            {
                odinContext.Caller.AssertCallerIsConnected();
                OdinValidationUtils.AssertIsTrue(odinId == odinContext.GetCallerOdinIdOrFail(), "caller does not match target identity");
            }

            var icr = await this.GetIcrAsync(odinId, odinContext);

            if (!icr.IsConnected())
            {
                logger.LogDebug("Skipping UpdateVerificationHash -[{icr}] is not connected", icr.OdinId);
                return false;
            }

            // if (icr.VerificationHash.IsNullOrEmpty())
            {
                // this should not occur since this process is running at the same time
                // we introduce the ability to have a null EncryptedClientAccessToken
                // for a connected identity; but #paranoid
                if (icr.EncryptedClientAccessToken == null)
                {
                    logger.LogDebug("Skipping UpdateVerificationHash since connected identity was missing EncryptedClientAccessToken");
                    return false;
                }

                var hash = this.CreateVerificationHash(randomCode, sharedSecret);

                logger.LogDebug("Saving identity [{identity}] with hash [{hash}]", icr.OdinId, hash.ToBase64());

                await circleNetworkStorage.UpdateVerificationHashAsync(icr.OdinId, icr.Status, hash);

                return true;
            }
            //
            // logger.LogDebug("Skipping verification hash update for identity [{identity}] " +
            //                 "called but one is already set [hash:{value}]",
            //     icr.OdinId,
            //     icr.VerificationHash.ToBase64());
            //
            // return false;
        }

        public byte[] CreateVerificationHash(Guid randomCode, SensitiveByteArray sharedSecret)
        {
            var combined = ByteArrayUtil.Combine(randomCode.ToByteArray(), sharedSecret.GetKey());
            var expectedHash = ByteArrayUtil.CalculateSHA256Hash(combined);
            return expectedHash;
        }

        public async Task<ClientAccessToken> CreatePeerIcrClientForCallerAsync(IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsConnected();
            var caller = odinContext.GetCallerOdinIdOrFail();

            var grantKeyStoreKey = odinContext.PermissionsContext.GetKeyStoreKey();
            var (accessRegistration, token) = await exchangeGrantService.CreateClientAccessToken(
                grantKeyStoreKey, ClientTokenType.PeerNotificationSubscriber);

            var icr = await GetIcrAsync(caller, odinContext, overrideHack: true, tryUpgradeEncryption: false);
            var client = new PeerIcrClient
            {
                Identity = caller,
                ConnectionCreated = icr.Created,
                ServerHalfOfClientKey = accessRegistration
            };

            await circleNetworkStorage.SavePeerIcrClientAsync(client);
            return token;
        }

        public async Task<PeerIcrClient> GetPeerIcrClientAsync(Guid accessRegId)
        {
            return await circleNetworkStorage.GetPeerIcrClientAsync(accessRegId);
        }

        /// <summary>
        /// Builds a <see cref="DepositedGrant"/> for the circle: drive storage keys are sourced
        /// from the caller's own permission context (throws for drives beyond its read scope)
        /// and sealed to the store's write-only public key. The caller never touches the store's
        /// key store key and can read nothing back.
        /// </summary>
        /// <summary>
        /// Completes the pending enrollments this caller is able to complete, and leaves the rest.
        /// Returns how many connections were touched and how many enrollments were finished.
        /// </summary>
        /// <remarks>
        /// A pending enrollment is a choice the owner made that nobody present could carry out -- almost
        /// always another app's circle, whose drives only that app can read.  This is the app coming back
        /// to finish its own share of a review someone else's client recorded.
        /// <para>
        /// Owning the circle <i>is</i> the authorization, which is why this asks for no permission of its
        /// own.  The decision was the owner's and was made at review time; the app is carrying it out, not
        /// making it, and a permission about deciding membership has nothing to say about executing a
        /// decision already taken.  An app sees only the entries for circles it owns; the owner console,
        /// scoped to no app, sees them all.
        /// </para>
        /// <para>
        /// Scope is still re-checked per entry rather than trusted from enqueue time, so nothing an app
        /// could not do directly becomes possible by way of the queue.
        /// </para>
        /// <para>
        /// For a read-bearing circle this moves the enrollment one step, not all the way: the app still
        /// cannot reach the Peer Key, so the result is a deposited grant that converts on the contact's
        /// next call, an owner touch, or the upgrade drain.
        /// </para>
        /// </remarks>
        public async Task<(int connectionsProcessed, int enrollmentsCompleted)> ProcessPendingEnrollmentsForAppAsync(
            IOdinContext odinContext)
        {
            // The question is which app is acting, not who the caller is: an app is the owner acting, with
            // less than the owner console has, so neither IsOwner nor HasMasterKey separates the two. An
            // app is scoped to the circles it owns; the owner console, being no app in particular, is not
            // scoped at all.
            var callerAppId = odinContext.Caller.OdinClientContext?.AppId?.Value;

            var connectionsProcessed = 0;
            var enrollmentsCompleted = 0;

            string cursor = null;
            do
            {
                var page = await GetConnectionsInternalAsync(int.MaxValue, cursor, ConnectionStatus.Connected, odinContext);
                cursor = page.Cursor;

                foreach (var icr in page.Results)
                {
                    if (!(icr.PeerKeyStore?.HasPendingEnrollments ?? false))
                    {
                        continue;
                    }

                    var completed = new List<GuidId>();

                    foreach (var entry in icr.PeerKeyStore.PendingEnrollments.ToList())
                    {
                        // Everything about one entry is inside the try, not just the enrolment: reading
                        // the definition and deciding whether this caller can grant it both reach into
                        // the drive manager, which throws for a drive that has gone missing. A throw
                        // there would otherwise abort the whole pass -- every later entry on this
                        // connection and every connection after it -- for one unlucky entry.
                        try
                        {
                            var circleDefinition = await circleDefinitionService.GetCircleAsync(entry.CircleId);

                            if (circleDefinition == null)
                            {
                                // The circle was deleted while the entry waited. There is nothing left to
                                // grant, so drop it rather than keeping an entry that can never complete
                                // -- the same way a deposit for a deleted circle is dropped at conversion.
                                logger.LogDebug("Dropping pending enrollment for {odinId}: circle {circleId} no longer exists",
                                    icr.OdinId, entry.CircleId);
                                completed.Add(entry.CircleId);
                                continue;
                            }

                            // Ownership is read from the definition, never from the entry's copy of it.
                            // PendingEnrollment.OwningAppId is denormalised at enqueue time, so it is
                            // whatever the circle said back then: adopting an unowned circle, or moving
                            // one between apps, leaves every waiting entry pointing at the previous
                            // answer. Filtering on that copy made the owning app process nothing at all,
                            // silently, which is the opposite of what adopting a circle is for. Nothing
                            // is saved by the copy here either -- the definition is loaded either way,
                            // one line above.
                            //
                            // A keyless circle is the exception: any caller can mint it, so it does not
                            // wait for its owning app (IsOutOfReachAsync). Entries parked before #1946
                            // drain this way the next time any app calls in. An owner-console circle still
                            // waits for the owner; AssertAppMayEnroll would refuse the app anyway.
                            var anyAppMayFinish = !await RequiresPeerKeyAsync(circleDefinition) &&
                                                  !OwnerConsoleApp.IsOwnerConsole(circleDefinition.AppId);
                            if (callerAppId != null && circleDefinition.AppId != callerAppId && !anyAppMayFinish)
                            {
                                logger.LogDebug(
                                    "Skipping pending enrollment for {odinId} in circle {circleId}: it belongs to " +
                                    "app {owningAppId}, not to the calling app {callerAppId}",
                                    icr.OdinId, entry.CircleId, circleDefinition.AppId, callerAppId);
                                continue;
                            }

                            if (await IsOutOfReachAsync(circleDefinition, odinContext))
                            {
                                // The reason an app that owns the circle still cannot finish the job:
                                // completing it needs the storage keys for the circle's drives, and this
                                // caller cannot source them. Left queued for a caller that can.
                                logger.LogDebug(
                                    "Leaving pending enrollment for {odinId} in circle {circleId} queued: the caller " +
                                    "cannot source the storage keys for its drives",
                                    icr.OdinId, entry.CircleId);
                                continue;
                            }

                            // The entry is a choice the owner made in a review, so it is carried out as one.
                            await EnrollInCircleInternalAsync(entry.CircleId, icr.OdinId, odinContext, ownerReview: true);
                            completed.Add(entry.CircleId);
                            enrollmentsCompleted++;
                        }
                        catch (Exception e)
                        {
                            // Left in place, so it is retried next time rather than being lost.
                            logger.LogWarning(e,
                                "Failed to complete pending enrollment for {odinId} in circle {circleId}; leaving it queued",
                                icr.OdinId, entry.CircleId);
                        }
                    }

                    if (completed.Count == 0)
                    {
                        continue;
                    }

                    // Re-read before stripping: enrollment saved the record itself, so the copy in hand is
                    // now stale and writing it back would undo the grant just made.
                    var current = await GetIdentityConnectionRegistrationInternalAsync(icr.OdinId);
                    current.PeerKeyStore.PendingEnrollments.RemoveAll(p => completed.Any(c => c == p.CircleId));
                    await SaveIcrAsync(current, odinContext);

                    connectionsProcessed++;
                }
            } while (!string.IsNullOrEmpty(cursor));

            // As on any add: a contact whose permission context is cached would otherwise not see the circle --
            // nor convert a deposit made here at their next call -- until that context expires.  Once per pass.
            if (enrollmentsCompleted > 0)
            {
                await odinContextCache.ResetAsync();
            }

            return (connectionsProcessed, enrollmentsCompleted);
        }

        /// <summary>
        /// True when minting this circle's grant needs the connection's Peer Key -- i.e. when some drive
        /// grant carries a storage key that has to be wrapped for the member
        /// (<see cref="StorageDrive.GrantCarriesStorageKey"/>).
        /// </summary>
        /// <remarks>
        /// This is the line between a grant an app can mint on its own and one it cannot.  A read grant
        /// escrows the drive's storage key under the Peer Key, which only the owner (master key) and the
        /// peer (their CAT) can reach -- so an app has to deposit it instead and let conversion finish the
        /// job.  A write/react grant, or any grant on a zero-knowledge drive, carries no key material at
        /// all: it is a plaintext <c>{driveId, permission}</c> record, and the Peer Key never enters into it.
        /// <para>
        /// Permission keys are deliberately not counted.  They live in clear on the grant, so they need no
        /// Peer Key either; whether an app may hand them out is a policy question, and the deposit path
        /// already answers it "yes" by carrying <c>PermissionSet</c> through untouched.
        /// </para>
        /// </remarks>
        private async Task<bool> RequiresPeerKeyAsync(CircleDefinition circleDefinition)
        {
            foreach (var req in circleDefinition.DriveGrants ?? [])
            {
                var drive = await driveManager.GetDriveAsync(req.PermissionedDrive.Drive.Alias, true);
                if (drive.GrantCarriesStorageKey(req.PermissionedDrive.Permission))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether this caller could produce every part of the circle's grant itself.
        /// </summary>
        /// <remarks>
        /// Deliberately mirrors what <see cref="CreateDepositedGrantAsync"/> actually does, rather than
        /// approximating it: a drive grant carrying Read needs the drive's storage key, which is sourced
        /// through <see cref="PermissionContextStorageKeySource"/> and so asks
        /// <c>TryGetDriveStorageKey</c>; one that does not need a key needs only that the caller holds the
        /// permission it is handing out.  Answering differently from the builder would either enqueue work
        /// that would have succeeded, or attempt work that throws.
        /// </remarks>
        private async Task<bool> CallerCanGrantCircleAsync(CircleDefinition circleDefinition, IOdinContext odinContext)
        {
            foreach (var req in circleDefinition.DriveGrants ?? [])
            {
                var drive = await driveManager.GetDriveAsync(req.PermissionedDrive.Drive.Alias, true);
                var permission = req.PermissionedDrive.Permission;

                var needsStorageKey = drive.GrantCarriesStorageKey(permission);

                if (needsStorageKey)
                {
                    if (!odinContext.PermissionsContext.HoldsDriveStorageKey(drive.Id))
                    {
                        return false;
                    }

                    continue;
                }

                if (!odinContext.PermissionsContext.HasDrivePermission(drive.Id, permission))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Records that the owner asked for a circle nothing present could grant.  Idempotent -- a circle
        /// already enqueued, deposited or granted is left alone.
        /// </summary>
        private void EnqueuePendingEnrollment(IdentityConnectionRegistration icr, CircleDefinition circleDefinition,
            IOdinContext odinContext)
        {
            if (!EnqueuePendingEnrollment(icr.PeerKeyStore, NewPendingEnrollment(circleDefinition, odinContext)))
            {
                return;
            }

            logger.LogDebug(
                "Enqueued pending enrollment for {odinId} in circle {circleId} (owned by app {owningAppId})",
                icr.OdinId, circleDefinition.Id, circleDefinition.AppId);

            // Deliberately silent. Telling the owning app is the caller's job, after its transaction has
            // committed -- announcing work that a rollback would erase is worse than announcing it late.
        }

        /// <summary>
        /// Adds <paramref name="entry"/> to <paramref name="store"/> unless its circle is already granted,
        /// deposited or queued there.  The store-level half of <see cref="EnqueuePendingEnrollment(IdentityConnectionRegistration, CircleDefinition, IOdinContext)"/>,
        /// for the connection-request paths, which build a store before any connection exists.
        /// </summary>
        public static bool EnqueuePendingEnrollment(PeerKeyStore store, PendingEnrollment entry)
        {
            store.PendingEnrollments ??= [];
            if (HoldsOrAwaits(store, entry.CircleId))
            {
                return false;
            }

            store.PendingEnrollments.Add(entry);
            return true;
        }

        private static PendingEnrollment NewPendingEnrollment(CircleDefinition circleDefinition, IOdinContext odinContext) =>
            NewPendingEnrollment(circleDefinition, odinContext.Caller.OdinClientContext?.AppId?.Value);

        private static PendingEnrollment NewPendingEnrollment(CircleDefinition circleDefinition, Guid? requestedByAppId)
        {
            return new PendingEnrollment
            {
                CircleId = circleDefinition.Id,
                OwningAppId = circleDefinition.AppId,
                RequestedByAppId = requestedByAppId,
                Requested = UnixTimeUtc.Now()
            };
        }

        /// <summary>
        /// An owner-console circle is the owner's own, and an app has no business putting anyone into one:
        /// nothing an app does should leave the contact waiting on the owner opening their console.  Apps are
        /// not shown these circles either (CircleMembershipService.GetCircleDefinitions), so a well-behaved
        /// client never asks.
        /// </summary>
        private static void AssertAppMayEnroll(CircleDefinition circleDefinition, OdinId odinId, IOdinContext odinContext)
        {
            if (OwnerConsoleApp.IsOwnerConsole(circleDefinition.AppId) && odinContext.Caller.OdinClientContext?.AppId != null)
            {
                throw new OdinSecurityException(
                    $"An app cannot add {odinId} to circle {circleDefinition.Id}; it belongs to the owner, not to an app");
            }
        }

        /// <summary>
        /// The owner chose a circle this caller cannot grant -- another app's, whose drives it cannot read.
        /// Such a circle is recorded as a <see cref="PendingEnrollment"/> so the app that can grant it may
        /// finish later, rather than failing an act the owner was entitled to perform.  Recording confers
        /// nothing: whoever processes the entry re-checks scope then.
        /// </summary>
        /// <remarks>
        /// A keyless circle (<see cref="RequiresPeerKeyAsync"/> false, e.g. Recovery's write-only
        /// grant) is never out of reach.  Its grant is a plaintext <c>{drive, permission}</c> record any
        /// caller can mint, and the circle definition is already the authority on what it hands out:
        /// built-in circles come from the catalogue, app circles were checked against their app when
        /// created, and the owner chose the member.  Asking whether the calling app also holds those
        /// permissions only parked the entry for an app that may never come to finish it (#1946).
        /// </remarks>
        private async Task<bool> IsOutOfReachAsync(CircleDefinition circleDefinition, IOdinContext odinContext)
        {
            return !odinContext.Caller.HasMasterKey &&
                   await RequiresPeerKeyAsync(circleDefinition) &&
                   !await CallerCanGrantCircleAsync(circleDefinition, odinContext);
        }

        /// <summary>
        /// Splits the circles an owner named in a review-time act the way <see cref="MarkReviewedAsync"/>
        /// splits them: those this caller can grant now, and those only their owning app can complete.
        /// </summary>
        /// <remarks>
        /// For the connection-request paths, which build a brand-new key store rather than enrolling into an
        /// existing one, so they mint the first list themselves and carry the second onto the store.  Sharing
        /// the decision with <see cref="EnrollInCircleInternalAsync"/> is the point: a circle named when a
        /// request is sent or accepted ends up where the same circle named in a later review would.  Throws
        /// for an owner-console circle named by an app, as a review does.
        /// </remarks>
        public async Task<(List<GuidId> GrantNow, List<PendingEnrollment> Queued)> RouteReviewCirclesAsync(
            IEnumerable<GuidId> circleIds, OdinId odinId, IOdinContext odinContext)
        {
            var grantNow = new List<GuidId>();
            var queued = new List<PendingEnrollment>();

            foreach (var circleId in (circleIds ?? []).Distinct())
            {
                var circleDefinition = await circleDefinitionService.GetCircleAsync(circleId);
                if (circleDefinition == null)
                {
                    throw new OdinClientException($"Circle {circleId} does not exist", OdinClientErrorCode.CircleNotFound);
                }

                AssertAppMayEnroll(circleDefinition, odinId, odinContext);

                if (await IsOutOfReachAsync(circleDefinition, odinContext))
                {
                    queued.Add(NewPendingEnrollment(circleDefinition, odinContext));
                }
                else
                {
                    grantNow.Add(circleId);
                }
            }

            return (grantNow, queued);
        }

        /// <summary>
        /// Refuses a grant the caller could not make itself: every drive permission being handed out must
        /// be one the caller already holds on that drive.
        /// </summary>
        /// <remarks>
        /// The write-side half of the scope constraint, mirroring the assertion
        /// <see cref="CreateDepositedGrantAsync"/> makes for the same reason.  The read side needs no
        /// check here because a read grant never reaches this path -- it requires the Peer Key and is
        /// deposited instead.
        /// </remarks>
        private void AssertCallerHoldsGrantedDrivePermissions(CircleDefinition circleDefinition, IOdinContext odinContext)
        {
            foreach (var req in circleDefinition.DriveGrants ?? [])
            {
                var driveId = req.PermissionedDrive.Drive.Alias;
                odinContext.PermissionsContext.AssertHasDrivePermission(driveId, req.PermissionedDrive.Permission);
            }
        }

        private async Task<DepositedGrant> CreateDepositedGrantAsync(PeerKeyStore store, CircleDefinition circleDefinition,
            IOdinContext odinContext)
        {
            if (store.WriteOnlyKeyPair == null)
            {
                throw new OdinClientException("This connection cannot accept deposited grants yet; " +
                                              "its write-only key is provisioned the next time the owner grants a circle on it");
            }

            var storageKeySource = new PermissionContextStorageKeySource(odinContext);

            var deposit = new DepositedGrant
            {
                CircleId = circleDefinition.Id,
                DepositingAppId = odinContext.Caller.OdinClientContext?.AppId?.Value,
                Deposited = UnixTimeUtc.Now(),
                PermissionSet = circleDefinition.Permissions
            };

            foreach (var req in circleDefinition.DriveGrants ?? [])
            {
                var drive = await driveManager.GetDriveAsync(req.PermissionedDrive.Drive.Alias, true);

                bool needsStorageKey = drive.GrantCarriesStorageKey(req.PermissionedDrive.Permission);

                EccEncryptedPayload sealedStorageKey = null;
                if (needsStorageKey)
                {
                    // The cryptographic scope boundary: throws for any drive the caller cannot read.
                    var storageKey = storageKeySource.GetStorageKey(drive);
                    sealedStorageKey = PeerKeyStoreWriteOnlyKey.Seal(store.WriteOnlyKeyPair, storageKey.GetKey());
                    storageKey.Wipe();
                }
                else
                {
                    // Write-side scope boundary: the depositor must itself hold what it grants.
                    odinContext.PermissionsContext.AssertHasDrivePermission(drive.Id, req.PermissionedDrive.Permission);
                }

                deposit.DriveGrants.Add(new DepositedDriveGrant
                {
                    DriveId = drive.Id,
                    PermissionedDrive = req.PermissionedDrive,
                    SealedStorageKey = sealedStorageKey
                });
            }

            return deposit;
        }

        /// <summary>
        /// Rewrites pending deposited grants as normal Peer-Key-encrypted circle grants; call
        /// whenever the store's key store key is in scope. Re-mints from the current circle
        /// definition (drops deposits for deleted circles; a direct grant made in the meantime
        /// wins). Mutates the store — the caller saves the ICR. Returns the circles newly granted, which leaves out
        /// a <see cref="DepositedGrant.Regrant"/>: its circle was held already.
        /// </summary>
        private async Task<List<Guid>> ConvertDepositedGrantsAsync(PeerKeyStore store, SensitiveByteArray keyStoreKey,
            IOdinContext odinContext)
        {
            var convertedCircleIds = new List<Guid>();

            if (!store.HasPendingDeposits || store.WriteOnlyKeyPair == null)
            {
                return convertedCircleIds;
            }

            foreach (var deposit in store.DepositedGrants.ToList())
            {
                if (store.CircleGrants.ContainsKey(deposit.CircleId) != deposit.Regrant)
                {
                    // A plain deposit whose circle was granted directly in the meantime (the direct grant wins), or a
                    // re-grant whose circle the member no longer holds (converting it would re-add them)
                    store.DepositedGrants.Remove(deposit);
                    continue;
                }

                var circleDefinition = await circleDefinitionService.GetCircleAsync(deposit.CircleId);
                if (circleDefinition == null)
                {
                    logger.LogDebug("Dropping deposited grant for deleted circle {circleId}", deposit.CircleId);
                    store.DepositedGrants.Remove(deposit);
                    continue;
                }

                // Sealed keys cover the drives that were in the definition at deposit time;
                // drives added since mint keyless and are healed by the owner's next touch.
                var storageKeySource = new DepositedGrantStorageKeySource(deposit, store.WriteOnlyKeyPair, keyStoreKey);
                var circleGrant =
                    await circleMembershipService.CreateCircleGrantAsync(keyStoreKey, circleDefinition, storageKeySource, odinContext);

                // Over the grant a re-grant was deposited beside (RegrantWithoutPeerKeyAsync)
                store.CircleGrants[deposit.CircleId] = circleGrant;
                store.DepositedGrants.Remove(deposit);

                // A re-grant's circle was held already: no new membership to announce, and its app grants were made
                // with it, so re-minting them here, keyless on the peer path, would only lose their keys.
                if (!deposit.Regrant)
                {
                    convertedCircleIds.Add(deposit.CircleId);
                }

                logger.LogDebug("Converted deposited grant for circle {circleId} (deposited by app {appId})",
                    deposit.CircleId, deposit.DepositingAppId);
            }

            return convertedCircleIds;
        }

        /// <summary>
        /// Opportunistic deposit conversion at peer auth — the peer's token, through
        /// <paramref name="accessReg"/> (the connection's own peer key, or a peer-notification
        /// subscriber token's, which wraps the same key store key), reconstructs the key store key,
        /// which is exactly the "next accessed with the key in scope" moment.
        /// Never fails the auth path. Also fans out AppCircleGrants for the converted circles, via
        /// <see cref="NoStorageKeySource"/> since there is no master key here: any drive grant that
        /// doesn't need Read (the common case -- e.g. Chat's Write|React grants) comes out fully
        /// working; one that needs Read comes out keyless (permission recorded, no storage key) and
        /// self-heals the next time <see cref="ReconcileAuthorizedCircles"/> runs for that app (i.e.
        /// the owner changes that app's registration) — same deferred-key pattern already used for
        /// introduction/auto-connect accepts. True when the caller should re-read the connection: this
        /// call converted its deposits, or a parallel one did.
        /// </summary>
        private async Task<bool> TryConvertDepositedGrantsAtPeerAuthAsync(IdentityConnectionRegistration icr,
            ServerHalfOfClientKey accessReg, ClientAuthenticationToken authToken, IOdinContext odinContext)
        {
            if (!(icr.PeerKeyStore?.HasPendingDeposits ?? false))
            {
                return false;
            }

            try
            {
                // One conversion per deposit: a device's parallel reads all arrive with it pending, and each would
                // otherwise convert, save, reset the cache and publish.  The first converts; the rest find it done
                // and only need the caller to re-read the connection.
                await using (await nodeLock.LockAsync(ConnectionLockKey(odinContext, icr.OdinId)))
                {
                    // Converted by a parallel call, or no longer a live connection: either way the caller re-reads,
                    // and its own check refuses a connection that is gone
                    var current = await GetIdentityConnectionRegistrationInternalAsync(icr.OdinId);
                    if (current == null || !IsLiveConnection(current) || !current.PeerKeyStore.HasPendingDeposits)
                    {
                        return true;
                    }

                    var (keyStoreKey, sharedSecret) = accessReg.DecryptUsingClientAuthenticationToken(authToken);
                    try
                    {
                        var convertedCircleIds = await ConvertDepositedGrantsAsync(current.PeerKeyStore, keyStoreKey, odinContext);

                        await FanOutAppCircleGrantsAsync(current, keyStoreKey, convertedCircleIds, NoStorageKeySource.Instance, odinContext);

                        await this.SaveIcrAsync(current, odinContext);

                        // Saved, so converted: what follows failing must not make the caller use the record from before
                        try
                        {
                            // As on an enrollment: the member's contexts cached on other paths (the same token's
                            // socket, say) were built without the converted circles.  The context this request is
                            // building is not stored across the reset either (OdinContextCache, #1909); the next
                            // request caches its own.
                            await odinContextCache.ResetAsync();

                            foreach (var convertedCircleId in convertedCircleIds)
                            {
                                await mediator.Publish(new ConnectionChangedNotification
                                {
                                    OdinContext = odinContext,
                                    OdinId = current.OdinId,
                                    CircleId = convertedCircleId,
                                    Change = ConnectionChangeType.CircleGranted,
                                });
                            }
                        }
                        catch (Exception e)
                        {
                            logger.LogWarning(e, "Converted deposited grants for {odinId} but failed resetting caches or notifying",
                                current.OdinId);
                        }

                        return true;
                    }
                    finally
                    {
                        keyStoreKey?.Wipe();
                        sharedSecret?.Wipe();
                    }
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed converting deposited grants for {odinId}; auth continues", icr.OdinId);
                return false;
            }
        }

        /// <summary>
        /// For each of <paramref name="grantedCircleIds"/>, finds every registered app that
        /// authorizes that circle (<see cref="RedactedAppRegistration.AuthorizedCircles"/>) and
        /// mints/updates that app's <see cref="AppCircleGrant"/> on <paramref name="icr"/>. Shared
        /// by <see cref="EnrollInCircleInternalAsync"/> (owner path, real keys via the master key) and
        /// <see cref="TryConvertDepositedGrantsAtPeerAuthAsync"/> (peer paths, no master key —
        /// see that call site for the <see cref="NoStorageKeySource"/> tradeoff). Mutates
        /// <paramref name="icr"/> in place; caller saves.
        /// </summary>
        private async Task FanOutAppCircleGrantsAsync(IdentityConnectionRegistration icr, SensitiveByteArray keyStoreKey,
            IEnumerable<Guid> grantedCircleIds, IStorageKeySource storageKeySource, IOdinContext odinContext)
        {
            // GetAppsGrantingCircleAsync (unlike GetRegisteredAppsAsync) does not assert the master
            // key -- required here since the peer-CAT caller (TryConvertDepositedGrantsAtPeerAuthAsync)
            // never has one.
            foreach (var grantedCircleId in grantedCircleIds)
            {
                var appsThatGrantThisCircle = await appRegistrationService.GetAppsGrantingCircleAsync(grantedCircleId, odinContext);
                foreach (var app in appsThatGrantThisCircle)
                {
                    var appCircleGrant = await this.CreateAppCircleGrantAsync(app, keyStoreKey, grantedCircleId, storageKeySource);
                    icr.PeerKeyStore.AddUpdateAppCircleGrant(appCircleGrant);
                }
            }
        }

        private async Task<AppCircleGrant> CreateAppCircleGrantAsync(
            RedactedAppRegistration appReg,
            SensitiveByteArray keyStoreKey,
            GuidId circleId,
            IStorageKeySource storageKeySource)
        {
            //map the exchange grant to a structure that matches ICR
            //(the KeyStore wrapper is discarded, so no master key wrap is needed here)
            var grant = await exchangeGrantService.CreateExchangeGrantAsync(
                keyStoreKey,
                appReg.CircleMemberPermissionSetGrantRequest.PermissionSet,
                appReg.CircleMemberPermissionSetGrantRequest.Drives,
                storageKeySource,
                masterKey: null);

            return new AppCircleGrant()
            {
                AppId = appReg.AppId,
                CircleId = circleId,
                KeyStoreKeyEncryptedDriveGrants = grant.DriveGrants,
                PermissionSet = grant.PermissionSet,
            };
        }


        /// <summary>
        /// What a connection's enabled circles grant it, as exchange grants by circle, with the circles' ids: its app circles'
        /// too when <paramref name="applyAppCircleGrants"/>.
        /// </summary>
        private async Task<(Dictionary<Guid, KeyStore> grants, List<GuidId> enabledCircles)> ConnectionGrantsAsync(
            IdentityConnectionRegistration icr, bool applyAppCircleGrants, IOdinContext odinContext)
        {
            var (grants, enabledCircles) = await
                circleMembershipService.MapCircleGrantsToExchangeGrantsAsync(icr.OdinId.AsciiDomain,
                    icr.PeerKeyStore.CircleGrants.Values.ToList(), odinContext);

            if (applyAppCircleGrants)
            {
                foreach (var kvp in icr.PeerKeyStore.AppGrants)
                {
                    // var appId = kvp.Key;
                    var appCircleGrantDictionary = kvp.Value;

                    foreach (var (_, appCg) in appCircleGrantDictionary)
                    {
                        var alreadyEnabledCircle = enabledCircles.Exists(cid => cid == appCg.CircleId);
                        if (alreadyEnabledCircle || await circleDefinitionService.IsEnabledAsync(appCg.CircleId))
                        {
                            if (!alreadyEnabledCircle)
                            {
                                enabledCircles.Add(appCg.CircleId);
                            }

                            if (grants.ContainsKey(kvp.Key))
                            {
                                //TODO: figuring out a production issue
                                if (grants.TryGetValue(kvp.Key, out var v))
                                {
                                    var existingKeyJson = OdinSystemSerializer.Serialize(v.Redacted());
                                    var newKeyJson = OdinSystemSerializer.Serialize(appCg);

                                    var message = $"Key with value [{kvp.Key}] already exists in grants.";
                                    message += $"\n Existing key has [{existingKeyJson}]";
                                    message += $"\n AppGrant Key [{newKeyJson}]";

                                    logger.LogDebug(message);
                                }
                                else
                                {
                                    logger.LogDebug(
                                        $"Wild; so wild. grants.ContainsKey says it has {kvp.Key} but grants.TryGetValues does not???");
                                }
                            }
                            else
                            {
                                grants.Add(kvp.Key, new KeyStore()
                                {
                                    Created = 0,
                                    Modified = 0,
                                    IsRevoked = false, //TODO
                                    DriveGrants = appCg.KeyStoreKeyEncryptedDriveGrants,
                                    MasterKeyEncryptedKeyStoreKey = null, //not required since this is not being created for the owner
                                    PermissionSet = appCg.PermissionSet
                                });
                            }
                        }
                    }
                }
            }

            return (grants, enabledCircles);
        }

        private async Task<(PermissionContext permissionContext, List<GuidId> circleIds)> CreatePermissionContextInternalAsync(
            IdentityConnectionRegistration icr,
            ClientAuthenticationToken authToken,
            ServerHalfOfClientKey accessReg,
            bool applyAppCircleGrants,
            IOdinContext odinContext)
        {
            // Note: the icr.AccessGrant.AccessRegistration and parameter accessReg might not be the same in the case of YouAuth; this is intentional

            var (grants, enabledCircles) = await ConnectionGrantsAsync(icr, applyAppCircleGrants, odinContext);

            // Ambient write-only grants: no read and no storage key, so nothing here can decrypt anything.
            async Task AddAmbientWriteGrantAsync(string name, TargetDrive drive, DrivePermission permission)
            {
                var grant = await exchangeGrantService.CreateExchangeGrantAsync(
                    ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray(), new Permissions_PermissionSet(),
                    [new DriveGrantRequest { PermissionedDrive = new() { Drive = drive, Permission = permission } }],
                    NoStorageKeySource.Instance,
                    masterKey: null,
                    icrKey: null);

                grants.Add(ByteArrayUtil.ReduceSHA256Hash(name), grant);
            }

            //TODO: only add this if I follow this identity and this is for transit
            // React as well: the system circles gave every connection Write and React on the feed, and this
            // grant is what every connection keeps once they are gone.
            await AddAmbientWriteGrantAsync("feed_drive_writer", FeedApp.FeedDrive,
                DrivePermission.Write | DrivePermission.React);

            // A reviewed connection may deposit a shard of their recovery key with us.  It rode the Confirmed
            // Connections circle until that retired (#1809); review is what Confirmed meant.  Below the
            // backfill version everyone counts as reviewed, the same rule the security tier uses.
            if (ReviewedSecurityTier.For(tenantContext.DataVersionNumber, icr) == SecurityGroupType.Connected)
            {
                await AddAmbientWriteGrantAsync("shard_recovery_drive_writer", RecoveryApp.ShardRecoveryDrive,
                    DrivePermission.Write);
            }

            var permissionKeys = tenantContext.Settings.GetAdditionalPermissionKeysForConnectedIdentities();
            var anonDrivePermissions = tenantContext.Settings.GetAnonymousDrivePermissionsForConnectedIdentities();

            var permissionCtx = await exchangeGrantService.CreatePermissionContext(
                authToken: authToken,
                grants: grants,
                accessReg: accessReg,
                odinContext: odinContext,
                additionalPermissionKeys: permissionKeys,
                includeAnonymousDrives: true,
                anonymousDrivePermission: anonDrivePermissions);

            var result = (permissionCtx, enabledCircles);
            return result;
        }


        private async Task<CursoredResult<IdentityConnectionRegistration>> GetConnectionsInternalAsync(int count, string cursor,
            ConnectionStatus status,
            IOdinContext odinContext)
        {
            var (list, nextCursor) = await circleNetworkStorage.GetListAsync(count, cursor, status);
            return new CursoredResult<IdentityConnectionRegistration>()
            {
                Cursor = nextCursor,
                Results = list
            };
        }

        /// <summary>
        /// Throws an exception if the odinId is blocked.
        /// </summary>
        /// <param name="registration">The connection info to be checked</param>
        /// <returns></returns>
        private void AssertConnectionIsNoneOrValid(IdentityConnectionRegistration registration)
        {
            if (registration.Status == ConnectionStatus.Blocked)
            {
                throw new OdinSecurityException("OdinId is blocked");
            }
        }

        /// <summary>
        /// Removes a drive from every grant this identity has handed out: circle definitions, circle and app grants
        /// (see <see cref="CircleMembershipService.RemoveDriveFromAllGrantsAsync"/>) and deposits. Apps re-create
        /// drives with the same alias, so a grant left behind would carry over to the new drive.
        /// </summary>
        public async Task RemoveDriveFromAllGrantsAsync(Guid driveId, IOdinContext odinContext)
        {
            await circleMembershipService.RemoveDriveFromAllGrantsAsync(driveId, odinContext);
            await UpdateAllConnectionsAsync(store => store.RemoveDriveFromDeposits(driveId), odinContext);
        }

        /// <summary>
        /// Takes a drive's storage key off every grant this identity has handed out, keeping the permission: circle and
        /// app grants (see <see cref="CircleMembershipService.RemoveStorageKeyFromAllGrantsAsync"/>) and deposits.  The
        /// drive went zero knowledge and kept its key (docs/zero-knowledge-drive-api-plan.md, 3.3).
        /// </summary>
        public async Task RemoveStorageKeyFromAllGrantsAsync(Guid driveId, IOdinContext odinContext)
        {
            await circleMembershipService.RemoveStorageKeyFromAllGrantsAsync(driveId, odinContext);
            await UpdateAllConnectionsAsync(store => store.RemoveStorageKeyFromDeposits(driveId), odinContext);
        }

        /// <summary>
        /// Removes an app from every connection, and deletes the circles it owns with their members and every
        /// grant made through them.
        /// </summary>
        public async Task RemoveAppFromAllConnectionsAsync(Guid appId, IReadOnlyCollection<Guid> ownedCircleIds,
            IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();

            await UpdateAllConnectionsAsync(store => store.RemoveAppAndCircles(appId, ownedCircleIds), odinContext);

            foreach (var circleId in ownedCircleIds)
            {
                await circleMembershipService.DeleteCircleAndMembersAsync(circleId, appId, odinContext);
                await mediator.Publish(new CircleDefinitionChangedNotification
                {
                    OdinContext = odinContext,
                    CircleId = circleId,
                    Change = CircleDefinitionChangeType.Deleted,
                });
            }
        }

        /// <summary>
        /// Applies <paramref name="update"/> to every connected and blocked identity's key store, saving each one
        /// it changed. Saving rewrites the circle-member and app-grant rows from the record.
        /// </summary>
        private async Task UpdateAllConnectionsAsync(Func<PeerKeyStore, bool> update, IOdinContext odinContext)
        {
            foreach (var status in new[] { ConnectionStatus.Connected, ConnectionStatus.Blocked })
            {
                var (icrs, _) = await circleNetworkStorage.GetListAsync(int.MaxValue, null, status);
                foreach (var icr in icrs)
                {
                    if (icr.PeerKeyStore != null && update(icr.PeerKeyStore))
                    {
                        await SaveIcrAsync(icr, odinContext);
                    }
                }
            }

            await odinContextCache.ResetAsync();
        }

        private async Task<IdentityConnectionRegistration> GetIdentityConnectionRegistrationInternalAsync(OdinId odinId)
        {
            var registration = await circleNetworkStorage.GetAsync(odinId);

            if (null == registration)
            {
                return new IdentityConnectionRegistration()
                {
                    OdinId = odinId,
                    Status = ConnectionStatus.None,
                    LastUpdated = -1
                };
            }

            return registration;
        }

        private static NodeLockKey CircleLockKey(IOdinContext odinContext, GuidId circleId) =>
            NodeLockKey.Create($"{nameof(CircleNetworkService)}:circle:{odinContext?.Tenant}:{circleId}");

        /// <summary>
        /// The lock for reading, changing and saving one connection's grants where a peer call can convert its deposits
        /// at the same time (<see cref="TryConvertDepositedGrantsAtPeerAuthAsync"/>, <see cref="UpdateCircleDefinitionAsync"/>).
        /// </summary>
        private static NodeLockKey ConnectionLockKey(IOdinContext odinContext, OdinId odinId) =>
            NodeLockKey.Create($"{nameof(CircleNetworkService)}:deposits:{odinContext?.Tenant}:{odinId}");

        private async Task SaveIcrAsync(IdentityConnectionRegistration icr, IOdinContext odinContext)
        {
            var lockKey = NodeLockKey.Create(nameof(CircleNetworkService) + ":" + odinContext?.Tenant);
            await using (await nodeLock.LockAsync(lockKey))
            {
                //TODO: this is a critical change; need to audit this
                if (icr.Status == ConnectionStatus.None)
                {
                    await circleNetworkStorage.DeleteAsync(icr.OdinId);
                }
                else
                {
                    await circleNetworkStorage.UpsertAsync(icr);
                }
            }
        }

        /// <returns>True when the upgrade wrote the stored record (not <paramref name="identity"/>), so a caller about to
        /// save its copy must refetch it first</returns>
        public async Task<bool> UpgradeTokenEncryptionIfNeededAsync(IdentityConnectionRegistration identity, IOdinContext odinContext)
        {
            if (identity.TemporaryWeakClientAccessToken != null && identity.EncryptedClientAccessToken == null)
            {
                // The upgrade re-encrypts the token under the ICR key, so only a caller holding that key can do it.
                // Many callers do not (peer, outbox and auto-accept contexts); for them the read goes ahead without
                // it, and the next caller that has the key upgrades the record. Asked only here, once an upgrade is
                // needed: resolving the key decrypts it, which can itself fail in contexts that never use it.
                var rawIcrKey = odinContext.PermissionsContext.GetIcrKey(failIfNotFound: false);
                if (rawIcrKey == null)
                {
                    return false;
                }

                logger.LogDebug("Upgrading ICR Token Encryption for {id}", identity.OdinId);

                byte[] keyStoreKey;
                try
                {
                    keyStoreKey = await publicPrivateKeyService.EccDecryptPayload(identity.TemporaryWeakClientAccessToken, odinContext);
                }
                catch (OdinClientException e)
                {
                    // EccDecryptPayload refuses a payload sealed to an ECC key this identity no longer
                    // holds. Unrecoverable, but nothing is wrong: the key rotated -- the same state the
                    // KSK upgrade tolerates.  Throwing here failed whatever was in flight for every other
                    // connection too, the v0 -> v1 upgrade included.
                    logger.LogWarning(e,
                        "Not upgrading ICR Token Encryption for {id}: its temporary token was sealed to a key " +
                        "this identity no longer holds. Left as-is", identity.OdinId);
                    return false;
                }

                var unencryptedCat = ClientAccessToken.FromPortableBytes(keyStoreKey);
                var encryptedCat = EncryptedClientAccessToken.Encrypt(rawIcrKey, unencryptedCat);

                await circleNetworkStorage.UpdateClientAccessTokenAsync(identity.OdinId, identity.Status, encryptedCat);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Attempts to upgrade the identity's master-key store-key encryption if it still requires it
        /// (i.e. the grant was established without the owner's master key). Returns true when the identity
        /// no longer requires the upgrade and is therefore safe to (re)grant circles to. Returns false when
        /// the upgrade could not be completed (e.g. the identity has no <see cref="IdentityConnectionRegistration.TempWeakKeyStoreKey"/>
        /// to recover from), in which case the caller should skip it and retry once the identity is upgraded.
        /// </summary>
        public async Task<bool> TryUpgradeMasterKeyStoreKeyEncryptionAsync(IdentityConnectionRegistration identity,
            IOdinContext odinContext)
        {
            if (!identity.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
            {
                return true;
            }

            await UpgradeMasterKeyStoreKeyEncryptionIfNeededInternalAsync(identity, odinContext);

            // The upgrade writes to the db, so refetch to determine whether it actually took effect.
            var refreshed = await GetIdentityConnectionRegistrationInternalAsync(identity.OdinId);
            return !refreshed.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade();
        }

        /// <summary>
        /// Iterates all connected identities and (1) upgrades the master-key store-key encryption for any
        /// that still require it (i.e. their grant was established without the owner's master key), and (2)
        /// backfills the write-only <see cref="PeerKeyStore.WriteOnlyKeyPair"/> for any that predate it, so
        /// apps can deposit circle grants via <see cref="CreateDepositedGrantAsync"/> without waiting for the
        /// owner to first touch that specific connection. Intended to be run once before version migrations
        /// so downstream migration logic can assume identities are upgraded. Identities that cannot be
        /// upgraded (e.g. no TempWeakKeyStoreKey to recover from) are left as-is and self-heal later via the
        /// lazy circle-definition reconcile path — the write-only keypair backfill is skipped for those too,
        /// since it also needs the key store key. Returns the number of identities upgraded, skipped, and
        /// keypair-provisioned so the caller can log a summary in its own trace.
        /// </summary>
        public async Task<(int upgraded, int skipped, int keyPairsProvisioned)> UpgradeMasterKeyStoreKeyEncryptionForConnectedIdentitiesAsync(
            IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            var masterKey = odinContext.Caller.GetMasterKey();

            var allIdentities = await GetConnectedIdentitiesAsync(int.MaxValue, null, odinContext);

            var upgraded = 0;
            var skipped = 0;
            var keyPairsProvisioned = 0;
            foreach (var identity in allIdentities.Results)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var requiredKskUpgrade = identity.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade();
                if (requiredKskUpgrade)
                {
                    if (await TryUpgradeMasterKeyStoreKeyEncryptionAsync(identity, odinContext))
                    {
                        upgraded++;
                    }
                    else
                    {
                        skipped++;
                        logger.LogWarning(
                            "Identity {odinId} still requires master key encryption upgrade after attempt; leaving for lazy reconcile",
                            identity.OdinId);
                        continue;
                    }
                }

                // The KSK upgrade above writes MasterKeyEncryptedPeerKey to the db; re-fetch so we decrypt
                // the current stored value rather than the stale in-memory copy.
                var current = requiredKskUpgrade
                    ? await GetIdentityConnectionRegistrationInternalAsync(identity.OdinId)
                    : identity;

                if (current.PeerKeyStore.WriteOnlyKeyPair == null)
                {
                    var keyStoreKey = current.PeerKeyStore.MasterKeyEncryptedPeerKey.DecryptKeyClone(masterKey);
                    current.PeerKeyStore.WriteOnlyKeyPair = PeerKeyStoreWriteOnlyKey.CreateKeyPair(keyStoreKey);
                    keyStoreKey.Wipe();

                    await SaveIcrAsync(current, odinContext);
                    keyPairsProvisioned++;
                }
            }

            return (upgraded, skipped, keyPairsProvisioned);
        }

        /// <summary>
        /// Turns every still-pending deposit for one of <paramref name="circleIds"/> back into a pending
        /// enrollment, so the app that owns the circle redoes it against the circle as it is now.  Returns the
        /// connections that got one, for the caller to notify once its transaction has committed.
        /// </summary>
        /// <remarks>
        /// A deposit carries the storage keys for the drives its circle granted when it was made.  Converted
        /// after the circle gained a Read grant, it mints that grant without a key
        /// (<see cref="ConvertDepositedGrantsAsync"/>).  Queuing it again hands the work back to the owning
        /// app, which seals or mints against the current definition.
        /// <para>
        /// For the upgrade: the deposit pre-pass has already converted every deposit it could reach, so what
        /// is left here is exactly the connections it had to skip.
        /// </para>
        /// </remarks>
        public async Task<List<OdinId>> RequeueDepositsAsPendingEnrollmentsAsync(IReadOnlyCollection<Guid> circleIds,
            IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();

            var requeued = new List<OdinId>();
            var allIdentities = await GetConnectedIdentitiesAsync(int.MaxValue, null, odinContext);
            var circles = new Dictionary<Guid, CircleDefinition>();

            foreach (var identity in allIdentities.Results)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A re-grant's member holds the circle already, so queuing it would be refused and the deposit lost
                var stale = identity.PeerKeyStore?.DepositedGrants?
                    .Where(d => circleIds.Contains(d.CircleId.Value) && !d.Regrant).ToList() ?? [];
                if (stale.Count == 0)
                {
                    continue;
                }

                foreach (var deposit in stale)
                {
                    // Removed first: a circle still deposited is never queued.
                    identity.PeerKeyStore!.DepositedGrants.Remove(deposit);

                    if (!circles.TryGetValue(deposit.CircleId, out var circle))
                    {
                        circle = await circleDefinitionService.GetCircleAsync(deposit.CircleId);
                        circles[deposit.CircleId] = circle;
                    }

                    if (circle == null)
                    {
                        continue;
                    }

                    EnqueuePendingEnrollment(identity.PeerKeyStore, NewPendingEnrollment(circle, deposit.DepositingAppId));

                    logger.LogInformation("Re-queued deposited grant for {odinId} in circle {circleId} as a pending enrollment",
                        identity.OdinId, deposit.CircleId);
                }

                await SaveIcrAsync(identity, odinContext);
                requeued.Add(identity.OdinId);
            }

            return requeued;
        }

        /// <summary>
        /// Converts every pending deposited grant across all connections, for identities whose Peer Key the
        /// owner can reach.  Returns the number of connections drained and the number of grants converted.
        /// </summary>
        /// <remarks>
        /// Deposits otherwise wait on one of two events: the contact's next inbound peer request, or the
        /// owner touching that specific connection.  Neither is guaranteed to happen -- a dormant contact
        /// can hold a pending grant indefinitely -- which leaves the data in two shapes at once, and every
        /// later pass over connections then has to understand both.
        ///
        /// <para>
        /// Running it in the upgrade flow is the cheap way to make that stop: the owner is present with the
        /// master key, we are already walking every connection for the key-store-key pre-pass, and draining
        /// here means each subsequent migration sees grants in one shape.  It does mean conversion is tied
        /// to the owner running an upgrade, which is a weaker trigger than either hook -- this is a
        /// backstop, not a replacement for them.
        /// </para>
        ///
        /// <para>
        /// A connection that still requires the master-key encryption upgrade is skipped rather than
        /// failed: its Peer Key is not reachable, which is the same reason the pre-pass above skips it.
        /// Ordering matters for that reason -- run this after the pre-pass, so anything it repaired is
        /// drainable here.
        /// </para>
        /// </remarks>
        public async Task<(int connectionsDrained, int grantsConverted)> ConvertDepositedGrantsForConnectedIdentitiesAsync(
            IOdinContext odinContext, CancellationToken cancellationToken)
        {
            odinContext.Caller.AssertHasMasterKey();
            var masterKey = odinContext.Caller.GetMasterKey();

            var allIdentities = await GetConnectedIdentitiesAsync(int.MaxValue, null, odinContext);

            var connectionsDrained = 0;
            var grantsConverted = 0;

            foreach (var identity in allIdentities.Results)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!(identity.PeerKeyStore?.HasPendingDeposits ?? false))
                {
                    continue;
                }

                if (identity.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
                {
                    logger.LogWarning(
                        "Identity {odinId} has pending deposits but still requires master key encryption upgrade; " +
                        "leaving them pending", identity.OdinId);
                    continue;
                }

                var keyStoreKey = identity.PeerKeyStore.MasterKeyEncryptedPeerKey.DecryptKeyClone(masterKey);
                try
                {
                    var depositsBefore = identity.PeerKeyStore.DepositedGrants.Count;
                    var convertedCircleIds = await ConvertDepositedGrantsAsync(identity.PeerKeyStore, keyStoreKey, odinContext);
                    if (identity.PeerKeyStore.DepositedGrants.Count == depositsBefore)
                    {
                        continue;
                    }

                    // The master key is in hand here, unlike the peer-CAT path, so app circle grants come
                    // out with real storage keys rather than keyless.
                    await FanOutAppCircleGrantsAsync(identity, keyStoreKey, convertedCircleIds,
                        new MasterKeyStorageKeySource(masterKey), odinContext);

                    await SaveIcrAsync(identity, odinContext);

                    connectionsDrained++;
                    grantsConverted += convertedCircleIds.Count;

                    foreach (var convertedCircleId in convertedCircleIds)
                    {
                        await mediator.Publish(new ConnectionChangedNotification
                        {
                            OdinContext = odinContext,
                            OdinId = identity.OdinId,
                            CircleId = convertedCircleId,
                            Change = ConnectionChangeType.CircleGranted,
                        });
                    }
                }
                catch (Exception e) when (e is OdinClientException or OdinSecurityException or CryptographicException)
                {
                    // One connection whose deposits cannot be converted must not fail the upgrade for the
                    // rest.  Its deposits stay pending and convert on the contact's next call or the owner's
                    // next touch of that connection.
                    logger.LogError(e, "Could not convert deposited grants for {odinId}; leaving them pending",
                        identity.OdinId);
                }
                catch (Exception e)
                {
                    // Same resilience, different claim. The batch still survives, but this is not one of the
                    // failures the loop is built to absorb, and reporting it in the same words as those hid
                    // whatever it actually is.
                    logger.LogError(e,
                        "Unexpected failure converting deposited grants for {odinId}; leaving them pending. " +
                        "This is not a connection that cannot be converted -- it is a fault in converting it",
                        identity.OdinId);
                }
                finally
                {
                    keyStoreKey.Wipe();
                }
            }

            return (connectionsDrained, grantsConverted);
        }

        private async Task<bool> UpgradeMasterKeyStoreKeyEncryptionIfNeededInternalAsync(IdentityConnectionRegistration identity,
            IOdinContext odinContext)
        {
            if (identity.PeerKeyStore.RequiresMasterKeyEncryptionUpgrade())
            {
                // Requires the upgrade and has nothing to recover the Peer Key from. This is a state, not
                // a failure: V7ToV8 and V11ToV12 both describe it as a tolerated skip, and the connection
                // self-heals when the contact next calls or the owner next touches it. Discovering it by
                // dereferencing null inside EccDecryptPayload logged it as an Error, which said the
                // opposite -- and the Error was the only evidence the upgrade had not happened.
                if (identity.TempWeakKeyStoreKey == null)
                {
                    logger.LogDebug(
                        "Not upgrading KSK Encryption for {id}: it requires the upgrade but has no temp weak " +
                        "key store key to recover the peer key from. Left as-is for a later pass", identity.OdinId);
                    return false;
                }

                logger.LogDebug("Upgrading KSK Encryption for {id}", identity.OdinId);
                try
                {
                    var keyStoreKey = await publicPrivateKeyService.EccDecryptPayload(identity.TempWeakKeyStoreKey, odinContext);
                    var masterKey = odinContext.Caller.GetMasterKey();
                    var masterKeyEncryptedKeyStoreKey = new SymmetricKeyEncryptedAes(masterKey, new SensitiveByteArray(keyStoreKey));
                    await circleNetworkStorage.UpdateKeyStoreKeyAsync(identity.OdinId, identity.Status, masterKeyEncryptedKeyStoreKey);
                    return true;
                }
                catch (OdinClientException e)
                {
                    // EccDecryptPayload refuses a payload sealed to an ECC key this identity no longer
                    // holds. Unrecoverable, but nothing is wrong: the key rotated.
                    logger.LogWarning(e,
                        "Not upgrading KSK Encryption for {id}: its temp weak key store key was sealed to a " +
                        "key this identity no longer holds. Left as-is", identity.OdinId);
                    return false;
                }
                catch (OdinSecurityException e)
                {
                    // Pre-existing tolerance: two of the call sites do not check for the master key before
                    // asking, and this used to return false rather than throw at them.
                    logger.LogWarning(e,
                        "Not upgrading KSK Encryption for {id}: the caller cannot supply the keys it needs",
                        identity.OdinId);
                    return false;
                }
                catch (CryptographicException e)
                {
                    // The stored key did not authenticate. Unlike the cases above, something is actually
                    // wrong with the data, so this keeps the Error it always had.
                    logger.LogError(e,
                        "Failed to upgrade KSK Encryption for {id}: its temp weak key store key did not " +
                        "authenticate", identity.OdinId);
                    return false;
                }

                // Deliberately no catch-all. Anything else here is a fault rather than a connection that
                // cannot be upgraded yet, and swallowing it is how an NRE in this method went unnoticed
                // while every test around it passed.
            }

            return false;
        }
    }
}