# ADR 0006: An OIDC Seam That Validates an Id Token, Not One That Redeems a Code

- **Status:** Accepted (revised 2026-12-07: the seam now has a real implementation)
- **Date:** 2026-12-03

## Context

Enterprise deployments authenticate people through a corporate provider (Entra ID, Okta,
PingFederate) rather than through local passwords, while local development, CI and the demo have
to stay self-contained. The first version of this seam was a configuration stub with no
validation behind it.

There are two ways to put a provider behind an HTTP API, and they have different trust models:

- **Server-side code exchange.** The browser sends the authorization code; the API redeems it at
  the token endpoint with a client secret, receives the tokens, and can bind the id token to the
  request with `nonce` and PKCE.
- **Token validation.** The client completes the flow and sends the resulting id token; the API
  validates the signature against the provider's published keys, plus issuer, audience and
  lifetime.

## Decision

Validate an id token. `OidcExternalIdentityProvider` reads
`{Authority}/.well-known/openid-configuration` over HTTP, caches it with
`ConfigurationManager<OpenIdConnectConfiguration>`, fetches the advertised `jwks_uri`, and
validates with `JsonWebTokenHandler`: RS256 against the published keys, issuer equal to the
metadata's issuer, audience equal to `Authentication:Oidc:ClientId`, lifetime enforced with two
minutes of clock skew. Metadata is refreshed on the library's schedule, so provider key rotation
is picked up without a restart. A metadata fetch failure fails closed.

`POST /api/auth/external` maps the subject to a local account, links it on first use (or
provisions it when `JitProvisionUsers` is true), and issues a normal AccessDesk session.

**The local account keeps the roles.** The provider authenticates, AccessDesk authorizes. Roles
in the token are read and returned to the client for display, but they are not mapped onto local
roles, because an unreviewed mapping from a tenant's group claim to a governance role is an
access grant.

`AllowLocalLogin` (default `true`) keeps the password endpoint available and can be turned off
once a tenant has migrated.

## Alternatives considered

1. **Authorization-code exchange with a client secret.** Stronger: the secret never leaves the
   server, the code is single-use, and `nonce`/PKCE can bind the id token to the request. Not
   chosen because it needs a registered confidential client per deployment, and the seam was
   built to be provider-agnostic first. This is the change to make before a real tenant goes
   live. Recorded as unproven in `docs/IDENTITY_AND_SESSIONS.md`.
2. **Provider-specific SDKs (Microsoft.Identity.Web, Okta SDK).** Less code, but it makes the
   seam vendor-shaped and drags in a dependency graph per provider. The metadata document is the
   same document at every provider; the current code has one implementation and no vendor
   branches.
3. **Trust the token without validating the signature** (decode and read claims). Rejected: it
   turns any client into an identity provider.
4. **Map provider group claims onto AccessDesk roles.** Rejected deliberately, and it is the
   decision most likely to be argued with. A tenant administrator who can add a group can then
   grant `SecurityAdmin` in this system. Role assignment stays a local, audited action.
5. **Require the provider immediately and drop local Identity.** Rejected: it breaks offline CI
   and the demo, and it would remove the only fallback if a tenant misconfigures the app
   registration.

## Consequences

- **Positive.** Nothing outside `OidcExternalIdentityProvider` knows which vendor is behind it.
  Entra ID and Okta are both a discovery document and a key set.
- **Positive.** A provider outage cannot become an open door: no metadata means no validation,
  which means no sign-in.
- **Negative.** The API cannot prove the id token was issued *for this request*. There is no
  `nonce` binding, no PKCE verifier and no code exchange, so a token captured from a client and
  replayed against `POST /api/auth/external` is accepted until it expires. This is the price of
  the simpler model and it is why the code-exchange path is the recommended next change.
- **Negative.** Audience validation compares `aud` to `ClientId`, but nothing requires the token
  to be an *id* token (`typ`). An access token minted for the same audience by the same provider
  would validate. Constrain `ValidTypes` when this is bound to a tenant.
- **Negative.** Account linking matches on the subject first and falls back to email. An
  existing local account whose email equals an unverified claim from the provider is linked to
  that subject on first sign-in, with no administrator in the loop. Acceptable only where the
  tenant guarantees `email` is verified.
- **Negative.** Tenant-specific claim shapes (`preferred_username` vs `email` vs `upn`, group
  overage, app roles only) are read by convention, not verified against a tenant.
