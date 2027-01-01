using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.Logging;
using Odin.Core;
using Odin.Core.Cryptography;
using Odin.Core.Cryptography.Data;
using Odin.Core.Cryptography.Login;
using Odin.Core.Exceptions;
using Odin.Core.Identity;
using Odin.Core.Logging.Caller;
using Odin.Core.Storage;
using Odin.Core.Storage.Database.Identity.Table;
using Odin.Core.Storage.Database.Identity.Wrappers;
using Odin.Core.Time;
using Odin.Services.Authorization;
using Odin.Services.Authorization.Acl;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Configuration;
using Odin.Services.Drives;
using Odin.Services.Drives.Management;
using Odin.Services.Mediator;
using Odin.Services.Membership.Connections;
using Odin.Services.Registry;
using Odin.Services.Security;
using Odin.Services.Security.PasswordRecovery.Shamir;
using Odin.Services.Tenant;

// Goals here are that:
//   * the password never leaves the clients.
//   * the password hash changes with every login request, making playback impossible
//   * the private encryption key on the server is encrypted with a KEK
//   * the KEK is only given by the client to the server once when creating a user / changing password / logging in
//   * all sessions contain server and client data that when merged results in a KEK (using XOR for speed, maybe reconsider)
namespace Odin.Services.Authentication.Owner
{
    /// <summary>
    /// Methods use for logging into the admin client of an Individual's DigitalIdentity
    /// Basic password authentication.  Returns a token you can use to maintain state of authentication (i.e. store in a cookie)
    /// </summary>
    public class OwnerAuthenticationService(
        ILogger<OwnerAuthenticationService> logger,
        OwnerSecretService secretService,
        TenantContext tenantContext,
        IDriveManager driveManager,
        IcrKeyService icrKeyService,
        TenantConfigService tenantConfigService,
        IIdentityRegistry identityRegistry,
        OdinConfiguration configuration,
        TableKeyValueCached tblKeyValue,
        ShamirRecoveryService shamirRecoveryService,
        OdinContextCache cache,
        ICallerLogContext callerLogContext,
        ITenantProvider tenantProvider,
        ClientRegistrationStorage clientRegistrationStorage,
        AppDriveService appDriveService)
        : INotificationHandler<DriveDefinitionAddedNotification>
    {
        private const string FirstRunContextKey = "c05d8c71-e75f-4998-ad74-7e94d8752b56";

        private static readonly SingleKeyValueStorage FirstRunInfoStorage =
            TenantSystemStorage.CreateSingleKeyValueStorage(Guid.Parse(FirstRunContextKey));

        /// <summary>
        /// Authenticates the owner based on the <see cref="PasswordReply"/> specified.
        /// </summary>
        /// <param name="reply"></param>
        /// <param name="devicePushNotificationKey"></param>
        /// <param name="odinContext"></param>
        /// <exception cref="OdinSecurityException">Thrown when a user cannot be authenticated</exception>
        public async Task<(ClientAuthenticationToken, SensitiveByteArray)> AuthenticateAsync(PasswordReply reply,
            Guid devicePushNotificationKey, IOdinContext odinContext)
        {
            var noncePackage = await secretService.AssertValidPasswordAsync(reply);

            //now that the password key matches, we set return the client auth token
            var keys = await secretService.GetOfflineEccKeyListAsync();

            var issuedTo = (OdinId)tenantProvider.GetCurrentTenant()?.Name;
            var (clientToken, serverToken) = OwnerConsoleTokenManager.CreateToken(issuedTo, noncePackage, reply, keys);
            serverToken.ZkSessionKey = NewZkSessionKey();
            await clientRegistrationStorage.SaveAsync(serverToken);

            // TODO: audit login some where, or in helper class below

            var token = new ClientAuthenticationToken()
            {
                Id = serverToken.Id,
                AccessTokenHalfKey = new SensitiveByteArray(clientToken.GetKey()),
                ClientTokenType = ClientTokenType.Owner
            };

            var clientContext = new OdinClientContext()
            {
                ClientIdOrDomain = string.Empty,
                CorsHostName = string.Empty,
                AccessRegistrationId = token.Id,
                DevicePushNotificationKey = devicePushNotificationKey
            };

            //set the odin context so the request of this request can use the master key (note: this was added, so we could set keys on first login)
            await this.UpdateOdinContextAsync(token, clientContext, odinContext);
            await EnsureFirstRunOperationsAsync(odinContext);

            //if You've successfully logged in, you can't be recovery mode
            await shamirRecoveryService.ForceExitRecoveryMode(odinContext);

            return (token, serverToken.SharedSecret.ToSensitiveByteArray());
        }

        /// <summary>
        /// Determines if the <paramref name="sessionTokenId"/> is valid and has not expired.  
        /// </summary>
        /// <param name="sessionTokenId">The token to be validated</param>
        /// <returns></returns>
        public async Task<bool> IsValidTokenAsync(Guid sessionTokenId)
        {
            //TODO: need to add some sort of validation that this deviceUid has not been rejected/blocked
            var entry = await GetSessionAsync(sessionTokenId);
            return IsAuthTokenEntryValid(entry);
        }

        /// <summary>
        /// Returns the LoginKek used to access the primary and application data encryption keys
        /// </summary>
        private async Task<(SensitiveByteArray, SensitiveByteArray)> GetMasterKeyAsync(Guid sessionTokenId, SensitiveByteArray clientSecret)
        {
            //TODO: need to audit who and what and why this was accessed (add justification/reason on parameters)
            var loginToken = await GetSessionAsync(sessionTokenId);

            if (!IsAuthTokenEntryValid(loginToken))
            {
                throw new OdinClientException("Token is invalid", OdinClientErrorCode.InvalidAuthToken);
            }

            var mk = await secretService.GetMasterKeyAsync(loginToken, clientSecret);

            if (mk.IsEmpty())
            {
                throw new OdinSecurityException("Invalid owner token");
            }

            //HACK: need to clone this here because the owner console token is getting wipe by the owner console token finalizer
            var len = loginToken!.SharedSecret.Length;
            var clone = new byte[len];
            Buffer.BlockCopy(loginToken.SharedSecret, 0, clone, 0, len);

            loginToken.Dispose();
            return (mk, clone.ToSensitiveByteArray());
        }

        private async Task<PermissionContext> GetPermissionContextAsync(SensitiveByteArray masterKey,
            SensitiveByteArray clientSharedSecret,
            IOdinContext odinContext)
        {
            var icrKey = await icrKeyService.GetMasterKeyEncryptedIcrKeyAsync();
            var allDrives = await driveManager.GetDrivesAsync(PageOptions.All, odinContext);

            var allDriveGrants = allDrives.Results.Select(d => new DriveGrant()
            {
                DriveId = d.Id,
                // Null on a zero-knowledge drive: the owner keeps every permission on it, but the server
                // holds no key to its files.
                KeyStoreKeyEncryptedStorageKey = d.MasterKeyEncryptedStorageKey,
                PermissionedDrive = new PermissionedDrive()
                {
                    Drive = d.TargetDriveInfo,
                    Permission = DrivePermission.All
                },
            });

            var permissionGroupMap = new Dictionary<string, PermissionGroup>
            {
                { "owner_grants", new PermissionGroup(new PermissionSet(PermissionKeys.All), allDriveGrants, masterKey, icrKey) },
            };

            var ctx = new PermissionContext(permissionGroupMap, clientSharedSecret, keyStoreKey: masterKey);

            return ctx;
        }

        /// <summary>
        /// Gets the <see cref="OdinContext"/> for the specified token from cache or disk.
        /// </summary>
        private async Task<IOdinContext> GetDotYouContextAsync(ClientAuthenticationToken token, OdinClientContext clientContext)
        {
            var creator = new Func<Task<IOdinContext>>(async () =>
            {
                if (!await IsValidTokenAsync(token.Id))
                {
                    throw new OdinSecurityException("Invalid owner token");
                }

                var (masterKey, clientSharedSecret) = await GetMasterKeyAsync(token.Id, token.AccessTokenHalfKey);

                var dotYouContext = new OdinContext
                {
                    Caller = new CallerContext(
                        odinId: tenantContext.HostOdinId,
                        masterKey: masterKey,
                        securityLevel: SecurityGroupType.Owner,
                        odinClientContext: clientContext)
                };

                dotYouContext.SetAuthContext(OwnerAuthConstants.SchemeName);

                // The master key is here: a drive an app created gets its owner's copy before the owner's grants are
                // built from those copies (#2248).  A new drive resets this cache (Handle below), so the next owner
                // request after an app creates one comes through here.  Never a reason to refuse the owner: a drive
                // still waiting is reachable through its app, and the next session tries again.
                try
                {
                    await appDriveService.EnsureOwnerKeyCopiesAsync(dotYouContext);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Could not make the owner's copies of the keys of drives apps created");
                }

                var permissionContext = await GetPermissionContextAsync(masterKey, clientSharedSecret, dotYouContext);
                dotYouContext.SetPermissionContext(permissionContext);

                dotYouContext.AuthTokenCreated = SequentialGuid.ToUnixTimeUtc(token.Id);

                return dotYouContext;
            });

            return await cache.GetOrAddContextAsync(token, creator);
        }

        /// <summary>
        /// The calling session's half of the browser's stored zero-knowledge master key, made at login.  A session
        /// from before then gets it on its first ask, saved to its record: a session is never issued again.
        /// </summary>
        public async Task<byte[]> GetZkSessionKeyAsync(IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            var tokenId = odinContext.Caller.OdinClientContext?.AccessRegistrationId?.Value
                          ?? throw new OdinSecurityException("No owner session");

            // A write is refused when the row changed since its read: another tab's first ask wrote a key, which the
            // next read returns, or the session was logged out, which it refuses
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var (registration, row) =
                    await clientRegistrationStorage.GetWithRowAsync<OwnerConsoleClientRegistration>(tokenId);
                AssertTokenIsValid(registration);
                if (registration.ZkSessionKey != null)
                {
                    return registration.ZkSessionKey;
                }

                registration.ZkSessionKey = NewZkSessionKey();
                if (await clientRegistrationStorage.UpdateAsync(row, registration))
                {
                    return registration.ZkSessionKey;
                }
            }

            throw new OdinSystemException("The session's key could not be saved");
        }

