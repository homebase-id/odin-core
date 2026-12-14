#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Core.Cryptography.Data;
using Odin.Hosting.Controllers.ClientToken.Shared.Drive;
using Odin.Hosting.Controllers.OwnerToken.AppManagement;
using Odin.Hosting.Controllers.OwnerToken.YouAuth;
using Odin.Hosting.Tests;
using Odin.Hosting.Tests._V2.ApiClient;
using Odin.Hosting.Tests.OwnerApi.ApiClient.Apps;
using Odin.Hosting.Tests.V2.YouAuth;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.Drives.Management;
using Odin.Services.Membership.Circles;
using Refit;

namespace Odin.Hosting.Tests.V2.Api;

public sealed partial class OwnerAdmin
{
    /// <summary>
    /// Registers an app with the given permissions. Failure here means the rest of the test setup
    /// is broken, so we throw (see <see cref="EnsureSuccess{T}"/>).
    /// </summary>
    /// <summary>
    /// Registers an app with no permissions and hands back its id — for tests that need an app the
    /// server will accept and nothing more. Two "owning app" fixtures did this 32 times between them.
    /// </summary>
    public async Task<Guid> RegisterBareApp()
    {
        var appId = Guid.NewGuid();
        await EnsureAppRegistered(appId);
        return appId;
    }

    /// <summary>A slug for a test app, derived from its id; see <see cref="TestAppSlug"/>.</summary>
    public static OdinSlug SlugFor(Guid appId) => TestAppSlug.For(appId);

    /// <summary>An app's drive by its slug, as the app's own drive answer gives it.</summary>
    public async Task<ClientDriveData> GetAppDrive(Guid appId, string driveSlug)
    {
        var response = await _owner.RefitFor<IAppDriveHttpClientApiV2>().GetAppDrive(SlugFor(appId).ToString(), driveSlug);
        EnsureSuccess(response, nameof(GetAppDrive));
        return response.Content!;
    }

    /// <summary>Uninstalls an app, with what it owns when asked; the status the server answered.</summary>
    public async Task<System.Net.HttpStatusCode> Uninstall(Guid appId, bool deleteOwnedCirclesAndDrives = false) =>
        (await _owner.RefitFor<IRefitOwnerAppRegistration>().Uninstall(new UninstallAppRequest
        {
            AppId = appId,
            DeleteOwnedCirclesAndDrives = deleteOwnedCirclesAndDrives
        })).StatusCode;

