using System;
using System.Threading.Tasks;
using Bitcoin.BIP39;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Odin.Core.Cryptography.Data;
using Odin.Core.Cryptography.Login;
using Odin.Core.Exceptions;
using Odin.Core.Fluff;
using Odin.Services.AppNotifications.Push;
using Odin.Services.Authentication.Owner;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;
using Odin.Services.EncryptionKeyService;
using Odin.Hosting.Authentication.YouAuth;
using Odin.Hosting.Controllers.Base;
using Odin.Hosting.UnifiedV2.Authentication;
using Odin.Services.Security;
using Odin.Services.Security.ZeroKnowledge;

namespace Odin.Hosting.Controllers.OwnerToken.Auth
{
    [ApiController]
    [Route(OwnerApiPathConstants.AuthV1)]
    [ApiExplorerSettings(GroupName = "owner-v1")]
    public class OwnerAuthenticationController(
        OwnerAuthenticationService authService,
        OwnerSecretService ss,
        PublicPrivateKeyService publicPrivateKeyService,
        ILogger<OwnerAuthenticationController> logger)
        : OdinControllerBase
    {
        // Its answer may carry the owner cookie
        [HttpGet("verifyToken")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> VerifyCookieBasedToken()
        {
            var value = Request.Cookies[OwnerAuthConstants.CookieName];
            if (!ClientAuthenticationToken.TryParse(value ?? "", out var token))
            {
                return new JsonResult(false);
            }

            // Exercise the full owner-auth decrypt chain (cookie half-key -> KEK ->
            // master key) so a stale-KEK cookie cannot pass verifyToken while every
            // other owner endpoint still rejects it.
            var pushDeviceToken = PushNotificationCookieUtil.GetDeviceKey(HttpContext.Request);
            var clientContext = new OdinClientContext
            {
                CorsHostName = null,
                ClientIdOrDomain = null,
                AccessRegistrationId = token.Id,
                DevicePushNotificationKey = pushDeviceToken
            };

            bool isValid;
            try
            {
                isValid = await authService.UpdateOdinContextAsync(token, clientContext, WebOdinContext);
            }
            catch (OdinSecurityException)
            {
                isValid = false;
            }

            if (isValid)
            {
                await authService.ExtendTokenLife(token.Id);
                // The browser's cookie slides too: set at login, it would expire six months on, in use or not
                AuthenticationCookieUtil.SetCookie(Response, OwnerAuthConstants.CookieName, token);
                await AddUpgradeRequiredHeaderAsync();
            }

            return new JsonResult(isValid);
        }

        [HttpPost]
        public async Task<OwnerAuthenticationResult> Authenticate([FromBody] PasswordReply package)
        {
            var pushDeviceToken = PushNotificationCookieUtil.GetDeviceKey(HttpContext.Request);
            var (clientAuthToken, sharedSecret) = await authService.AuthenticateAsync(package, pushDeviceToken.GetValueOrDefault(), WebOdinContext);
            AuthenticationCookieUtil.SetCookie(Response, OwnerAuthConstants.CookieName, clientAuthToken);
            PushNotificationCookieUtil.EnsureDeviceCookie(HttpContext);

            //TODO: need to encrypt shared secret using client public key
            return new OwnerAuthenticationResult() { SharedSecret = sharedSecret.GetKey() };
        }
        
        [HttpGet("logout")]
        public async Task<JsonResult> ExpireCookieBasedToken()
        {
            var value = Request.Cookies[OwnerAuthConstants.CookieName];
            if (ClientAuthenticationToken.TryParse(value, out var result))
            {
                await authService.ExpireTokenAsync(result.Id);
            }

            // Match the options the cookie was set with (see AuthenticationCookieUtil.SetCookie);
            // some browsers refuse to delete a Secure cookie via a non-Secure Set-Cookie.
            Response.Cookies.Delete(OwnerAuthConstants.CookieName, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
            });
            return new JsonResult(true);
        }

        [HttpPost("expire")]
        public async Task<NoResultResponse> Expire(Guid token)
        {
            await authService.ExpireTokenAsync(token);
            return new NoResultResponse(true);
        }

        [HttpGet]
        public async Task<bool> IsValid(Guid token)
        {
            var isValid = await authService.IsValidTokenAsync(token);
            return isValid;
        }

        /// <remarks>
        /// Never cached: each nonce is used once, and a browser that answered two parallel requests with
        /// one response gave two password proofs the same nonce, so the second was refused.
        /// </remarks>
        [HttpGet("nonce")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<NonceData> GenerateAuthenticationNonce()
        {
            var result = await ss.GenerateAuthenticationNonceAsync();
            return result;
        }

        [HttpPost("passwd")]
        public async Task<NoResultResponse> SetNewPassword([FromBody] PasswordReply reply)
        {
            await ss.SetNewPasswordAsync(reply);
            return new NoResultResponse(true);
        }

        [HttpPost("resetpasswdrk")]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordUsingRecoveryKeyRequest reply)
        {
            try
            {
                await ss.ResetPasswordUsingRecoveryKeyAsync(reply, WebOdinContext);
            }
            catch (BIP39Exception e)
            {
                logger.LogDebug("BIP39 failed: {message}", e.Message);
                return new UnauthorizedResult();
            }

            return new OkResult();
        }

        /// <summary>
        /// Recovery with the phrase (docs/zero-knowledge-recovery-plan.md): the zero-knowledge master key
        /// and the phrase's private key, both locked by the phrase, and the password sealed to the
        /// phrase's public key.  No login, because all of it is useless without the phrase, a random
        /// 128-bit key.  404 until the browser took the phrase over; the page then falls back to
        /// <c>resetpasswdrk</c>.  409 when a reset with today's master key forgot the copies: the
        /// phrase can't recover until the owner types it in again.
        /// </summary>
        [HttpGet("zk-phrase-recovery")]
        public async Task<ActionResult<ZkPhraseRecoveryResponse>> GetPhraseRecovery(
            [FromServices] ZeroKnowledgeRecoveryService zeroKnowledgeRecoveryService)
        {
            var (recovery, needsReentry) = await zeroKnowledgeRecoveryService.GetPhraseRecoveryAsync();
            return recovery != null ? recovery : needsReentry ? Conflict() : NotFound();
        }

        /// <summary>
        /// Recovery with the phrase or with friends when it gave back no password, or one that doesn't
        /// log in: the reset key (from the phrase, or from the friends' secret), encrypted to the host,
        /// sets a new password.  No login; a wrong key is refused (403), a malformed request 400.
        /// </summary>
        [HttpPost("zk-reset")]
        public async Task<IActionResult> ResetPasswordWithResetKey([FromBody] ZkResetRequest request,
            [FromServices] ZeroKnowledgeRecoveryService zeroKnowledgeRecoveryService)
        {
            await zeroKnowledgeRecoveryService.ResetPasswordWithResetKeyAsync(request, WebOdinContext);
            return Ok();
        }

        [HttpPost("ispasswordset")]
        public async Task<bool> IsMasterPasswordSet()
        {
            return await ss.IsMasterPasswordSetAsync();
        }

        [HttpGet("getsalts")]
        public async Task<NonceData> GenerateSalts()
        {
            var salts = await ss.GenerateNewSaltsAsync();
            return salts;
        }

        [HttpGet("publickey_ecc")]
        public async Task<GetEccPublicKeyResponse> GetEccKey(PublicPrivateKeyType keyType)
        {
            var key = await publicPrivateKeyService.GetPublicEccKeyAsync(keyType);
            var result = new GetEccPublicKeyResponse()
            {
                PublicKeyJwkBase64Url = key.PublicKeyJwkBase64Url(),
                CRC32c = key.crc32c,
                Expiration = key.expiration.milliseconds
            };

            return result;
        }
    }
}