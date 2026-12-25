# Sign-up guard

Limits how many identities can be created, so nobody can mass-create junk ones. The limits, the counting and the admin
page are in [homebase-id/raven-hosting](https://github.com/homebase-id/raven-hosting) (its README, "Sign-up guard").
odin-core only asks it, and refuses to create anything without its **pass**.

## In odin-core

`SignupGuardClient` is the one plug point, used by `IdentityRegistrationService`. It has **no setting of its own**: it is on
wherever the invitation-code service is (`Registry:InvitationCodeService:Url` and `:ApiKey`, `docs/invitation-codes.md`),
because it is part of that service. Whether it refuses anyone is decided there: in Watch only, no pass is needed. A host
without the service asks nothing and lets everyone sign up, as before.

| Endpoint (`/api/registration/v1/registration`) | Does |
|---|---|
| `GET check-signup` | whether to show the form at all, and whether with an invitation code. Counts nothing. Someone who has a good pass is always let on |
| `POST request-signup-pass/{domain}` | the real check, once a name is chosen. Counts, and gives the pass for that exact name. Needs a valid invitation code first, where codes are needed, and a name nobody has (412) |
| `create-managed-domain`, `create-own-domain-zone` | refuse before any DNS is made, unless the pass is good for that name |
| `create-identity-on-domain` | uses the pass up; a pass creates one identity. Given back if creating fails |

- **Answers:** the first two have an `answer`: `pass`, `busy`, `later` or `unavailable`. `request-signup-pass` adds `passId` and
  `expiresAt` to a `pass`, on a host with the guard. `check-signup` adds `invitationCodeNeeded` and `takesInvitationCodes`, from
  the same one call to the service, since the page waits for both.
- **The pass goes in the `Signup-Pass` header** of all four `POST`s, and of `check-signup` once there is one. Not in the query, which is logged: whoever has a pass can
  use it. Asking again with a pass that is still good for the name keeps it, and counts nothing.
- **Refusals:** without a good pass, a create call is a 400 with `errorCode` `signupPassNotValid`. The page then asks for a new pass **for the same name** and
  repeats that call. It must not go back to choosing a name: once its DNS is made, a managed name no longer counts as
  available, to its own visitor either.
- **When the service cannot be asked, nothing is created**, and the visitor is told to try again: `unavailable`, or a 503
  with `Retry-After`, also when it was an invitation code that could not be checked.
  Otherwise, knocking it over would lift the limits.
- **The visitor's address** is the connection's, sent with this host's provisioning domain, since the service only sees the
  host's own address.

## Without an invitation code

An invitation code is required until an admin turns that off for this host, on the service's sign-up guard page. odin-core asks
(`POST /api/v1/signup-guard/invitation-code`) each time it matters, so the switch works at once, also for a sign-up under way.

- `check-signup` and `is-invitation-code-needed` then say that no code is needed, and an empty code is accepted. One that is
  entered must still be valid. `takesInvitationCodes` tells the page to keep a field for it.
- Someone without a code starts on the service's **free plan**, with what it gives then: using the pass up (`withoutCode`)
  answers it, and it is stored on the registration like a code's (`docs/hosting-plans.md`). A service that names none leaves
  no plan, the host's default quota and **no public home page**, until a plan or verifying a card there turns it on.
- When the service cannot be asked, `is-invitation-code-needed` answers 503 and not a guess, so an open page, which
  asks it again when it is refused, keeps what it knew; nobody can sign up meanwhile. With a service older than the switch a code is required, as on a host with only
  configured codes (`Registry:InvitationCodes`) and no service.

## Order to ship

The service first. One without the guard's API yet answers 404, which is a service that cannot be asked: **every sign-up on
the host stops**. Then odin-core, while the guard is in Watch only, so the sign-up page in use needs no pass. Then the page
that asks for passes, and only then is the guard turned on, on its admin page.
