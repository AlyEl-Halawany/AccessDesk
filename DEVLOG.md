# Architecture & Design Log (DEVLOG)

## 1. Clean Architecture & Rich Domain Model
AccessDesk separates `Domain`, `Application`, `Infrastructure`, and `Api` so business invariants (`AccessRequest` state transitions, self-approval guards, `ApplicationUser.Deactivate()`) live on domain entities and raise typed `IDomainEvent` notifications without EF Core or ASP.NET Core dependencies.

## 2. Explicit Unit of Work & Concurrency Safety
Multi-step governance flows (request transition + hash-chained `AuditLog` + `Notification` + domain events) execute inside `IUnitOfWork.ExecuteInTransactionAsync`. `AccessRequest.RowVersion` uses SQL Server `rowversion` optimistic concurrency (`409 Conflict` ProblemDetails on stale concurrent approvals).

## 3. Session Security & Immediate JWT Revocation
Access tokens have a 15-minute lifetime and embed a `tv` (`TokenVersion`) claim and a `sid` (session id) claim. Refresh tokens are stored only as SHA-256 hashes (`TokenHash`), belong to a family (`SessionId` + `Generation`), and rotate through a conditional update on `RefreshToken.Version`. Reuse of a rotated refresh token ends every session of the account, revokes every live refresh token and increments `TokenVersion`, audited as `Security.RefreshTokenReuseDetected`. `ITokenRevocationStore` answers `tv` and the session verdict on every authenticated request from shared state in one `MGET`, with SQL Server as the durable backstop and no local TTL cache, so `Leaver` events invalidate active JWTs on every instance.

## 4. Tamper-Evident Hash-Chained Audit Log
`AuditLog` entries are append-only at the controller (`GET` only), repository, and `AccessDeskDbContext` (`EnsureAuditLogsAppendOnly`) layers. New entries are sealed under a lease on shared state (`DistributedAuditChainGate`) that is held until the transaction commits, so appends are serialised across instances and the chain stays linear; a unique index on `SequenceNumber` is the backstop. SHA-256 digests (`PreviousHash` → `RecordHash`) are verifiable through `GET /api/audit-logs/verify`.

## 5. Observability & Resilient Background Expiration
`CorrelationAndMetricsMiddleware` propagates `X-Correlation-Id` into Serilog `LogContext` and `ProblemDetails`, while recording HTTP latency/errors alongside `AccessDeskMetrics` counters exposed at `/metrics`. `AccessExpiryService` processes expired grants per-item with 3 bounded retries and dead-letter isolation, reporting status via `/health/ready`.

## 6. Transactional Outbox
Domain events and queued emails are rows in `OutboxMessages`, written by the same `SaveChanges` as the state change, so the side effect cannot be lost between commit and dispatch. `OutboxProcessor` claims with a conditional `UPDATE` per row, retries with exponential backoff, dead-letters after five attempts, and records an `OutboxDeliveryReceipt` per (message, handler) so redelivery is idempotent. Lag and dead letters degrade `/health/ready`.

## 7. Shared State for Multi-Instance Correctness
Revocation versions, rate-limit counters and the audit-chain lease live in `IDistributedStateStore` (Redis in deployment, an in-process store otherwise). Every primitive is one command or one Lua script, so the decision is made inside the store. Login and refresh limits fail closed when the store is unreachable; the write and global limits fail open. Without the store the API still runs on process-local state, and `/health/ready` reports `Degraded` with `scalable: false` so the deployment cannot be scaled out by accident.
