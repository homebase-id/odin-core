using System.Collections.Generic;
using System.Threading.Tasks;
using Odin.Services.Base;

namespace Odin.Services.Authentication.YouAuth;

#nullable enable

// ReSharper disable InconsistentNaming
public enum ClientType
{
    unknown,
    app,
    domain
}
// ReSharper restore InconsistentNaming

public interface IYouAuthUnifiedService
{
    Task<bool> AppNeedsRegistration(string clientIdOrDomain, string permissionRequest, IOdinContext odinContext);

    Task<bool> NeedConsent(
        string tenant,
        ClientType clientType,
        string clientIdOrDomain,
        string permissionRequest,
        string redirectUri,
        string jwkbase64UrlPublicKey,
        bool wantsZkAppKey,
        IReadOnlyList<string> alsoApps,
        IOdinContext odinContext);

    /// <summary>
    /// Keeps, for the sign-in it belongs to, the app's zero-knowledge key the owner's browser sealed at consent to the
    /// sign-in's public key (docs/zero-knowledge-drive-api-plan.md, step 3).  The server can't open it; it checks that
    /// <paramref name="lockedZkAppKey"/>, the copy the browser opened, is still the app's key.
    /// </summary>
    Task StoreSealedZkAppKeyAsync(string clientId, string jwkbase64UrlPublicKey, string sealedZkAppKey64, string lockedZkAppKey,
        IOdinContext odinContext);

    /// <summary>
    /// Refuses <see cref="YouAuthDefaults.AlsoApps"/> naming the app signing in, or one app twice, by id and by slug alike;
    /// an app that isn't registered is left for the token step to answer.
    /// </summary>
    Task AssertAlsoAppsAreOtherAppsAsync(string clientId, IReadOnlyList<string> alsoApps, IOdinContext odinContext);

    /// <summary>
    /// Records the owner's consent; for the sign-in it was given to, named by its public key, it also lets that sign-in's
    /// next authorize through once, and no other sign-in of the same client.
    /// </summary>
    Task StoreConsentAsync(string clientIdOrDomain, ClientType clientType, string jwkbase64UrlPublicKey,
        IReadOnlyList<string> alsoApps, ConsentRequirements consentRequirements, IOdinContext odinContext);

    Task<(string exchangePublicKey, string exchangeSalt)> CreateClientAccessTokenAsync(
        ClientType clientType,
        string clientId,
        string clientInfo,
        string permissionRequest,
        string jwkbase64UrlPublicKey,
        YouAuthCipher cipher,
        IOdinContext odinContext,
        bool wantsZkAppKey = false,
        IReadOnlyList<string>? alsoApps = null);

    Task<EncryptedTokenExchange?> ExchangeDigestForEncryptedToken(string exchangeSharedSecretDigest);
}

public sealed class EncryptedTokenExchange
{
    public byte[] SharedSecretCipher { get; set; }
    public byte[] SharedSecretIv { get; set; }
    public byte[] ClientAuthTokenCipher { get; set; }
    public byte[] ClientAuthTokenIv { get; set; }

    /// <summary>What sealed the two ciphers; an entry written before the field existed reads back as CBC.</summary>
    public YouAuthCipher Cipher { get; set; }

    /// <summary>
    /// The app's zero-knowledge key, sealed by the owner's browser to the sign-in's public key (<c>ZkSeal</c>, base64);
    /// null unless the app asked for it (docs/zero-knowledge-drive-api-plan.md, 3.5).
    /// </summary>
    public string? ZkAppKey { get; set; }

    /// <summary>One entry per app of <see cref="YouAuthDefaults.AlsoApps"/>, in the order asked; null when none was.</summary>
    public List<EncryptedAppTokenExchange>? AlsoApps { get; set; }

    public EncryptedTokenExchange(
        byte[] sharedSecretCipher,
        byte[] sharedSecretIv,
        byte[] clientAuthTokenCipher,
        byte[] clientAuthTokenIv,
        YouAuthCipher cipher)
    {
        SharedSecretCipher = sharedSecretCipher;
        SharedSecretIv = sharedSecretIv;
        ClientAuthTokenCipher = clientAuthTokenCipher;
        ClientAuthTokenIv = clientAuthTokenIv;
        Cipher = cipher;
    }
}

/// <summary>
/// An app's token in a sign-in of several apps (<see cref="YouAuthDefaults.AlsoApps"/>): sealed as the primary app's, with the
/// same exchange secret and cipher, each with its own IVs; or, without one, the reason as one of the <c>Error...</c> codes.
/// </summary>
public sealed class EncryptedAppTokenExchange
{
    /// <summary>The app as the request named it: its id or its slug.</summary>
    public string ClientId { get; set; } = "";

    public byte[]? SharedSecretCipher { get; set; }
    public byte[]? SharedSecretIv { get; set; }
    public byte[]? ClientAuthTokenCipher { get; set; }
    public byte[]? ClientAuthTokenIv { get; set; }

    /// <summary>As <see cref="EncryptedTokenExchange.ZkAppKey"/>, for this app.</summary>
    public string? ZkAppKey { get; set; }

    /// <summary>Why this app got no token: <see cref="YouAuthDefaults.ErrorAppNotRegistered"/>, <see cref="YouAuthDefaults.ErrorAppRevoked"/>,
    /// <see cref="YouAuthDefaults.ErrorZkAppKeyMissing"/> or <see cref="YouAuthDefaults.ErrorServerError"/>; null when it got one.</summary>
    public string? Error { get; set; }
}
