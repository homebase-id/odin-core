using System;
using Odin.Core.Exceptions;
using Odin.Services.Apps.Platform;
using Odin.Services.Authorization.Permissions;
using Odin.Services.Base;
using Odin.Services.Drives;

namespace Odin.Services.Security;

#nullable enable

/// <summary>
/// Who the identity's security status answers: the owner console and the Chat app, no other app, and the server's own
/// health check job (docs/security-model.md, section 9).  <c>Caller.IsOwner</c> alone lets every app in.
/// </summary>
public static class SecurityStatusCaller
{
    public static bool IsAllowed(IOdinContext odinContext)
    {
        // The policy asks this after a failed login too, which sets no caller
        if (odinContext.Caller == null)
        {
            return false;
        }

        var appId = AppIdOf(odinContext);
        return odinContext.Caller.IsOwner && (appId == null || appId == ChatApp.AppId);
    }

    public static void Assert(IOdinContext odinContext)
    {
        if (!IsAllowed(odinContext))
        {
            throw new OdinSecurityException("Only the owner console and the Chat app may use the security status");
        }
    }

    /// <summary>
    /// For the Chat app, which has no grant on the Shard Recovery drive: a copy of its context with
    /// <paramref name="permission"/> there, and ReadConnections, which checking the friends needs, for this call
    /// only.  Any other allowed caller has its own access already.
    /// </summary>
    public static IOdinContext WithRecoveryDrive(IOdinContext odinContext, DrivePermission permission)
    {
        Assert(odinContext);
        return AppIdOf(odinContext) == null
            ? odinContext
            : OdinContextUpgrades.UsePermissions(
                OdinContextUpgrades.UpgradeToByPassAclCheck(RecoveryApp.ShardRecoveryDrive, permission, odinContext),
                PermissionKeys.ReadConnections);
    }

    public static bool IsApp(IOdinContext odinContext) => AppIdOf(odinContext) != null;

    private static Guid? AppIdOf(IOdinContext odinContext) => odinContext.Caller.OdinClientContext?.AppId?.Value;
}
