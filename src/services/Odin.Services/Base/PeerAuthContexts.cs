using System;

namespace Odin.Services.Base;

/// <summary>
/// The <see cref="IOdinContext.AuthContext"/> of another identity's server calling this one; Hosting's authentication
/// schemes of the same name (<c>PeerAuthConstants</c>) are these
/// </summary>
public static class PeerAuthContexts
{
    /// <summary>Another identity's server over Transit</summary>
    public const string TransitCapi = "TransitCapiAuthScheme";

    /// <summary>Another identity's server authenticated by Hosting's automated-identity scheme</summary>
    public const string AutomatedIdentity = "AutomatedIdentityAuthScheme";

    /// <summary>
    /// Whether <paramref name="odinContext"/>'s caller is another identity's server on Transit CAPI or the automated-identity
    /// scheme, the peer callers of the drive read and write endpoints; not the feed, follower or public-transit schemes
    /// </summary>
    public static bool IsPeerServer(IOdinContext odinContext) =>
        string.Equals(odinContext.AuthContext, TransitCapi, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(odinContext.AuthContext, AutomatedIdentity, StringComparison.OrdinalIgnoreCase);
}
