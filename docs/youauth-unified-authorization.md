# YouAuth unified flow

The identity's side of this flow is `YouAuthUnifiedController`; the relying party's side is the
reference implementation under `src/apps/YouAuthClientReferenceImplementation` and, for one identity
signing in on another's home site, `HomeAuthenticationController`. All three cite the step numbers
below as `YouAuth [nnn]` comments, so `grep -rn "YouAuth \[060\]"` finds every implementation of a
step. Brought in from `YouFoundation/stories-and-architecture-docs` (`concepts/YouAuth/unified-authorization.md`)
so a change to the flow and to its diagram land in the same diff.

```mermaid
sequenceDiagram
    participant user as Sam
    participant client as Sam's browser
    participant frodosBackend as Program seeking to get proof of Sam's identity<br/> (third-party must implement)
    participant samsBackendAuthorize as https://samwise.me/api/youauth/authorize<br/> BACKEND
    participant samsFrontend as https://samwise.me/owner<br/> FRONTEND
    participant samsBackendToken as https://samwise.me/api/youauth/token<br/> BACKEND

    user->>client: browse

    note over client, client: Sam types his Odin ID sam.me<br/>and clicks login

    frodosBackend->>frodosBackend: [010] Generate or use ECC private/public key pair<br/>

    client->>samsBackendAuthorize: [030] Request authorization code<br/> Browser: GET /authorize?<br/> client_id = uuid_or_domain<br/> client_type = app_or_domain<br/> client_info = json_or_url_with_client_info<br/> permission_request = list_of_permissions_to_consent_to<br/> public_key = public_key_from_previous_step<br/> state = user defined value<br/> redirect_uri = callback_url_with_authorize_response<br/> cipher = aes-cbc | aes-gcm (optional; absent is aes-cbc)

    samsBackendAuthorize-->>client: [030] Redirect target not trusted?<br/> HTTP 400 at the identity when redirect_uri does not parse, client_type<br/> or client_id is missing, a domain's redirect host is not its client_id,<br/> or the client is this identity. Nobody has vouched for redirect_uri yet,<br/> so the browser is not sent there, not even with an error.

    samsBackendAuthorize->>frodosBackend: [030] What does the redirect domain say about itself?<br/> GET https://<client_id>/.well-known/youauth-client.json (domain clients, cached)<br/> name = what the domain calls itself (shown small, under the domain, never instead)<br/> redirect_uris = its callbacks; when published, redirect_uri must be one of them<br/> (scheme, host and path; query ignored) or it is HTTP 400 as above.<br/> No document, or a bad one, means none of this: the host rule and the bare domain.

    samsBackendAuthorize-->>samsFrontend: [040] Logged in?<br/>If Sam is not logged in (no owner-cookie), redirect (302) to<br/> https://samwise.me/owner/login?returnUrl=<current uri>

    samsFrontend-->>samsBackendAuthorize: [042] Log in and redirect back<br/> Sam logs in and the browser is redirected back to 'returnUrl'

    samsBackendAuthorize-->>samsFrontend: [045] client_type is app?<br/> If app is not registered at Sam's identity, redirect (302) to<br/> https://samwise.me/owner/appreg?<app parameters from permission_request><br/> return = <current uri><br/> cancel = redirect_uri<br/> An app nobody has registered is not a trusted redirect target (see [030]);<br/> a registered one is, from here on.

    samsFrontend-->>samsBackendAuthorize: [047] Approve app registration<br/> Sam is shown approval screen. If Sam clicks OK,<br/> app is registered.<br/> Redirect browser back to 'return'.<br/> If Sam declines: redirect (302) to redirect_uri<br/> error = cancelled-by-user

    samsBackendAuthorize-->>samsFrontend: [050] Consent needed?<br/> If backend determines that Sam needs to consent, redirect (302) to<br/> https://samwise.me/owner/youauth/consent?returnUrl=<request as validated><br/> (client_id, client_info and permission_request travel inside returnUrl;<br/> for a domain, client_info is the name from [030], not what the link said)

    samsFrontend-->>samsBackendAuthorize: [055] Give consent and redirect back<br/> Sam is shown consent screen. If Sam clicks OK,<br/> consent to/for client_id and permission_request are stored in database<br/> by POST'ing to /authorize.<br/> Finally redirect browser back to 'returnUrl'.<br/> If Sam declines: redirect (302) to redirect_uri<br/> error = cancelled-by-user

    samsBackendAuthorize->>frodosBackend: [060] Something wrong from [030] on?<br/> Redirect (http 302) to redirect_uri<br/> error = invalid-request | app-revoked | access-denied | server-error<br/> error_description = human-readable detail (not for server-error)<br/> state = user defined value from above<br/> Only once the redirect target is trusted (see [030] and [045]);<br/> the query redirect_uri already carried is kept.

    samsBackendAuthorize->>samsBackendAuthorize: [070] Create ECC private/public key pair, random salt<br/> and shared secret based on public_key from step 30.<br/> Create client access token and store it encrypted<br/> with shared secret in cache for later lookup,<br/> sealed with the cipher named at [030].

    note over client, samsBackendAuthorize: (below: redirect because native app must be able to intercept it)

    samsBackendAuthorize->>frodosBackend: [080] Return identity host's public key and salt.<br/> Redirect (http 302) to redirect_uri<br/> state = user defined value from above<br/> public_key = public key from above<br/> salt = random salt from above<br/> identity = authorizing identity<br/> The query redirect_uri already carried is kept.<br/> The relying party trusts the identity it stored in its own state, not this parameter.

    frodosBackend->>frodosBackend: [090] Calculate shared secret and digtest for token exchange<br/> based on private key from step 10 and public key<br/> and salt from previous step.

    frodosBackend->>samsBackendToken: [100] Request exchange digest of shared secret for access token<br /> POST /token?<br/> secret_digest = SHA256 digest of shared secret

    samsBackendToken->>samsBackendToken: [110] Load encrypted client access token<br/> from cache based on shared secret<br/>

    samsBackendToken-->>frodosBackend: [120] Return 404 if lookup failed

    samsBackendToken->>frodosBackend: [140] Return encrypted cat and new shared secret<br/> and the cipher that sealed them<br/> Return(http 200)

    frodosBackend->>frodosBackend: [150] Decrypt token with ECC exchange shared secret,<br/> with the cipher the response names

    note over frodosBackend: Authentication and authorization now complete. Program now has proof of Sam's identity.

    frodosBackend->>frodosBackend: [400] Post-YouAuth for homepage login:<br/> fetch remote half key in order to unlock Sam's key-box on Frodo's homepage.<br/> Then we can generate CAT from Frodo's server to Sam's browser. Set the cookies.<br/> The result goes to the page sealed with the cipher the page declared in state; ecc names it.

```

