# Engineering Overview

AccessDesk demonstrates a request and approval lifecycle for application access. It is a
portfolio project, not a production IGA platform.

## Runtime architecture

```mermaid
flowchart LR
  SPA[React SPA] -->|HTTP + JWT| API[ASP.NET Core API]
  API --> APP[Application use cases]
  API --> INF[Infrastructure]
  APP --> DOM[Domain]
  INF --> DOM
  INF --> DB[(SQL Server)]
  INF --> REDIS[(Redis)]
  INF --> SMTP[SMTP relay]
```

The Domain project contains workflow entities, transition rules, and repository contracts.
Application contains use cases, validators, outbox contracts and handlers. Infrastructure
implements persistence, Identity, token services, email, shared state, and background work. The
API is the composition root and owns HTTP authentication, authorization, middleware, and
endpoints.

Two dependencies are not obvious from the diagram. Redis holds the state that has to be the same
on every instance: token revocation versions, rate-limit counters and the audit-chain lease. SQL
Server holds everything that has to survive: state, the audit chain and the outbox. The split is
deliberate and is explained in [ADR 0007](adr/0007-redis-for-shared-state.md); what happens when
either is missing is in [Failure Modes](FAILURE_MODES.md).

## Request lifecycle

An employee submits a time-bounded request. The manager approves first, then the application
owner. Domain transition methods enforce the order and reject invalid decisions. SoD checks can
block submission or flag a request for SecurityAdmin resolution. SQL Server `rowversion` prevents
a stale concurrent approval from silently overwriting a newer decision; the API maps a concurrency
conflict to HTTP 409.

Multi-step API operations run inside `IUnitOfWork` transactions. Domain events raised by tracked
aggregates are written to the outbox **in the same transaction as the state change**, and a
background processor delivers them afterwards, with retries, backoff, dead-lettering and delivery
receipts. Nothing is dispatched from memory after the commit. See
[Outbox](OUTBOX.md) and [ADR 0005](adr/0005-domain-events-and-idempotent-workers.md).

Audit rows are sealed into the hash chain under a lease on shared state that is held until the
transaction commits, which is what keeps the chain linear when two instances write at once. See
[ADR 0008](adr/0008-audit-chain-lease-held-to-commit.md) and
[Multi-instance consistency](MULTI_INSTANCE.md).

## Security and audit boundaries

Identity manages password hashing and lockout. The API issues short-lived JWT access tokens and
rotates hashed refresh tokens. Every authenticated request reads the user's minimum valid token
version and its session verdict from shared state in one round trip; a miss falls back to SQL
Server, and a token whose state cannot be checked is refused. See
[Identity and sessions](IDENTITY_AND_SESSIONS.md) and [ADR 0009](adr/0009-revocation-read-per-validation.md).

Audit entries are append-only through application repositories, EF change tracking, and a
database-level unique sequence. Each row is SHA-256 chained to the previous row, and a read-only
verification endpoint reports the first broken link. This detects accidental or partial
modification; a privileged database operator can rewrite a complete chain. External immutable
retention is needed for stronger evidence.

## Provisioning, risk and certification

Three subsystems sit beside the request workflow and share its outbox and audit chain.

**Provisioning.** `ProvisioningTarget` binds one application to one SCIM 2.0 endpoint and access
group; `ProvisionedIdentity` is the link ledger, one row per person per target, holding the
target's own id, the last operation and its idempotency key, what the target last reported, and
the last failure. Lifecycle changes become plans (`ProvisioningPlanner`) and are applied by
`ProvisioningOutboxHandler` over the existing outbox: create user, deactivate, add and remove
group membership, each followed by a read-back. `ProvisioningReconciler` compares intended state
against what the target holds and reports findings; it never writes. `HttpScimClient` is the only
code that speaks HTTP to a target.

**Risk.** `RiskScorer` turns five inputs into a score out of 100 and a band, returning every
factor with the input it read and the points it contributed. `SecurityController` reads the
candidates, the held grants, the SoD rules, the last session per person and the account creation
dates, then scores in memory, so the order is reproducible from recorded inputs and nothing reads
a clock inside the scorer.

**Certification.** `AccessReview` carries its scope, its closure reason and a reopen count;
`AccessReviewItem` carries the decision. A campaign can be closed with items outstanding, where
`RevokeOnNonResponse` turns silence into revocation of the underlying grant, and reopened without
losing a decision. Bulk decisions authorize every item before writing any.

## Verification

See [Testing](TESTING.md) for the tiers, the engines behind them, and what each one cannot prove.
In brief: unit tests cover domain and handler behaviour; `WebApplicationFactory` tests run the
real pipeline over EF InMemory; SQLite in shared-cache mode covers transactions and concurrency;
SQL Server and Redis tests are gated behind environment variables and skip without a server. The
CI jobs are in `.github/workflows/ci.yml`; check the latest run before treating any of it as
proven. CI runs only the jobs a change can reach, so a documentation commit shows three skipped
jobs rather than a green build: a skipped job is not a passing one.

## Operations and decisions

- [Failure Modes](FAILURE_MODES.md) is the catalogue: what breaks, what the system does, how you
  find out, how you recover.
- [Runbook](RUNBOOK.md) is the procedure: first sixty seconds, recovery steps, security events.
- [Migration](MIGRATION.md) is the path from one instance to several, with a rollback.
- [Threat Model](THREAT_MODEL.md) names the assets, the trust boundaries and the threats this
  design's surfaces make possible.
- [Architecture Decision Records](adr/) explain the dependency, token, audit, concurrency, event,
  shared-state and identity choices, including the ones not taken.
- The README documents local setup, demo accounts, screenshots, and what would still block a
  production release.
