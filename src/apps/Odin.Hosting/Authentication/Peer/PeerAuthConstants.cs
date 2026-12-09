namespace Odin.Hosting.Authentication.Peer
{
    /// <summary />
    public static class PeerAuthConstants
    {
        /// <summary>
        /// Scheme for authenticating external Digital Identity hosts when using Transit. 
        /// </summary>
        public const string TransitCapiAuthScheme = Odin.Services.Base.PeerAuthContexts.TransitCapi;
        
        /// <summary>
        /// Requests from identities for Connection Requests, Follower subscriptions, etc.  Anything that requires anonymous access to establish
        /// </summary>
        public const string PublicTransitAuthScheme = Odin.Services.Base.PeerAuthContexts.PublicTransit;
        
        /// <summary>
        /// Scheme for allowing identities I follow to send me data
        /// </summary>
        public const string FeedAuthScheme = Odin.Services.Base.PeerAuthContexts.Feed;

        /// <summary>
        /// Scheme for allowing my followers to send reactions to my content
        /// </summary>
        public const string FollowerCertificateAuthScheme = Odin.Services.Base.PeerAuthContexts.FollowerCertificate;
        
        public const string AutomatedIdentityAuthScheme = Odin.Services.Base.PeerAuthContexts.AutomatedIdentity;

    }
}