---

The purpose of YouAuth is to:

- Obtain user consent for a `program` to access certain data.
- Return a machine readable token to the `program` facilitating said access.

`program` can be one of:

- `app` (single page or native app - e.g. photos.odin.earth)
- `domain` (e.g. frodo.me or shop.amazon.com)

## `authorize` endpoint

`GET` query parameters for the `authorize` endpoint:

- `redirect_uri` (required): The callback uri where the authorization parameters are delivered (see below).
- `client_type` (required): This parameter will help determine what kind of permissions go into the final Client Access Token (CAT). It can be one of the following values:
  - `app`: The client will use this value when it is an app. E.g. Sam logging on to photos app on his phone.
    - consent: An app always requires consent from the user.
  - `domain`: The client will use this value when it is a domain. E.g. Sam using his identity to log on to amazon.com or frodo.me/home.
    - consent: Consent will be necessitated for any domain unless Sam has previously granted approval for automatic consent on that specific domain. If `permission_request` is set, and is requesting permissions not already granted, then a consent is always required.
- `client_id` (required): unique identifier of the client. The value requirement depends on the `client_type`:
  - `app`: The value is required and should be a uuid.
  - `domain`: The value must match the callback domain in the `redirect_uri`.
- `public_key` (required): Base64 encoded ECC public key.
- `state` (optional): A value included in the request that is also returned in the authorization callback response/redirect.
- `permission_request` (required for `app`, otherwise optional): for an app, the JSON `YouAuthAppParameters` (app id, name, slug, origin, friendly client name, drives, circles, permissions) the app-registration page shows Sam. For a domain it is not used today.
- `cipher` (optional): which cipher the client can open the token response with, `aes-cbc` or `aes-gcm`. Absent means `aes-cbc`, so a client written before the parameter existed keeps getting exactly the bytes it got then. Any other value is `invalid-request` (step 060). Use `aes-gcm` in new clients; `aes-cbc` has no integrity check and will be retired once the identities' logs show no client still relies on it.
- `zk_app_key` (optional, `app` only): `1` asks for the app's zero-knowledge key, which the owner's browser seals to `public_key` at consent and the token response carries as `zkAppKey`. It always goes through the consent page, since only the browser can give the key.
- `also_apps` (optional, `app` only): other registered apps the same device signs in as at the same time, comma-separated, each by its id or slug, at most 10, never the app's own `client_id`. The server always sends the browser to the consent page, which lists every app; the owner's one click approves them all. With `zk_app_key=1` the page's POST gives each app its own key in `also_apps_zk_app_keys` (JSON: each app named as `also_apps` names it, to `{sealed, locked}`); an entry for another name, or without both copies, is left out, and that app gets no token. Each app gets an ordinary client of its own, revoked on its own, and the app signing in never fails because of another one. Naming the app signing in, or one app twice (by id and by slug alike), is `invalid-request`.
- `client_info` (optional): for an app it is overwritten with the friendly client name from `permission_request`. For a domain it is overwritten with the name the domain published for itself (below), or emptied when it published none; what the link said is never shown, since anyone can put anything in a link.

