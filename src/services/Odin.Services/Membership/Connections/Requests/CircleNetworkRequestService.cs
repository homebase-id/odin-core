using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography.Data;
using Odin.Core.Exceptions;
using Odin.Core.Fluff;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage.Cache;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Core.Time;
using Odin.Core.Util;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.JobManagement;
using Odin.Core.Cryptography.Crypto;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Configuration.VersionUpgrade;
using Odin.Services.Contacts;
using Odin.Services.DataSubscription.Follower;
using Odin.Services.Drives;
using Odin.Services.Optimization.Cdn;
using Odin.Services.EncryptionKeyService;
using Odin.Services.Membership.CircleMembership;
using Odin.Services.Membership.Circles;
using Odin.Services.Membership.Connections.Verification;
using Odin.Services.Peer;
using Odin.Services.Peer.Outgoing.Drive.Transfer.Outbox;
using Odin.Services.Util;
using Refit;
using Odin.Services.Apps.Platform;


namespace Odin.Services.Membership.Connections.Requests
{
    /// <summary>
    /// Establishes connections between individuals
    /// </summary>
    public class CircleNetworkRequestService(
        CircleNetworkService cns,
        ILogger<CircleNetworkRequestService> logger,
        IOdinHttpClientFactory odinHttpClientFactory,
        IMediator mediator,
        TenantContext tenantContext,
        PublicPrivateKeyService publicPrivateKeyService,
        ExchangeGrantService exchangeGrantService,
        IcrKeyService icrKeyService,
        CircleMembershipService circleMembershipService,
        FollowerService followerService,
        FileSystemResolver fileSystemResolver,
        CircleNetworkVerificationService verificationService,
        OdinConfiguration odinConfiguration,
        TableKeyThreeValueCached tblKeyThreeValue,
        ITenantLevel2Cache<CircleNetworkRequestService> cache,
        TenantConfigService tenantConfigService,
        ContactService contactService,
        ContactEnrichmentService contactEnrichmentService,
        ContactKeysService contactKeysService,
        StaticFileContentService staticFileContentService,
        VersionUpgradeScheduler versionUpgradeScheduler,
        PeerOutbox peerOutbox,
        CircleDefinitionService circleDefinitionService,
        IJobManager jobManager)
        : PeerServiceBase(odinHttpClientFactory, cns, fileSystemResolver, odinConfiguration)
    {
        private static readonly byte[] PendingRequestsDataType = Guid.Parse("e8597025-97b8-4736-8f6c-76ae696acd86").ToByteArray();
        private static readonly byte[] SentRequestsDataType = Guid.Parse("32130ad3-d8aa-445a-a932-162cb4d499b4").ToByteArray();

        private const string PendingContextKey = "11e5788a-8117-489e-9412-f2ab2978b46d";

        private readonly ThreeKeyValueStorage _pendingRequestValueStorage =
            TenantSystemStorage.CreateThreeKeyValueStorage(Guid.Parse(PendingContextKey));

        private const string SentContextKey = "27a49f56-dd00-4383-bf5e-cd94e3ac193b";

        private readonly ThreeKeyValueStorage _sentRequestValueStorage =
            TenantSystemStorage.CreateThreeKeyValueStorage(Guid.Parse(SentContextKey));

        private readonly CircleNetworkService _cns = cns;
        private readonly IOdinHttpClientFactory _odinHttpClientFactory = odinHttpClientFactory;

        private readonly OdinConfiguration _odinConfiguration = odinConfiguration;

        /// <summary>
        /// Gets a pending request by its sender
        /// </summary>
        public async Task<ConnectionRequest> GetPendingRequestAsync(OdinId sender, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnectionRequests);
            var header = await _pendingRequestValueStorage.GetAsync<PendingConnectionRequestHeader>(tblKeyThreeValue,
                MakePendingRequestsKey(sender));

            if (null == header)
            {
                return null;
            }

            byte[] payloadBytes;

            // Updated to fall back to ecc encryption until we fully remove RSA
            if (null == header.Payload)
            {
                if (null == header.EccEncryptedPayload)
                {
                    logger.LogDebug($"RSA Payload for incoming/pending request from {sender} was null");
                    return null;
                }

                payloadBytes = await publicPrivateKeyService.EccDecryptPayload(header.EccEncryptedPayload, odinContext);
            }
            else
            {
                logger.LogError("GetPendingRequest from {odinId} is old and uses RSA encryption.  This must be deleted and recent", sender);
                throw new OdinClientException("Request is out of date and must be resent");
                // (isValidPublicKey, payloadBytes) =
                //     await publicPrivateKeyService.RsaDecryptPayloadAsync(PublicPrivateKeyType.OnlineKey, header.Payload, odinContext);
                //
                // if (isValidPublicKey == false)
                // {
                //     throw new OdinClientException("Invalid or expired public key", OdinClientErrorCode.InvalidOrExpiredRsaKey);
                // }
            }

            // To use an online key, we need to store most of the payload encrypted but need to know who it's from
            ConnectionRequest request = OdinSystemSerializer.Deserialize<ConnectionRequest>(payloadBytes.ToStringFromUtf8Bytes());
            request.ReceivedTimestampMilliseconds = header.ReceivedTimestampMilliseconds;
            request.SenderOdinId = header.SenderOdinId;
            return request;
        }

