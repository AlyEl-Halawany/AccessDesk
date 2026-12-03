# Engineering Overview

AccessDesk demonstrates a request and approval lifecycle for application access. It is a portfolio project, not a production IGA platform.

## Runtime architecture

```mermaid
flowchart LR
  SPA[React SPA] -->|HTTP + JWT| API[ASP.NET Core API]
  API --> APP[Application use cases]
  API --> INF[Infrastructure]
  APP --> DOM[Domain]
  INF --> DOM
  INF --> DB[(SQL Server)]
  INF --> SMTP[SMTP relay]
```

The Domain project contains workflow entities, transition rules, and repository contracts. Application contains use cases, validators, and domain event dispatch abstractions. Infrastructure implements persistence, Identity, token services, email, and background work. The API is the composition root and owns HTTP authentication, authorization, middleware, and endpoints.

## Request lifecycle

An employee submits a time-bounded request. The manager approves first, then the application owner. Domain transition methods enforce the order and reject invalid decisions. SoD checks can block submission or flag a request for SecurityAdmin resolution. SQL Server `rowversion` prevents a stale concurrent approval from silently overwriting a newer decision; the API maps a concurrency conflict to HTTP 409.

Multi-step API operations use `IUnitOfWork` transactions for relational providers. Events are collected by aggregates and dispatched through the Application layer after the transaction commits. Dispatch is in-process and is not durable: a crash after commit can lose side effects, so an outbox is a prerequisite for reliable external event delivery.

## Security and audit boundaries

Identity manages password hashing and lockout. The API issues short-lived JWT access tokens and rotates hashed refresh tokens. User token-version changes and refresh-token revocation invalidate tokens through a process-local revocation store; use shared storage and consistent invalidation before horizontal scaling.

Audit entries are append-only through application repositories and EF change tracking. Each row is SHA-256 chained to the previous row, and a read-only verification endpoint reports chain integrity. This detects accidental or partial modification; a privileged database operator can rewrite a complete chain. External immutable retention is needed for stronger evidence.

Domain types do not reference MediatR. The Application layer adapts domain events to MediatR notifications through `IDomainEventDispatcher`.

## Verification

See [Testing Strategy](TESTING_STRATEGY.md) for the exact test commands and what each provider proves. In brief: unit tests cover domain and handler behavior; WebApplicationFactory tests use EF InMemory; one opt-in test checks SQL Server rowversion; Playwright drives the local browser workflow. The CI SQL Server/browser job is configured in `.github/workflows/ci.yml`; verify its latest run before treating it as proven.

## Operations and decisions

- [Operations Runbook](RUNBOOK.md) covers local startup, health, metrics, and common failures.
- [STRIDE Threat Model](SECURITY_THREAT_MODEL.md) records threats, mitigations, and residual production gaps.
- [Architecture Decision Records](adr/) explain the major dependency, token, audit, concurrency, event, and identity choices.
- The README documents local setup, demo accounts, screenshots, and that Docker Compose remains unverified.
