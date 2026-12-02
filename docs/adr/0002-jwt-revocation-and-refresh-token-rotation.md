# ADR 0002: Short-Lived JWTs, Hashed Refresh Rotation, and Immediate TokenVersion Revocation

- **Status:** Accepted
- **Date:** 2026-12-03

## Context
Stateless JWT access tokens minimize database load on every API call, but standard JWTs remain valid until expiration (`exp`) even after an employee is offboarded (`Leaver`), permissions change, or refresh token reuse is detected. Storing raw refresh tokens in SQL Server also increases risk if database backups are exposed.

## Decision
1. **Short-lived JWTs (15 min)** embed a `tv` (`TokenVersion`) claim matching `ApplicationUser.TokenVersion`.
2. **Refresh tokens** are 64-byte CSPRNG values returned to clients once and persisted solely as SHA-256 hex digests (`TokenHash`).
3. **Refresh rotation & reuse detection:** Refreshing rotates the token inside a database transaction (`ReplacedByTokenHash`). Presenting a previously revoked refresh token triggers an incident response that revokes all active refresh tokens for that user, increments `TokenVersion`, and records a `Security.RefreshTokenReuseDetected` audit event.
4. **Immediate access-token revocation:** `JwtBearerEvents.OnTokenValidated` validates `tv >= minValidTokenVersion` against `ITokenRevocationStore`, backed by an in-memory TTL cache with SQL Server fallback on cache miss. `Leaver` processing sets the user's cached minimum valid version to `int.MaxValue` immediately.

## Consequences
- **Positive:** Terminated employees and compromised sessions lose API access immediately (`401 Unauthorized`) without issuing a SQL query on every authenticated request.
- **Negative:** `TokenRevocationStore` uses process-local memory. Multi-instance horizontal scaling requires swapping the in-memory dictionary for Redis (`IDistributedCache`) or pub/sub invalidation.

## Alternatives Considered
1. **Pure stateless JWTs (wait for expiry):** Leaves up to a 15-minute window where a terminated user can still call endpoints.
2. **Database lookup on every request:** Guarantees consistency across instances but adds DB latency to every authenticated API call.
