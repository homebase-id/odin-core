using Odin.Core.Cryptography.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;
using Microsoft.AspNetCore.Mvc;
using Odin.Services.Authentication.YouAuth;
using Odin.Hosting.ApiExceptions.Client;

namespace Odin.Hosting.Controllers.OwnerToken.YouAuth;

#nullable enable

public sealed class YouAuthAuthorizeRequest
{
    public const string RedirectUriName = "redirect_uri";
    [BindProperty(Name = RedirectUriName, SupportsGet = true)]
    public string RedirectUri { get; set; } = "";
    
    public const string ClientIdName = "client_id";
    [BindProperty(Name = ClientIdName, SupportsGet = true)]
    public string ClientId { get; set; } = "";
        
    public const string ClientTypeName = "client_type";
    [BindProperty(Name = ClientTypeName, SupportsGet = true)]
    public ClientType ClientType { get; set; } = ClientType.unknown;
    
    public const string ClientInfoName = "client_info";
    [BindProperty(Name = ClientInfoName, SupportsGet = true)]
    public string ClientInfo { get; set; } = "";

    public const string PermissionRequestName = "permission_request";
    [BindProperty(Name = PermissionRequestName, SupportsGet = true)]
    public string PermissionRequest { get; set; } = "";

    public const string PublicKeyName = "public_key";
    [BindProperty(Name = PublicKeyName, SupportsGet = true)]
    public string PublicKey { get; set; } = "";

    public const string StateName = "state";
    [BindProperty(Name = StateName, SupportsGet = true)]
    public string State { get; set; } = "";

    /// <summary>
    /// Which cipher the client can open the token response with; see <see cref="YouAuthDefaults.Cipher"/>.
    /// Empty when the client sent nothing, and then left out of <see cref="ToQueryString"/> so such a
    /// request comes back from the consent page byte for byte.
    /// </summary>
    [BindProperty(Name = YouAuthDefaults.Cipher, SupportsGet = true)]
    public string Cipher { get; set; } = "";

    /// <summary>
    /// <c>1</c> when an app asks for its zero-knowledge key (<see cref="YouAuthDefaults.ZkAppKey"/>); empty otherwise,
    /// and then left out of <see cref="ToQueryString"/>.
    /// </summary>
    [BindProperty(Name = YouAuthDefaults.ZkAppKey, SupportsGet = true)]
    public string ZkAppKey { get; set; } = "";

    public bool WantsZkAppKey => ZkAppKey == "1";

    /// <summary>
    /// The other apps an app signs in as at the same time (<see cref="YouAuthDefaults.AlsoApps"/>), comma-separated;
    /// empty otherwise, and then left out of <see cref="ToQueryString"/>.
    /// </summary>
    [BindProperty(Name = YouAuthDefaults.AlsoApps, SupportsGet = true)]
    public string AlsoApps { get; set; } = "";

