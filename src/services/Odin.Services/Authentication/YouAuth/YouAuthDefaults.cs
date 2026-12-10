
namespace Odin.Services.Authentication.YouAuth
{
    public static class YouAuthDefaults
    {
        public const string XTokenCookieName = "XT32";
        
        public const string PublicKey = "public_key";
        public const string Salt = "salt";
        public const string State = "state";
        public const string Identity = "identity";

        /// <summary>
        /// Optional on the authorize request: which cipher seals the token response. Absent means
        /// <see cref="CipherAesCbc"/>, what every client got before the parameter existed. Echoed
        /// in every token response so a client can refuse a downgrade.
        /// </summary>
        public const string Cipher = "cipher";
        public const string CipherAesCbc = "aes-cbc";
        public const string CipherAesGcm = "aes-gcm";

        /// <summary>
        /// An app asks for its zero-knowledge key with <c>zk_app_key=1</c>; the token response then carries it, sealed
        /// to the sign-in's public key (docs/zero-knowledge-drive-api-plan.md, 3.5).
        /// </summary>
        public const string ZkAppKey = "zk_app_key";

        /// <summary>
        /// Optional on an app's authorize request: other registered apps the same device signs in as at the same time,
        /// comma-separated, each by its id or slug. The owner consents to all of them on one page, and the token response
        /// carries one entry per app: its token and, with <see cref="ZkAppKey"/>, its key; or one of the
        /// <c>Error...</c> codes below for why it has none. The app signing in never fails because of another one.
        /// </summary>
        public const string AlsoApps = "also_apps";

        public const int MaxAlsoApps = 10;

        /// <summary>
        /// Where a relying party publishes what it calls itself and which paths are its callbacks.
        /// See docs/youauth-client-metadata-plan.md.
        /// </summary>
        public const string ClientMetadataPath = "/.well-known/youauth-client.json";

        /// <summary>
        /// Query parameter carrying a failure back to the relying party's redirect URI; the codes
        /// below are its values. The reference client reads it.
        /// </summary>
        public const string Error = "error";
        public const string ErrorDescription = "error_description";

        public const string ErrorInvalidRequest = "invalid-request";
        public const string ErrorAppRevoked = "app-revoked";
        public const string ErrorAccessDenied = "access-denied";
        public const string ErrorServerError = "server-error";

        /// <summary>An app of <see cref="AlsoApps"/> that isn't registered (or was uninstalled, which deletes its registration).</summary>
        public const string ErrorAppNotRegistered = "app-not-registered";

        /// <summary>An app of <see cref="AlsoApps"/> whose zero-knowledge key the owner's browser didn't give at consent.</summary>
        public const string ErrorZkAppKeyMissing = "zk-app-key-missing";

        /// <summary>
        /// Never sent by this server: the owner app's consent and app-registration pages send it
        /// when the owner declines. Recorded here so the vocabulary is in one place.
        /// </summary>
        public const string ErrorCancelledByUser = "cancelled-by-user";
    }
}