    public async Task<bool> IsAppRegistered(Guid appId)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var existing = await RefitCreator.RestServiceFor<IRefitOwnerAppRegistration>(client, ss)
            .GetRegisteredApp(new GetAppRequest { AppId = appId });
        return existing.IsSuccessStatusCode && existing.Content != null;
    }

    /// <summary>Revokes a registered app, as the owner console does.</summary>
    public async Task RevokeApp(Guid appId)
    {
        var response = await _owner.RefitFor<IRefitOwnerAppRegistration>().RevokeApp(new GetAppRequest { AppId = appId });
        EnsureSuccess(response, nameof(RevokeApp));
    }

    /// <summary>A registered app, as the owner console reads it.</summary>
    public async Task<RedactedAppRegistration> GetRegisteredApp(Guid appId)
    {
        var response = await _owner.RefitFor<IRefitOwnerAppRegistration>().GetRegisteredApp(new GetAppRequest { AppId = appId });
        EnsureSuccess(response, nameof(GetRegisteredApp));
        return response.Content!;
    }

    /// <summary>Whether a registered app is revoked.</summary>
    public async Task<bool> IsAppRevoked(Guid appId)
    {
        var response = await _owner.RefitFor<IRefitOwnerAppRegistration>().GetRegisteredApp(new GetAppRequest { AppId = appId });
        EnsureSuccess(response, nameof(IsAppRevoked));
        return response.Content!.IsRevoked;
    }

    /// <summary>
    /// Registers a bare app under an id the caller has already chosen, unless something is registered
    /// there.  For fixtures that name an owning app for a drive or circle: the server requires it to
    /// exist, and which app it is is not what those tests are about.
    /// </summary>
    public async Task EnsureAppRegistered(Guid appId)
    {
        if (!await IsAppRegistered(appId))
        {
            await RegisterApp(appId, new PermissionSetGrantRequest());
        }
    }

    public async Task<ApiResponse<RedactedAppRegistration>> RegisterApp(
        Guid appId,
        PermissionSetGrantRequest appPermissions,
        List<Guid>? authorizedCircles = null,
        PermissionSetGrantRequest? circleMemberGrantRequest = null,
        OdinSlug appSlug = default,
        List<CreateDriveRequest>? ownDrives = null,
        List<CreateAppCircleRequest>? circles = null)
    {
        var response = await TryRegisterApp(appId, appPermissions, authorizedCircles, circleMemberGrantRequest, appSlug,
            ownDrives, circles);
        EnsureSuccess(response, nameof(RegisterApp));
        return response;
    }

    /// <summary>
    /// Gives a registered app exactly these grants, as the owner console's update calls do: for a test that reshapes
    /// an app it didn't register, a provisioned built-in or a fixture's bare owner.  Registering it again is refused
    /// (#2039), and would replace its keys.
    /// </summary>
    public async Task SetAppGrants(
        Guid appId,
        PermissionSetGrantRequest appPermissions,
        List<Guid>? authorizedCircles = null,
        PermissionSetGrantRequest? circleMemberGrantRequest = null)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitOwnerAppRegistration>(client, ss);

        await svc.UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            PermissionSet = appPermissions.PermissionSet,
            Drives = appPermissions.Drives?.ToList()
        });
        await svc.UpdateAuthorizedCircles(new UpdateAuthorizedCirclesRequest
        {
            AppId = appId,
            AuthorizedCircles = authorizedCircles ?? new List<Guid>(),
            CircleMemberPermissionGrant = circleMemberGrantRequest ?? new PermissionSetGrantRequest()
        });
    }

    /// <summary>As <see cref="RegisterApp"/>, for a registration that may be refused: the response as it came.</summary>
    public async Task<ApiResponse<RedactedAppRegistration>> TryRegisterApp(
        Guid appId,
        PermissionSetGrantRequest appPermissions,
        List<Guid>? authorizedCircles = null,
        PermissionSetGrantRequest? circleMemberGrantRequest = null,
        OdinSlug appSlug = default,
        List<CreateDriveRequest>? ownDrives = null,
        List<CreateAppCircleRequest>? circles = null)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitOwnerAppRegistration>(client, ss);

        return await svc.RegisterApp(new AppRegistrationRequest
        {
            Name = $"Test_{appId}",
            AppId = appId,

            // Required at registration, so a caller that names none gets one derived from the app id.
            AppSlug = appSlug.HasValue ? appSlug : SlugFor(appId),
            PermissionSet = appPermissions.PermissionSet,
            Drives = appPermissions.Drives?.ToList(),
            AuthorizedCircles = authorizedCircles ?? new List<Guid>(),
            CircleMemberPermissionGrant = circleMemberGrantRequest ?? new PermissionSetGrantRequest(),
            OwnDrives = ownDrives,
            Circles = circles
        });
    }

    /// <summary>
    /// Registers a client for an already-registered app and runs the ECC + AES-CBC exchange to
    /// extract the issued client auth token and shared secret. Mirrors
    /// <c>AppManagementApiClient.RegisterAppClient</c>.
    /// </summary>
    public async Task<(ClientAuthenticationToken token, byte[] sharedSecret)> RegisterAppClient(Guid appId)
    {
        var (client, ss) = _owner.NewAdminHttpClient();
        var svc = RefitCreator.RestServiceFor<IRefitOwnerAppRegistration>(client, ss);

        var clientPrivateKey = new SensitiveByteArray(Guid.NewGuid().ToByteArray());
        var clientKeyPair = new EccFullKeyData(clientPrivateKey, EccKeySize.P384, 1);

        var regResponse = await svc.RegisterAppOnClientUsingEcc(new AppClientRegistrationRequest
        {
            AppId = appId,
            JwkBase64UrlPublicKey = clientKeyPair.PublicKeyJwkBase64Url(),
            ClientFriendlyName = "test in-process app client"
        });
        EnsureSuccess(regResponse, nameof(RegisterAppClient) + ".RegisterAppOnClientUsingEcc");
        if (regResponse.Content == null)
        {
            throw new InvalidOperationException(
                $"{nameof(RegisterAppClient)}.RegisterAppOnClientUsingEcc returned 2xx but empty content");
        }

        var reply = regResponse.Content;
        var remotePublicKey = EccPublicKeyData.FromJwkBase64UrlPublicKey(reply.ExchangePublicKeyJwkBase64Url);
        var remoteSalt = Convert.FromBase64String(reply.ExchangeSalt64);

        var exchangeSecret = clientKeyPair.GetEcdhSharedSecret(clientPrivateKey, remotePublicKey, remoteSalt);
        var exchangeSecretDigest = SHA256.Create().ComputeHash(exchangeSecret.GetKey()).ToBase64();

        var tokenResp = await svc.ExchangeDigestForToken(new YouAuthTokenRequest { SecretDigest = exchangeSecretDigest });
        EnsureSuccess(tokenResp, nameof(RegisterAppClient) + ".ExchangeDigestForToken");
        if (tokenResp.Content == null)
        {
            throw new InvalidOperationException(
                $"{nameof(RegisterAppClient)}.ExchangeDigestForToken returned 2xx but empty content");
        }

        return YouAuthFlow.OpenAppToken(tokenResp.Content, exchangeSecret);
    }
}