    /// <summary>Each app of <see cref="AlsoApps"/> once, in the order asked.</summary>
    public IReadOnlyList<string> AlsoAppClientIds =>
        (AlsoApps ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    //

    public YouAuthAuthorizeRequest()
    {
        // Empty on purpose. Needed by controller.
    }
    
    //

    private YouAuthAuthorizeRequest(
        string redirectUri,
        ClientType clientType,
        string clientId,
        string publicKey,
        string permissionRequest,
        string clientInfo,
        string state,
        string cipher,
        string zkAppKey,
        string alsoApps)
    {
        RedirectUri = redirectUri;
        ClientType = clientType;
        ClientId = clientId;
        PublicKey = publicKey;
        PermissionRequest = permissionRequest;
        ClientInfo = clientInfo;
        State = state;
        Cipher = cipher;
        ZkAppKey = zkAppKey;
        AlsoApps = alsoApps;
    }
    
    //
    
    public string ToQueryString()
    {
        var qs = HttpUtility.ParseQueryString(string.Empty);
        
        qs[ClientIdName] = ClientId;
        qs[ClientTypeName] = ClientType.ToString();
        qs[ClientInfoName] = ClientInfo;
        qs[RedirectUriName] = RedirectUri;
        qs[PermissionRequestName] = PermissionRequest;
        qs[PublicKeyName] = PublicKey;
        qs[StateName] = State;
        if (!string.IsNullOrEmpty(Cipher))
        {
            qs[YouAuthDefaults.Cipher] = Cipher;
        }
        if (!string.IsNullOrEmpty(ZkAppKey))
        {
            qs[YouAuthDefaults.ZkAppKey] = ZkAppKey;
        }
        if (!string.IsNullOrEmpty(AlsoApps))
        {
            qs[YouAuthDefaults.AlsoApps] = AlsoApps;
        }

        return qs.ToString() ?? string.Empty;
    }
    
    //
    
    public static YouAuthAuthorizeRequest FromQueryString(string queryString)
    {
        var qs = HttpUtility.ParseQueryString(queryString);

        if (!Enum.TryParse(qs[ClientTypeName], out ClientType clientType))
        {
            clientType = ClientType.unknown;
        }
        
        return new YouAuthAuthorizeRequest(
            clientType: clientType,
            clientId: qs[ClientIdName] ?? string.Empty, 
            clientInfo: qs[ClientInfoName] ?? string.Empty,
            permissionRequest: qs[PermissionRequestName] ?? string.Empty,
            publicKey: qs[PublicKeyName] ?? string.Empty,
            redirectUri: qs[RedirectUriName] ?? string.Empty,
            state: qs[StateName] ?? string.Empty,
            cipher: qs[YouAuthDefaults.Cipher] ?? string.Empty,
            zkAppKey: qs[YouAuthDefaults.ZkAppKey] ?? string.Empty,
            alsoApps: qs[YouAuthDefaults.AlsoApps] ?? string.Empty);
    }

    //
    
    /// <summary>
    /// The checks that decide whether the redirect URI may be trusted. Fails with a 400: the redirect
    /// target is not yet trusted (see <c>YouAuthUnifiedController.Authorize</c>).
    /// </summary>
    public void ValidateRedirectTarget(string redirectUriHost)
    {
        if (ClientType != ClientType.app && ClientType != ClientType.domain)
        {
            throw new BadRequestException($"Bad or missing {ClientTypeName}: {ClientType}");
        }
        if (string.IsNullOrWhiteSpace(ClientId))
        {
            throw new BadRequestException($"Bad or missing {ClientIdName}");
        }
        if (string.IsNullOrWhiteSpace(RedirectUri))
        {
            throw new BadRequestException($"Bad or missing {RedirectUriName}");
        }
        if (ClientType == ClientType.domain && ClientId != redirectUriHost)
        {
            // Make it easier to do local app development
            if (redirectUriHost != "localhost")
            {
                throw new BadRequestException($"{ClientIdName} must equal host {redirectUriHost} when {ClientTypeName} is {ClientType.domain}");
            }
        }
    }

    /// <summary>
    /// The rest of the request, checked once the redirect target is trusted; the authorize endpoint
    /// reports a failure here to the relying party.
    /// </summary>
    public void ValidateRequest()
    {
        if (ClientType == ClientType.app && string.IsNullOrWhiteSpace(PermissionRequest))
        {
            throw new BadRequestException($"{PermissionRequestName} is required when {ClientTypeName} is {ClientType.app}");
        }
        // P-384 because [070] answers with a key on that curve. Checked here, or the owner consents to a sign-in that can't finish
        if (string.IsNullOrWhiteSpace(PublicKey) || !EccPublicKeyData.IsJwkBase64UrlPublicKey(PublicKey, EccKeySize.P384))
        {
            throw new BadRequestException($"Bad or missing {PublicKeyName}");
        }
        if (!string.IsNullOrEmpty(ZkAppKey) && (!WantsZkAppKey || ClientType != ClientType.app))
        {
            throw new BadRequestException($"{YouAuthDefaults.ZkAppKey} is 1, and only for {ClientTypeName} {ClientType.app}");
        }
        if (!string.IsNullOrEmpty(AlsoApps))
        {
            var alsoApps = AlsoAppClientIds;
            if (ClientType != ClientType.app || alsoApps.Count == 0)
            {
                throw new BadRequestException($"{YouAuthDefaults.AlsoApps} lists apps, and only for {ClientTypeName} {ClientType.app}");
            }
            if (alsoApps.Count > YouAuthDefaults.MaxAlsoApps)
            {
                throw new BadRequestException($"{YouAuthDefaults.AlsoApps} lists at most {YouAuthDefaults.MaxAlsoApps} apps");
            }
            if (alsoApps.Contains(ClientId, StringComparer.OrdinalIgnoreCase))
            {
                throw new BadRequestException($"{YouAuthDefaults.AlsoApps} names the app signing in, {ClientId}");
            }
        }
        ParsedCipher();
    }

    /// <summary>The cipher the client asked for, CBC when it asked for none; a 400 for one the identity does not know.</summary>
    public YouAuthCipher ParsedCipher()
    {
        try
        {
            return YouAuthCiphers.Parse(Cipher);
        }
        catch (ArgumentException e)
        {
            throw new BadRequestException(e.Message);
        }
    }
}

public class YouAuthAuthorizeConsentGiven
{
    public const string ReturnUrlName = "return_url";
    public const string ConsentRequirementName = "consent_req";

    /// <summary>The app's zero-knowledge key, sealed by the browser to the sign-in's public key, when the app asked for it.</summary>
    public const string SealedZkAppKeyName = "zk_app_key_sealed";

    /// <summary>
    /// The app's key locked with the zero-knowledge master key, as the browser opened (or made) it to seal: the server
    /// checks it is still the app's key, so the device isn't handed one a concurrent sign-in replaced.
    /// </summary>
    public const string LockedZkAppKeyName = "zk_app_key_locked";

    /// <summary>
    /// The zero-knowledge keys of the apps of <see cref="YouAuthDefaults.AlsoApps"/>, as JSON: each app's client id to its
    /// <see cref="AlsoAppZkAppKey"/>. An app the browser couldn't give a key is left out, and gets no token.
    /// </summary>
    public const string AlsoAppsZkAppKeysName = "also_apps_zk_app_keys";
}

/// <summary>One app's key in <see cref="YouAuthAuthorizeConsentGiven.AlsoAppsZkAppKeysName"/>: as the primary app's two fields.</summary>
public sealed class AlsoAppZkAppKey
{
    public string Sealed { get; set; } = "";
    public string Locked { get; set; } = "";
}