        /// <summary>
        /// Gets a list of requests awaiting approval.
        /// </summary>
        /// <returns></returns>
        public async Task<PagedResult<PendingConnectionRequestHeader>> GetPendingRequestsAsync(PageOptions pageOptions,
            IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnectionRequests);
            var results = await _pendingRequestValueStorage.GetByCategoryAsync<PendingConnectionRequestHeader>(tblKeyThreeValue,
                PendingRequestsDataType);
            return new PagedResult<PendingConnectionRequestHeader>(pageOptions, 1, results.Select(p => p.Redacted()).ToList());
        }

        /// <summary>
        /// Get outgoing requests awaiting approval by their recipient
        /// </summary>
        /// <returns></returns>
        public async Task<PagedResult<ConnectionRequest>> GetSentRequestsAsync(PageOptions pageOptions, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnectionRequests);
            var results = await _sentRequestValueStorage.GetByCategoryAsync<ConnectionRequest>(tblKeyThreeValue, SentRequestsDataType);
            return new PagedResult<ConnectionRequest>(pageOptions, 1, results.ToList());
        }

        /// <summary>
        /// Sends a <see cref="ConnectionRequest"/> as an invitation.
        /// </summary>
        /// <returns></returns>
        public Task SendConnectionRequestAsync(ConnectionRequestHeader header, CancellationToken cancellationToken,
            IOdinContext odinContext)
        {
            return SendConnectionRequestInternalAsync(header, reviewOnCompletion: false, cancellationToken, odinContext);
        }

        /// <param name="reviewOnCompletion">
        /// True only from <see cref="SendReviewedConnectionRequestAsync"/>: the named circles are routed the
        /// way a review routes them, and the connection is reviewed when it completes.  See
        /// <see cref="ConnectionRequest.ReviewOnCompletion"/>.
        /// </param>
        private async Task SendConnectionRequestInternalAsync(ConnectionRequestHeader header, bool reviewOnCompletion,
            CancellationToken cancellationToken, IOdinContext odinContext)
        {
            if (header.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
            {
                odinContext.AssertCanManageConnections();
            }

            var recipient = (OdinId)header.Recipient;

            // [DEBUG-754] Trace entry to SendConnectionRequest so we can correlate with the eventual
            // RemoteServerMissingOutgoingRequest throw at line 754 (CircleNetworkRequestService.cs).
            logger.LogInformation(
                "[DEBUG-754] SendConnectionRequestAsync entry. recipient={recipient} origin={origin}",
                recipient, header.ConnectionRequestOrigin);

            if (recipient == odinContext.Caller.OdinId)
            {
                throw new OdinClientException(
                    "I get it, connecting with yourself is critical..yet you sent a connection request to yourself but you are already you",
                    OdinClientErrorCode.ConnectionRequestToYourself);
            }

            // Check if already connected
            var existingConnection = await _cns.GetIcrAsync((OdinId)header.Recipient, odinContext);
            if (existingConnection.Status == ConnectionStatus.Blocked)
            {
                throw new OdinClientException("You've blocked this connection", OdinClientErrorCode.BlockedConnection);
            }

            // Our own data too old to connect on (#2105): the grant the recipient would hold is minted from our
            // Connect circles, which old data does not have yet.  Checked before anything is created or sent,
            // and before the send-becomes-accept branch, so the caller hears it as its own upgrade.
            if (await versionUpgradeScheduler.IsBlockedByUpgradeAsync())
            {
                logger.LogInformation("Refusing connection request to {recipient}: tenant data is v{tenant}, an upgrade to v{release} blocks it",
                    recipient, (await tenantConfigService.GetVersionInfoAsync()).DataVersionNumber, Version.DataVersionNumber);
                throw new OdinClientException("This identity server requires a version upgrade before it can connect",
                    OdinClientErrorCode.SenderRequiresUpgrade);
            }

            // [DEBUG-754] Snapshot local state before any branching: ICR status, sent-request,
            // pending-incoming. These three answer "did we have any reason to short-circuit
            // into accept-mode?" If pending-incoming is non-null here, we will go through
            // AcceptConnectionRequestAsync and can hit line 754. PendingConnectionRequestHeader
            // is encrypted-at-rest so we only log presence + timestamp; origin lives inside
            // the encrypted payload.
            var existingSentForTrace = await GetSentRequestInternalAsync(recipient);
            var existingPendingForTrace = await GetPendingRequestInternalAsync(recipient);
            logger.LogInformation(
                "[DEBUG-754] Pre-branch state. recipient={recipient} icrStatus={icrStatus} icrIsConnected={isConnected} " +
                "hasSentRequest={hasSent} sentOrigin={sentOrigin} hasPendingIncoming={hasPending} pendingReceivedAt={pendingReceivedAt}",
                recipient,
                existingConnection.Status,
                existingConnection.IsConnected(),
                existingSentForTrace != null,
                existingSentForTrace?.ConnectionRequestOrigin,
                existingPendingForTrace != null,
                existingPendingForTrace?.ReceivedTimestampMilliseconds.milliseconds);

            if (existingConnection.IsConnected() && header.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
            {
                var verifyResult = await verificationService.VerifyConnectionAsync(recipient, cancellationToken, odinContext);
                logger.LogInformation(
                    "[DEBUG-754] VerifyConnectionAsync result. recipient={recipient} isValid={isValid} remoteWasConnected={remoteConnected}",
                    recipient, verifyResult.IsValid, verifyResult.RemoteIdentityWasConnected);

                if (verifyResult.IsValid)
                {
                    // connection is good
                    throw new OdinClientException("Cannot send connection request to a valid connection",
                        OdinClientErrorCode.CannotSendConnectionRequestToValidConnection);
                }
            }

            if (header.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwnerApp)
            {
                await HandleConnectionRequestInternalForAppAsync(header, reviewOnCompletion, odinContext);
                return;
            }

            if (header.ConnectionRequestOrigin == ConnectionRequestOrigin.Introduction)
            {
                // Checked again here, not only when the introduction arrived (ReceiveIntroductions): the other
                // introducee's request may have connected us since. Sending anyway would have them accept a
                // second request and re-key a working connection.
                if (existingConnection.IsConnected())
                {
                    logger.LogInformation("Introduction connect: already connected to {recipient}; not sending a request", recipient);
                    return;
                }

                await HandleConnectionRequestInternalForIntroductionAsync(header, odinContext);
                return;
            }

            if (header.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
            {
                await HandleConnectionRequestInternalForIdentityOwnerAsync(header, reviewOnCompletion, odinContext);
            }
        }

        /// <summary>
        /// Sends a connection request as an app-origin "auto-connect" call. Delegates to the
        /// existing <see cref="SendConnectionRequestAsync"/> flow with origin
        /// <see cref="ConnectionRequestOrigin.IdentityOwnerApp"/>, then inspects local state to
        /// describe what actually happened (connected, pending, blocked, etc.) so the calling app
        /// can respond without a second round trip.
        /// </summary>
        public Task<ConnectionRequestResult> SendAutoConnectRequestAsync(ConnectionRequestHeader header,
            CancellationToken cancellationToken, IOdinContext odinContext)
        {
            return SendAutoConnectRequestInternalAsync(header, reviewOnCompletion: false, cancellationToken, odinContext);
        }

        private async Task<ConnectionRequestResult> SendAutoConnectRequestInternalAsync(ConnectionRequestHeader header,
            bool reviewOnCompletion, CancellationToken cancellationToken, IOdinContext odinContext)
        {
            if (header == null || string.IsNullOrWhiteSpace(header.Recipient))
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.InvalidRequest };
            }

            var recipient = (OdinId)header.Recipient;

            // Pre-flight: the existing IdentityOwnerApp send path does not guard against
            // re-sending to an already-connected recipient (see CircleNetworkRequestService.cs
            // line 175 — the guard there is IdentityOwner-only). Short-circuit here so the
            // caller gets a clear AlreadyConnected outcome instead of a redundant round trip.
            // Local IsConnected() can be stale, so verify with the recipient before short-
            // circuiting. App context has no master key, so use tryRepairMissingHash: false.
            // If verification can't be performed (no ICR key access, etc.) or returns invalid,
            // fall through to the send flow so the request can repair the connection.
            var preIcr = await _cns.GetIcrAsync(recipient, odinContext);
            if (preIcr.Status == ConnectionStatus.Blocked)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.Blocked };
            }

            if (preIcr.IsConnected() && await IsConnectionRemotelyValidAsync(recipient, cancellationToken, odinContext))
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.AlreadyConnected };
            }

            // Force app-origin regardless of what the caller passed; the endpoint is the
            // statement of intent.
            var autoHeader = new ConnectionRequestHeader
            {
                Recipient = header.Recipient,
                ContactData = header.ContactData,
                Message = header.Message,
                CircleIds = header.CircleIds,
                IntroducerOdinId = header.IntroducerOdinId,
                ConnectionRequestOrigin = ConnectionRequestOrigin.IdentityOwnerApp,
            };

            // Snapshot whether we already had a pending incoming request from the recipient so
            // we can tell the AcceptedFromExistingIncoming case apart from Connected afterward.
            var hadIncomingPending = await GetPendingRequestInternalAsync(recipient) != null;

            var failure = await TrySendAndMapOutcomeAsync(autoHeader, reviewOnCompletion, cancellationToken, odinContext);
            if (failure != null)
            {
                return failure;
            }

            // Send completed without throwing. Inspect local state to decide what actually happened.
            // Local IsConnected() alone isn't enough — our ICR can be Connected (stale, or just
            // marked so by AcceptConnectionRequestAsync) while the recipient still only has a
            // pending-incoming. Verify with the recipient before reporting success.
            var postIcr = await _cns.GetIcrAsync(recipient, odinContext);
            if (postIcr.IsConnected() && await IsConnectionRemotelyValidAsync(recipient, cancellationToken, odinContext))
            {
                return new ConnectionRequestResult
                {
                    Outcome = hadIncomingPending
                        ? AutoConnectOutcome.AcceptedFromExistingIncoming
                        : AutoConnectOutcome.Connected
                };
            }

            return new ConnectionRequestResult { Outcome = AutoConnectOutcome.PendingManualApproval };
        }

        // App-context wrapper around VerifyConnectionAsync. Uses the read-only repair-skip path
        // since IdentityOwnerApp has no master key, and treats any verification exception as
        // "couldn't verify" -> not valid, so the caller can be pessimistic about success.
        private async Task<bool> IsConnectionRemotelyValidAsync(OdinId recipient, CancellationToken cancellationToken,
            IOdinContext odinContext)
        {
            try
            {
                var verification = await verificationService.VerifyConnectionAsync(recipient, cancellationToken, odinContext,
                    tryRepairMissingHash: false);
                return verification.IsValid;
            }
            catch (OdinIdentityVerificationException)
            {
                return false;
            }
            catch (OdinSecurityException)
            {
                return false;
            }
        }

        /// <summary>
        /// Owner-origin counterpart to <see cref="SendAutoConnectRequestAsync"/>: sends a connection
        /// request and returns a <see cref="ConnectionRequestResult"/> describing the outcome.
        /// Forces <see cref="ConnectionRequestOrigin.IdentityOwner"/> regardless of what the caller
        /// passed — the endpoint is the statement of intent. The IdentityOwner origin also ensures
        /// the existing verification guard in <see cref="SendConnectionRequestAsync"/> (which only
        /// runs for IdentityOwner origin) short-circuits on a valid existing connection. Post-send
        /// state is inspected so the local "accept existing incoming" path resolves to
        /// <see cref="AutoConnectOutcome.AcceptedFromExistingIncoming"/> instead of being
        /// mis-reported as <see cref="AutoConnectOutcome.PendingManualApproval"/>.
        /// </summary>
        public Task<ConnectionRequestResult> SendConnectionRequestWithOutcomeAsync(
            ConnectionRequestHeader header,
            CancellationToken cancellationToken,
            IOdinContext odinContext)
        {
            return SendConnectionRequestWithOutcomeInternalAsync(header, reviewOnCompletion: false, cancellationToken, odinContext);
        }

        /// <summary>
        /// The review-time send: the owner -- console or app -- connects and names the circles, and that is the
        /// review (docs/connection-defaults.md, "The review-time send").  Circles are routed as
        /// <see cref="CircleNetworkService.MarkReviewedAsync"/> routes them; unlike it, the stamp waits for the
        /// connection to complete.  The origin comes from the
        /// caller, never the body.
        /// </summary>
        public async Task<ConnectionRequestResult> SendReviewedConnectionRequestAsync(
            ConnectionRequestHeader header,
            CancellationToken cancellationToken,
            IOdinContext odinContext)
        {
            return odinContext.Caller.HasMasterKey
                ? await SendConnectionRequestWithOutcomeInternalAsync(header, reviewOnCompletion: true, cancellationToken, odinContext)
                : await SendAutoConnectRequestInternalAsync(header, reviewOnCompletion: true, cancellationToken, odinContext);
        }

        private async Task<ConnectionRequestResult> SendConnectionRequestWithOutcomeInternalAsync(
            ConnectionRequestHeader header,
            bool reviewOnCompletion,
            CancellationToken cancellationToken,
            IOdinContext odinContext)
        {
            if (header == null || string.IsNullOrWhiteSpace(header.Recipient))
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.InvalidRequest };
            }

            var recipient = (OdinId)header.Recipient;

            // Force owner origin regardless of what the caller passed; the endpoint is the
            // statement of intent. Symmetric with SendAutoConnectRequestAsync forcing IdentityOwnerApp.
            var ownerHeader = new ConnectionRequestHeader
            {
                Recipient = header.Recipient,
                ContactData = header.ContactData,
                Message = header.Message,
                CircleIds = header.CircleIds,
                IntroducerOdinId = header.IntroducerOdinId,
                ConnectionRequestOrigin = ConnectionRequestOrigin.IdentityOwner,
            };

            // Snapshot whether we already had a pending incoming request from the recipient so we
            // can tell the AcceptedFromExistingIncoming case apart from Connected afterward.
            var hadIncomingPending = await GetPendingRequestInternalAsync(recipient) != null;

            var failure = await TrySendAndMapOutcomeAsync(ownerHeader, reviewOnCompletion, cancellationToken, odinContext);
            if (failure != null)
            {
                return failure;
            }

            // Send completed without throwing. Inspect local state to decide what actually happened.
            // Local IsConnected() alone isn't enough — our ICR can be Connected (stale, or just
            // marked so by AcceptConnectionRequestAsync) while the recipient still only has a
            // pending-incoming. Verify with the recipient before reporting success. Owner origin
            // has the master key, so the repair path inside VerifyConnectionAsync is safe here.
            var postIcr = await _cns.GetIcrAsync(recipient, odinContext);
            if (postIcr.IsConnected())
            {
                IcrVerificationResult verification;
                try
                {
                    verification = await verificationService.VerifyConnectionAsync(recipient, cancellationToken, odinContext);
                }
                catch (OdinIdentityVerificationException)
                {
                    // Couldn't verify — be pessimistic and report as pending so the caller
                    // doesn't get a false AcceptedFromExistingIncoming/Connected.
                    return new ConnectionRequestResult { Outcome = AutoConnectOutcome.PendingManualApproval };
                }

                if (verification.IsValid)
                {
                    return new ConnectionRequestResult
                    {
                        Outcome = hadIncomingPending
                            ? AutoConnectOutcome.AcceptedFromExistingIncoming
                            : AutoConnectOutcome.Connected
                    };
                }
            }

            return new ConnectionRequestResult { Outcome = AutoConnectOutcome.PendingManualApproval };
        }

        /// <summary>
        /// Sends a connection request and translates any thrown exception into a
        /// <see cref="ConnectionRequestResult"/>. Returns null on success so the caller can build
        /// its own success outcome (e.g., Connected vs PendingManualApproval). Single source of
        /// truth for exception→outcome mapping across the auto-connect and owner-send paths.
        /// </summary>
        private async Task<ConnectionRequestResult> TrySendAndMapOutcomeAsync(
            ConnectionRequestHeader header,
            bool reviewOnCompletion,
            CancellationToken cancellationToken,
            IOdinContext odinContext)
        {
            try
            {
                await SendConnectionRequestInternalAsync(header, reviewOnCompletion, cancellationToken, odinContext);
                return null;
            }
            // A refused circle on a reviewed send is the error it is, not an outcome -- the same 403 / 400
            // POST review gives.  Routing runs before anything is written, so nothing was sent.
            catch (OdinSecurityException) when (reviewOnCompletion)
            {
                throw;
            }
            catch (OdinClientException e) when (reviewOnCompletion && e.ErrorCode == OdinClientErrorCode.CircleNotFound)
            {
                throw;
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.ConnectionRequestToYourself)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.InvalidRequest, Detail = e.Message };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.BlockedConnection)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.Blocked };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.ConnectionRequestAlreadySent)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.OutgoingRequestAlreadyExists };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.IntroductoryRequestAlreadySent)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.DuplicateIntroductoryRequest };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.CannotSendConnectionRequestToValidConnection)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.AlreadyConnected };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.PublicKeyEncryptionIsInvalid)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.RecipientUnreachable };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.RecipientIdentityNotConfigured)
            {
                return new ConnectionRequestResult
                    { Outcome = AutoConnectOutcome.RecipientIdentityNotConfigured, Detail = e.Message };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.RecipientRequiresUpgrade)
            {
                return new ConnectionRequestResult
                    { Outcome = AutoConnectOutcome.RecipientRequiresUpgrade, Detail = e.Message };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.SenderRequiresUpgrade)
            {
                return new ConnectionRequestResult
                    { Outcome = AutoConnectOutcome.SenderRequiresUpgrade, Detail = e.Message };
            }
            catch (OdinClientException e) when (e.ErrorCode == OdinClientErrorCode.RemoteServerReturnedForbidden)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.RecipientRejected, Detail = e.Message };
            }
            catch (OdinRemoteIdentityException e)
            {
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.RecipientUnreachable, Detail = e.Message };
            }
            catch (OdinClientException e)
            {
                // Any OdinClientException whose error code wasn't caught above is a validation /
                // input-shape failure (ArgumentError, NoErrorCode, etc.) — route to InvalidRequest
                // so the caller gets a specific outcome instead of a generic Failed.
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.InvalidRequest, Detail = e.Message };
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Send connection request to {recipient} failed with unexpected error",
                    header.Recipient);
                return new ConnectionRequestResult { Outcome = AutoConnectOutcome.Failed, Detail = e.Message };
            }
        }

        private async Task<PendingConnectionRequestHeader> GetPendingRequestInternalAsync(OdinId sender)
        {
            return await _pendingRequestValueStorage
                .GetAsync<PendingConnectionRequestHeader>(tblKeyThreeValue, MakePendingRequestsKey(sender));
        }

        /// <summary>
        /// Stores a new pending/incoming request that is not yet accepted.
        /// </summary>
        public async Task<ConnectionRequestReceipt> ReceiveConnectionRequestAsync(EccEncryptedPayload payload,
            CancellationToken cancellationToken, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsAuthenticated();

            // Pre-flight: our server must be past initial setup. Otherwise, the ECC key, ICR
            // lookups, and storage are all unreliable — tell the sender so they can reach the
            // recipient out of band.
            if (!await tenantConfigService.IsIdentityServerConfiguredAsync())
            {
                throw new OdinClientException(
                    "Recipient identity server has not completed initial setup",
                    OdinClientErrorCode.RecipientIdentityNotConfigured);
            }

            // Pre-flight: refuse a request our data is too old to accept (#2105).  Checked before the
            // request is stored, so the sender hears it now and can retry once we have upgraded.
            await AssertDataIsCurrentForConnectingAsync(odinContext.GetCallerOdinIdOrFail());

            try
            {
                //TODO: check robot detection code

                if (!await publicPrivateKeyService.IsValidEccPublicKeyAsync(payload.KeyType, payload.EncryptionPublicKeyCrc32))
                {
                    throw new OdinClientException("Encrypted Payload Public Key does not match recipient",
                        OdinClientErrorCode.PublicKeyEncryptionIsInvalid);
                }

                var sender = odinContext.GetCallerOdinIdOrFail();
                var recipient = tenantContext.HostOdinId;

                var existingConnection = await _cns.GetIcrAsync(sender, odinContext, true);
                if (existingConnection.Status == ConnectionStatus.Blocked)
                {
                    throw new OdinSecurityException("Identity is blocked");
                }

                var outgoingTimestamp = await cache.TryGetAsync<Guid>(CacheKey(sender), cancellationToken);
                if (outgoingTimestamp.HasValue)
                {
                    //who short first?  if mine was sent first
                    if (ByteArrayUtil.muidcmp(outgoingTimestamp, payload.TimestampId) == -1)
                    {
                        throw new OdinClientException("Introductory request already sent",
                            OdinClientErrorCode.IntroductoryRequestAlreadySent);
                    }
                }

                var request = new PendingConnectionRequestHeader()
                {
                    SenderOdinId = odinContext.GetCallerOdinIdOrFail(),
                    ReceivedTimestampMilliseconds = UnixTimeUtc.Now(),
                    EccEncryptedPayload = payload
                };

                await UpsertPendingConnectionRequestAsync(request);

                await mediator.Publish(new ConnectionRequestReceivedNotification()
                {
                    Sender = request.SenderOdinId,
                    Recipient = recipient,
                    OdinContext = odinContext,
                    Request = request,
                }, cancellationToken);
            }
            catch (OdinClientException)
            {
                // Already a mapped error code — let the sender receive it verbatim.
                throw;
            }
            catch (OdinSecurityException)
            {
                // Recipient deliberately refused (blocked) — surface as 403 unchanged.
                throw;
            }

            // Success: hand the sender our public profile card so they can name our contact in this
            // same round-trip. Best-effort — never fail the receipt over a missing/unreadable card.
            var receipt = new ConnectionRequestReceipt();
            try
            {
                var (_, exists, bytes) = await staticFileContentService.GetStaticFileStreamAsync(
                    StaticFileConstants.PublicProfileCardFileName);
                if (exists && bytes is { Length: > 0 })
                {
                    receipt.RecipientPublicCardJson = bytes.ToStringFromUtf8Bytes();
                }
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "Could not read public profile card for the connection-request receipt");
            }

            return receipt;
        }

        /// <summary>
        /// Gets a connection request sent to the specified recipient
        /// </summary>
        /// <returns>Returns the <see cref="ConnectionRequest"/> if one exists, otherwise null</returns>
        public async Task<ConnectionRequest> GetSentRequestAsync(OdinId recipient, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnectionRequests);

            return await this.GetSentRequestInternalAsync(recipient);
        }

        /// <summary>
        /// Deletes the sent request record.  If the recipient accepts the request
        /// after it has been deleted, the connection will not be established.
        /// </summary>
        /// <param name="notifyRemote">
        /// When true, the recipient is notified (best-effort, via the outbox) so it withdraws the matching
        /// pending request from its side. When false (the default), the cancel is one-sided and the recipient
        /// keeps its pending request until it independently reconciles the asymmetry.
        /// </param>
        public async Task DeleteSentRequest(OdinId recipient, IOdinContext odinContext, bool notifyRemote = false)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ManageContacts);

            Guid? withdrawalTimestampId = null;
            if (notifyRemote)
            {
                // Capture the request instance id before we delete the record, so the recipient can confirm the
                // withdrawal targets the request it currently holds (and not a newer re-send).
                var sentRequest = await GetSentRequestInternalAsync(recipient);
                withdrawalTimestampId = sentRequest?.OutgoingRequestTimestampId;
            }

            await DeleteSentRequestInternalAsync(recipient);

            if (notifyRemote && withdrawalTimestampId is { } timestampId && timestampId != Guid.Empty)
            {
                await EnqueueWithdrawConnectionRequestAsync(recipient, timestampId);
            }
        }

        /// <summary>
        /// Handles an inbound notification that the caller has withdrawn a connection request they previously sent
        /// us; we remove the matching pending request.  Invoked from the peer perimeter, where the caller's identity
        /// has already been verified by certificate.
        /// </summary>
        public async Task ReceiveConnectionRequestWithdrawalAsync(ConnectionRequestWithdrawal withdrawal, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsAuthenticated();
            OdinValidationUtils.AssertNotNull(withdrawal, nameof(withdrawal));

            var sender = odinContext.GetCallerOdinIdOrFail();

            var pending = await _pendingRequestValueStorage.GetAsync<PendingConnectionRequestHeader>(
                tblKeyThreeValue, MakePendingRequestsKey(sender));

            if (pending == null)
            {
                // Nothing to withdraw -- already accepted, already deleted, or never received. No-op.
                return;
            }

            // Only honor the withdrawal if it targets the request instance we currently hold. If the caller
            // cancelled an earlier request and then sent a newer one, a stale withdrawal for the earlier request
            // must not remove the newer pending request.
            if (pending.EccEncryptedPayload?.TimestampId != withdrawal.TimestampId)
            {
                logger.LogDebug("Ignoring stale connection-request withdrawal from {sender}; the pending request " +
                                "we hold is a different instance than the one being withdrawn.", sender);
                return;
            }

            await DeletePendingRequestInternal(sender);
        }

        private async Task DeleteSentRequestInternalAsync(OdinId recipient)
        {
            var newKey = MakeSentRequestsKey(recipient);
            var recordFromNewKeyFormat = await _sentRequestValueStorage.GetAsync<ConnectionRequest>(tblKeyThreeValue, newKey);
            if (null != recordFromNewKeyFormat)
            {
                await _sentRequestValueStorage.DeleteAsync(tblKeyThreeValue, newKey);
                return;
            }

            try
            {
                //old method
                await _sentRequestValueStorage.DeleteAsync(tblKeyThreeValue, recipient.ToHashId());
            }
            catch (Exception e)
            {
                throw new OdinSystemException("old key lookup method failed", e);
            }
        }

        /// <summary>
        /// Queues a best-effort, retried notification telling the recipient that we have cancelled a connection
        /// request we sent them, so they withdraw the matching pending request from their side.
        /// </summary>
        private async Task EnqueueWithdrawConnectionRequestAsync(OdinId recipient, Guid timestampId)
        {
            var withdrawal = new ConnectionRequestWithdrawal { TimestampId = timestampId };

            var item = new OutboxFileItem
            {
                Recipient = recipient,
                Priority = 50, //high priority to ensure the withdrawal is delivered promptly
                Type = OutboxItemType.WithdrawConnectionRequest,
                AttemptCount = 0,
                File = RecipientNoticeKey.For(OutboxItemType.WithdrawConnectionRequest, recipient),
                DependencyFileId = default,
                State = new OutboxItemState
                {
                    TransferInstructionSet = null,
                    OriginalTransitOptions = null,
                    // The withdrawal is delivered over the certificate-authenticated peer perimeter (no
                    // connection/CAT exists for a pending request), so there is no auth token to carry.
                    EncryptedClientAuthToken = Array.Empty<byte>(),
                    Data = OdinSystemSerializer.Serialize(withdrawal).ToUtf8ByteArray()
                },
            };

            await peerOutbox.RemoveIntroductionNoticesAsync(recipient);
            await peerOutbox.AddItemAsync(item, useUpsert: true);
        }

        /// <summary>
        /// Accepts a connection request.  This will store the public key certificate
        /// of the sender then send the recipients public key certificate to the sender.
        /// </summary>
        /// <param name="markReviewed">
        /// True when the owner is the one accepting -- an explicit accept from a client.  That act is the
        /// connection review happening at accept time, so it stamps
        /// <see cref="IdentityConnectionRegistration.ReviewedAt"/> (docs/connection-defaults.md, "On
        /// verify").  False for the introduction auto-accept, which nobody reviewed: an auto-connection
        /// stays New until the owner looks at it.  Deliberately required, not defaulted -- a forgetful call
        /// site would silently mint a connection the owner never vouched for, or vouch for one they never
        /// saw.
        /// <para>
        /// The send-becomes-accept short-circuit -- "a request from them was already waiting, so accept
        /// it rather than send one" -- is <b>not</b> automatically an owner accept.  It passes whatever
        /// the waiting request's <see cref="ConnectionRequestOrigin"/> says, because an introduction that
        /// completes through that branch is still an introduction: two identities a third party named to
        /// each other, connecting without the owner present.  Hardcoding true there made the stamp depend
        /// on which side's request arrived first, so the same introduction was reviewed or not by
        /// coincidence of timing.
        /// </para>
        /// </param>
        /// <param name="callerToken">
        /// The accepting owner's or app's token, carried to the channel-sync job so it can rebuild their
        /// context. Null when no owner or app is present (an introduction auto-accept, or a send that
        /// completes a waiting request); the job cannot run without one, so none is scheduled.
        /// </param>
        public async Task AcceptConnectionRequestAsync(AcceptRequestHeader header, bool tryOverrideAcl, bool markReviewed,
            IOdinContext odinContext, ClientAuthenticationToken callerToken = null)
        {
            header.Validate();

            // Every accept goes through here: auto-accepts (app-initiated and introductions), a manual
            // accept-incoming and send-becomes-accept.  Refuse before anything is written (#2105).
            await AssertDataIsCurrentForConnectingAsync((OdinId)header.Sender);

            // [DEBUG-754] Trace the entry point so we can tell whether AcceptConnectionRequestAsync
            // was reached via the IdentityOwner Send short-circuit, an explicit accept-incoming
            // call from the UI, the Introduction auto-accept, or the App handler.
            logger.LogInformation(
                "[DEBUG-754] AcceptConnectionRequestAsync entry. sender={sender} tryOverrideAcl={tryOverride} authContext={ac}",
                header.Sender, tryOverrideAcl, odinContext.AuthContext);

            var incomingRequest = await GetPendingRequestAsync((OdinId)header.Sender, odinContext);
            if (null == incomingRequest)
            {
                throw new OdinClientException($"No pending request was found from sender [{header.Sender}]",
                    OdinClientErrorCode.IncomingRequestNotFound);
            }

            // [DEBUG-754] Capture the pending-incoming we'll be acting on so the user can confirm
            // it really existed at call time, even if it's no longer in storage when they look later.
            logger.LogInformation(
                "[DEBUG-754] Acting on pending-incoming. sender={sender} origin={origin} introducer={introducer} receivedAt={receivedAt}",
                incomingRequest.SenderOdinId,
                incomingRequest.ConnectionRequestOrigin,
                incomingRequest.IntroducerOdinId,
                incomingRequest.ReceivedTimestampMilliseconds.milliseconds);

            incomingRequest.Validate();
            var senderOdinId = (OdinId)incomingRequest.SenderOdinId;
            PeerKeyStore accessGrant = null;

            // An accept the owner made is a review, so the circles they named are routed as a review routes
            // them: granted when this caller can, queued for the owning app when it cannot, refused when an
            // app names an owner circle.  Done before anything is written, so a refusal leaves no trace.
            var namedCircles = header.CircleIds;
            List<PendingEnrollment> queuedEnrollments = [];
            if (markReviewed)
            {
                (namedCircles, queuedEnrollments) = await _cns.RouteReviewCirclesAsync(header.CircleIds, senderOdinId, odinContext);
            }

            //Note: this option is used for auto-accepting connection requests for the Invitation feature
            if (tryOverrideAcl)
            {
                //If I had previously sent a connection request; use the ACLs I already created
                var existingSentRequest = await GetSentRequestInternalAsync(senderOdinId);
                if (null != existingSentRequest && existingSentRequest.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
                {
                    accessGrant = existingSentRequest.PendingPeerKeyStore;
                }
            }

            logger.LogInformation($"Accept Connection request called for sender {senderOdinId} to {incomingRequest.Recipient}");
            var remoteClientAccessToken = ClientAccessToken.FromPortableBytes64(incomingRequest.ClientAccessToken64);

            var keyStoreKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();

            // Note: We want to use the same shared secret for the identities so let use the shared secret created
            // by the identity who sent the request
            var (accessRegistration, clientAccessTokenReply) = await exchangeGrantService.CreateClientAccessToken(keyStoreKey,
                ClientTokenType.IdentityConnectionRegistration,
                sharedSecret: remoteClientAccessToken.SharedSecret);

            SensitiveByteArray masterKey = odinContext.Caller.HasMasterKey ? odinContext.Caller.GetMasterKey() : null;
            // No master key (an app or introduction accepting without the owner online): source storage
            // keys from the caller's own drive access. Drives it cannot read still mint keyless, and
            // nothing re-mints those later -- the master-key upgrade only re-encrypts the Peer Key.
            var storageKeySource = StorageKeySource.FromMasterKeyOrCaller(masterKey, odinContext);
            var circles = await WithConnectCirclesAsync(namedCircles);
            accessGrant ??= new PeerKeyStore()
            {
                MasterKeyEncryptedPeerKey = odinContext.Caller.HasMasterKey
                    ? new SymmetricKeyEncryptedAes(masterKey, keyStoreKey)
                    : null,
                WriteOnlyKeyPair = PeerKeyStoreWriteOnlyKey.CreateKeyPair(keyStoreKey),
                IsRevoked = false,
                CircleGrants = await circleMembershipService.CreateCircleGrantListAsync(
                    keyStoreKey,
                    circles,
                    storageKeySource,
                    odinContext),
                AppGrants = await _cns.CreateAppCircleGrantList(keyStoreKey, circles, storageKeySource, odinContext),
                PeerClientKey = accessRegistration
            };

            queuedEnrollments.ForEach(e => CircleNetworkService.EnqueuePendingEnrollment(accessGrant, e));

            var verificationHash = _cns.CreateVerificationHash(
                incomingRequest.VerificationRandomCode,
                remoteClientAccessToken.SharedSecret);

            EncryptedClientAccessToken encryptedCat = null;
            (EccEncryptedPayload Token, EccEncryptedPayload KeyStoreKey) eccEncryptedKeys = default;

            if (odinContext.Caller.HasMasterKey)
            {
                //TODO: read ICR key from app?
                encryptedCat = await icrKeyService.EncryptClientAccessTokenUsingIrcKeyAsync(remoteClientAccessToken, odinContext);
            }
            else
            {
                //TODO: should we validate all drives are write-only ?
                var keyType = GetPublicPrivateKeyType(incomingRequest.ConnectionRequestOrigin);
                var eccEncryptedCat = await publicPrivateKeyService.EccEncryptPayload(
                    keyType,
                    remoteClientAccessToken.ToPortableBytes());

                var eccEncryptedKeyStoreKey = await publicPrivateKeyService.EccEncryptPayload(keyType,
                    keyStoreKey.GetKey());

                eccEncryptedKeys = (Token: eccEncryptedCat, KeyStoreKey: eccEncryptedKeyStoreKey);
            }

            // Our half is written before the requester is asked to write theirs (below). If that call fails,
            // this is put back, so we never hold a connection the requester has no record of -- and the
            // pending request, which is only deleted on success, can be accepted again (#1778).
            var previousIcr = await _cns.GetIcrAsync(senderOdinId, odinContext, overrideHack: true, tryUpgradeEncryption: false);

            // Announced below, once the requester has confirmed and the requests and contact are up to date: the
            // finalized handlers reset caches, delete the introduction this accept came from and tell the owner's
            // apps we are connected.
            await _cns.ConnectAsync(senderOdinId,
                accessGrant,
                keys: (encryptedCat, eccEncryptedKeys),
                incomingRequest.ContactData,
                incomingRequest.ConnectionRequestOrigin,
                incomingRequest.IntroducerOdinId,
                verificationHash,
                odinContext);

            if (markReviewed)
            {
                await _cns.StampReviewedIfUnsetAsync(senderOdinId);
            }

            keyStoreKey.Wipe();

            // Now tell the remote to establish the connection

            ConnectionRequestReply acceptedReq = new()
            {
                SenderOdinId = tenantContext.HostOdinId,
                ContactData = header.ContactData,
                ClientAccessTokenReply64 = clientAccessTokenReply.ToPortableBytes64(),
                TempKey = incomingRequest.TempRawKey,
                VerificationHash = verificationHash
            };

            try
            {
                await SendEstablishConnectionAsync(senderOdinId, acceptedReq, remoteClientAccessToken, odinContext);
            }
            catch
            {
                await RestoreAfterFailedAcceptAsync(previousIcr, odinContext);
                throw;
            }

            await this.DeleteSentRequestInternalAsync(senderOdinId);
            await this.DeletePendingRequestInternal(senderOdinId);

            // Materialize a contact for the now-connected sender from the card they sent (best-effort).
            await TryUpsertConnectionContactAsync(senderOdinId, CardFromRequestData(incomingRequest.ContactData),
                odinContext, enrichFromPublicIfNoName: false);
            await contactKeysService.TryRefreshAsync(senderOdinId, odinContext, remoteClientAccessToken.ToAuthenticationToken());

            await _cns.AnnounceConnectionFinalizedAsync(senderOdinId, odinContext);

            // Fetching the new contact's channels is not this request's work. Inline it meant two
            // retry-wrapped peer calls on a user-facing accept -- three attempts each against a 100s
            // default timeout, no cancellation -- so an unreachable sender could hold the accept open for
            // minutes. Scheduled instead, and the accept returns.
            //
            // The job cannot reach the ICR key that authenticates the channel query -- it is master-key
            // protected and there is no caller once the request ends -- so it carries this caller's token,
            // encrypted under the tenant's temporal key, the way VersionUpgradeJob carries the owner's.
            await ScheduleChannelSyncAsync(senderOdinId, callerToken);

            // Only now that both sides hold the connection: an app told to come and finish an enrollment
            // must find a connection to finish it on.
            if (accessGrant.HasPendingEnrollments)
            {
                await _cns.PublishPendingEnrollmentNotificationsAsync(senderOdinId, alreadyQueued: [], odinContext);
            }

            remoteClientAccessToken.AccessTokenHalfKey.Wipe();
            remoteClientAccessToken.SharedSecret.Wipe();
        }

        /// <summary>
        /// Asks the requester to write their half of the connection this accept just wrote ours of. Throws if they
        /// did not.
        /// </summary>
        private async Task SendEstablishConnectionAsync(OdinId senderOdinId, ConnectionRequestReply acceptedReq,
            ClientAccessToken remoteClientAccessToken, IOdinContext odinContext)
        {
            var authenticationToken64 = remoteClientAccessToken.ToAuthenticationToken().ToPortableBytes64();

            ApiResponse<NoResultResponse> httpResponse = null;

            try
            {
                await TryRetry.Create()
                    .WithAttempts(_odinConfiguration.Host.PeerOperationMaxAttempts)
                    .WithDelay(_odinConfiguration.Host.PeerOperationDelayMs)
                    .ExecuteAsync(async () =>
                    {
                        var json = OdinSystemSerializer.Serialize(acceptedReq);
                        var encryptedPayload = SharedSecretEncryptedPayload.Encrypt(json.ToUtf8ByteArray(),
                            remoteClientAccessToken.SharedSecret);
                        var d = new Dictionary<string, string>()
                        {
                            { OdinHeaderNames.EstablishConnectionAuthToken, authenticationToken64 }
                        };
                        var client = await _odinHttpClientFactory.CreateClientAsync<ICircleNetworkRequestHttpClient>(senderOdinId,
                            headers: d);

                        httpResponse = await client.EstablishConnection(encryptedPayload);
                    });
            }
            catch (TryRetryException)
            {
                throw new OdinSystemException("Failed to establish connection request.  Either " +
                                              "response was empty or server returned a failure");
            }

            if (!httpResponse.IsSuccessStatusCode)
            {
                // [DEBUG-754] Dump everything we know at the moment of failure: the recipient
                // (=senderOdinId here, since this is the accept-flow), the http code, and our
                // current local state. This is the diagnostic snapshot for the
                // "A connected to B / B has nothing for A" puzzle.
                string remoteBody = null;
                try
                {
                    remoteBody = httpResponse.Error?.Content;
                }
                catch
                {
                    // best-effort
                }

                ConnectionRequest pendingNow = null;
                try
                {
                    pendingNow = await GetPendingRequestAsync(senderOdinId, odinContext);
                }
                catch
                {
                    // best-effort
                }

                var sentNow = await GetSentRequestInternalAsync(senderOdinId);
                // No encryption upgrade: that needs the ICR key, which an auto-accept does not hold, and a
                // diagnostic must not throw in place of the failure it is describing.
                var icrNow = await _cns.GetIcrAsync(senderOdinId, odinContext, overrideHack: true, tryUpgradeEncryption: false);

                logger.LogWarning(
                    "[DEBUG-754] EstablishConnection failed. peer={peer} httpStatus={status} httpReason={reason} " +
                    "remoteBody={body} localPendingPresent={hasPending} localPendingOrigin={pendingOrigin} " +
                    "localPendingIntroducer={pendingIntroducer} localSentPresent={hasSent} localSentOrigin={sentOrigin} " +
                    "localIcrStatus={icrStatus} localIcrIsConnected={icrConnected}",
                    senderOdinId,
                    (int)httpResponse.StatusCode,
                    httpResponse.ReasonPhrase,
                    remoteBody,
                    pendingNow != null,
                    pendingNow?.ConnectionRequestOrigin,
                    pendingNow?.IntroducerOdinId,
                    sentNow != null,
                    sentNow?.ConnectionRequestOrigin,
                    icrNow.Status,
                    icrNow.IsConnected());

                if (httpResponse.StatusCode == HttpStatusCode.Forbidden)
                {
                    // The remote server does not have a corresponding outgoing request for this sender
                    throw new OdinClientException("The remote identity does not have a corresponding outgoing request.",
                        OdinClientErrorCode.RemoteServerMissingOutgoingRequest);
                }

                throw new OdinSystemException("Failed to establish connection request.  Either " +
                                              "response was empty or server returned a failure");
            }
        }

        /// <summary>
        /// Undoes the local half of an accept whose requester never recorded theirs: puts the connection
        /// record back as it was before <see cref="AcceptConnectionRequestAsync"/> overwrote it.
        /// </summary>
        private async Task RestoreAfterFailedAcceptAsync(IdentityConnectionRegistration previousIcr, IOdinContext odinContext)
        {
            try
            {
                await _cns.RestoreIcrAsync(previousIcr, odinContext);
            }
            catch (Exception e)
            {
                // The accept's own failure is what the caller sees; this one is only ours to report.
                logger.LogError(e, "Accepting the connection request from {sender} failed, and restoring the " +
                                   "connection record to its state before the accept failed too", previousIcr.OdinId);
            }
        }

        /// <summary>
        /// Queues the channel-file fetch for a newly accepted connection.
        /// </summary>
        /// <remarks>
        /// Best-effort by construction: a connection is established whether or not their back-catalogue
        /// arrives, so a failure to schedule is logged and swallowed rather than undoing the accept.
        /// <para>
        /// Only for an identity this one already follows: the sync fetches nothing otherwise, and following
        /// later back-fills on its own (<see cref="FollowerService.FollowAsync"/>). An introduction
        /// auto-accept is almost never followed yet, and scheduling it anyway with no token is what failed
        /// five times and gave up at Error (#1849).
        /// </para>
        /// </remarks>
        private async Task ScheduleChannelSyncAsync(OdinId senderOdinId, ClientAuthenticationToken callerToken)
        {
            try
            {
                if (!await followerService.IsFollowingAsync(senderOdinId))
                {
                    return;
                }

                if (callerToken == null)
                {
                    // Followed, but no owner or app to authenticate the channel query as.
                    logger.LogInformation("Not back-filling channels from followed {sender}: the accept had no " +
                                          "caller token", senderOdinId);
                    return;
                }

                var (callerIv, encryptedCallerToken) = AesCbc.Encrypt(
                    callerToken.ToPortableBytes(), tenantContext.TemporalEncryptionKey);

                var job = jobManager.NewJob<SyncChannelFilesJob>(tenantContext.DotYouRegistryId);
                job.Data = new SyncChannelFilesJobData
                {
                    Tenant = tenantContext.HostOdinId,
                    PeerIdentity = senderOdinId,
                    EncryptedCallerToken = encryptedCallerToken,
                    CallerIv = callerIv
                };

                logger.LogDebug("AcceptConnectionRequest - scheduling channel sync from {sender}", senderOdinId);

                await jobManager.ScheduleJobAsync(job, new JobSchedule
                {
                    RunAt = DateTimeOffset.Now,
                    MaxAttempts = 5,
                    RetryDelay = TimeSpan.FromMinutes(1),
                    OnSuccessDeleteAfter = TimeSpan.FromMinutes(0),
                    OnFailureDeleteAfter = TimeSpan.FromMinutes(0),
                });
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to schedule the channel sync for {sender}", senderOdinId);
            }
        }

        /// <summary>
        /// Establishes a connection between two individuals.  This must be called
        /// from a recipient who has accepted a sender's connection request
        /// </summary>
        public async Task EstablishConnection(SharedSecretEncryptedPayload payload, string authenticationToken64, IOdinContext odinContext)
        {
            // Note: This method runs under the Transit Context because it's called by another identity
            // therefore, all operations that require master key or owner access must have already been completed

            //TODO: need to add a blacklist and other checks to see if we want to accept the request from the incoming DI

            var authToken = ClientAuthenticationToken.FromPortableBytes64(authenticationToken64);
            var caller = odinContext.GetCallerOdinIdOrFail();
            var originalRequest = await GetSentRequestInternalAsync(caller);

            // [DEBUG-754] We are the recipient (B in the puzzle scenario). Log whether we
            // actually have a sent-request for the caller (A), and our ICR view of A.
            // If originalRequest is null we are about to throw — which surfaces back to A
            // as 403 and triggers the line-754 throw on A's side.
            ConnectionStatus icrStatusForCaller;
            bool icrConnectedForCaller;
            try
            {
                var callerIcr = await _cns.GetIcrAsync(caller, odinContext, true);
                icrStatusForCaller = callerIcr.Status;
                icrConnectedForCaller = callerIcr.IsConnected();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[DEBUG-754] EstablishConnection: failed to load ICR for caller {caller}", caller);
                icrStatusForCaller = ConnectionStatus.None;
                icrConnectedForCaller = false;
            }

            logger.LogInformation(
                "[DEBUG-754] EstablishConnection (recipient side) entry. caller={caller} hasSentRequest={hasSent} " +
                "sentOrigin={sentOrigin} icrStatus={icrStatus} icrIsConnected={icrConnected}",
                caller,
                originalRequest != null,
                originalRequest?.ConnectionRequestOrigin,
                icrStatusForCaller,
                icrConnectedForCaller);

            //Assert that I previously sent a request to the identity attempting to connected with me
            if (null == originalRequest)
            {
                // this can also happen if the connection was already approved via auto-accept 
                var existingConnection = await _cns.GetIcrAsync(caller, odinContext, true);
                if (existingConnection.IsConnected() && existingConnection.ConnectionRequestOrigin == ConnectionRequestOrigin.Introduction)
                {
                    logger.LogDebug("Ignoring EstablishConnection from {caller}. Already connected via introduction", caller);
                    return;
                }

                throw new OdinSecurityException("The original request no longer exists in Sent Requests");
            }

            var recipient = (OdinId)originalRequest.Recipient;

            var (keyStoreKey, sharedSecret) = originalRequest.PendingPeerKeyStore
                .PeerClientKey.DecryptUsingClientAuthenticationToken(authToken);
            var payloadBytes = payload.Decrypt(sharedSecret);

            ConnectionRequestReply reply = OdinSystemSerializer.Deserialize<ConnectionRequestReply>(payloadBytes.ToStringFromUtf8Bytes());

            if (!ByteArrayUtil.EquiByteArrayCompare(originalRequest.VerificationHash, reply.VerificationHash))
            {
                throw new OdinSecurityException("The original request's verification has does not match the reply");
            }

            var remoteClientAccessToken = ClientAccessToken.FromPortableBytes64(reply.ClientAccessTokenReply64);

            EncryptedClientAccessToken encryptedCat = null;
            (EccEncryptedPayload Token, EccEncryptedPayload KeyStoreKey) eccEncryptedKeys = default;

            var tempKey = reply.TempKey.ToSensitiveByteArray();
            SensitiveByteArray rawIcrKey = null;

            // if we never had a key...
            if (originalRequest.TempEncryptedIcrKey == null)
            {
                // we're here because the original request was
                // automatically sent (w/o the owner)
                //TODO: should we validate all drives are write-only ?
                var keyType = GetPublicPrivateKeyType(originalRequest.ConnectionRequestOrigin);

                var eccEncryptedCat = await publicPrivateKeyService.EccEncryptPayload(keyType,
                    remoteClientAccessToken.ToPortableBytes());

                var eccEncryptedKeyStoreKey = await publicPrivateKeyService.EccEncryptPayload(keyType,
                    keyStoreKey.GetKey());

                eccEncryptedKeys = (Token: eccEncryptedCat, KeyStoreKey: eccEncryptedKeyStoreKey);
            }
            else
            {
                rawIcrKey = originalRequest.TempEncryptedIcrKey?.DecryptKeyClone(tempKey);
                encryptedCat = EncryptedClientAccessToken.Encrypt(rawIcrKey, remoteClientAccessToken);
            }

            await _cns.ConnectAsync(reply.SenderOdinId,
                originalRequest.PendingPeerKeyStore,
                keys: (encryptedCat, eccEncryptedKeys),
                reply.ContactData,
                originalRequest.ConnectionRequestOrigin,
                originalRequest.IntroducerOdinId,
                originalRequest.VerificationHash,
                odinContext);

            // This side has no drive key here, and needs none: the keys file isn't encrypted
            await contactKeysService.TryRefreshAsync((OdinId)reply.SenderOdinId, odinContext,
                remoteClientAccessToken.ToAuthenticationToken());

            // The sender's half of the review.  An IdentityOwner-origin request is one the owner sent
            // deliberately, naming the circles this connection is about to be enrolled in -- so by the time
            // the recipient accepts, the owner has already done everything the review dialog asks for, and
            // the circle memberships being minted right here must imply a review (docs/connection-defaults.md:
            // "circleIdList ACLs check membership, not tier, so membership must imply review").  A request
            // sent through the review-time send says so explicitly, and covers an app sending as the owner.
            // An Introduction-origin request was sent without the owner present and stays New.
            if (originalRequest.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner ||
                originalRequest.ReviewOnCompletion)
            {
                await _cns.StampReviewedIfUnsetAsync((OdinId)reply.SenderOdinId);
            }

            try
            {
                if (originalRequest.TempEncryptedFeedDriveStorageKey != null)
                {
                    var patchedContext = OdinContextUpgrades.PrepForSynchronizeChannelFiles(odinContext,
                        tempKey,
                        originalRequest.TempEncryptedFeedDriveStorageKey,
                        originalRequest.TempEncryptedIcrKey);

                    logger.LogDebug("EstablishConnection - Running SynchronizeChannelFiles");
                    await followerService.SynchronizeChannelFilesAsync(recipient, patchedContext, sharedSecret);
                }
                else
                {
                    logger.LogDebug("skipping Feed drive sync since no temp feed drive storage key was available");
                }
            }
            catch (Exception e)
            {
                logger.LogError(e, "Failed to sync channel files");
            }

            rawIcrKey?.Wipe();
            tempKey.Wipe();

            // Not before the channel sync: an accept retried while it runs is refused once the sent request is gone.
            await this.DeleteSentRequestInternalAsync(recipient);
            await this.DeletePendingRequestInternal(recipient);

            // Only now, so an app told of the connection finds the review stamped and the requests gone.
            await _cns.AnnounceConnectionFinalizedAsync((OdinId)reply.SenderOdinId, odinContext);

            // Circles queued at send time for apps that could not grant them then; the connection they
            // are to be finished on exists only now.
            if (originalRequest.PendingPeerKeyStore.HasPendingEnrollments)
            {
                await _cns.PublishPendingEnrollmentNotificationsAsync(recipient, alreadyQueued: [], odinContext);
            }

            if (originalRequest.ConnectionRequestOrigin == ConnectionRequestOrigin.Introduction)
            {
                await mediator.Publish(new IntroductionsAcceptedNotification()
                {
                    Recipient = recipient,
                    IntroducerOdinId = originalRequest.IntroducerOdinId.GetValueOrDefault(),
                    OdinContext = odinContext,
                });
            }
            else
            {
                await mediator.Publish(new ConnectionRequestAcceptedNotification()
                {
                    Sender = (OdinId)originalRequest.SenderOdinId,
                    Recipient = recipient,
                    OdinContext = odinContext,
                });
            }
        }

        /// <summary>
        /// Deletes a pending request.  This is useful if the user decides to ignore a request.
        /// </summary>
        public Task DeletePendingRequest(OdinId sender, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ManageContacts);
            return DeletePendingRequestInternal(sender);
        }

        public async Task<bool> HasPendingOrSentRequest(OdinId identity, IOdinContext odinContext)
        {
            odinContext.PermissionsContext.AssertHasPermission(PermissionKeys.ReadConnectionRequests);
            var hasPendingRequest = await HasPendingRequestInternal(identity);
            if (hasPendingRequest)
            {
                return true;
            }

            var hasSentRequest = await GetSentRequestInternalAsync(identity);
            if (null != hasSentRequest)
            {
                return true;
            }

            return false;
        }

        private async Task<bool> HasPendingRequestInternal(OdinId sender)
        {
            var header = await _pendingRequestValueStorage.GetAsync<PendingConnectionRequestHeader>(tblKeyThreeValue,
                MakePendingRequestsKey(sender));
            return header != null;
        }

        private async Task DeletePendingRequestInternal(OdinId sender)
        {
            var newKey = MakePendingRequestsKey(sender);
            var recordFromNewKeyFormat = await _pendingRequestValueStorage
                .GetAsync<PendingConnectionRequestHeader>(tblKeyThreeValue, newKey);

            if (null != recordFromNewKeyFormat)
            {
                await _pendingRequestValueStorage.DeleteAsync(tblKeyThreeValue, newKey);
                return;
            }

            //try the old key
            try
            {
                await _pendingRequestValueStorage.DeleteAsync(tblKeyThreeValue, sender.ToHashId());
            }
            catch (Exception e)
            {
                throw new OdinSystemException("Failed with old key lookup method.", e);
            }
        }

        /// <summary>
        /// Takes a deleted drive out of the grants every sent, not-yet-accepted request offers: for the owner console, or
        /// the app that owns the drive deleting it (DriveDeletionService checks which first, #2248).
        /// </summary>
        public Task RemoveDriveFromSentRequestsAsync(Guid driveId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertCallerIsOwner();
            return UpdateAllSentRequestsAsync(store => store.RemoveDrive(driveId));
        }

        /// <summary>Takes a drive's storage key off every sent request's grants, keeping the permission (a drive gone zero knowledge).</summary>
        public Task RemoveStorageKeyFromSentRequestsAsync(Guid driveId, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            return UpdateAllSentRequestsAsync(store => store.RemoveStorageKey(driveId));
        }

        /// <summary>Takes an uninstalled app, and the circles it owned, out of every sent, not-yet-accepted request.</summary>
        public Task RemoveAppFromSentRequestsAsync(Guid appId, IReadOnlyCollection<Guid> ownedCircleIds,
            IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            return UpdateAllSentRequestsAsync(store => store.RemoveAppAndCircles(appId, ownedCircleIds));
        }

        /// <summary>
        /// Adds <paramref name="circle"/>, a circle granted on connect that was made after they were sent, to every sent
        /// request still waiting: whoever accepts one then is in the circle, as whoever is sent a request now
        /// (<see cref="WithConnectCirclesAsync"/>).  Returns how many requests it was added to.
        /// </summary>
        /// <remarks>
        /// Minted as the request's other grants were (<see cref="CreateTokenAndExchangeGrantAsync"/>): with the request's
        /// own key where the owner sent it, and without one where an app or an introduction did, which a circle granted
        /// on connect doesn't need, as it grants no key.  A request that refuses it
        /// (<see cref="CircleNetworkService.IsRefusalForOneIdentity"/>) is logged as an error and skipped, and its recipient
        /// stays out of the circle until someone adds them; any other failure is thrown on.
        /// </remarks>
        public async Task<int> AddConnectCircleToSentRequestsAsync(CircleDefinition circle, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            var masterKey = odinContext.Caller.GetMasterKey();
            var circleId = circle.Id.Value;
            var added = 0;
            foreach (var request in await _sentRequestValueStorage.GetByCategoryAsync<ConnectionRequest>(tblKeyThreeValue, SentRequestsDataType))
            {
                var store = request.PendingPeerKeyStore;
                if (store == null || store.CircleGrants.ContainsKey(circleId) ||
                    (store.PendingEnrollments ?? []).Any(p => p.CircleId == circleId))
                {
                    continue;
                }

                try
                {
                    using var keyStoreKey = store.MasterKeyEncryptedPeerKey?.DecryptKeyClone(masterKey);
                    IStorageKeySource storageKeySource =
                        keyStoreKey == null ? NoStorageKeySource.Instance : new MasterKeyStorageKeySource(masterKey);
                    store.CircleGrants[circleId] =
                        await circleMembershipService.CreateCircleGrantAsync(keyStoreKey, circle, storageKeySource, odinContext);
                    var appGrants = await _cns.CreateAppCircleGrantList(keyStoreKey, [circle.Id], storageKeySource, odinContext);
                    foreach (var appGrant in appGrants.Values.SelectMany(byCircle => byCircle.Values))
                    {
                        store.AddUpdateAppCircleGrant(appGrant);
                    }

                    await UpsertSentConnectionRequestAsync(request);
                    added++;
                }
                catch (Exception e) when (CircleNetworkService.IsRefusalForOneIdentity(e))
                {
                    logger.LogError(e, "Adding the {circle} circle ({circleId}) to the request sent to {recipient} failed: skipped",
                        circle.Name, circleId, request.Recipient);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Adding the {circle} circle ({circleId}) to the request sent to {recipient} failed: thrown on",
                        circle.Name, circleId, request.Recipient);
                    throw;
                }
            }

            return added;
        }

        /// <remarks>
        /// A sent request carries its own copy of the grants it offers, and accepting it turns that copy into the
        /// connection unchanged -- so a removal that reaches only connections would come back with the acceptance.
        /// Its callers check who may.
        /// </remarks>
        private async Task UpdateAllSentRequestsAsync(Func<PeerKeyStore, bool> update)
        {
            var requests = await _sentRequestValueStorage.GetByCategoryAsync<ConnectionRequest>(tblKeyThreeValue, SentRequestsDataType);
            foreach (var request in requests)
            {
                if (request.PendingPeerKeyStore != null && update(request.PendingPeerKeyStore))
                {
                    await UpsertSentConnectionRequestAsync(request);
                }
            }
        }

        private async Task UpsertSentConnectionRequestAsync(ConnectionRequest request)
        {
            request.SenderOdinId = tenantContext.HostOdinId; //store for when we support multiple domains per identity
            await _sentRequestValueStorage.UpsertAsync(tblKeyThreeValue, MakeSentRequestsKey(new OdinId(request.Recipient)), GuidId.Empty,
                SentRequestsDataType,
                request);
        }

        private async Task UpsertPendingConnectionRequestAsync(PendingConnectionRequestHeader request)
        {
            await _pendingRequestValueStorage.UpsertAsync(tblKeyThreeValue, MakePendingRequestsKey(request.SenderOdinId), GuidId.Empty,
                PendingRequestsDataType,
                request);
        }

        private async Task<ConnectionRequest> GetSentRequestInternalAsync(OdinId recipient)
        {
            var result = await _sentRequestValueStorage.GetAsync<ConnectionRequest>(tblKeyThreeValue, MakeSentRequestsKey(recipient));
            return result;
        }

        private Guid MakeSentRequestsKey(OdinId recipient)
        {
            var combined = ByteArrayUtil.Combine(recipient.ToHashId().ToByteArray(), SentRequestsDataType);
            var bytes = ByteArrayUtil.ReduceSHA256Hash(combined);
            return new Guid(bytes);
        }

        private Guid MakePendingRequestsKey(OdinId sender)
        {
            var combined = ByteArrayUtil.Combine(sender.ToHashId().ToByteArray(), PendingRequestsDataType);
            var bytes = ByteArrayUtil.ReduceSHA256Hash(combined);
            return new Guid(bytes);
        }

        /// <summary>
        /// Best-effort: upsert a contact for <paramref name="odinId"/> from the connection-flow contact
        /// data (the peer's full <see cref="ContactContent"/> card when present, else their name) and,
        /// when <paramref name="enrichFromProfile"/> is set, fill it from the peer's profile — on send
        /// that's their <b>public</b> profile (keyless), so the contact always gets a real name rather
        /// than an empty record. Skips silently when the context lacks the ContactDrive storage key
        /// (peer/introduction) and never throws into the connection flow.
        /// </summary>
        private async Task TryUpsertConnectionContactAsync(OdinId odinId, PeerContactContent card,
            IOdinContext odinContext, bool enrichFromPublicIfNoName)
        {
            try
            {
                if (!odinContext.PermissionsContext.HoldsDriveStorageKey(ContactsApp.ContactDrive.Alias))
                {
                    // No ContactDrive storage key here (peer/introduction context). The peer's card is
                    // preserved on the ICR; an owner-keyed /sync can materialize the contact later.
                    return;
                }

                var content = card ?? new PeerContactContent();
                content.OdinId = odinId.DomainName;   // authoritative identity for the contact
                content.Source = "contact";           // connection-derived

                await contactService.MergeAsync(content, ContactMergeSource.Api, odinContext);

                if (enrichFromPublicIfNoName && string.IsNullOrWhiteSpace(content.Name?.DisplayName))
                {
                    // No name from the delivery receipt — pull the peer's public profile (keyless).
                    await contactEnrichmentService.EnrichAsync(odinId, odinContext);
                }
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "Connection-flow contact upsert for {odinId} failed; ignoring", odinId);
            }
        }

        /// <summary>Builds a contact card from the peer's request data — their full shared card, else their name.</summary>
        private static PeerContactContent CardFromRequestData(ContactRequestData data)
        {
            if (data?.Contact != null)
            {
                return data.Contact;
            }

            return string.IsNullOrWhiteSpace(data?.Name)
                ? null
                : new PeerContactContent { Name = new ContactName { DisplayName = data.Name } };
        }

        /// <summary>Builds a contact card from the recipient's public profile card returned on delivery.</summary>
        private static PeerContactContent CardFromReceipt(ConnectionRequestReceipt receipt)
        {
            if (string.IsNullOrWhiteSpace(receipt?.RecipientPublicCardJson))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(receipt.RecipientPublicCardJson);
                if (doc.RootElement.TryGetProperty("name", out var name) &&
                    name.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(name.GetString()))
                {
                    return new PeerContactContent { Name = new ContactName { DisplayName = name.GetString() } };
                }
            }
            catch
            {
                // malformed card — fall back to the public-profile fetch
            }

            return null;
        }

        private async Task HandleConnectionRequestInternalForIdentityOwnerAsync(ConnectionRequestHeader header, bool reviewOnCompletion,
            IOdinContext odinContext)
        {
            odinContext.AssertCanManageConnections();
            var masterKey = odinContext.Caller.GetMasterKey();

            var recipient = (OdinId)header.Recipient;

            logger.LogDebug("Sending Identity-owner-connection request to {recipient}", recipient);

            var incomingRequest = await this.GetPendingRequestAsync(recipient, odinContext);
            if (incomingRequest != null)
            {
                // [DEBUG-754] We are short-circuiting Send into Accept because a pending-incoming
                // from the recipient was found. This is the path that leads to line 754 if the
                // remote 403s on EstablishConnection.
                logger.LogInformation(
                    "[DEBUG-754] IdentityOwner short-circuit: pending-incoming present for {recipient}; " +
                    "diverting Send into AcceptConnectionRequestAsync. " +
                    "incomingSender={sender} incomingOrigin={origin} incomingIntroducer={introducer}",
                    recipient,
                    incomingRequest.SenderOdinId,
                    incomingRequest.ConnectionRequestOrigin,
                    incomingRequest.IntroducerOdinId);

                // just accept the request; using the ACL info (header.CircleIds, etc.)
                var ac = new AcceptRequestHeader
                {
                    Sender = recipient,
                    CircleIds = header.CircleIds,
                    ContactData = header.ContactData
                };

                // Whether this counts as a review is the incoming request's to decide, not this
                // path's. The short-circuit is "a request from them was already waiting, so accept
                // it instead of sending one" -- and for an introduction-origin request nobody
                // accepted anything: two identities a third party introduced connected on their
                // own. Stamping it would vouch for a connection the owner never saw, and would do
                // so only on the ordering where their request happened to arrive first -- unless
                // this is the review-time send, which says outright that it is a review.
                await this.AcceptConnectionRequestAsync(ac, tryOverrideAcl: false,
                    markReviewed: reviewOnCompletion || incomingRequest.ConnectionRequestOrigin != ConnectionRequestOrigin.Introduction,
                    odinContext);
                return;
            }

            var existingOutgoingRequest = await this.GetSentRequestInternalAsync(recipient);
            if (null == existingOutgoingRequest)
            {
                logger.LogInformation(
                    "[DEBUG-754] IdentityOwner: no pending-incoming, no existing sent-request — creating fresh outgoing to {recipient}",
                    recipient);
                await CreateAndSendRequestInternalAsync(header, masterKey, reviewOnCompletion, odinContext);
            }
            else
            {
                logger.LogInformation(
                    "[DEBUG-754] IdentityOwner: no pending-incoming; existing sent-request present (origin={origin}) for {recipient}",
                    existingOutgoingRequest.ConnectionRequestOrigin, recipient);

                if (existingOutgoingRequest.ConnectionRequestOrigin == ConnectionRequestOrigin.Introduction)
                {
                    //overwrite this with new request and send it
                    await CreateAndSendRequestInternalAsync(header, masterKey, reviewOnCompletion, odinContext);
                }
                else if (existingOutgoingRequest.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
                {
                    //merge with existing request
                    await ResendMergedAsync(header, existingOutgoingRequest, masterKey, reviewOnCompletion, odinContext);
                }
            }
        }

        private async Task HandleConnectionRequestInternalForIntroductionAsync(ConnectionRequestHeader header, IOdinContext odinContext)
        {
            OdinValidationUtils.AssertNotNullOrEmpty(header.IntroducerOdinId, nameof(header.IntroducerOdinId));

            //
            // validate you can only have write access to drives with allowAnonymous = false
            //

            // TODO - ?? not yet sure how I want to handle this
            // await ValidateWriteOnlyDriveGrants(header, odinContext, cn);

            var recipient = (OdinId)header.Recipient;

            logger.LogDebug("Sending Introduced-connection request to {recipient}", recipient);

            if (tenantContext.Settings.DisableAutoAcceptIntroductionsForTests)
            {
                var existingOutgoingRequest = await this.GetSentRequestInternalAsync(recipient);
                if (null == existingOutgoingRequest)
                {
                    await CreateAndSendRequestInternalAsync(header, masterKey: null, reviewOnCompletion: false, odinContext);
                }
                else
                {
                    var existingRequestOrigin = existingOutgoingRequest.ConnectionRequestOrigin;
                    if (existingRequestOrigin == ConnectionRequestOrigin.Introduction)
                    {
                        // overwrite this with newly incoming request and send it
                        // reason: the new request is created by the owner, so it will more explicit info (like circles)
                        await CreateAndSendRequestInternalAsync(header, masterKey: null, reviewOnCompletion: false, odinContext);
                    }
                    else if (existingRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
                    {
                        // Resend the request - using the circles from the existing request
                        header.CircleIds = existingOutgoingRequest.PendingPeerKeyStore.CircleGrants.Keys.Select(c => new GuidId(c))
                            .ToList();
                        await CreateAndSendRequestInternalAsync(header, masterKey: null, reviewOnCompletion: false, odinContext);
                    }
                }
            }
            else
            {
                var incomingRequest = await this.GetPendingRequestAsync(recipient, odinContext);
                if (incomingRequest == null)
                {
                    await CreateAndSendRequestInternalAsync(header, masterKey: null, reviewOnCompletion: false, odinContext);
                }
                else
                {
                    // just accept the request; using the ACL info (header.CircleIds, etc.)
                    var ac = new AcceptRequestHeader
                    {
                        Sender = recipient,
                        CircleIds = header.CircleIds,
                        ContactData = header.ContactData
                    };

                    // Whether this counts as a review is the incoming request's to decide, not this
                    // path's. The short-circuit is "a request from them was already waiting, so accept
                    // it instead of sending one" -- and for an introduction-origin request nobody
                    // accepted anything: two identities a third party introduced connected on their
                    // own. Stamping it would vouch for a connection the owner never saw, and would do
                    // so only on the ordering where their request happened to arrive first.
                    await this.AcceptConnectionRequestAsync(ac, tryOverrideAcl: false,
                        markReviewed: incomingRequest.ConnectionRequestOrigin != ConnectionRequestOrigin.Introduction,
                        odinContext);
                }
            }
        }

        private async Task HandleConnectionRequestInternalForAppAsync(ConnectionRequestHeader header, bool reviewOnCompletion,
            IOdinContext ctx)
        {
            ctx.Caller.AssertCallerIsOwner();
            var odinContext = OdinContextUpgrades.UsePermissions(ctx, PermissionKeys.ReadCircleMembership);

            var recipient = (OdinId)header.Recipient;

            logger.LogDebug("Sending app-connection request to {recipient}; meaning there is no master key", recipient);

            var incomingRequest = await this.GetPendingRequestAsync(recipient, odinContext);
            if (incomingRequest != null)
            {
                // just accept the request; using the ACL info (header.CircleIds, etc.)
                var ac = new AcceptRequestHeader
                {
                    Sender = recipient,
                    CircleIds = header.CircleIds,
                    ContactData = header.ContactData
                };

                // Whether this counts as a review is the incoming request's to decide, not this
                // path's. The short-circuit is "a request from them was already waiting, so accept
                // it instead of sending one" -- and for an introduction-origin request nobody
                // accepted anything: two identities a third party introduced connected on their
                // own. Stamping it would vouch for a connection the owner never saw, and would do
                // so only on the ordering where their request happened to arrive first -- unless
                // this is the review-time send (see the owner path above).
                await this.AcceptConnectionRequestAsync(ac, tryOverrideAcl: false,
                    markReviewed: reviewOnCompletion || incomingRequest.ConnectionRequestOrigin != ConnectionRequestOrigin.Introduction,
                    odinContext);
                return;
            }

            var existingOutgoingRequest = await this.GetSentRequestInternalAsync(recipient);
            if (null == existingOutgoingRequest)
            {
                await CreateAndSendRequestInternalAsync(header, masterKey: null, reviewOnCompletion, odinContext);
                return;
            }

            var existingRequestOrigin = existingOutgoingRequest.ConnectionRequestOrigin;
            if (existingRequestOrigin == ConnectionRequestOrigin.Introduction)
            {
                // overwrite with the new app-initiated request and resend
                await CreateAndSendRequestInternalAsync(header, masterKey: null, reviewOnCompletion, odinContext);
            }
            else if (existingRequestOrigin == ConnectionRequestOrigin.IdentityOwnerApp)
            {
                // Resend in case something changed on the recipient side (e.g. they
                // deleted the pending request). Merge circles so we don't lose any
                // grants from the earlier app-origin request.
                await ResendMergedAsync(header, existingOutgoingRequest, masterKey: null, reviewOnCompletion, odinContext);
            }
            else if (existingRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
            {
                // An owner-console request already exists; the app path has no master
                // key so it cannot reproduce the ICR-key-bound grant — refuse rather
                // than silently downgrade.
                throw new OdinClientException("There is an existing outgoing connection request",
                    OdinClientErrorCode.ConnectionRequestAlreadySent);
            }
        }

        private async Task CreateAndSendRequestInternalAsync(ConnectionRequestHeader header, SensitiveByteArray masterKey,
            bool reviewOnCompletion, IOdinContext odinContext)
        {
            var recipient = (OdinId)header.Recipient;

            // Routed before anything is cached or stored, so a refused circle leaves no trace.
            var circles = header.CircleIds?.ToList() ?? new List<GuidId>();
            List<PendingEnrollment> queuedEnrollments = [];
            if (reviewOnCompletion)
            {
                (circles, queuedEnrollments) = await _cns.RouteReviewCirclesAsync(circles, recipient, odinContext);
            }

            //TODO: scalability - _outgoingIntroductionRequests needs to work across servers
            var timestamp = SequentialGuid.CreateGuid();
            await cache.SetAsync(CacheKey(recipient), timestamp, TimeSpan.FromHours(1));

            var keyStoreKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();

            var (clientAccessToken, grant) = await CreateTokenAndExchangeGrantAsync(keyStoreKey, circles, masterKey, odinContext);
            queuedEnrollments.ForEach(e => CircleNetworkService.EnqueuePendingEnrollment(grant, e));

            var tempRawKey = ByteArrayUtil.GetRndByteArray(16).ToSensitiveByteArray();
            var randomCode = ByteArrayUtil.GetRandomCryptoGuid();
            var outgoingRequest = new ConnectionRequest
            {
                Id = header.Id,
                ContactData = header.ContactData,
                Recipient = header.Recipient,
                Message = header.Message,
                ClientAccessToken64 = "",
                TempRawKey = null,
                OutgoingRequestTimestampId = timestamp,
                VerificationRandomCode = randomCode,
                ConnectionRequestOrigin = header.ConnectionRequestOrigin,
                IntroducerOdinId = header.IntroducerOdinId,
                PendingPeerKeyStore = grant,
                ReviewOnCompletion = reviewOnCompletion,
                VerificationHash = _cns.CreateVerificationHash(randomCode, clientAccessToken.SharedSecret)
            };

            if (header.ConnectionRequestOrigin == ConnectionRequestOrigin.IdentityOwner)
            {
                var rawIcrKey = odinContext.PermissionsContext.GetIcrKey();
                outgoingRequest.TempEncryptedIcrKey = new SymmetricKeyEncryptedAes(tempRawKey, rawIcrKey);

                var feedDriveStorageKey = odinContext.PermissionsContext.GetDriveStorageKey(FeedApp.FeedDrive.Alias);
                outgoingRequest.TempEncryptedFeedDriveStorageKey = new SymmetricKeyEncryptedAes(tempRawKey, feedDriveStorageKey);
            }

            try
            {
                await UpsertSentConnectionRequestAsync(outgoingRequest);

                // Clean up items we do not want being sent to the recipient
                //give the key to the recipient, so they can give it back when they accept the request
                outgoingRequest.TempRawKey = tempRawKey.GetKey();
                outgoingRequest.ClientAccessToken64 = clientAccessToken.ToPortableBytes64();
                outgoingRequest.VerificationHash = null;
                outgoingRequest.PendingPeerKeyStore = null;
                outgoingRequest.ReviewOnCompletion = false;
                outgoingRequest.TempEncryptedIcrKey = null;
                outgoingRequest.TempEncryptedFeedDriveStorageKey = null;
                clientAccessToken.SharedSecret.Wipe();
                clientAccessToken.AccessTokenHalfKey.Wipe();

                var (sendSucceeded, receipt) = await TrySendRequestInternalAsync((OdinId)header.Recipient, outgoingRequest, timestamp);
                if (!sendSucceeded)
                {
                    await DeleteSentRequestInternalAsync(recipient);
                }
                else
                {
                    // Name the recipient's contact from the public card they returned on delivery; fall
                    // back to a keyless pub/profile fetch if the card wasn't provided. Best-effort.
                    await TryUpsertConnectionContactAsync(recipient, CardFromReceipt(receipt), odinContext,
                        enrichFromPublicIfNoName: true);
                }
            }
            finally
            {
                await cache.RemoveAsync(CacheKey(recipient));
            }

            keyStoreKey.Wipe();
            tempRawKey.Wipe();
        }

        /// <summary>
        /// Resends over an earlier outgoing request, keeping the circles it named.  A resend over a reviewed
        /// request stays reviewed.
        /// </summary>
        /// <remarks>
        /// A plain resend keeps every circle the earlier store granted, as it always has.  A reviewed one
        /// re-routes what it carries forward, so it takes what the owner named -- granted or queued -- and
        /// leaves out what the pipeline added itself: the enabled <see cref="CircleGrantOn.Connect"/> circles,
        /// which are added again regardless.
        /// </remarks>
        private async Task ResendMergedAsync(ConnectionRequestHeader header, ConnectionRequest existing,
            SensitiveByteArray masterKey, bool reviewOnCompletion, IOdinContext odinContext)
        {
            var review = reviewOnCompletion || existing.ReviewOnCompletion;
            var store = existing.PendingPeerKeyStore;
            IEnumerable<GuidId> carried = store.CircleGrants.Keys.Select(c => new GuidId(c));

            if (review)
            {
                var connectCircles = await EnabledConnectCircleIdsAsync();
                carried = carried
                    .Concat((store.PendingEnrollments ?? []).Select(p => p.CircleId))
                    .Where(c => !connectCircles.Contains(c));
            }

            header.CircleIds = (header.CircleIds ?? []).Union(carried).ToList();
            await CreateAndSendRequestInternalAsync(header, masterKey, review, odinContext);
        }

        private async Task<(ClientAccessToken clientAccessToken, PeerKeyStore)> CreateTokenAndExchangeGrantAsync(
            SensitiveByteArray keyStoreKey,
            List<GuidId> circles,
            SensitiveByteArray masterKey,
            IOdinContext odinContext)
        {
            var (accessRegistration, clientAccessToken) = await exchangeGrantService.CreateClientAccessToken(
                keyStoreKey,
                ClientTokenType.IdentityConnectionRegistration);

            // The sender's half: this key store is what the sender holds once the connection completes.
            circles = await WithConnectCirclesAsync(circles);

            // The master key is null for requests sent by an app or an introduction: source storage keys
            // from the caller's own drive access. Drives it cannot read still mint keyless, and nothing
            // re-mints those later -- the master-key upgrade only re-encrypts the Peer Key.
            var storageKeySource = StorageKeySource.FromMasterKeyOrCaller(masterKey, odinContext);
            var grant = new PeerKeyStore()
            {
                MasterKeyEncryptedPeerKey = masterKey == null ? null : new SymmetricKeyEncryptedAes(masterKey, keyStoreKey),
                WriteOnlyKeyPair = PeerKeyStoreWriteOnlyKey.CreateKeyPair(keyStoreKey),
                IsRevoked = false,
                CircleGrants = await circleMembershipService.CreateCircleGrantListAsync(
                    keyStoreKey,
                    circles,
                    storageKeySource,
                    odinContext),
                AppGrants = await _cns.CreateAppCircleGrantList(keyStoreKey, circles, storageKeySource, odinContext),
                PeerClientKey = accessRegistration
            };

            return (clientAccessToken, grant);
        }

        /// <summary>
        /// The circles a new connection is granted: the ones named by the caller, plus every
        /// <see cref="CircleGrantOn.Connect"/> circle.
        /// </summary>
        /// <remarks>
        /// Every origin, deliberately.  <see cref="CircleGrantOn.Connect"/> says the qualifying act is
        /// connecting, so an owner-approved contact must hold at least what an introduced stranger does --
        /// the opposite would be backwards.  It is the same rule the enrolment offer and the v17 -&gt; v18
        /// backfill already apply: connected is the whole test (<see cref="CircleNetworkService"/>'s
        /// <c>IsEnrollmentCandidate</c>).  The client may still name these circles at review time
        /// (docs/connection-defaults.md, "On verify"); enrolling here makes that a belt-and-braces
        /// repeat rather than the only thing standing between a manual accept and a chat that works.
        /// <para>
        /// Safe without the owner present because of what a Connect circle may contain, not because of who
        /// is calling: <see cref="CircleDefinitionService.AssertDepositOnlyIfAmbientAsync"/> holds it to
        /// write/react grants when the definition is written, so nothing minted here can read.
        /// </para>
        /// <para>
        /// Not yet filtered by a per-app owner toggle; that setting does not exist
        /// (docs/connection-review-todo.md).  Returns a new list so the caller's is never mutated.
        /// </para>
        /// </remarks>
        private async Task<List<GuidId>> WithConnectCirclesAsync(IEnumerable<GuidId> circleIds)
        {
            var circles = circleIds?.ToList() ?? new List<GuidId>();

            foreach (var circleId in await EnabledConnectCircleIdsAsync())
            {
                circles.EnsureItem(circleId);
            }

            return circles;
        }

        /// <summary>
        /// Throws <see cref="OdinClientErrorCode.RecipientRequiresUpgrade"/> when this tenant's data is too old
        /// to accept a connection on; see <see cref="VersionUpgradeScheduler.IsBlockedByUpgradeAsync"/>.
        /// </summary>
        private async Task AssertDataIsCurrentForConnectingAsync(OdinId sender)
        {
            if (!await versionUpgradeScheduler.IsBlockedByUpgradeAsync())
            {
                return;
            }

            logger.LogInformation("Refusing connection from {sender}: tenant data is v{tenant}, an upgrade to v{release} blocks it",
                sender, (await tenantConfigService.GetVersionInfoAsync()).DataVersionNumber, Version.DataVersionNumber);

            throw new OdinClientException("Recipient identity server requires a version upgrade",
                OdinClientErrorCode.RecipientRequiresUpgrade);
        }

        private async Task<List<GuidId>> EnabledConnectCircleIdsAsync()
        {
            return (await circleDefinitionService.GetCirclesByGrantOnAsync(CircleGrantOn.Connect))
                .Where(c => !c.Disabled)
                .Select(c => c.Id)
                .ToList();
        }

        private async Task<(bool success, ConnectionRequestReceipt receipt)> TrySendRequestInternalAsync(
            OdinId recipient, ConnectionRequest request, Guid timestamp)
        {
            var keyType = GetPublicPrivateKeyType(request.ConnectionRequestOrigin);

            async Task<(bool encryptionSucceeded, ApiResponse<ConnectionRequestReceipt> deliveryResponse)> Send()
            {
                EccEncryptedPayload eccEncryptedPayload;
                try
                {
                    var payloadBytes = OdinSystemSerializer.Serialize(request).ToUtf8ByteArray();
                    eccEncryptedPayload = await publicPrivateKeyService.EccEncryptPayloadForRecipientAsync(
                        keyType,
                        recipient,
                        payloadBytes);
                }
                catch (OdinRemoteIdentityException e)
                {
                    logger.LogInformation(e, "Failed to encrypt payload for recipient");
                    return (false, null);
                }

                var client = await _odinHttpClientFactory.CreateClientAsync<ICircleNetworkRequestHttpClient>(recipient);

                eccEncryptedPayload.TimestampId = timestamp;

                var response = await client.DeliverConnectionRequest(eccEncryptedPayload);

                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    var code = response.Error.ParseProblemDetails();
                    if (code == OdinClientErrorCode.PublicKeyEncryptionIsInvalid)
                    {
                        return (false, response);
                    }
                }

                return (true, response);
            }

            var sendResult1 = await Send();
            if (sendResult1.encryptionSucceeded)
            {
                if (sendResult1.deliveryResponse.StatusCode == HttpStatusCode.BadRequest)
                {
                    var code = sendResult1.deliveryResponse.Error.ParseProblemDetails();
                    if (code == OdinClientErrorCode.IntroductoryRequestAlreadySent)
                    {
                        return (false, null);
                        // there was already a request sent, bubble this up
                        // throw new OdinClientException("Remote server already sent a request",
                        //     OdinClientErrorCode.IntroductoryRequestAlreadySent);
                    }

                    if (code == OdinClientErrorCode.RecipientIdentityNotConfigured)
                    {
                        throw new OdinClientException(
                            "Recipient identity server has not completed initial setup",
                            OdinClientErrorCode.RecipientIdentityNotConfigured);
                    }

                    if (code == OdinClientErrorCode.RecipientRequiresUpgrade)
                    {
                        throw new OdinClientException(
                            "Recipient identity server requires a version upgrade",
                            OdinClientErrorCode.RecipientRequiresUpgrade);
                    }
                }
            }
            else
            {
                logger.LogDebug("TrySendRequestInternal to {recipient} failed the first time. " +
                                "Invalidating public key cache and retrying", recipient);

                await publicPrivateKeyService.InvalidateRecipientEccPublicKeyAsync(keyType, recipient);
                sendResult1 = await Send();

                if (!sendResult1.encryptionSucceeded)
                {
                    throw new OdinRemoteIdentityException("Failed to encrypt payload for recipient");
                }
            }

            if (sendResult1.deliveryResponse.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new OdinClientException("Remote server denied connection",
                    OdinClientErrorCode.RemoteServerReturnedForbidden);
            }

            if (!sendResult1.deliveryResponse.IsSuccessStatusCode)
            {
                var sendResult2 = await Send();
                if (sendResult2.deliveryResponse.StatusCode == HttpStatusCode.Forbidden)
                {
                    throw new OdinClientException("Remote server denied connection",
                        OdinClientErrorCode.RemoteServerReturnedForbidden);
                }

                if (!sendResult2.deliveryResponse.IsSuccessStatusCode)
                {
                    throw new OdinClientException("Failed to establish connection request");
                }

                return (true, sendResult2.deliveryResponse.Content);
            }

            return (true, sendResult1.deliveryResponse.Content);
        }

        private PublicPrivateKeyType GetPublicPrivateKeyType(ConnectionRequestOrigin origin)
        {
            return origin == ConnectionRequestOrigin.IdentityOwner
                ? PublicPrivateKeyType.OnlineIcrEncryptedKey
                : PublicPrivateKeyType.OfflineKey;
        }

        private static string CacheKey(Guid uuid)
        {
            return "OutgoingIntroductionRequests:" + uuid;
        }
    }
}