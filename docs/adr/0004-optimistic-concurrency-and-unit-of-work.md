# ADR 0004: Optimistic Concurrency (RowVersion) and Unit of Work

- **Status:** Accepted
- **Date:** 2026-12-03

## Context
Two managers or owners approving/rejecting the same `AccessRequest` concurrently can race, overwriting decisions or emitting inconsistent audit/notification records. Additionally, multi-step operations (updating request state, appending audit entries, creating notifications) should succeed or fail atomically.

## Decision
1. **`AccessRequest.RowVersion`:** Configured as SQL Server `rowversion` (`IsRowVersion()`). Stale concurrent updates raise `DbUpdateConcurrencyException`, mapped by `GlobalExceptionMiddleware` to HTTP `409 Conflict` (`application/problem+json`).
2. **`IUnitOfWork` (`EfUnitOfWork`):** Wraps multi-step state mutations and audit writes inside an explicit EF Core transaction (when relational) and dispatches collected `IDomainEvent`s through the Application dispatcher only after commit. Domain event types do not depend on MediatR.

## Consequences
- **Positive:** Prevents silent lost updates without pessimistic database row locks, and keeps audit records consistent with entity transitions.
- **Negative:** Under heavy contention on the same request row, callers must handle `409 Conflict` and reload; EF InMemory ignores `rowversion` semantics, so concurrency is verified explicitly against SQL Server in `SqlServerConcurrencyTests`.

## Alternatives Considered
1. **Pessimistic locking (`UPDLOCK`):** Holds database locks across request lifetime and couples Application logic to SQL Server lock hints.
2. **Per-repository `SaveChangesAsync()` calls:** Risks partial persistence where an entity updates but the audit log write fails.
