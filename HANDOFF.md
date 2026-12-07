# AccessDesk Handoff

## Current status

- **DONE** — Clean Architecture .NET 10 API with `DomainEvents`, `IUnitOfWork` (`EfUnitOfWork`), `DomainException` hierarchy, `Roles`/`AuditActions`/`EntityTypes` constants, and soft delete on `Application`/`SodConflict`.
- **DONE** — Short-lived JWTs (15m) with `TokenVersion` (`tv` claim) + `ITokenRevocationStore` immediate revocation on `Leaver` and `POST /api/auth/revoke-sessions`, plus SHA-256 hashed refresh rotation with reuse detection.
- **DONE** — Granular rate limiting (`login`, `auth-refresh`, `api-write`, global), security headers (`CSP`, `HSTS`, `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, `Cache-Control: no-store`), and RFC 7807 `ProblemDetails` with `correlationId`.
- **DONE** — Tamper-evident SHA-256 hash-chained `AuditLog` (`SequenceNumber`, `PreviousHash`, `RecordHash`, `Outcome`, `CorrelationId`) with `GET /api/audit-logs/verify` integrity checks and automated tamper-detection tests.
- **DONE** — Observability & resilience: `X-Correlation-Id` Serilog enrichment, `/health/live`, `/health/ready`, `/metrics` (Prometheus text), and idempotent `AccessExpiryService` with 3-attempt per-item retries and dead-letter tracking.
- **DONE** — External IdP seam (`IExternalIdentityProvider` / `OidcSettings`) and `GET /api/auth/providers`.
- **DONE** — Frontend UX upgrades: `AuditLogPage` hash-chain verification banner, `MyRequestsPage` filtering/sorting/stage stepper, `ApplicationsPage` SoD creation/soft-delete/flagged resolution queue, and updated Playwright E2E + screenshots.
- **DONE** — Engineering docs: `README.md`, `docs/adr/0001..0011`, `docs/FAILURE_MODES.md`, `docs/RUNBOOK.md`, `docs/THREAT_MODEL.md`, `docs/TESTING.md`, `docs/MIGRATION.md`, `docs/ENGINEERING_OVERVIEW.md`, `docs/ENGINEERING_REFERENCE.md`, `docs/MULTI_INSTANCE.md`, `docs/OUTBOX.md`, `docs/IDENTITY_AND_SESSIONS.md`, `docs/MFA.md`, `.github/CODEOWNERS`, `KNOWN_ISSUES.md`, `DEVLOG.md`.
- **DONE** — GitHub repository metadata/topics configured and CI workflow expanded with SQL Server 2022 service container, NuGet vulnerability scan, frontend typecheck/build, and Playwright E2E job; GitHub Actions run `47009078931` passed all 3 jobs on `main`.
- **DONE** — Transactional outbox: `OutboxMessages` and `OutboxDeliveryReceipts` are written in the same transaction as the state change by `EfUnitOfWork`; `OutboxProcessor` claims with a conditional update, retries with exponential backoff, dead-letters after the attempt budget, and `OutboxHealthCheck` degrades `/health/ready` on lag or dead letters. Review-invitation emails are delivered through it. See `docs/OUTBOX.md`.
- **PARTIAL** — `docker-compose.yml` (including optional `observability` Prometheus profile) is updated, but the file does not parse: a duplicated `redis` block sits inside the `api` service's `depends_on`. `docker compose up` fails on it. Documentation-only pass found this; it is not fixed.
- **DONE** — Documentation set on `docs/engineering-set`, branching off `feat/transactional-outbox` (`e352d91`): a failure mode catalogue, ADRs 0007 to 0011 (and 0002/0005/0006 revised against the code), a rewritten runbook with recovery procedures, a design-specific threat model replacing the STRIDE table, a testing document that names what each engine proves, a step-by-step migration to multi-instance, and a "what I would still refuse to ship" section in the README. Every claim was checked against the code; where the code and an existing document disagreed, the document was corrected. No application code changed and no test run was performed, so the counts in the verification section below are from earlier sessions.
- **DONE** — Multi-instance readiness: token revocation, rate limiting and audit-chain sequencing now run on shared state (`IDistributedStateStore`, Redis in deployment, in-process store otherwise). The audit chain is sealed under a lease held until the transaction commits. `/health/ready` gains a `distributed_state` check that separates process-local, reachable and unreachable shared state. See `docs/MULTI_INSTANCE.md`.
- **DONE** — Identity and session security beyond JWT: `UserSession` rows with the session id in the access token (`sid`), refresh-token families with atomic rotation and reuse detection that holds across instances, session listing and revocation for users and administrators (audited), forced logout that kills the refresh family and the access token on every instance, a real OpenID Connect provider behind the existing seam with local Identity kept as the default, and a second-factor flow with a real TOTP implementation and a mock. See `docs/IDENTITY_AND_SESSIONS.md` and `docs/MFA.md`.
- **DONE** — Resource-level authorization: a policy layer in `AccessDesk.Application.Authorization` answers every authorization question about a specific principal and a specific resource. A manager approves only requests from their own direct reports, an application owner only requests for applications they own, the self-approval and self-review guards are requirements in the same layer, and a security administrator's override is a named, narrow path recorded on the audit entry as an administrative override. Handlers and read paths authorize the row they loaded; route gates are generated from the rules, so they cannot drift. The rules are asserted as a specification table with no web host and no database. See `docs/AUTHORIZATION.md` and `docs/adr/0011-resource-aware-authorization.md`.
- **DONE** — Schema delete topology: `RefreshTokens` is reachable from `AspNetUsers` by exactly one cascade path, through `UserSessions`, and the token's own `UserId` is `ON DELETE NO ACTION`. The `AddUserSessionsAndRefreshTokenFamilies` migration was amended in place (it could not run on SQL Server, so no fresh database could build), and `SqlServerMigrationCascadePathTests` now fails on a second cascade path in the generated DDL without needing a server. See `docs/IDENTITY_AND_SESSIONS.md`.
- **TODO** — Verify `docker compose --profile observability up --build` on a host with Docker installed.

## Next task

Fix `docker-compose.yml` (the `api` service has a duplicated `redis` block inside `depends_on`, so
the file is invalid YAML), then run `docker compose --profile observability up --build` on a
Docker-enabled host to verify multi-container startup (`sqlserver`, `redis`, `mailhog`, `api`,
`frontend`, `prometheus`). Relevant files are `docker-compose.yml` and `docs/prometheus.yml`.

After that, the two defects with the most security weight are in `KNOWN_ISSUES.md`:
security headers on the SPA (`frontend/nginx.conf`) and `ForwardedHeaders` behind a proxy.

## Known issues and limitations

- `docker-compose.yml` is invalid YAML and cannot be started. See `KNOWN_ISSUES.md` item 1.
- Defects found while writing the documentation are listed in `KNOWN_ISSUES.md` under
  "Defects found while writing the documentation (2026-12-07)": the Compose file, the missing SPA
  security headers, the missing `ForwardedHeaders`, the leaver path's unpublished session markers,
  the 500-instead-of-503 mapping for an unreachable store, the MFA audit row written in a second
  transaction, the outbox metric names, and replay containment depending on Redis.
- Shared state is Redis-backed, but the Redis implementation is unverified without a server: `RedisMultiInstanceTests` is skipped unless `ACCESSDESK_REDIS_CONNECTION` is set. The multi-instance guarantees are proven against the in-process store shared by two service containers, which is not Redis.
- Without `DistributedState:RedisConnectionString` the API still runs, on process-local state; `/health/ready` reports `distributed_state: Degraded` and the deployment must stay single-instance.
- Hash chaining provides tamper evidence inside SQL Server, not absolute DBA-proof immutability; production requires external WORM/SIEM log retention.
- `MailKit` email delivery logs a warning and `/health/ready` reports `smtp: Degraded` when MailHog is not running locally; core governance flows remain unaffected.
- `vite build` reports a chunk-size advisory (~838 kB minified) due to Recharts.

## Verification evidence

- **The cascade-path fix was verified without a server.** `dotnet ef migrations script` was generated for SQL Server and the DDL inspected: `AspNetUsers -> UserSessions` and `UserSessions -> RefreshTokens` are `ON DELETE CASCADE`, `AspNetUsers -> RefreshTokens` is `NO ACTION`, and the amended migration drops the direct cascade before it adds the session path. The gated SQL Server tests still skip on this host, so the script was read, not executed. `dotnet build AccessDesk.slnx` (this session, .NET SDK 10.0.404 on Linux): 0 warnings, 0 errors. `dotnet test` (no SQL Server, no Redis): 156 unit tests and 81 integration tests passed, 7 skipped (3 SQL Server, 4 Redis). The five new unit tests fail on the pre-fix tree with the two paths named, which is how the check was shown to catch the defect.
- **The documentation pass did not run the suite.** It had no .NET SDK, so every statement in
  `docs/` about test coverage is read from the tests, not observed. The counts below are from the
  sessions that did run it.
- `dotnet build AccessDesk.slnx` (this session, .NET SDK 10.0.404 on Linux): 0 warnings, 0 errors.
- `dotnet test AccessDesk.slnx` (resource-level authorization, no SQL Server, no Redis): 149 unit tests and 72 integration tests passed, 7 skipped (3 SQL Server, 4 Redis). Baseline on `feat/transactional-outbox` at `e352d91`: 84 unit and 65 integration passed, 7 skipped. The authorization work adds 65 unit tests (a 48-row specification table plus the engine and catalogue invariants) and 7 HTTP-boundary tests.
- `dotnet test AccessDesk.slnx` (identity and session work, no SQL Server, no Redis): 84 unit tests and 65 integration tests passed, 7 skipped (3 SQL Server, 4 Redis). Baseline on `feat/transactional-outbox`: 74 unit and 48 integration passed, 7 skipped.
- The refresh-family, reuse-detection and forced-logout claims are proven by `RefreshTokenFamilyMultiInstanceTests` against two service containers sharing one SQLite database (real transactions, real conditional update) and one shared-state store; the OIDC claims by `OidcSignInIntegrationTests` against a stub provider that serves real discovery, a real JWKS and RS256-signed tokens over HTTP; the MFA claims by `MfaIntegrationTests`. What none of them prove is listed in `docs/IDENTITY_AND_SESSIONS.md`.
- `dotnet test AccessDesk.slnx` (multi-instance session, no SQL Server, no Redis): 74 unit tests and 48 integration tests passed, 7 skipped (3 SQL Server, 4 Redis). Before the multi-instance work on `feat/transactional-outbox`: 74 unit and 28 integration passed, 3 skipped.
- `dotnet test AccessDesk.slnx` (outbox session, no SQL Server available): 74 unit tests and 28 integration tests passed, 3 skipped — the pre-existing `SqlServerConcurrencyTests` plus the two `SqlServerOutboxTests`, which need `ACCESSDESK_SQLSERVER_CONNECTION`. Baseline before the outbox work on `fix/review-findings`: 39 unit, 22 integration, 1 skipped.
- Outbox transaction, dedupe-index and claim tests run against SQLite in-memory (`OutboxTransactionTests`), which is a real relational engine with real transactions; the SQL Server variants are present but skipped here.
- EF Core migration `AddTransactionalOutbox` generated and reviewed; it has not been applied to a live SQL Server from this host.

- `dotnet build AccessDesk.slnx`: 0 warnings, 0 errors (when offline NuGet vulnerability feed is reachable, `NU1900` does not appear; 0 code warnings/errors).
- `dotnet test AccessDesk.slnx` (with `ACCESSDESK_SQLSERVER_CONNECTION` targeting `localhost\SQLEXPRESS`): 31 unit tests (including `AuditLog_ComputeHash_MatchesAfterSqlServerUnspecifiedKindRoundTrip`) and 22 integration tests (including `SqlServerConcurrencyTests`, `SecurityBoundaryIntegrationTests`, `AuditIntegrityIntegrationTests`, `GovernanceWorkflowIntegrationTests`) verified.
- Clean database migration (`dotnet ef database drop --force` + `dotnet ef database update`) verified against `localhost\SQLEXPRESS` (`AccessDeskDb`).
- `cd frontend; npm run typecheck; npm run build`: passed with 0 TypeScript/build errors.
- Playwright E2E (`npm run test:e2e`) and screenshot capture (`npm run capture:screenshots`) verified against live API + SQL Server Express + Vite.

## Repository map

- `src/AccessDesk.Domain/` — entities, enums, constants (`Constants/DomainConstants.cs`), exceptions (`Exceptions/DomainException.cs`), domain events (`Events/DomainEvents.cs`), repository & `IUnitOfWork` contracts.
- `src/AccessDesk.Application/` — MediatR commands/queries, `ValidationBehavior`, event handlers (`AccessRequests/EventHandlers/DomainEventHandlers.cs`), security/telemetry interfaces (`Common/Interfaces/SecurityAndTelemetryContracts.cs`).
- `src/AccessDesk.Infrastructure/` — `AccessDeskDbContext`, `EfUnitOfWork`, migrations, `TokenService`, `TokenRevocationStore`, `PrometheusMetricsCollector`, `AccessDeskHealthChecks`, `AccessExpiryService`, repositories.
- `src/AccessDesk.Api/` — composition root (`Program.cs`), controllers, `CorrelationAndMetricsMiddleware`, `SecurityHeadersMiddleware`, `GlobalExceptionMiddleware`.
- `tests/AccessDesk.UnitTests/` — domain state machine, SoD, audit hash, and handler unit tests.
- `tests/AccessDesk.IntegrationTests/` — `WebApplicationFactory` functional, security boundary, audit tamper-detection, and real SQL Server `rowversion` concurrency tests.
- `frontend/src/` — React 19 SPA (`App.tsx`, `Layout.tsx`, `AuditLogPage.tsx`, `MyRequestsPage.tsx`, `ApplicationsPage.tsx`, `JmlPage.tsx`, etc.).
- `frontend/e2e/governance-workflow.test.mjs` — Playwright E2E test covering RBAC route guards, multi-stage approvals, and audit chain verification.
- `docs/OUTBOX.md` — outbox design, idempotency model, and which claim is proven against which engine.
- `docs/AUTHORIZATION.md` — the authorization model, the rule table, the rules that were guessed at, and what is not proved.
- `docs/` — `adr/0001..0011`, `FAILURE_MODES.md`, `RUNBOOK.md`, `THREAT_MODEL.md`, `TESTING.md`, `MIGRATION.md`, `MULTI_INSTANCE.md`, `OUTBOX.md`, `IDENTITY_AND_SESSIONS.md`, `MFA.md`, `ENGINEERING_OVERVIEW.md`, `ENGINEERING_REFERENCE.md`, `prometheus.yml`, `screenshots/`.
- `.github/workflows/ci.yml` — backend build/vuln-scan/unit/SQL-integration, frontend typecheck/build, and Playwright E2E jobs.

## Architecture and dependencies

```mermaid
flowchart LR
  Web[React 19 SPA] -->|HTTP + JWT + X-Correlation-Id| API[AccessDesk.Api]
  API --> APP[AccessDesk.Application]
  API --> INF[AccessDesk.Infrastructure]
  APP --> DOM[AccessDesk.Domain]
  INF --> APP
  INF --> SQL[(SQL Server)]
```

## Access request status flow

```mermaid
stateDiagram-v2
  [*] --> PendingManager: employee submits
  [*] --> FlaggedForReview: nonblocking SoD conflict
  FlaggedForReview --> PendingManager: SecurityAdmin clears
  FlaggedForReview --> Rejected: SecurityAdmin rejects
  PendingManager --> PendingOwner: manager approves
  PendingManager --> Rejected: manager rejects
  PendingOwner --> Approved: owner approves
  PendingOwner --> Rejected: owner rejects
  PendingManager --> Cancelled: requester cancels
  PendingOwner --> Cancelled: requester cancels
  FlaggedForReview --> Cancelled: requester cancels
  Approved --> Expired: expiry worker / review revoke / leaver
```

## Environment notes

- Host: Windows 11, .NET SDK `10.0.404`, Node `26.13.1`, npm `11.20.0`, SQL Server Express `localhost\SQLEXPRESS`.
- API HTTP port: `5201` (`--launch-profile http`); Vite dev port: `5173`; Compose ports: frontend `3000`, API `5000`, MailHog `8025`, Prometheus (profile `observability`) `9090`.
- Demo accounts (Development only): `admin@accessdesk.dev` / `Admin@123!`; `alice@accessdesk.dev` / `Manager@123!`; `bob@accessdesk.dev` / `Owner@123!`; `charlie@accessdesk.dev`, `diana@accessdesk.dev`, `evan@accessdesk.dev` / `Employee@123!`.

## Working agreement for future AI agents

- Always read `AGENTS.md` and `HANDOFF.md` before making changes, and update both files regularly as you complete milestones or uncover new issues.

- `dotnet test AccessDesk.slnx` (governance domain at scale, branch `feat/domain-scale` rebased onto `b906943`, no SQL Server, no Redis): 223 unit tests and 116 integration tests passed, 7 skipped (3 SQL Server, 4 Redis). The work adds 20 unit and 5 integration tests over the `b906943` baseline of 203 and 111, plus the SCIM suite's 9. The Playwright job needs an API and a SQL Server, so it was not run on this host; `npm ci`, `npm run typecheck` and `npm run build` were run and pass.
