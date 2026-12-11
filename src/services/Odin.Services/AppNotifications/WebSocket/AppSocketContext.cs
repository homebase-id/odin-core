using System.Threading.Tasks;
using Odin.Core.Exceptions;
using Odin.Services.Authorization.Apps;
using Odin.Services.Authorization.ExchangeGrants;
using Odin.Services.Base;

namespace Odin.Services.AppNotifications.WebSocket;

#nullable enable

/// <summary>An app token's context on a socket: the bearer route's, and each app a socket adds (<see cref="SocketCommandType.AddAppTokens"/>)</summary>
public static class AppSocketContext
{
    /// <summary>
    /// The context of <paramref name="token"/>, an app's (OdinSecurityException for any other kind, or a refused one),
    /// with <paramref name="authContext"/> and <paramref name="apiVersion"/> set on it; null when none resolves.
    /// </summary>
    public static async Task<IOdinContext?> ResolveAsync(IAppRegistrationService appRegistrationService,
        ClientAuthenticationToken token, IOdinContext odinContext, string? authContext, int apiVersion)
    {
        AssertAppToken(token);

        // GetAppPermissionContextAsync returns a token-keyed CACHED IOdinContext that is shared across requests. Calling
        // SetAuthContext on it mutates that shared instance: the first WS upgrade for a token sets AuthContext, and every
        // subsequent upgrade for the same token then throws OdinSecurityException("Cannot reset auth context") -> 401
        // until the cache entry expires. That is the intermittent reconnect-401 flap. Clone first so the per-connection
        // auth context never touches the cached entry.
        return Prepared((await appRegistrationService.GetAppPermissionContextAsync(token, odinContext))?.Clone(), authContext,
            apiVersion);
    }

    /// <summary>As <see cref="ResolveAsync"/>, built from the stored grants (<see cref="IAppRegistrationService.BuildAppPermissionContextAsync"/>)</summary>
    public static async Task<IOdinContext?> RebuildAsync(IAppRegistrationService appRegistrationService,
        ClientAuthenticationToken token, IOdinContext odinContext, string? authContext, int apiVersion)
    {
        AssertAppToken(token);
        return Prepared(await appRegistrationService.BuildAppPermissionContextAsync(token, odinContext), authContext, apiVersion);
    }

    private static void AssertAppToken(ClientAuthenticationToken token)
    {
        if (token.ClientTokenType != ClientTokenType.App)
        {
            throw new OdinSecurityException("Invalid Client Token Type");
        }
    }

    private static IOdinContext? Prepared(IOdinContext? resolved, string? authContext, int apiVersion)
    {
        if (authContext != null)
        {
            resolved?.SetAuthContext(authContext);
        }

        // A V2 socket's events answer what a V2 request does (DriveFileUtility.AnswersVersionUpdated)
        resolved?.SetApiVersion(apiVersion);
        return resolved;
    }
}
