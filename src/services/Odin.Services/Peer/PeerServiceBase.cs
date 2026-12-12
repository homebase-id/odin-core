using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Serialization;
using Odin.Core.Storage;
using Odin.Core.Util;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.DriveCore.Storage;
using Odin.Services.Drives.FileSystem;
using Odin.Services.Membership.Connections;
using Odin.Services.Peer.Outgoing.Drive.Reactions;
using Odin.Services.Util;
using Refit;

namespace Odin.Services.Peer
{
    /// <summary>
    /// Base class for the transit subsystem providing various functions specific to Transit
    /// </summary>
    public abstract class PeerServiceBase(
        IOdinHttpClientFactory odinHttpClientFactory,
        CircleNetworkService circleNetworkService,
        FileSystemResolver fileSystemResolver,
        OdinConfiguration odinConfiguration)
    {
        protected readonly IOdinHttpClientFactory OdinHttpClientFactory = odinHttpClientFactory;

        protected readonly OdinConfiguration OdinConfiguration = odinConfiguration;

        protected readonly CircleNetworkService CircleNetworkService = circleNetworkService;

        protected FileSystemResolver FileSystemResolver { get; } = fileSystemResolver;

        protected SharedSecretEncryptedTransitPayload CreateSharedSecretEncryptedPayload(ClientAccessToken token, object o)
        {
            var iv = ByteArrayUtil.GetRndByteArray(16);
            // var key = token?.SharedSecret ?? new SensitiveByteArray(Guid.Empty.ToByteArray());
            var jsonBytes = OdinSystemSerializer.Serialize(o).ToUtf8ByteArray();
            // var encryptedBytes = AesCbc.Encrypt(jsonBytes, ref key, iv);
            var encryptedBytes = jsonBytes;

            var payload = new SharedSecretEncryptedTransitPayload()
            {
                Iv = iv,
                Data = Convert.ToBase64String(encryptedBytes)
            };

            return payload;
        }

        /// <summary>
        /// For an ordinary file operation on the peer: the access it needs is decided by <see cref="PeerAccess"/>
        /// </summary>
        protected async Task<ClientAccessToken> ResolveClientAccessTokenAsync(OdinId recipient, IOdinContext odinContext,
            PeerAccess access, bool failIfNotConnected = true)
        {
            odinContext.PermissionsContext.AssertCanUsePeer(access);
            return await ResolveClientAccessTokenAsync(recipient, odinContext, failIfNotConnected);
        }

        protected async Task<ClientAccessToken> ResolveClientAccessTokenAsync(OdinId recipient, IOdinContext odinContext,
            bool failIfNotConnected = true)
        {
            //TODO: this check is duplicated in the TransitQueryService.CreateClient method; need to centralize
            odinContext.PermissionsContext.AssertHasAtLeastOnePermission(
                PermissionKeys.UseTransitWrite,
                PermissionKeys.UseTransitRead);

            
            //Note here we overrideHack the permission check because we have either UseTransitWrite or UseTransitRead
            var icr = await CircleNetworkService.GetIcrAsync(recipient, odinContext, overrideHack: true);
            if (icr.IsConnected() == false)
            {
                if (failIfNotConnected)
                {
                    throw new OdinClientException("Cannot resolve client access token; not connected",
                        OdinClientErrorCode.NotAConnectedIdentity);
                }

                return null;
            }
            
            return icr!.CreateClientAccessToken(odinContext.PermissionsContext.GetIcrKey());
        }

        protected async Task<(ClientAccessToken token, IPeerReactionHttpClient client)> CreateReactionContentClientAsync(OdinId odinId,
            IOdinContext odinContext,
            FileSystemType? fileSystemType = null)
        {
            var token = await ResolveClientAccessTokenAsync(odinId, odinContext, false);

            if (token == null)
            {
                var httpClient = await OdinHttpClientFactory.CreateClientAsync<IPeerReactionHttpClient>(odinId, fileSystemType);
                return (null, httpClient);
            }
            else
            {
                var httpClient = await OdinHttpClientFactory.CreateClientUsingAccessTokenAsync<IPeerReactionHttpClient>(
                    odinId,
                    token.ToAuthenticationToken(),
                    fileSystemType);
                return (token, httpClient);
            }
        }

        protected async Task<(ClientAccessToken token, T client)> CreateHttpClientAsync<T>(
            OdinId odinId,
            IOdinContext odinContext)
        {
            var token = await ResolveClientAccessTokenAsync(odinId, odinContext);

            var httpClient = await OdinHttpClientFactory.CreateClientUsingAccessTokenAsync<T>(
                odinId,
                token.ToAuthenticationToken());

            return (token, httpClient);
        }

        protected async Task<T> DecryptUsingSharedSecretAsync<T>(SharedSecretEncryptedTransitPayload payload, IOdinContext odinContext)
        {
            var caller = odinContext.Caller.OdinId;
            OdinValidationUtils.AssertIsTrue(caller.HasValue, "Caller OdinId missing");

            //TODO: put decryption back in place
            // var t = await ResolveClientAccessToken(caller!.Value, tokenSource);
            // var sharedSecret = t.SharedSecret;
            // var encryptedBytes = Convert.FromBase64String(payload.Data);
            // var decryptedBytes = AesCbc.Decrypt(encryptedBytes, ref sharedSecret, payload.Iv);

            var decryptedBytes = Convert.FromBase64String(payload.Data);
            var json = decryptedBytes.ToStringFromUtf8Bytes();
            await Task.CompletedTask;
            return OdinSystemSerializer.Deserialize<T>(json);
        }

        /// <summary>
        /// The stored header of the file a peer writes to on a drive with no inbox, found without the read rule, which
        /// hides a client-locked file from a peer; what they may do with it is asked after.  Refused when there is none.
        /// <paramref name="permission"/> is the drive permission the write needs, when it isn't Read or Write.
        /// </summary>
        protected static async Task<ServerFileHeader> GetHeaderForPeerWriteAsync(IDriveFileSystem fileSystem,
            GlobalTransitIdFileIdentifier file, IOdinContext odinContext, DrivePermission? permission = null) =>
            await fileSystem.Query.GetServerFileHeaderByGlobalTransitIdSkippingFileAcl(file.TargetDrive.Alias, file.GlobalTransitId,
                odinContext, permission, confirmAMiss: true)
            ?? throw new OdinClientException($"Invalid global transit id {file.GlobalTransitId} on drive {file.TargetDrive}",
                OdinClientErrorCode.InvalidGlobalTransitId);

        /// <summary>
        /// Looks up a file by a global transit identifier
        /// </summary>
        /// <param name="confirmAMiss">For a write that refuses a missing file; not a read (#2323)</param>
        protected async Task<InternalDriveFileId?> ResolveInternalFile(GlobalTransitIdFileIdentifier file, IOdinContext odinContext,
            bool failIfNull = false, bool confirmAMiss = false)
        {
            var (_, fileId) = await FileSystemResolver.ResolveFileSystem(file, odinContext, confirmAMiss: confirmAMiss);

            if (failIfNull && fileId == null)
            {
                // throw new OdinRemoteIdentityException($"Invalid global transit id {file.GlobalTransitId} on drive {file.TargetDrive}");
                // logger.LogInformation($"Invalid global transit id {file.GlobalTransitId} on drive {file.TargetDrive}");
                throw new OdinClientException($"Invalid global transit id {file.GlobalTransitId} on drive {file.TargetDrive}",
                    OdinClientErrorCode.InvalidGlobalTransitId);
            }

            return fileId;
        }

        /// <summary>
        /// Executes a http request with retry and error mapping
        /// </summary>
        protected async Task<PeerTryRetryResult<TApiResponse>> ExecuteRequestAsync<TApiResponse>(
            Func<Task<ApiResponse<TApiResponse>>> action, CancellationToken cancellationToken)
        {
            var result = new PeerTryRetryResult<TApiResponse>();

            try
            {
                await TryRetry.Create()
                    .WithAttempts(OdinConfiguration.Host.PeerOperationMaxAttempts)
                    .WithDelay(OdinConfiguration.Host.PeerOperationDelayMs)
                    .WithCancellation(cancellationToken)
                    .ExecuteAsync(async () => { result.Response = await action(); });

                result.IssueType = MapIssueType(result.Response);

                //TODO: how do i handle this scenario?
                // var ric = result.Response.Headers.IsTrue(OdinHeaderNames.RequiresInitialConfiguration);
            }
            catch (TryRetryException tryRetryException) when
                (tryRetryException.InnerException is SocketException)
            {
                result.IssueType = PeerRequestIssueType.SocketError;
            }
            catch (TryRetryException tryRetryException) when
                (tryRetryException.InnerException is HttpRequestException)
            {
                result.IssueType = PeerRequestIssueType.HttpRequestFailed;
            }
            catch (TryRetryException tryRetryException) when
                (tryRetryException.InnerException is TaskCanceledException)
            {
                result.IssueType = PeerRequestIssueType.OperationCancelled;
            }
            catch (TryRetryException tryRetryException) when
                (tryRetryException.InnerException is OperationCanceledException)
            {
                result.IssueType = PeerRequestIssueType.OperationCancelled;
            }

            return result;
        }


        private PeerRequestIssueType MapIssueType<T>(ApiResponse<T> response)
        {
            if (response.IsSuccessStatusCode)
            {
                return PeerRequestIssueType.None;
            }

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                return PeerRequestIssueType.BadRequest;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                if (response.Headers.IsTrue(HttpHeaderConstants.RemoteServerIcrIssue))
                {
                    return PeerRequestIssueType.ForbiddenWithInvalidRemoteIcr;
                }

                return PeerRequestIssueType.Forbidden;
            }

            if (response.StatusCode == HttpStatusCode.InternalServerError)
            {
                return PeerRequestIssueType.InternalServerError;
            }

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return PeerRequestIssueType.ServiceUnavailable;
            }

            return PeerRequestIssueType.Unhandled;
        }
    }
}