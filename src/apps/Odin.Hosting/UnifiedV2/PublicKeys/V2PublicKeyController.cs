using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Odin.Hosting.ApiExceptions.Client;
using Odin.Services.EncryptionKeyService;

namespace Odin.Hosting.UnifiedV2.PublicKeys;

/// <summary>
/// The V2 twin of the V1 <c>public/keys</c> routes the browser asks for, and of its signing key route. Public keys, for
/// anyone.
/// </summary>
/// <remarks>
/// No caller is resolved, as on V1, so this skips the unified policies on purpose. These are asked for by a client
/// holding no shared secret, from a browser that may well hold the owner's cookie: resolving it would encrypt the
/// answer with a secret the client hasn't got, and a stale one would turn even the anonymous policy into a 401.
/// </remarks>
[ApiController]
[Route(UnifiedApiRouteConstants.PublicKeys)]
[AllowAnonymous]
[NoSharedSecretOnRequest]
[NoSharedSecretOnResponse]
[ApiExplorerSettings(GroupName = "v2")]
public class V2PublicKeyController(PublicPrivateKeyService publicKeyService) : ControllerBase
{
    /// <summary>
    /// The identity's signing public key, answered as V1's <c>public/keys/signing</c> answers and also as a JWK, the
    /// form a browser imports: the key the owner's browser made once it has stored one, the one the server made until
    /// then, and a 404 for an identity with neither.
    /// </summary>
    [HttpGet("signing")]
    public async Task<V2SigningPublicKeyResponse> GetSigningKey()
    {
        var key = await publicKeyService.GetSigningPublicKeyAsync();

        if (key == null)
        {
            throw new NotFoundException("Signing ECC public key not found.");
        }

        return new V2SigningPublicKeyResponse
        {
            PublicKey = key.publicKey,
            Crc32 = key.crc32c,
            PublicKeyJwk = key.PublicKeyJwk()
        };
    }

    [HttpGet("offline-ecc")]
    public async Task<string> GetOfflineEccPublicKey()
    {
        var key = await publicKeyService.GetOfflineEccPublicKeyAsync();

        if (key == null)
        {
            throw new NotFoundException("Offline ECC public key not found.");
        }

        var expiration = Math.Min(key.expiration.seconds, 3600);
        Response.Headers.CacheControl = $"public,max-age={expiration}";
        return key.PublicKeyJwkBase64Url();
    }

    [HttpGet("notifications-pk")]
    public async Task<string> GetNotificationsPk()
    {
        return await publicKeyService.GetNotificationsEccPublicKeyAsync();
    }
}
