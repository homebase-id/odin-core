using System;
using Odin.Core.Exceptions;
using Odin.Services.Base;
using Odin.Services.Apps.Platform;

namespace Odin.Services.Apps;

#nullable enable

/// <summary>
/// The owner acting through an app, and what of the identity's it may manage with no master key: only what that app owns
/// (circles, drives).  Owning a resource is the whole of an app's authority over it; no permission key is involved.
/// </summary>
public static class CallingApp
{
    /// <summary>The calling app's id; refused with <paramref name="refusal"/> when the caller is the owner but not an app.</summary>
    public static Guid Id(IOdinContext odinContext, string refusal)
    {
        odinContext.Caller.AssertCallerIsOwner();
        return odinContext.Caller.OdinClientContext?.AppId?.Value ?? throw new OdinSecurityException(refusal);
    }

    /// <summary>
    /// Whether a resource owned by <paramref name="resourceAppId"/> is <paramref name="callerAppId"/>'s.  A resource the
    /// owner owns is never an app's.  That is not implied by the id comparison: owner-owned resources are tagged
    /// SystemAppId, and System is a registered app a client token can be minted for, so its token would match every
    /// owner-owned one.
    /// </summary>
    public static bool Owns(Guid? resourceAppId, Guid callerAppId) =>
        !OwnerConsoleApp.IsOwnerConsole(resourceAppId) && resourceAppId == callerAppId;
}