        private static byte[] NewZkSessionKey() => ByteArrayUtil.GetRndByteArray(16);

        /// <summary>
        /// Expires the <paramref name="tokenId"/> thus making it invalid.  This can be used when a user
        /// clicks logout.  Invalid or expired tokens are ignored.
        /// </summary>
        /// <param name="tokenId"></param>
        public async Task ExpireTokenAsync(Guid tokenId)
        {
            await clientRegistrationStorage.DeleteAsync(tokenId);
        }

        /// <summary>
        /// The owner session <paramref name="tokenId"/> names, or null.  Its row's type decides: an app's or a
        /// domain's registration doesn't become an owner session by being read as one.
        /// </summary>
        private async Task<OwnerConsoleClientRegistration> GetSessionAsync(Guid tokenId)
        {
            var (entry, row) = await clientRegistrationStorage.GetWithRowAsync<OwnerConsoleClientRegistration>(tokenId);
            return row?.catType == OwnerConsoleClientRegistration.CatType ? entry : null;
        }

        /// <summary>
        /// Its expiry is its row's, which each verify (a console load, <see cref="ExtendTokenLife"/>) moves to
        /// <see cref="OwnerConsoleClientRegistration.Lifetime"/> on: the storage drops it then.
        /// </summary>
        private bool IsAuthTokenEntryValid(OwnerConsoleClientRegistration entry) => entry != null && entry.Id != Guid.Empty;