The response to the `authorize` endpoint is delivered using `HTTP 302 Redirect` to `redirect_uri` parameter with the following query parameters. Any query `redirect_uri` already carried is kept.

- `identity`: The identity id. The relying party must trust only the identity it stored in its own state, never this echo.
- `public_key`: The identity host's public key (required below).
- `salt`: The identity host's random salt (required below).
- `state`: Copy of the user defined state data.

When something is wrong (step 060), the redirect carries these instead:

- `error`: one of `invalid-request` (a parameter is missing or malformed), `app-revoked` (Sam revoked the app), `access-denied`, `server-error` (the identity logged the detail), or `cancelled-by-user` (sent by the owner app's consent and app-registration pages, never by the server).
- `error_description`: optional human-readable detail; never sent for `server-error`.
- `state`: Copy of the user defined state data.

A request that fails before the redirect target is trusted (step 030: `redirect_uri` does not parse, `client_type` or `client_id` missing, a domain's redirect host is not its `client_id`, the client is the identity itself, or the app is not registered) is answered with `HTTP 400` at the identity instead, because bouncing the browser to an unvouched-for address would make the endpoint an open redirector.

## The relying party's own document

A domain client may publish `https://<client_id>/.well-known/youauth-client.json`:

```json
{
  "name": "Amazon",
  "redirect_uris": ["https://amazon.com/auth/homebase/callback"]
}
```

Every field is optional. The identity fetches it from the redirect domain at step 030 (cached for an hour when found, a few minutes when not), so each field is bound to that domain and nothing more: each `redirect_uris` entry must be https on the domain itself or it is dropped; `name` is trimmed, cleaned of control characters and capped at 64 characters. When `redirect_uris` is present, the request's `redirect_uri` must match one on scheme, host and path (the query is ignored) or the request is a 400. The name goes to the consent page as `client_info` and onto the domain registration. There is deliberately no logo: it would add persuasion and no information, since any site can serve another's. Not published, absent, unreachable, oversized, or not JSON: today's behaviour, the host rule and the bare domain. Nothing is registered anywhere.

The trust is in the domain, never in whoever runs it. A document proves that the domain which will receive the token calls itself by that name, which is why the consent page leads with the domain, large and with its non-ASCII characters painted, and shows the name small beneath it as "Calling itself '...'", never in its place. Every Homebase identity serves such a document about itself (the owner's public name; no callback list, since an identity host has one relying party on it, itself) so a peer signing in on another's home site sees a name too. Client ids that are IP addresses are never fetched. See `docs/youauth-client-metadata-plan.md`.

## `token` endpoint

`POST` body parameters for the `token` endpoint:

- `secret_digest`: SHA256 digest of the ECC shared secret calculated from {client private key from step 10, identity host public key from step 80, identity host random salt from step 80}. It must match the digest created on the identity host during `authorize`.

The response to the `token` endpoint is a JSON object with the following members:

- `base64SharedSecretCipher`: The encrypted new shared secret. Use base64SharedSecretIv (below) and shared secret from step 90 to decrypt.
- `base64SharedSecretIv`: (see above)
- `base64ClientAuthTokenCipher`: The encrypted CAT. Use base64ClientAuthTokenIv (below) and shared secret from step 90 to decrypt.
- `base64ClientAuthTokenIv`: (see above)
- `cipher`: which cipher sealed the two, `aes-cbc` or `aes-gcm`: what the client asked for at step 030, so a client can refuse a downgrade. An identity that predates the field sends no member, which means `aes-cbc`.
- `zkAppKey`: the app's zero-knowledge key, sealed to `public_key`, when it asked with `zk_app_key=1`.
- `apps`: only with `also_apps`, one entry per app in the order asked: `clientId` as asked, and either its own four `base64...` members (sealed with the same shared secret and `cipher`, each with its own IVs) and `zkAppKey`, or `error` instead: `app-not-registered` (also an uninstalled app), `app-revoked`, `zk-app-key-missing` (the browser didn't give its key; the app gets no token without it), or `server-error` (the identity logged the detail).

Both ciphers use the 16-byte shared secret from step 90 as the AES-128 key.

- `aes-cbc`: PKCS#7 padding; the IV member is the 16-byte CBC IV. No integrity check: a wrong key yields a padding error or garbage.
- `aes-gcm`: the IV member is 16 bytes of which the first 12 are the GCM nonce (the last 4 are unused); the cipher member is the ciphertext with the 16-byte authentication tag appended; no associated data. A wrong key or a modified byte fails authentication.

The home-site login uses the same two layouts a second time at step 400: the page declares `cipher` in the `state` it sends to its own identity, and the `ecc` JSON that comes back with the sealed result (`pk`, `salt`, `iv`, `cipher`) names what was used. An older page bundle declares nothing and gets `aes-cbc`.

## The V2 routes

The same endpoints answer under `/api/v2`, and V1 stays for everyone who has it (chat-kmp, third-party apps, links in the wild):

| V1 | V2 | Authentication, as on V1 |
|---|---|---|
| `/api/owner/v1/youauth/authorize` | `/api/v2/youauth/authorize` | owner scheme, redirects to login |
| `/api/owner/v1/youauth/token` | `/api/v2/youauth/token` | anonymous |
| `/api/owner/v1/authentication/*` | `/api/v2/auth/owner/*` | none; verifyToken and logout read the cookie themselves |
| `/api/guest/v1/auth/ident` | `/api/v2/auth/ident` | none |
| `/api/guest/v1/builtin/home/auth/*` | `/api/v2/home/auth/*` | guest scheme for is-authenticated and ping, none for the rest |
| `/api/guest/v1/builtin/home/data/cacheable/*` | `/api/v2/home/data/cacheable/*` | guest scheme |

The V2 controllers (`UnifiedV2/SignIn`) inherit V1's, so there is one implementation. **They keep V1's authentication schemes rather than the unified one on purpose**, and moving them would change what a browser sees:

- **Authorize would stop redirecting.** With no token the unified scheme answers an anonymous success, so a policy wanting an owner forbids rather than challenges: a 403 where a browser needs a redirect to login. A valid app or visitor token does the same.
- **`is-authenticated` would change.** The unified scheme reads the owner's cookie first, so it would say true for the owner's cookie, and 401 for a stale one. (The home cache would not leak: `HomeCachingService` builds every result as an anonymous visitor, whoever asked.)
- **Login would read drives first.** The unified anonymous policy loads the anonymous drives; these routes must answer during an upgrade and on an identity with no setup.

The path-based behaviour that names these routes: the redirect at step [040] (`OwnerAuthenticationHandler.RedirectPaths`), the upgrade middleware's exemptions and its redirect at authorize (`VersionUpgradeMiddleware`), the guest scheme's path check (`YouAuthAuthenticationHandler`), and shared-secret encryption (`NoSharedSecret*` on the controllers, and the path list for `is-authenticated`). All the cookies are `Path=/`, host-only, `Secure`, `SameSite=Strict`, so a cookie set on either generation is sent to both.

**Consent posts to V2.** The handler refuses a return URL with any path but its own (`Path mismatch`), and the owner console's consent page posts to `/api/v2/youauth/authorize`, so a sign-in has to start there.

**A client calling another identity uses these routes too.** Every identity gets a release at the same time, so the login box's ident check and its authorize redirect, and the token exchange, can count on them. So does the identity server's own exchange at [100] (`IHomePerimeterHttpClient`). V1's routes stay for clients that haven't moved, but the consent page posts to V2 only, so a sign-in started on V1 fails at consent.

## `Shared secret` calculation
Both the identity host and the third-party site compute the shared secret independently using their private keys and the other party's public key, combined with a random salt provided by the identity host. The formula for the shared secret could be expressed as:

    Shared Secret = HKDF(ECDH(private_key_self, public_key_other_party), salt)

The ECDH output is the X coordinate of the shared point encoded at the curve's field length (48 bytes for P-384), zero-padded; dropping a leading zero byte made one exchange in 256 derive a different key on one side (odin-core issue #1728). The HKDF output is 16 bytes with no info label.

This ensures that both parties derive the same shared secret without transmitting it over the network. Using a KDF strengthens the shared secret by ensuring it's uniformly random and resistant to attacks. It also allows the incorporation of the salt in a cryptographically secure manner.
