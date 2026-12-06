# ADR 0002: Short-Lived JWTs and Hashed Refresh-Token Rotation

- **Status:** Accepted (revised 2026-12-07)
- **Date:** 2026-12-03

## Context

AccessDesk authenticates people and then has to answer, on every request, whether the caller is
still allowed to be here. Two forces pull against each other:

- A stateless access token keeps the hot path cheap but stays valid until it expires, whatever
  happens to the account in the meantime.
- A database lookup per request makes revocation instant but puts a query in front of every
  API call.

The refresh token is the other half of the problem: it is long-lived by necessity, so it is the
credential most likely to be stolen, and a stolen one is only useful if it can be replayed
without anyone noticing.

## Decision

1. **Access tokens are HS256 JWTs with a 15-minute lifetime** (`Jwt:AccessTokenExpiryMinutes`),
   carrying `sub`, `jti`, roles, the user's `TokenVersion` (`tv`) and, since sessions were
   introduced, the session id (`sid`).
2. **Refresh tokens are 64 bytes of CSPRNG output, returned once, stored only as a SHA-256 hex
   digest.** A database dump does not yield usable refresh tokens.
3. **Every rotation is a conditional update.** `RefreshToken.Version` is a concurrency token, so
   the `UPDATE` that revokes a token carries `WHERE Id = @id AND Version = @version`. Two
   instances cannot both rotate the same token; the loser re-reads the row and classifies the
   presentation as a replay.
4. **Every refresh token belongs to a family** (`SessionId` + `Generation`), and every family
   belongs to one `UserSession` with an absolute expiry that does not slide on refresh.
5. **Revocation is checked on every request** against shared state, with SQL Server as the
   durable backstop. That decision, including why there is no local TTL cache, is ADR 0009.
6. **A replayed token revokes the whole account, not the family.** That decision is ADR 0010.

## Alternatives considered

1. **Pure stateless JWTs, wait for expiry.** Rejected: up to 15 minutes of access after a leaver
   is processed. For a governance product that is the wrong direction, and 15 minutes is a
   number that gets quoted in an audit finding.
2. **A database lookup on every request instead of a version claim.** Not rejected as
   incorrect, rejected as the default: it puts SQL in front of every API call. The design keeps
   it as the fallback when the shared store is unreachable, which is where it earns its cost.
3. **Opaque session tokens validated server-side, no JWT at all.** Simpler to revoke, but every
   request becomes a lookup plus a session join, and the stateless verification path (signature,
   issuer, audience, lifetime) disappears. Rejected for cost, not for security.
4. **Refresh tokens stored in plaintext.** Rejected outright: a backup leak becomes account
   takeover.
5. **Rotation without reuse detection** (issue a new token, revoke the old, ignore a repeat).
   Rejected: it makes theft silent, which is the failure the design exists to make loud.
6. **Sliding session expiry on refresh.** Rejected: a stolen refresh token could keep a session
   alive forever. The session has an absolute end.

## Consequences

- **Positive.** Offboarding, session revocation and replay containment take effect on the next
  request, on every instance, without a per-request SQL query in the normal case. A stolen
  refresh token is single-use, and a second use is loud.
- **Positive.** Role claims in the token mean authorization needs no database read; the
  `TokenVersion` check means a role change is one increment away from effective.
- **Negative.** Access tokens are bearer credentials for up to 15 minutes, and anything holding
  one is indistinguishable from the user until it expires. The `sid` marker closes that window
  for a single session but not for the token version alone.
- **Negative.** The revocation path makes an authenticated request depend on Redis. That is a
  deliberate trade recorded in ADR 0009, and it is the reason `/health/ready` fails when the
  store is unreachable.
- **Negative.** A `RefreshToken:ReuseGraceSeconds` of 0 (the default) means a genuine client
  double submit signs the account out. Chosen because the false positive is visible and
  recoverable and the false negative is not.
