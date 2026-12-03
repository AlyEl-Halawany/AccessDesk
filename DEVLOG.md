# Architecture & Design Log (DEVLOG)

## 1. Clean Architecture & Rich Domain Model
AccessDesk separates `Domain`, `Application`, `Infrastructure`, and `Api` so business invariants (`AccessRequest` state transitions, self-approval guards, `ApplicationUser.Deactivate()`) live on domain entities and raise typed `IDomainEvent` notifications without EF Core or ASP.NET Core dependencies.

## 2. Explicit Unit of Work & Concurrency Safety
Multi-step governance flows (request transition + hash-chained `AuditLog` + `Notification` + domain events) execute inside `IUnitOfWork.ExecuteInTransactionAsync`. `AccessRequest.RowVersion` uses SQL Server `rowversion` optimistic concurrency (`409 Conflict` ProblemDetails on stale concurrent approvals).

## 3. Session Security & Immediate JWT Revocation
Access tokens have a 15-minute lifetime and embed a `tv` (`TokenVersion`) claim. Refresh tokens are stored only as SHA-256 hashes (`TokenHash`) and rotated transactionally (`ReplacedByTokenHash`). Reuse of a revoked refresh token triggers incident revocation of all active tokens and increments `TokenVersion`. `ITokenRevocationStore` validates `tv` on every authenticated request via an in-memory TTL cache so `Leaver` events invalidate active JWTs immediately.

## 4. Tamper-Evident Hash-Chained Audit Log
`AuditLog` entries are append-only at the controller (`GET` only), repository, and `AccessDeskDbContext` (`EnsureAuditLogsAppendOnly`) layers. New entries are serialized under `AuditChainGate` to assign sequential `SequenceNumber` values and compute SHA-256 digests (`PreviousHash` → `RecordHash`), verifiable through `GET /api/audit-logs/verify`.

## 5. Observability & Resilient Background Expiration
`CorrelationAndMetricsMiddleware` propagates `X-Correlation-Id` into Serilog `LogContext` and `ProblemDetails`, while recording HTTP latency/errors alongside `AccessDeskMetrics` counters exposed at `/metrics`. `AccessExpiryService` processes expired grants per-item with 3 bounded retries and dead-letter isolation, reporting status via `/health/ready`.