        private void AssertTokenIsValid(OwnerConsoleClientRegistration entry)
        {
            if (IsAuthTokenEntryValid(entry) == false)
            {
                throw new OdinSecurityException("Auth token entry is invalid");
            }
        }

        public async Task Handle(DriveDefinitionAddedNotification notification, CancellationToken cancellationToken)
        {
            //reset cache so the drive is reached on the next request
            if (notification.IsNewDrive)
            {
                logger.LogDebug("New drive created [{0}]; Purging cache ", notification.Drive.TargetDriveInfo);
                await cache.ResetAsync();
            }
        }

        public async Task<bool> UpdateOdinContextAsync(ClientAuthenticationToken token, OdinClientContext clientContext,
            IOdinContext odinContext)
        {
            odinContext.SetAuthContext(OwnerAuthConstants.SchemeName);

            IOdinContext ctx = await this.GetDotYouContextAsync(token, clientContext);

            if (null == ctx)
            {
                return false;
            }

            odinContext.AuthTokenCreated = ctx.AuthTokenCreated;
            odinContext.Caller = ctx.Caller;
            odinContext.SetPermissionContext(ctx.PermissionsContext);

            callerLogContext.Caller = odinContext.Caller.OdinId;
            return true;
        }

        //

        private async Task EnsureFirstRunOperationsAsync(IOdinContext odinContext)
        {
            var fli = await FirstRunInfoStorage.GetAsync<FirstOwnerLoginInfo>(tblKeyValue, FirstOwnerLoginInfo.Key);
            if (fli == null)
            {
                await tenantConfigService.CreateInitialKeysAsync(odinContext);

                await FirstRunInfoStorage.UpsertAsync(tblKeyValue, FirstOwnerLoginInfo.Key, new FirstOwnerLoginInfo()
                {
                    FirstLoginDate = UnixTimeUtc.Now()
                });

                // put new identity on latest version of data from the get go so upgrades dont run                
                await tenantConfigService.ForceVersionNumberAsync(Version.DataVersionNumber);
            }
        }

