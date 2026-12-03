# AccessDesk

[![CI](https://github.com/AlyEl-Halawany/AccessDesk/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/AlyEl-Halawany/AccessDesk/actions/workflows/ci.yml)

AccessDesk is an identity governance app built with .NET 10, SQL Server, and React.
<br>Employees request time-bound access; managers and application owners review each request.
<br>SoD controls, lifecycle events, access reviews, expiry, and audit search govern that access.

| Dashboard | Approval inbox |
|---|---|
| ![AccessDesk dashboard](docs/screenshots/dashboard-redesigned.png) | ![Manager approval inbox](docs/screenshots/approval-inbox-redesigned.png) |

This is a portfolio-scale implementation and is not production-ready or compliance-certified.

<details>
<summary>View eight more application screens</summary>

| Screen | Screenshot |
|---|---|
| Login | ![Login](docs/screenshots/login-redesigned.png) |
| New request | ![New request](docs/screenshots/new-request-redesigned.png) |
| Application-owner inbox | ![Application-owner inbox](docs/screenshots/approval-inbox-owner-redesigned.png) |
| My access | ![My access](docs/screenshots/my-access-redesigned.png) |
| Audit log | ![Audit log](docs/screenshots/audit-log-redesigned.png) |
| Applications and SoD | ![Applications and SoD](docs/screenshots/applications-redesigned.png) |
| JML console | ![JML console](docs/screenshots/jml-console-redesigned.png) |
| Access reviews | ![Access reviews](docs/screenshots/access-reviews-redesigned.png) |

</details>

## Contents

- [What it does](#what-it-does)
- [Governance concepts](#governance-concepts)
- [Screenshots](#screenshots)
- [Architecture](#architecture)
- [Authentication and approval flow](#authentication-and-approval-flow)
- [Audit and concurrency](#audit-and-concurrency)
- [Technology stack](#technology-stack)
- [Local setup](#local-setup)
- [Build and tests](#build-and-tests)
- [Design decisions](#design-decisions-and-tradeoffs)
- [Security considerations](#security-considerations-and-future-improvements)
- [Repository map](#repository-map)

## What it does

| Capability | Behavior |
|---|---|
| Access requests | Employees submit an application, level, duration, and justification (minimum 20 characters). |
| Two-stage approval | Manager approval, then application-owner approval, with required rejection reasons. |
| SoD | Blocking rules reject the submission; non-blocking rules flag it for SecurityAdmin review. |
| Time-bound grants | Approved access expires; a background worker records expiry and notifies the user. |
| JML | Joiners create accounts; movers reassign managers; leavers lose active grants and refresh sessions. |
| Access reviews | SecurityAdmin launches campaigns; managers confirm or revoke assigned entitlements. |
| Audit | SecurityAdmin searches an append-only log of security-relevant actions. |
| Session security | Short-lived JWTs, rotating hashed refresh tokens with reuse detection, login throttling, and account lockout. |

Role boundaries: **Employee** requests and views own access; **Manager** and **AppOwner** approve their steps; **SecurityAdmin** manages applications, SoD, reviews, JML, and audit search.

## Governance concepts

- **IAM** controls who can sign in and which roles they hold. AccessDesk uses ASP.NET Core Identity, JWTs, and role-based API policies.
- **IGA** governs why access is needed, who approved it, how long it remains active, and whether it should be reviewed or revoked.
- **RBAC** assigns user capabilities through Employee, Manager, AppOwner, and SecurityAdmin roles.
- **SoD** prevents conflicting access combinations, such as administering payroll and independently auditing financial records.
- **JML** models employee joiner, mover, and leaver changes; a leaver loses active grants and refresh sessions.
- **Access certification** asks reviewers to confirm or revoke active entitlements on a campaign schedule.
- **Auditability** makes security actions searchable and SHA-256 hash chained. App paths reject ordinary audit edits/deletes; database administrators can still rewrite a complete chain.

## Screenshots

Captures of the running Development UI are stored in [`docs/screenshots/`](docs/screenshots/). They were generated with Playwright against SQL Server-backed data, not mocked fixtures. Screenshots cover Employee, Manager, AppOwner, and SecurityAdmin experiences.

Recreate them after the API (`http://localhost:5201`) and Vite app (`http://localhost:5173`) are running:

```powershell
cd frontend
npm ci
npx playwright install chromium
npm run capture:screenshots
```

The script signs in with Development demo accounts and writes PNG files to `docs/screenshots/`.

## Architecture

Clean Architecture keeps business rules independent of HTTP and persistence. Dependencies point inward: Application depends on Domain contracts; Infrastructure implements them; the API is the composition root. The React SPA talks to the API over HTTP with JWT bearer tokens.

```mermaid
flowchart LR
  SPA[React 19 + TypeScript] -->|HTTP / JWT| API[AccessDesk.Api]
  API --> APP[AccessDesk.Application]
  API --> INF[AccessDesk.Infrastructure]
  APP --> DOM[AccessDesk.Domain]
  INF --> DOM
  INF --> DB[(SQL Server)]
  INF --> SMTP[SMTP / MailHog]
```

### Data model

```mermaid
erDiagram
  ApplicationUser ||--o{ AccessRequest : requests
  ApplicationUser ||--o{ Application : owns
  ApplicationUser o|--o{ ApplicationUser : manages
  Application ||--o{ AccessRequest : protects
  AccessRequest ||--o{ AuditLog : records
  AccessRequest ||--o{ AccessReviewItem : reviewed
  AccessReview ||--o{ AccessReviewItem : contains
  ApplicationUser ||--o{ RefreshToken : receives
  ApplicationUser ||--o{ Notification : receives
  Application ||--o{ SodConflict : first_application
  Application ||--o{ SodConflict : second_application
```

`AccessRequest` stores the requested level, justification, duration, status, approvers/timestamps, and SQL Server `rowversion`. `RefreshToken` stores a SHA-256 digest, never the raw bearer token. Audit records chain each SHA-256 hash to its predecessor. This detects partial edits and row reordering; an administrator with direct database access could recompute the full chain.

## Authentication and approval flow

Identity hashes passwords. Access tokens are short-lived JWTs. Refresh rotates a random token in a database transaction; only its hash is stored. Reuse of a revoked token revokes the user's other active refresh tokens. Login is limited to five attempts per IP per minute; Identity locks an account after five failed password checks.

```mermaid
stateDiagram-v2
  [*] --> PendingManager: employee submits
  PendingManager --> PendingOwner: manager approves
  PendingManager --> Rejected: manager rejects
  PendingOwner --> Approved: owner approves
  PendingOwner --> Rejected: owner rejects
  PendingManager --> Cancelled: requester cancels
  PendingOwner --> Cancelled: requester cancels
  Approved --> Expired: expiry worker
  PendingManager --> FlaggedForReview: nonblocking SoD conflict
  PendingOwner --> FlaggedForReview: nonblocking SoD conflict
  FlaggedForReview --> PendingManager: SecurityAdmin clears conflict
  FlaggedForReview --> Rejected: SecurityAdmin rejects conflict
```

A blocking SoD rule rejects the submission. A nonblocking rule flags it for SecurityAdmin review. The sample rule pairs Payroll Admin and Financial Audit Admin access.

## Audit and concurrency

Audit search and chain verification are restricted to SecurityAdmin. The repository exposes add/search, the API exposes GET only, and `AccessDeskDbContext` rejects tracked updates/deletes. Hash chaining detects tampering, but is not immutable storage against a privileged database operator. The sequence allocation lock is process-local.

SQL Server generates a new `rowversion` for each access-request update. A stale concurrent approval produces HTTP 409 ProblemDetails. An opt-in SQL Server test verifies the second update fails.

## Technology stack

- **Backend:** ASP.NET Core / .NET 10, C# (nullable enabled), EF Core 10.0.13, SQL Server, ASP.NET Core Identity.
- **Application:** MediatR 12.4.1, FluentValidation 11.11, Serilog, JWT bearer, MailKit 5.
- **Frontend:** React 19, TypeScript 7, Vite 8, React Router 7, TanStack Query 5, Tailwind 4, Recharts 3, Lucide icons.
- **Tests:** xUnit 2, Moq, FluentAssertions, WebApplicationFactory, EF InMemory, SQL Server rowversion test, and Playwright browser flow.
- **Tooling:** local `dotnet-ef` 10.0.13, Docker Compose (unverified), GitHub Actions (.NET 10, Node 22), Playwright screenshots and E2E.

## Local setup

Prerequisites: .NET 10 SDK, Node.js LTS/npm, and SQL Server Express/LocalDB (or Docker for Compose).

### Configure database and JWT

Copy `src/AccessDesk.Api/appsettings.Development.example.json` to `src/AccessDesk.Api/appsettings.Development.json` (the latter is git-ignored). Update `ConnectionStrings:DefaultConnection` for your SQL Server, or override it with `ConnectionStrings__DefaultConnection`. The template uses LocalDB:

```text
Server=localhost\SQLEXPRESS;Database=AccessDeskDb;Trusted_Connection=True;MultipleActiveResultSets=true;TrustServerCertificate=True
```

Keep development settings and signing keys out of Git. Store a local signing key with user-secrets:

```powershell
dotnet user-secrets init --project src/AccessDesk.Api
dotnet user-secrets set "Jwt:Secret" "Replace-With-A-Local-Secret-At-Least-32-Chars" --project src/AccessDesk.Api
```

The example keeps `Jwt:Secret` empty so the signing key must be set locally; user-secrets overrides Development JSON configuration.

### Run the API

```powershell
dotnet tool restore
dotnet ef database update --project src/AccessDesk.Infrastructure --startup-project src/AccessDesk.Api
dotnet run --project src/AccessDesk.Api --launch-profile http
```

The API listens at `http://localhost:5201`. Swagger is `/swagger`, health is `/health`. Startup migrates in non-Testing environments and seeds demo data only in Development.

### Run the frontend

```powershell
cd frontend
npm ci
npm run dev
```

Vite serves `http://localhost:5173` and proxies `/api` to port 5201.

### Docker Compose

In PowerShell, provide local-only values first (Compose rejects missing values):

```powershell
$env:MSSQL_SA_PASSWORD = Read-Host "Local SQL Server SA password"
$env:JWT_SECRET = Read-Host "Local JWT signing secret (32+ characters)"
docker compose up --build
Remove-Item Env:MSSQL_SA_PASSWORD, Env:JWT_SECRET
```

Compose exposes frontend `http://localhost:3000`, API `http://localhost:5000`, SQL Server on 1433, and MailHog UI on 8025. Compose configuration not yet verified.

### Development demo accounts

These accounts are seeded only in Development. Do not reuse their passwords elsewhere.

| Role | Email | Password |
|---|---|---|
| SecurityAdmin | `admin@accessdesk.dev` | `Admin@123!` |
| Manager | `alice@accessdesk.dev` | `Manager@123!` |
| AppOwner | `bob@accessdesk.dev` | `Owner@123!` |
| Employee | `charlie@accessdesk.dev` | `Employee@123!` |
| Employee | `diana@accessdesk.dev` | `Employee@123!` |
| Employee | `evan@accessdesk.dev` | `Employee@123!` |

The login page shows autofill buttons only when running Vite in development mode; production builds omit the buttons and demo credentials.

## Build and tests

```bash
dotnet build AccessDesk.slnx
dotnet test AccessDesk.slnx
cd frontend && npm ci && npm run build
```

The default API integration tests use EF InMemory. For the SQL Server rowversion test, set `ACCESSDESK_SQLSERVER_CONNECTION` and run:

```powershell
$env:ACCESSDESK_SQLSERVER_CONNECTION = "Server=localhost\SQLEXPRESS;Database=AccessDeskDb;Trusted_Connection=True;TrustServerCertificate=True"
dotnet test tests/AccessDesk.IntegrationTests/AccessDesk.IntegrationTests.csproj
```

The Playwright governance flow requires a running Development API and Vite server, plus Chromium:

```bash
cd frontend && npm ci && npx playwright install chromium && npm run test:e2e
```

GitHub Actions is configured to provision SQL Server 2022, run the rowversion test, and exercise this browser flow. Verify the latest run before treating that new job as a passing check.

## Design decisions and tradeoffs

- **Clean Architecture:** isolates business rules and makes provider swaps/test doubles possible; it adds project and mapping boundaries.
- **MediatR:** makes use cases and validation explicit; it adds indirection, so simple reads remain direct.
- **Refresh-token rotation:** limits replay and enables revocation; an already-issued access JWT remains valid until expiry.
- **Hash-chained audit:** app controls prevent ordinary mutation and the SHA-256 chain detects partial changes; a privileged database operator can still rewrite the complete chain.
- **Domain events:** events are dispatched in-process after commit; there is no transactional outbox, so a crash can lose side effects.
- **Rowversion:** detects stale approvals without long-held locks; a conflicting client must reload and retry.

## Security considerations and future improvements

This is a learning project, not a production deployment. Production use would need external identity/MFA, managed secrets, operational monitoring, backup and retention policies, database-level immutable audit storage, and an HRIS integration. SMTP is local MailHog; campaign persistence succeeds even when SMTP is unavailable.

Access JWTs are stateless and remain usable until their short expiry even after refresh-token revocation or leaver processing.

Next engineering steps: verify the SQL Server and browser workflow on GitHub Actions; add broader negative authorization coverage; add durable event delivery and distributed revocation/audit sequencing before multi-instance use; integrate external identity, tenant-aware administration, and immutable external audit retention.

## Repository map

| Path | Role |
|---|---|
| `src/AccessDesk.Domain/` | Entities, enums, state transitions, repository contracts |
| `src/AccessDesk.Application/` | MediatR use cases, validators, pipeline behavior |
| `src/AccessDesk.Infrastructure/` | EF mappings/migrations, Identity/JWT/mail, expiry worker |
| `src/AccessDesk.Api/` | Controllers, auth policy, middleware, composition root |
| `tests/` | Unit tests and WebApplicationFactory integration tests |
| `frontend/` | React SPA |
| `frontend/capture-screenshots.mjs` | Playwright captures for README images |
| `docs/screenshots/` | Login, dashboard, request, manager/owner approvals, access, apps/SoD, audit, JML, reviews |
| `.github/workflows/ci.yml` | Backend/frontend build, InMemory API tests, SQL Server rowversion check, and Playwright browser workflow |
| `docs/TESTING_STRATEGY.md` | Test tiers, exact commands, and CI boundaries |
| `docs/adr/` | Architecture decision records |
| `docs/SECURITY_THREAT_MODEL.md` | STRIDE review and residual risks |
| `docs/RUNBOOK.md` | Local operations and failure response |
| `HANDOFF.md` | Session status, verification, and known blockers |

Additional engineering notes: [`DEVLOG.md`](DEVLOG.md), [`KNOWN_ISSUES.md`](KNOWN_ISSUES.md), [Engineering Overview](docs/ENGINEERING_OVERVIEW.md), [`AGENTS.md`](AGENTS.md).
