# ADR 0005: Domain Events and Idempotent Background Workers

- **Status:** Accepted
- **Date:** 2026-12-03

## Context
Cross-cutting side effects (operational metrics, structured domain logging, downstream notifications) should be decoupled from core entity state transitions, while the `AccessExpiryService` background worker must safely expire temporary access grants without crashing the entire cycle on a single transient failure.

## Decision
1. **Domain Events (`IDomainEvent`):** `AccessRequest` and `ApplicationUser` record plain C# domain event records (`RequestSubmittedEvent`, `RequestApprovedEvent`, `RequestRejectedEvent`, `AccessExpiredEvent`, `SodConflictDetectedEvent`, `LeaverProcessedEvent`) on the aggregate. Domain does not depend on MediatR; Application wraps events in MediatR notifications through `IDomainEventDispatcher`.
2. **Unit of Work dispatch timing:** `EfUnitOfWork` dispatches events after `ExecuteInTransactionAsync` commits. Direct `SaveChangesAsync` calls dispatch after persistence. This keeps external handlers from observing work before the transaction commits.
3. **Resilient `AccessExpiryService`:** Processes each expired request in its own DI scope and transaction with idempotent status checking (`Status == Approved`), bounded retries (up to 3 attempts), per-item isolation (failure logging instead of aborting the batch), and `ExpiryWorkerState` tracking surfaced on `/health/ready`.

## Consequences
- **Positive:** Clear audit/telemetry extensibility and resilient batch expiration that preserves isolation across grants.
- **Negative:** In-process dispatch does not survive a process crash between commit and side effects; production scale with external message brokers should upgrade to a persisted Outbox table. A handler failure after commit can also leave committed state without all side effects.

## Alternatives Considered
1. **Full Transactional Outbox + Hangfire/Quartz:** Stronger durability across process crashes, deferred to keep local/Docker dependencies minimal; documented as a clear production upgrade path.
