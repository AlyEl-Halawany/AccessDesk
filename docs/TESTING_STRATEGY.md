# Testing Strategy

AccessDesk uses a four-tier automated test pyramid so domain invariants, API security boundaries, relational concurrency, and browser workflows are all verified continuously.

## 1. Unit Tests (`tests/AccessDesk.UnitTests`)
- **Scope:** Pure domain state machine (`AccessRequest`, `ApplicationUser`, `AuditLog.ComputeHash`), FluentValidation rules, SoD conflict evaluation, and MediatR command handlers with mocked repositories and `IUnitOfWork`.
- **Speed & Isolation:** Zero database or network dependencies; runs in ~2 seconds.

## 2. API & Security Integration Tests (`tests/AccessDesk.IntegrationTests`)
- **Scope:** Full ASP.NET Core HTTP pipeline via `WebApplicationFactory<Program>` backed by isolated EF Core `InMemoryDatabase` per fixture.
- **Coverage:**
  - Multi-stage workflow (`Submit → Manager Approve → Owner Approve → Audit Log`)
  - Horizontal & vertical privilege escalation (`401`/`403` boundaries, IDOR prevention)
  - Self-approval rejection & unauthorized manager/owner rejection
  - Immediate JWT revocation on `Leaver` (`TokenVersion` invalidation returns `401`)
  - Refresh token SHA-256 hashing, rotation, and reuse-detection incident response
  - Append-only `AuditLog` enforcement + SHA-256 hash-chain tamper detection (modification and deletion)
  - Security headers, `ProblemDetails` error contracts, health endpoints (`/health/live`, `/health/ready`), and Prometheus `/metrics`

## 3. Relational SQL Server Concurrency Tests (`SqlServerConcurrencyTests`)
- **Scope:** Real SQL Server `rowversion` optimistic concurrency verification (`DbUpdateConcurrencyException` on simultaneous manager approvals).
- **Execution:** Opt-in via `ACCESSDESK_SQLSERVER_CONNECTION` locally and executed automatically in GitHub Actions against a SQL Server 2022 service container.

## 4. End-to-End Browser Tests (`frontend/e2e/`)
- **Scope:** Playwright Chromium tests verifying real login, request submission, multi-stage approvals, audit log verification, and JML flows against the running SPA + API.
