using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;

namespace Odin.Services.Authorization.Apps;

#nullable enable

/// <summary>An app token's own context, for a caller who presents it besides their own: a socket's, or a copy's source</summary>
public static class AppTokenContext
{
    /// <summary>
    /// The context of <paramref name="token"/>, an app's (OdinSecurityException for any other kind, or a refused one), a
    /// copy of its own, with <paramref name="apiVersion"/> set on it; null when none resolves.
    /// </summary>
    public static async Task<IOdinContext?> ResolveAsync(IAppRegistrationService appRegistrationService,
        ClientAuthenticationToken token, IOdinContext odinContext, int apiVersion)
    {
        if (token.ClientTokenType != ClientTokenType.App)
        {
            throw new OdinSecurityException("Invalid Client Token Type");
        }

        // GetAppPermissionContextAsync returns a token-keyed CACHED IOdinContext that is shared across requests. Calling
        // SetAuthContext on it mutates that shared instance: the first WS upgrade for a token sets AuthContext, and every
        // subsequent upgrade for the same token then throws OdinSecurityException("Cannot reset auth context") -> 401
        // until the cache entry expires. That is the intermittent reconnect-401 flap. Clone first so the per-connection
        // auth context, or the api version, never touches the cached entry.
        var resolved = (await appRegistrationService.GetAppPermissionContextAsync(token, odinContext))?.Clone();
        resolved?.SetApiVersion(apiVersion);
        return resolved;
    }
}
