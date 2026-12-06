# Engineering Reference

Key mechanics, invariants and extension seams. This is the "where does it live" document; the
reasoning is in [`adr/`](adr/) and the failure behaviour is in
[`FAILURE_MODES.md`](FAILURE_MODES.md).

## 1. Domain state machine and invariants

`AccessRequest` (`src/AccessDesk.Domain/Entities/AccessRequest.cs`) owns every lifecycle
transition; controllers and handlers call it rather than setting status:

- `AccessRequest.Create(...)` rejects a non-positive requester or application id, a justification
  under 20 characters, and a duration outside 1 to 365 days.
- `ApproveByManager(managerId)` and `ApproveByOwner(ownerId)` throw `DomainAuthorizationException`
  on self-approval and `InvalidStateTransitionException` from the wrong state. The owner approval
  sets `AccessGrantedAt`, and `ExpiresAt` is derived as `AccessGrantedAt + DurationDays`.
- `Reject(approverId, reason, isManagerStage)` requires a reason; `Cancel()` is the requester's
  exit from any pending state.
- `FlagForSodReview()` and `ResolveSodConflict(allow, note, resolverId)` move a request between
  `FlaggedForReview` and `PendingManager`/`Rejected`, and refuse self-clearance.
- Every transition raises a typed `IDomainEvent` record: `RequestSubmittedEvent`,
  `RequestApprovedEvent`, `RequestRejectedEvent`, `AccessExpiredEvent`,
  `SodConflictDetectedEvent`, `LeaverProcessedEvent`.

Which approval stage applies is a property of the request's status, not of the caller's roles.
Deriving it from `User.IsInRole` dead-ended requests for an approver who was both the requester's
manager and the application owner.

## 2. Unit of work, outbox and domain events

`EfUnitOfWork` (`src/AccessDesk.Infrastructure/Persistence/EfUnitOfWork.cs`):

- `SaveChangesAsync` moves every event raised by a tracked aggregate into `OutboxMessages`
  **before** calling `SaveChanges`, so the event rows are part of the same change set and the same
  transaction. `IOutbox.Enqueue` does the same for messages that are not raised by an aggregate.
- `ExecuteInTransactionAsync` opens the transaction on relational providers, commits or rolls
  back, and releases the audit-chain lease in its `finally`.
- Nothing is dispatched from memory after the commit. Delivery is `OutboxProcessor`'s job.

`OutboxProcessor` claims a batch with a conditional `UPDATE` per row, processes each message in
its own scope, retries with exponential backoff and dead-letters after the attempt budget.
`OutboxDeliveryReceipts` (unique on message id + handler name) is what makes redelivery
idempotent. The full model, including which claim is proven against which engine, is in
[`OUTBOX.md`](OUTBOX.md).

## 3. Authentication, tokens and revocation

- **Password hashing:** ASP.NET Core Identity, PBKDF2 with HMAC-SHA256, 5-failure lockout for 5
  minutes.
- **Access JWTs:** 15 minutes, HS256, carrying `ClaimTypes.Role`, `tv` (`TokenVersion`) and `sid`
  (session id). The API refuses to start if `Jwt:Secret` is missing or under 32 bytes.
- **Refresh tokens:** 64 bytes of CSPRNG output, returned once, stored as SHA-256 hex digests.
  Rotation is a conditional update on `RefreshToken.Version`, so two instances cannot both rotate
  the same token; the loser re-reads the row and classifies the presentation as a replay.
- **Reuse detection:** a replayed token ends every session of the account, revokes every live
  refresh token, raises `TokenVersion`, and writes `Security.RefreshTokenReuseDetected` in the
  same transaction. A token revoked *without* being replaced is treated as a stale client.
- **Revocation on the hot path:** `JwtBearerEvents.OnTokenValidated` calls
  `ITokenRevocationStore.GetAccessTokenStateAsync`, which reads `auth:token-version:{userId}` and
  `auth:session:{sessionId}` in one `MGET`. A miss falls back to `ApplicationUser.TokenVersion` +
  `DeactivatedAt` and `UserSessions`. If the answer cannot be obtained, the token is refused.
  There is no local TTL cache in front of it.
