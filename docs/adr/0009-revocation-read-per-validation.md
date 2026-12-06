# ADR 0009: Revocation Is Read on Every Validation, With SQL as the Backstop

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

A short-lived JWT is a bearer credential with a fixed expiry, so the system needs an out-of-band
answer to "is this token still good" that does not wait for `exp`. The first implementation
answered it with a process-local `ConcurrentDictionary` holding the user's minimum valid token
version with a two-minute TTL, falling back to SQL on a miss.

That design has two problems, and the second one is the reason this ADR exists:

1. **The window is the TTL.** A revocation on instance A reached instance B only when B's entry
   expired, so a terminated employee kept working for up to two minutes on every instance that
   had the old value cached.
2. **The failure is silent.** A missed invalidation looks exactly like a valid token. Nothing
   logs, nothing degrades, nothing alerts. The system is wrong and reports itself healthy.

## Decision

Read the revocation state on every validation, from shared state, with SQL Server as the durable
backstop, and no local cache in front of it.

- `JwtBearerEvents.OnTokenValidated` calls `ITokenRevocationStore.GetAccessTokenStateAsync`,
  which reads two keys in **one round trip** (`MGET`): `auth:token-version:{userId}` and
  `auth:session:{sessionId:N}`.
- A miss (expired entry, flushed store, first request after a deploy) falls back to
  `ApplicationUser.TokenVersion` + `DeactivatedAt`, and `UserSessions.RevokedAt` +
  `ExpiresAt`. That answer is written back with a 24-hour TTL.
- A revocation **publishes to shared state before the rows commit**. If the store cannot be
  reached the operation fails and nothing is reported as done; if the commit then fails, the
  session marker is put back.
- If shared state is unreachable the read falls back to SQL. If SQL is unreachable too, the token
  is refused: `context.Fail("Revocation state is unavailable; the token cannot be validated.")`.

The session marker is what makes "sign out of this device" possible without moving the token
version: the version alone can only express "all sessions".

## Alternatives considered

1. **Keep the in-process TTL cache and shorten the TTL.** Moves the window, does not close it,
   and keeps the silent-miss property. Rejected.
2. **In-process cache plus pub/sub invalidation.** Fast on the hot path, and the failure is still
   silent: Redis pub/sub is not durable, so a subscriber that is reconnecting when the message
   is published keeps serving the stale answer forever. Rejected.
3. **A database read on every request, no store at all.** Correct and simpler, and it was the
   pre-existing fallback path. Rejected as the default because it puts a query in front of every
   API call and makes the whole API's latency a function of the audit database's load. It
   survives as the degraded path, where the extra query is the right price for correctness.
4. **Encode the session state in the token and trust it.** Rejected: it is the same as no
   revocation check.
5. **Push revocation through a message bus to every instance.** Correct but heavier: a broker, a
   subscription lifecycle, and a delivery guarantee to reason about, for one integer and one
   marker per session.
6. **Revoke by deleting the session row and letting the 401 come from the row lookup.**
   Rejected: it makes every validation a database read, which is option 3.

## Consequences

- **Positive.** The window in which a revoked token is still accepted is one store round trip,
  not a TTL. There is no configuration that can silently widen it.
- **Positive.** Losing the store's contents costs one SQL query per affected user, never a
  missed revocation. The store is a cache plus a coordination point, not a source of truth.
- **Negative.** Every authenticated request depends on Redis. That dependency is the reason
  `/health/ready` reports Unhealthy when the store is unreachable and the reason a Redis outage
  is a user-visible event rather than an internal one.
- **Negative.** An unreachable store with a cold cache turns into 401s, not 500s, when SQL is
  also down. Correct, and easy to misread as a mass logout. Documented in
  `docs/FAILURE_MODES.md`.
- **Negative.** A revocation *write* that cannot reach the store throws, so the endpoint fails
  with a 500 and no status that tells the client to retry. Recorded as a defect in
  `docs/FAILURE_MODES.md` entry 1b.
