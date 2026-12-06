# AccessDesk

[![CI](https://github.com/AlyEl-Halawany/AccessDesk/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/AlyEl-Halawany/AccessDesk/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

AccessDesk is an enterprise **Identity Governance and Administration (IGA)** platform built with **.NET 10**, **SQL Server**, and **React 19**. It governs the full entitlement lifecycle: time-bound access requests, two-stage manager/owner approvals, Separation of Duties (SoD) controls, Joiner/Mover/Leaver (JML) automation, periodic access certification campaigns, automated expiration, and a tamper-evident hash-chained audit log.

| Executive Dashboard | Manager Approval Inbox |
|---|---|
| ![AccessDesk dashboard](docs/screenshots/dashboard-redesigned.png) | ![Manager approval inbox](docs/screenshots/approval-inbox-redesigned.png) |

<details>
<summary>View eight additional UI screens across Employee, AppOwner, and SecurityAdmin workflows</summary>

| Screen | Screenshot |
|---|---|
| Login | ![Login](docs/screenshots/login-redesigned.png) |
| New access request | ![New request](docs/screenshots/new-request-redesigned.png) |
| Application-owner inbox | ![Application-owner inbox](docs/screenshots/approval-inbox-owner-redesigned.png) |
| My active access | ![My access](docs/screenshots/my-access-redesigned.png) |
| Audit log & chain verification | ![Audit log](docs/screenshots/audit-log-redesigned.png) |
| Applications, SoD & conflict queue | ![Applications and SoD](docs/screenshots/applications-redesigned.png) |
| JML lifecycle console | ![JML console](docs/screenshots/jml-console-redesigned.png) |
| Access review campaigns | ![Access reviews](docs/screenshots/access-reviews-redesigned.png) |

</details>

---

## Core Capabilities

| Domain | Implemented Behavior |
|---|---|
| **Access Requests & Two-Stage Workflow** | Employees submit application, access level (`Read`/`Write`/`Admin`), duration (`1–365` days), and justification (`>= 20` chars). Approvals follow `PendingManager → PendingOwner → Approved`, with mandatory rejection reasons and `rowversion` optimistic concurrency (`409 Conflict` on stale writes). |
| **Separation of Duties (SoD)** | Configurable `(Application, Level)` conflict pairs. Blocking rules reject submissions immediately (`Outcome=Blocked`); non-blocking rules route to `FlaggedForReview` for `SecurityAdmin` resolution. |
| **Time-Bound Entitlements** | `AccessExpiryService` runs idempotently with bounded per-item retries (3 attempts) and dead-letter isolation to expire elapsed grants, emit audit events, and notify users. |
| **Joiner / Mover / Leaver (JML)** | Joiners provision employee accounts and manager links; Movers reassign managers and auto-launch targeted access reviews; Leavers deactivate users, expire active grants, revoke refresh tokens, and invalidate active JWTs immediately. |
| **Access Certification Reviews** | `SecurityAdmin` launches time-bound campaigns; managers confirm or revoke team entitlements; revocations immediately expire underlying active access. |
| **Tamper-Evident Audit Log** | Append-only at API (`GET` only), repository, and `DbContext` levels, sealed with monotonic `SequenceNumber` and SHA-256 hash chaining (`PreviousHash` → `RecordHash`). `GET /api/audit-logs/verify` detects modified, deleted, or reordered records. |
| **Session & API Security** | 15-minute JWTs carrying a token version (`tv`) and a session id (`sid`), revocation read from shared state on every request with SQL Server as the backstop, SHA-256 hashed refresh rotation with reuse detection that ends every session of the account, shared rate limits that fail closed for credentials and open for load shedding, security headers (`CSP`, `HSTS`, `X-Content-Type-Options`, `X-Frame-Options`), and RFC 7807 `ProblemDetails`. |
| **Observability & Operations** | `X-Correlation-Id` propagation into Serilog logs and `ProblemDetails`, `/health/live` & `/health/ready` checks (database, shared state, expiry worker, outbox, SMTP), and Prometheus `/metrics` exposition. |

---

## System Architecture

AccessDesk follows **Clean Architecture** with strict inward dependency direction and explicit transactional boundaries (`IUnitOfWork`) plus MediatR domain event dispatch.

```mermaid
flowchart TB
    User["Browser / Client"] --> SPA["React 19 + TypeScript SPA<br/>(Vite, TanStack Query, Tailwind)"]
    SPA -->|"HTTPS / JWT Bearer + X-Correlation-Id"| API["AccessDesk.Api<br/>Controllers, Rate Limiter, Middleware, /health, /metrics"]
    API --> APP["AccessDesk.Application<br/>MediatR CQRS, FluentValidation, Domain Event Handlers"]
    API --> INFRA["AccessDesk.Infrastructure<br/>EF Core, Identity/JWT, TokenRevocationStore, ExpiryWorker"]
    INFRA --> APP
    APP --> DOM["AccessDesk.Domain<br/>Rich Entities, State Machine, Domain Events, Repository & UoW Contracts"]
    INFRA -->|"EF Core / RowVersion"| SQL[("SQL Server")]
    INFRA -->|"MailKit SMTP"| SMTP["SMTP Relay / MailHog"]
    INFRA -->|"IDistributedStateStore"| REDIS[("Redis<br/>revocation, rate limits, chain lease")]
    PROM["Prometheus (Optional Profile)"] -->|"/metrics"| API
```

### Multi-Stage Request & Approval Sequence

```mermaid
sequenceDiagram
    actor Emp as Employee
    participant API as AccessDesk.Api
    participant Handler as MediatR + UnitOfWork
    participant DB as SQL Server (state, audit chain, outbox)
    participant Redis as Shared state (chain lease)
    actor Mgr as Manager
    actor Owner as App Owner

    Emp->>API: POST /api/requests
    API->>Handler: SubmitAccessRequestCommand
    Handler->>DB: Check SoD rules & persist AccessRequest
    Handler->>Redis: Acquire audit chain lease
    Handler->>DB: Append hash-chained AuditLog (Sequence #N) + outbox row
    Handler->>Redis: Release lease after commit
    Handler-->>API: 201 Created (PendingManager or FlaggedForReview)
    Mgr->>API: POST /api/requests/{id}/approve
    API->>Handler: ApproveRequestCommand (Manager check + RowVersion)
    Handler->>DB: Transition to PendingOwner + Audit + Notification + outbox row
    Owner->>API: POST /api/requests/{id}/approve
    API->>Handler: ApproveRequestCommand (Owner check + RowVersion)
    Handler->>DB: Transition to Approved + AccessGrantedAt + Audit + Notification
```

### Access Request State Machine

```mermaid
stateDiagram-v2
    [*] --> PendingManager: Employee submits (no SoD conflict)
    [*] --> FlaggedForReview: Non-blocking SoD conflict
    FlaggedForReview --> PendingManager: SecurityAdmin clears
    FlaggedForReview --> Rejected: SecurityAdmin rejects
    PendingManager --> PendingOwner: Manager approves
    PendingManager --> Rejected: Manager rejects (reason required)
    PendingOwner --> Approved: AppOwner approves
    PendingOwner --> Rejected: AppOwner rejects (reason required)
    PendingManager --> Cancelled: Requester cancels
    PendingOwner --> Cancelled: Requester cancels
    FlaggedForReview --> Cancelled: Requester cancels
    Approved --> Expired: AccessExpiryService / Review revoke / Leaver
```

### Data Model

```mermaid
erDiagram
    ApplicationUser ||--o{ AccessRequest : submits
    ApplicationUser ||--o{ Application : owns
    ApplicationUser o|--o{ ApplicationUser : manages
    Application ||--o{ AccessRequest : governs
    AccessRequest ||--o{ AuditLog : records
    AccessRequest ||--o{ AccessReviewItem : reviewed_by
    AccessReview ||--o{ AccessReviewItem : contains
    ApplicationUser ||--o{ RefreshToken : holds
    ApplicationUser ||--o{ Notification : receives
    Application ||--o{ SodConflict : conflicts_first
    Application ||--o{ SodConflict : conflicts_second
```

---

## Technology Stack

- **Backend:** .NET 10 (`net10.0`), ASP.NET Core Web API, C# (nullable enabled), EF Core `10.0.13`, SQL Server, ASP.NET Core Identity
- **Application & Observability:** MediatR `12.4.1`, FluentValidation `11.11.0`, Serilog `9.0.0`, MailKit `5.0.0`, `System.Diagnostics.Metrics` (`/metrics`), ASP.NET Core HealthChecks (`/health/live`, `/health/ready`)
- **Frontend:** React `19`, TypeScript `~7.0`, Vite `8`, React Router `7`, TanStack Query `5`, Tailwind CSS `4`, Recharts `3`, Lucide icons
- **Testing & CI:** xUnit, Moq, FluentAssertions, `WebApplicationFactory`, SQL Server 2022 service container in GitHub Actions, Playwright Chromium E2E

---

## Quick Local Setup

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Node.js 22+ LTS](https://nodejs.org/)
- SQL Server LocalDB / SQL Server Express (or Docker)

### Option A: Local Development (2 Commands)
1. Configure local database and signing key (once):
   ```powershell
   Copy-Item src/AccessDesk.Api/appsettings.Development.example.json src/AccessDesk.Api/appsettings.Development.json
   dotnet user-secrets init --project src/AccessDesk.Api
   dotnet user-secrets set "Jwt:Secret" "Replace-With-A-Local-Secret-At-Least-32-Chars" --project src/AccessDesk.Api
   ```
   Update `ConnectionStrings:DefaultConnection` in `src/AccessDesk.Api/appsettings.Development.json` if using `localhost\SQLEXPRESS` instead of `(localdb)\mssqllocaldb`.
2. Start backend & frontend:
   ```powershell
   dotnet run --project src/AccessDesk.Api --launch-profile http
   ```
   ```powershell
   cd frontend; npm ci; npm run dev
   ```
   - **Frontend:** `http://localhost:5173`
   - **API / Swagger / Health / Metrics:** `http://localhost:5201/swagger`, `/health/ready`, `/metrics`

### Option B: Docker Compose (Multi-Service Stack)
```powershell
$env:MSSQL_SA_PASSWORD = "LocalDev_SqlPassword123!"
$env:JWT_SECRET = "Replace-With-A-Local-Secret-At-Least-32-Chars"
docker compose up --build
```
Add `--profile observability` to also start Prometheus on port `9090` scraping `/metrics`.
- **Frontend:** `http://localhost:3000` · **API:** `http://localhost:5000` · **MailHog UI:** `http://localhost:8025`

### Development Demo Accounts (Development Environment Only)
Seeded strictly when `ASPNETCORE_ENVIRONMENT=Development`:

| Role | Email | Password |
|---|---|---|
| `SecurityAdmin` | `admin@accessdesk.dev` | `Admin@123!` |
| `Manager` | `alice@accessdesk.dev` | `Manager@123!` |
| `AppOwner` | `bob@accessdesk.dev` | `Owner@123!` |
| `Employee` | `charlie@accessdesk.dev` | `Employee@123!` |
| `Employee` | `diana@accessdesk.dev` | `Employee@123!` |
| `Employee` | `evan@accessdesk.dev` | `Employee@123!` |

> Note: Production deployments must never enable development seeding and must inject `Jwt:Secret` and connection strings via managed secret stores (Azure Key Vault, AWS Secrets Manager, or HashiCorp Vault).

---

## Verification & Testing

```powershell
# Backend unit + integration tests (InMemory by default)
dotnet test AccessDesk.slnx

# Include real SQL Server concurrency test
$env:ACCESSDESK_SQLSERVER_CONNECTION = "Server=localhost\SQLEXPRESS;Database=AccessDeskDb;Trusted_Connection=True;TrustServerCertificate=True"
dotnet test AccessDesk.slnx

# Frontend typecheck, production build, and Playwright E2E
cd frontend
npm run typecheck
npm run build
npm run test:e2e
```

---

## Engineering Documentation

- **Failure Modes:** [`docs/FAILURE_MODES.md`](docs/FAILURE_MODES.md): Redis unreachable by operation, lost Redis data, outbox lag and dead letters, simultaneous approvals, refresh-token replay, a writer dying under the audit lease, and the database going away. Behaviour, detection and recovery for each.
- **Architecture Decision Records:** [`docs/adr/`](docs/adr/) (`0001` Clean Architecture/CQRS, `0002` JWT & refresh rotation, `0003` Hash-chained audit log, `0004` RowVersion & unit of work, `0005` Transactional outbox, `0006` OIDC seam, `0007` Redis for shared state, `0008` Audit lease held to commit, `0009` Revocation read per validation, `0010` Replay revokes the account, `0011` Resource-aware authorization)
- **Threat Model:** [`docs/THREAT_MODEL.md`](docs/THREAT_MODEL.md): assets, trust boundaries, and the threats this design's own surfaces make possible.
- **Operations Runbook:** [`docs/RUNBOOK.md`](docs/RUNBOOK.md): first sixty seconds of an incident, recovery procedures, dead-letter replay, security events.
- **Testing:** [`docs/TESTING.md`](docs/TESTING.md): what each tier proves, the two-instance harness and its limits, the gated SQL Server and Redis tests, the mutation check for the audit lease.
- **Migration:** [`docs/MIGRATION.md`](docs/MIGRATION.md): single node to multi-instance, step by step, with a rollback.
- **Engineering Reference:** [`docs/ENGINEERING_REFERENCE.md`](docs/ENGINEERING_REFERENCE.md), [`docs/MULTI_INSTANCE.md`](docs/MULTI_INSTANCE.md), [`docs/OUTBOX.md`](docs/OUTBOX.md), [`docs/IDENTITY_AND_SESSIONS.md`](docs/IDENTITY_AND_SESSIONS.md), [`docs/MFA.md`](docs/MFA.md)
- **Known Issues & History:** [`KNOWN_ISSUES.md`](KNOWN_ISSUES.md), [`DEVLOG.md`](DEVLOG.md)

---

## Production Readiness Checklist

- [x] Strict Clean Architecture boundaries with domain events and `IUnitOfWork` transactions
- [x] Short-lived JWTs + SHA-256 hashed refresh rotation with reuse detection + `TokenVersion` immediate revocation
- [x] Resource-aware authorization checks & domain self-approval guards
- [x] Shared-state rate limiting across instances, with credential policies failing closed and load-shedding policies failing open
- [x] Security headers and RFC 7807 `ProblemDetails`
- [x] Sessions with an absolute expiry, refresh-token families, cross-instance revocation, and a second factor (TOTP)
- [x] Transactional outbox with retry, backoff, dead-lettering and delivery receipts
- [x] Multi-instance audit sequencing under a lease held to commit
- [x] SHA-256 hash-chained `AuditLog` with integrity verification endpoint (`/api/audit-logs/verify`)
- [x] SQL Server `rowversion` optimistic concurrency (`409 Conflict`)
- [x] Correlation IDs, readiness/liveness health probes, and Prometheus `/metrics`
- [x] CI running vulnerability scan, unit tests, SQL Server 2022 concurrency tests, frontend typecheck/build, and Playwright E2E

## What I would still refuse to ship

Not a roadmap. These are the things I would not put in front of real users, in the order I would
fix them.

1. **Docker Compose starts, but its healthcheck lies.** The file parses and `docker compose up`
   works. The `api` healthcheck still calls `curl`, which the `aspnet:10.0` runtime image does not
   ship, so the container reports unhealthy forever. Nothing gates on it, so the deployment story
   stands, but the signal is false.
2. **The SPA serves security headers, and the tokens still live in `localStorage`.**
   `frontend/nginx.conf` now sets a CSP, `X-Frame-Options`, `X-Content-Type-Options`,
   `Referrer-Policy`, `Permissions-Policy` and HSTS. Residual: `style-src` needs `unsafe-inline`
   for the app's own style attributes, and one injected script can still read the refresh token
   out of `localStorage`.
3. **Redis is an authorization input with no authentication.** In Compose it is published on
   6379 with no `requirepass`. Write access to it re-enables revoked tokens and blocks every
   governance write by holding the chain lock.
4. **Rate limiting trusts a proxy list you have to configure.** `ForwardedHeaders` is wired
   first in the pipeline and nginx forwards `X-Forwarded-For` and `X-Forwarded-Proto`. Trust is
   explicit: with neither `KnownProxies` nor `KnownNetworks` set, the fallback trusts loopback and
   the private ranges, which is right for Compose and wrong for a TLS terminator you do not own.
5. **One hung writer blocks all governance writes.** The audit lease is held to commit with no
   fencing token and no forced break. A live-but-stuck transaction renews it indefinitely.
6. **Replay containment and the leaver path no longer depend on a store write that can fail.**
   Both save first and publish inside a catch, so the revocation commits even when the store
   refuses the markers. Residual: a total store outage still refuses the commit, because the audit
   row cannot be sealed without the chain lock, which fails closed by design.
7. **There is no external audit sink.** Hash chaining detects tampering; a DBA with write access
   can still rewrite the chain from `GENESIS`, and nothing off-box contradicts it.
8. **Recovering a dead letter is an unaudited manual `UPDATE`.** There is no replay endpoint, so
   the one recovery path a governance product needs most leaves no trace.
9. **Authorization rules are code, not configuration.** Every route gate and resource check comes
   from one policy catalogue (ADR 0011), so a new endpoint cannot be added without naming its
   policy. Changing a rule still means a deploy, and the rules are proved against EF InMemory and
   resource snapshots rather than SQL Server.
10. **The Redis implementation has never run in CI.** `RedisMultiInstanceTests` skips everywhere
    because no job provides a server, so the deployment configuration of the store is proven by a
    double that shares its interface and nothing else.arse.** The `api` service has a duplicated `redis` block
   spliced into its `depends_on`, so `docker compose up` fails before it starts anything. The
   deployment story in the README cannot be followed as written.
2. **The SPA is served without security headers, and the tokens live in `localStorage`.**
   `frontend/nginx.conf` sets no CSP and no `X-Frame-Options`. One injected script reads the
   refresh token and owns the account. The API sets headers; the document that holds the tokens
   does not.
3. **Redis is an authorization input with no authentication.** In Compose it is published on
   6379 with no `requirepass`. Write access to it re-enables revoked tokens and blocks every
   governance write by holding the chain lock.
4. **Rate limiting collapses behind a proxy.** The partition key is `RemoteIpAddress` and there
   is no `ForwardedHeaders` middleware, so behind the SPA proxy every user shares one budget and
   one client can lock out sign-in for the deployment.
5. **One hung writer blocks all governance writes.** The audit lease is held to commit with no
   fencing token and no forced break. A live-but-stuck transaction renews it indefinitely.
6. **Replay containment and the leaver path both depend on a store write that can fail.** A
   replay with Redis down returns 500 and does not revoke the account; a leaver that fails its
   post-commit publish leaves access tokens valid for up to 15 minutes.
7. **There is no external audit sink.** Hash chaining detects tampering; a DBA with write access
   can still rewrite the chain from `GENESIS`, and nothing off-box contradicts it.
8. **Recovering a dead letter is an unaudited manual `UPDATE`.** There is no replay endpoint, so
   the one recovery path a governance product needs most leaves no trace.
9. **Authorization is per-endpoint.** Role attributes plus handler checks, no policy layer, so a
   new endpoint is protected only if its author remembers. See ADR 0011.
10. **The Redis implementation has never run in CI.** `RedisMultiInstanceTests` skips everywhere
    because no job provides a server, so the deployment configuration of the store is proven by a
    double that shares its interface and nothing else.