- **Sessions:** one `UserSession` per sign-in with an absolute expiry that does not slide on
  refresh; ending one publishes a `revoked` marker before the rows commit.
- **External IdP:** `IExternalIdentityProvider` / `OidcSettings` validate an id token against the
  provider's discovery document and JWKS. The local account keeps the roles; provider claims do
  not map onto local roles.

Details and proof boundaries: [`IDENTITY_AND_SESSIONS.md`](IDENTITY_AND_SESSIONS.md),
[`MFA.md`](MFA.md).

## 4. Tamper-evident hash-chained audit log

- `AccessDeskDbContext` throws if any tracked `AuditLog` entry is `Modified` or `Deleted`
  (`EnsureAuditLogsAppendOnly`), and the repository contract has no update or delete operation.
- `AuditChainSealer` reads the chain head and seals every pending row with the next
  `SequenceNumber` and the previous `RecordHash`. It runs inside the caller's `SaveChanges`.
- The seal happens under a lease on `audit:chain-lock` that is held until the transaction commits
  (`AuditChainSession`, `DistributedAuditChainGate`). A unique index on `SequenceNumber` is the
  backstop if a lease ever lapses.
- `AuditChainVerifier.Verify` walks the ordered rows and reports the first break: sequence gap,
  `PreviousHash` mismatch, or `RecordHash` mismatch. `GET /api/audit-logs/verify` exposes it.
- `AuditLogChainInitializer` backfills rows written before chaining existed. It runs at startup,
  before the instance serves traffic, and is the only code path that issues an `UPDATE` against
  `AuditLogs`.

Hashes are computed over a length-prefixed canonical payload (`HashFormatV2`), so a separator
inside free text cannot shift field boundaries. Rows written under the legacy format still verify,
but only up to the first v2 row.

## 5. Optimistic concurrency and background work

- `AccessRequest.RowVersion` is a SQL Server `rowversion`. A stale save raises
  `DbUpdateConcurrencyException`, mapped by `GlobalExceptionMiddleware` to 409
  (`application/problem+json`). EF InMemory ignores it, so the behaviour is proven against SQL
  Server.
- `AccessExpiryService` runs each expired request in its own DI scope and transaction, checks
  status idempotently, retries up to 3 times per item, and records dead letters instead of
  aborting the batch. `ExpiryWorkerHealthCheck` surfaces its last cycle on `/health/ready`.
- `OutboxProcessor` runs a claim/process/record cycle every `Outbox:PollInterval` (5 s), batch 20,
  lease 2 minutes. `OutboxHealthCheck` degrades readiness on dead letters or lag over 5 minutes.

## 6. Shared state

`IDistributedStateStore` (`src/AccessDesk.Application/Common/Interfaces/DistributedStateContracts.cs`)
has eight methods, and every one that has to be atomic is a single command or a single Lua script:
set-if-absent (lock acquisition), compare-and-delete (release, challenge redemption),
compare-and-extend (lease renewal), fixed-window increment (rate limiting), and a multi-key read
for the revocation hot path.

Redis implements it when `DistributedState:RedisConnectionString` is set; otherwise
`InMemoryDistributedStateStore` does, which is correct for one instance and is reported as
`Degraded` by readiness. Key families: `auth:token-version:{userId}`, `auth:session:{sessionId:N}`,
`ratelimit:{policy}:{partition}`, `audit:chain-lock`, `mfa:challenge:{id}`.

Rate limiting has four policies: `login` (5/min) and `auth-refresh` (15/min) fail closed when the
store is unreachable; `api-write` (60/min) and the global limiter (180/min) fail open. The
partition key is the user id once authenticated and the client IP before that.

[`MULTI_INSTANCE.md`](MULTI_INSTANCE.md) records the per-operation guarantees and what the
two-container proof does not cover. [`MIGRATION.md`](MIGRATION.md) is the operator's path to
using it.
