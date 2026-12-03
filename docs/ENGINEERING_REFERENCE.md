# Engineering Reference

This document summarizes key architectural mechanics, invariants, and extension seams in AccessDesk.

## 1. Domain State Machine & Invariants

`AccessRequest` (`src/AccessDesk.Domain/Entities/AccessRequest.cs`) enforces all request lifecycle transitions in domain methods rather than controllers or services:
- `AccessRequest.Create(...)` validates `RequesterId`, `ApplicationId`, justification length (>= 20 chars), and duration (`1..365` days).
- `ApproveByManager(int managerId)` and `ApproveByOwner(int ownerId)` throw `DomainAuthorizationException` on self-approval (`approverId == RequesterId`) and `InvalidStateTransitionException` when called from an invalid state.
- `FlagForSodReview()` transitions active pending requests to `FlaggedForReview`; `ResolveSodConflict(bool allow, string? note, int? resolverId)` enforces non-self-clearance and routes cleared requests back to `PendingManager` or transitions to `Rejected`.
- Every transition raises typed `IDomainEvent` records (`RequestSubmittedEvent`, `RequestApprovedEvent`, `RequestRejectedEvent`, `AccessExpiredEvent`, `SodConflictDetectedEvent`, `LeaverProcessedEvent`).

## 2. Transactional Unit of Work & Domain Event Dispatch

`EfUnitOfWork` (`src/AccessDesk.Infrastructure/Persistence/EfUnitOfWork.cs`) wraps multi-step workflows (entity transition + hash-chained `AuditLog` append + `Notification` creation) inside an explicit database transaction on relational providers (`IsRelational()`). Collected `IHasDomainEvents` aggregates are cleared and dispatched via MediatR `IPublisher` once persistence succeeds.

## 3. Authentication, Token Rotation & Immediate Revocation

- **Password hashing:** ASP.NET Core Identity PBKDF2 with HMAC-SHA256.
- **Access JWTs:** 15-minute expiry, signed with HMAC-SHA256, carrying `ClaimTypes.Role` and `tv` (`TokenVersion`).
- **Refresh tokens:** 64-byte CSPRNG values returned to clients once and stored as SHA-256 hex digests (`char(64)`). Rotation executes inside a transaction (`ReplacedByTokenHash`). Presenting a revoked token triggers incident revocation of all active refresh tokens for that user, increments `TokenVersion`, and records `Security.RefreshTokenReuseDetected`.
- **Immediate JWT revocation:** `JwtBearerEvents.OnTokenValidated` validates `tv >= minValidTokenVersion` via `ITokenRevocationStore` (`TokenRevocationStore.cs`), backed by a 2-minute TTL memory cache with SQL Server fallback. `JmlController.Leaver` and `AuthController.RevokeSessions` increment `TokenVersion` and update the store immediately, rejecting previously issued JWTs with `401 Unauthorized`.
- **External IdP seam:** `IExternalIdentityProvider` (`OidcSettings` under `Authentication:Oidc`) decouples external OIDC token validation from local RBAC authorization.

## 4. Tamper-Evident Hash-Chained Audit Log

`AccessDeskDbContext` rejects `Modified` and `Deleted` states on tracked `AuditLog` entries (`EnsureAuditLogsAppendOnly`) and serializes new inserts under `AuditChainGate` (`SemaphoreSlim`) to assign sequential `SequenceNumber` values and compute SHA-256 digests linking `PreviousHash` → `RecordHash`. `AuditLogRepository.VerifyIntegrityAsync()` walks the full sequence and detects payload edits, sequence gaps, or reordering.

## 5. Optimistic Concurrency & Idempotent Background Processing

- `AccessRequest.RowVersion` (`IsRowVersion()`) detects stale concurrent updates in SQL Server, mapped by `GlobalExceptionMiddleware` to HTTP `409 Conflict` (`application/problem+json`).
- `AccessExpiryService` runs each expired request inside an isolated DI scope and `IUnitOfWork` transaction with idempotent status checking and up to 3 retry attempts per item before dead-letter logging, surfacing status through `ExpiryWorkerHealthCheck` (`/health/ready`).
