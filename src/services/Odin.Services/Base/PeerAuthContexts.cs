using System;

namespace Odin.Services.Base;

/// <summary>
/// The <see cref="IOdinContext.AuthContext"/>s through which another identity reaches this one: its server on each peer
/// scheme (Hosting's authentication schemes of the same name, <c>PeerAuthConstants</c>, are these), and its app on a peer
/// app subscription, a socket or a V2 direct read
/// </summary>
public static class PeerAuthContexts
{
    /// <summary>Another identity's server over Transit</summary>
    public const string TransitCapi = "TransitCapiAuthScheme";

    /// <summary>Another identity's server authenticated by Hosting's automated-identity scheme</summary>
    public const string AutomatedIdentity = "AutomatedIdentityAuthScheme";

    /// <summary>Another identity's server with no token of ours, or whose token failed: an unconnected follower, say</summary>
    public const string PublicTransit = "PublicTransitCertificate";

    /// <summary>An identity this one follows, sending its feed</summary>
    public const string Feed = "FeedAuthScheme";

    /// <summary>A follower of this identity, sending reactions to its content</summary>
    public const string FollowerCertificate = "FollowerCertificateAuthScheme";

    /// <summary>Another identity's app subscribed to this identity's peer app notifications</summary>
    public const string PeerAppSubscriber = "websocket-peer-app-subscriber-token";

    /// <summary>
    /// Whether <paramref name="odinContext"/>'s caller is another identity's server on Transit CAPI or the automated-identity
    /// scheme, the peer callers of the drive read and write endpoints; not the feed, follower or public-transit schemes
    /// (<see cref="IsAnotherIdentity"/>).  A link preview's anonymous read is on Transit CAPI too
    /// (OdinContextMiddleware.LoadLinkPreviewContextAsync), so this is true for it
    /// </summary>
    public static bool IsPeerServer(IOdinContext odinContext) =>
        string.Equals(odinContext.AuthContext, TransitCapi, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(odinContext.AuthContext, AutomatedIdentity, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="odinContext"/>'s caller is another identity, its server on any peer scheme or its app on a
    /// peer app subscription: who never gets this identity's LocalAppMetadata (#2187)
    /// </summary>
    public static bool IsAnotherIdentity(IOdinContext odinContext) =>
        IsPeerServer(odinContext) ||
        string.Equals(odinContext.AuthContext, PublicTransit, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(odinContext.AuthContext, Feed, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(odinContext.AuthContext, FollowerCertificate, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(odinContext.AuthContext, PeerAppSubscriber, StringComparison.OrdinalIgnoreCase);
}
