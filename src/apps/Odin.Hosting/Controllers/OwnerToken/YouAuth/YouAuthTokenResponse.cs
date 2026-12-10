using System;
using System.Collections.Generic;
using System.Linq;
using Odin.Services.Authentication.YouAuth;

namespace Odin.Hosting.Controllers.OwnerToken.YouAuth;

#nullable enable

public class YouAuthTokenResponse
{
    public string? Base64SharedSecretCipher { get; set; }
    public string? Base64SharedSecretIv { get; set; }

    public string? Base64ClientAuthTokenCipher { get; set; }
    public string? Base64ClientAuthTokenIv { get; set; }

    /// <summary>
    /// Which cipher sealed the two fields above: <c>aes-cbc</c> or <c>aes-gcm</c>. Nullable because
    /// this DTO also reads a peer's response, and a peer that predates the field sends none (CBC).
    /// </summary>
    public string? Cipher { get; set; }

    /// <summary>
    /// The app's zero-knowledge key, sealed by the owner's browser to the sign-in's public key (<c>ZkSeal</c> version 1,
    /// base64); only when the app asked for it with <c>zk_app_key=1</c> (docs/zero-knowledge-drive-api-plan.md, 3.5).
    /// </summary>
    public string? ZkAppKey { get; set; }

    /// <summary>
    /// One entry per app of <see cref="YouAuthDefaults.AlsoApps"/>, in the order asked: its token, sealed with the same
    /// exchange secret and <see cref="Cipher"/> as the fields above, or the reason it has none.  Null when none was asked.
    /// </summary>
    public List<YouAuthAppTokenResponse>? Apps { get; set; }

    /// <summary>YouAuth [140]: what the identity cached at [070], base64, with the cipher that sealed it.</summary>
    public static YouAuthTokenResponse From(EncryptedTokenExchange exchange) => new()
    {
        Base64SharedSecretCipher = Convert.ToBase64String(exchange.SharedSecretCipher),
        Base64SharedSecretIv = Convert.ToBase64String(exchange.SharedSecretIv),
        Base64ClientAuthTokenCipher = Convert.ToBase64String(exchange.ClientAuthTokenCipher),
        Base64ClientAuthTokenIv = Convert.ToBase64String(exchange.ClientAuthTokenIv),
        Cipher = exchange.Cipher.WireName(),
        ZkAppKey = exchange.ZkAppKey,
        Apps = exchange.AlsoApps?.Select(YouAuthAppTokenResponse.From).ToList(),
    };
}

/// <summary>An app's entry in <see cref="YouAuthTokenResponse.Apps"/>.</summary>
public class YouAuthAppTokenResponse
{
    /// <summary>The app as the request named it in <see cref="YouAuthDefaults.AlsoApps"/>: its id or its slug.</summary>
    public string ClientId { get; set; } = "";

    public string? Base64SharedSecretCipher { get; set; }
    public string? Base64SharedSecretIv { get; set; }
    public string? Base64ClientAuthTokenCipher { get; set; }
    public string? Base64ClientAuthTokenIv { get; set; }

    /// <summary>As <see cref="YouAuthTokenResponse.ZkAppKey"/>, for this app.</summary>
    public string? ZkAppKey { get; set; }

    /// <summary>
    /// Why the app has no token: <see cref="YouAuthDefaults.ErrorAppNotRegistered"/>, <see cref="YouAuthDefaults.ErrorAppRevoked"/>
    /// or <see cref="YouAuthDefaults.ErrorZkAppKeyMissing"/>; null when it has one.
    /// </summary>
    public string? Error { get; set; }

    public static YouAuthAppTokenResponse From(EncryptedAppTokenExchange app) => new()
    {
        ClientId = app.ClientId,
        Base64SharedSecretCipher = ToBase64(app.SharedSecretCipher),
        Base64SharedSecretIv = ToBase64(app.SharedSecretIv),
        Base64ClientAuthTokenCipher = ToBase64(app.ClientAuthTokenCipher),
        Base64ClientAuthTokenIv = ToBase64(app.ClientAuthTokenIv),
        ZkAppKey = app.ZkAppKey,
        Error = app.Error,
    };

    private static string? ToBase64(byte[]? bytes) => bytes == null ? null : Convert.ToBase64String(bytes);
}