        public async Task MarkForDeletionAsync(PasswordReply currentPasswordReply, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            var _ = await secretService.AssertValidPasswordAsync(currentPasswordReply);
            await identityRegistry.MarkForDeletionAsync(tenantContext.HostOdinId);

            var tc = identityRegistry.CreateTenantContext(tenantContext.HostOdinId);
            tc.Update(tc);
        }

        public async Task UnmarkForDeletionAsync(PasswordReply currentPasswordReply, IOdinContext odinContext)
        {
            odinContext.Caller.AssertHasMasterKey();
            var _ = await secretService.AssertValidPasswordAsync(currentPasswordReply);
            await identityRegistry.UnmarkForDeletionAsync(tenantContext.HostOdinId);

            var tc = identityRegistry.CreateTenantContext(tenantContext.HostOdinId);
            tc.Update(tc);
        }

        public async Task<AccountStatusResponse> GetAccountStatusAsync(IOdinContext odinContext)
        {
            SecurityStatusCaller.Assert(odinContext);

            var idReg = await identityRegistry.GetAsync(tenantContext.HostOdinId);

            return new AccountStatusResponse()
            {
                PlannedDeletionDate = idReg.MarkedForDeletionDate.HasValue
                    ? idReg.MarkedForDeletionDate.Value.AddDays(configuration.Registry.DaysUntilAccountDeletion)
                    : null,
                PlanId = idReg.PlanId,
            };
        }

        public async Task ExtendTokenLife(Guid id)
        {
            await clientRegistrationStorage.ExtendLife(id);
        }
    }
}