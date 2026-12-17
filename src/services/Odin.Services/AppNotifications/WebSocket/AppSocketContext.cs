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
        return Prepared(await AppTokenContext.ResolveAsync(appRegistrationService, token, odinContext, apiVersion), authContext,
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
