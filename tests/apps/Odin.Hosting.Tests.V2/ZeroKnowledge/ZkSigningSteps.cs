#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Odin.Core;
using Odin.Core.Cryptography.Crypto;
using Odin.Hosting.Tests.V2.Api;
using Odin.Hosting.UnifiedV2;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Security.ZeroKnowledge;
using Refit;

namespace Odin.Hosting.Tests.V2.ZeroKnowledge;

/// <summary>
/// What the owner console's browser does with the identity's signing key (docs/owner-keys.md, "The signing key"), on
/// the V2 routes: it makes the pair, stores it, and locks a copy of the private half for an app that may sign.
/// </summary>
internal static class ZkSigningSteps
{
    public const string PublicSigningKeyRoute = UnifiedApiRouteConstants.PublicKeys + "/signing";

    public static IZkSigningOwnerClient Client(OwnerSession owner) => owner.RefitFor<IZkSigningOwnerClient>();

    /// <summary>A signing key pair as the browser makes it, and the request that stores it.</summary>
    public sealed record SigningKey(byte[] PrivateKeyPkcs8, string PublicKeyJwk, ZkSigningKeyRequest Request);

    /// <summary>A new P-384 signing pair: the public half a JWK, the private half PKCS8 locked with the zero-knowledge master key.</summary>
    public static SigningKey MakeSigningKey(byte[] zkMasterKey)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var q = ecdsa.ExportParameters(false).Q;
        var jwk = JsonSerializer.Serialize(new
        {
            kty = "EC", crv = "P-384", x = Base64UrlEncoder.Encode(q.X!), y = Base64UrlEncoder.Encode(q.Y!)
        });
        var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        return new SigningKey(pkcs8, jwk, new ZkSigningKeyRequest
        {
            SigningPublicKeyJwk = jwk,
            ZkMasterKeyEncryptedSigningPrivateKey = ZkBrowser.Lock(pkcs8, zkMasterKey)
        });
    }

    /// <summary>The browser's first keys, saved on V2; returns the zero-knowledge master key.</summary>
    public static async Task<byte[]> CreateKeysAsync(OwnerSession owner, string password)
    {
        var keys = ZkBrowser.MakeKeys(password);
        var response = await Client(owner).CreateKeys(keys.Request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return keys.MasterKey;
    }

    public static async Task<SigningKey> StoreSigningKeyAsync(OwnerSession owner, byte[] zkMasterKey)
    {
        var key = MakeSigningKey(zkMasterKey);
        var response = await Client(owner).SaveSigningKey(key.Request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return key;
    }

    public static async Task<ZkStatusResponse> GetStatusAsync(OwnerSession owner)
    {
        var response = await Client(owner).GetStatus();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!;
    }

    public static async Task<ZkAppKeysResponse> GetAppKeysAsync(OwnerSession owner, Guid appId)
    {
        var response = await Client(owner).GetAppKeys();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!.Single(a => a.AppId == appId);
    }

    /// <summary>An app with one device, holding <paramref name="permissionKeys"/> and no drive.</summary>
    public static Task<AppSession> NewAppAsync(OwnerSession owner, params int[] permissionKeys) =>
        AppSession.SetupAsync(owner, new PermissionSetGrantRequest
        {
            Drives = [],
            PermissionSet = new PermissionSet(permissionKeys.ToList())
        });

    /// <summary>An app that may sign documents.</summary>
    public static Task<AppSession> NewSigningAppAsync(OwnerSession owner) => NewAppAsync(owner, PermissionKeys.SignDocuments);

    /// <summary>The browser makes the app's zero-knowledge key and saves it locked; returns the key, as the app's devices hold it.</summary>
    public static async Task<byte[]> GiveAppItsKeyAsync(OwnerSession owner, Guid appId, byte[] zkMasterKey)
    {
        var appKey = ByteArrayUtil.GetRndByteArray(16);
        var response = await Client(owner).SaveAppKeys(new ZkAppKeysRequest
        {
            AppId = appId,
            ZkMasterKeyEncryptedAppKey = ZkBrowser.Lock(appKey, zkMasterKey)
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return appKey;
    }

    /// <summary>
    /// What the browser sends to give an app its copy: the signing private key, opened with the zero-knowledge master
    /// key from the status, locked with the app's key.
    /// </summary>
    public static async Task<ApiResponse<HttpContent>> TryGiveCopyAsync(OwnerSession owner, Guid appId, byte[] appKey, byte[] zkMasterKey)
    {
        var status = await GetStatusAsync(owner);
        var privateKey = ZkBrowser.Open(status.ZkMasterKeyEncryptedSigningPrivateKey, zkMasterKey);
        return await Client(owner).SaveAppKeys(new ZkAppKeysRequest
        {
            AppId = appId,
            ZkAppKeyEncryptedSigningPrivateKey = ZkBrowser.Lock(privateKey, appKey)
        });
    }

    public static async Task GiveCopyAsync(OwnerSession owner, Guid appId, byte[] appKey, byte[] zkMasterKey)
    {
        var response = await TryGiveCopyAsync(owner, appId, appKey, zkMasterKey);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
    }

    /// <summary>
    /// An app that may sign, with its key and its copy of the signing key, as it is after the owner granted the
    /// permission in the console.  Returns its device and the app key the device holds.
    /// </summary>
    public static async Task<(AppSession App, byte[] AppKey)> NewSigningAppWithCopyAsync(OwnerSession owner, byte[] zkMasterKey)
    {
        var app = await NewSigningAppAsync(owner);
        var appKey = await GiveAppItsKeyAsync(owner, app.AppId, zkMasterKey);
        await GiveCopyAsync(owner, app.AppId, appKey, zkMasterKey);
        return (app, appKey);
    }

    /// <summary>The app's copy of the signing key, as its device reads it with its permissions; null for none.</summary>
    public static async Task<string?> ReadCopyAsync(AppSession app)
    {
        var response = await app.Auth.GetSecurityContext();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
        return response.Content!.PermissionContext.ZkAppKeyEncryptedSigningPrivateKey;
    }

    /// <summary>Takes <paramref name="permissionKeys"/> as the app's whole permission set, as the console's permission page does.</summary>
    public static async Task SetPermissionsAsync(OwnerSession owner, Guid appId, params int[] permissionKeys)
    {
        var response = await Client(owner).UpdateAppPermissions(new UpdateAppPermissionsRequest
        {
            AppId = appId,
            PermissionSet = new PermissionSet(permissionKeys.ToList()),
            Drives = new List<DriveGrantRequest>()
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), response.Error?.Content);
    }
}

/// <summary>The owner console's V2 routes for the signing key and the apps' copies of it.</summary>
public interface IZkSigningOwnerClient
{
    [Get(UnifiedApiRouteConstants.SecurityZk)]
    Task<ApiResponse<ZkStatusResponse>> GetStatus();

    [Post(UnifiedApiRouteConstants.SecurityZk + "/keys")]
    Task<ApiResponse<HttpContent>> CreateKeys([Body] ZkKeysRequest request);

    [Post(UnifiedApiRouteConstants.SecurityZk + "/signing-key")]
    Task<ApiResponse<HttpContent>> SaveSigningKey([Body] ZkSigningKeyRequest request);

    [Get(UnifiedApiRouteConstants.SecurityZk + "/app-keys")]
    Task<ApiResponse<List<ZkAppKeysResponse>>> GetAppKeys();

    [Post(UnifiedApiRouteConstants.SecurityZk + "/app-keys")]
    Task<ApiResponse<HttpContent>> SaveAppKeys([Body] ZkAppKeysRequest request);

    [Post(UnifiedApiRouteConstants.SecurityZk + "/convert-drive")]
    Task<ApiResponse<HttpContent>> ConvertDrive([Body] ZkConvertDriveKeepingKeyRequest request);

    [Post(UnifiedApiRouteConstants.AppManagement + "/register/update-app-permissions")]
    Task<ApiResponse<HttpContent>> UpdateAppPermissions([Body] UpdateAppPermissionsRequest request);

    [Post(UnifiedApiRouteConstants.AppManagement + "/register/update-authorized-circles")]
    Task<ApiResponse<HttpContent>> UpdateAuthorizedCircles([Body] UpdateAuthorizedCirclesRequest request);
}
