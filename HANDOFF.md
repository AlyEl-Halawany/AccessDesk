# AccessDesk Handoff

## Active continuation (2026-12-03)

Antigravity's latest committed baseline is `1f7175f feat(governance): add domain events, UnitOfWork, hash-chained audit, JWT revocation, and observability`. This continuation is still uncommitted. Earlier uncommitted changes and tests were reviewed and preserved.

### Work completed in this continuation

- Fixed Unit of Work event timing: events collected in `ExecuteInTransactionAsync` now dispatch after relational commit. Added an ordering integration test.
- Removed the Domain project's MediatR dependency. Domain events are plain types; Application adapts them to MediatR notifications through `IDomainEventDispatcher`.
- Replaced the broken InMemory-provider audit integration test with coverage for valid chain verification and append-only update/delete rejection; domain tests check hash sensitivity to payload changes.
- Moved legacy audit hash-chain backfill out of Development-only seeding. API startup now backfills legacy rows after migration in all non-Testing environments and before serving requests.
- Added a Playwright end-to-end request flow for employee submission, manager approval, owner approval, and active grant visibility. Added actionable approval failure feedback in the UI.
- Configured a GitHub Actions SQL Server 2022 job to run the SQL rowversion check and browser workflow. The workflow has not yet been pushed/run, so CI behavior is pending verification.
- Replaced inaccurate testing-strategy claims and added an engineering overview; updated ADRs, README, and `AGENTS.md` to state delivery and scaling limits accurately.

### Verification in this continuation

- `dotnet build AccessDesk.slnx --configuration Release -m:1`: passed, 0 errors. NuGet vulnerability feed could not be reached during restore (`NU1900` warnings).
- `dotnet test AccessDesk.slnx --no-build --configuration Release --verbosity normal`: passed; 30 unit tests passed; 20 integration tests passed; one SQL Server concurrency test skipped because `ACCESSDESK_SQLSERVER_CONNECTION` was unset.
- `cd frontend && npm run build`: passed; Vite reports its existing >500 kB chunk advisory.
- `node --check frontend/e2e/governance-workflow.test.mjs`: passed. The browser test itself has not run locally because neither the SQL Server instance nor Docker is available in this session.
- GitHub Actions run `47004842117` passed all three jobs: backend build/tests, frontend build, and SQL Server/browser governance. The SQL Server migration/startup and rowversion check ran; Playwright completed the request/manager/owner approval flow. The screenshot script regenerated all ten captures from the SQL-backed Development app, uploaded them as `readme-screenshots`, and the PNGs were reviewed and copied into `docs/screenshots/`.
- The SQL workflow starts against a fresh database, so it verifies the migration/startup path but has not yet exercised hash backfill against a populated pre-chain legacy database.

## Current project boundaries

- The API migrates a relational database at startup, seeds only in Development, and backfills legacy audit chain values before serving requests. The latest GitHub SQL Server job verified startup/migrations on a fresh SQL Server 2022 database; the populated legacy-row backfill scenario remains unverified.
- Standard API integration tests use EF Core InMemory; they do not prove SQL transaction, constraint, or rowversion behavior.
- CI's SQL Server, Playwright, screenshot capture/upload, backend, and frontend jobs passed on run `47004842117`.
- Compose is unverified. The local environment recorded in this handoff has no usable Docker command and could not connect to `localhost\\SQLEXPRESS`.
- Domain events use in-process MediatR dispatch after commit; there is no durable outbox. A crash after commit can lose downstream side effects.
- Audit chaining detects partial edits/reordering but a database administrator can rewrite the full chain. Audit sequence locking and token-revocation cache state are process-local, so multi-instance use requires shared coordination/storage.
- Short-lived access JWTs are not immediately revoked when refresh tokens are revoked; they remain usable until expiry except where token-version validation invalidates them.
- SMTP/MailHog unavailability degrades email delivery but should not block governance state changes.

## Next steps

1. Verify audit hash backfill against a SQL Server database containing pre-chain legacy audit rows.
2. Expand authorization-negative tests and establish shared token revocation/audit sequence coordination before considering multi-instance deployment.
3. Add durable event delivery before relying on domain-event side effects in a production deployment.

## Repository map

- `src/AccessDesk.Domain/` — entities, workflow transitions, events, repository contracts.
- `src/AccessDesk.Application/` — use cases, validators, event dispatch abstraction/adaptation.
- `src/AccessDesk.Infrastructure/` — EF mappings/migrations, repositories, Identity/JWT/mail, audit initialization, worker.
- `src/AccessDesk.Api/` — composition root, controllers, policies, middleware, health/metrics.
- `tests/` — domain/application unit tests, InMemory HTTP integration tests, opt-in SQL Server concurrency test.
- `frontend/src/` — React SPA; `frontend/e2e/` contains Playwright browser assertions; `frontend/capture-screenshots.mjs` captures docs images.
- `docs/` — ADRs, STRIDE threat model, testing strategy, runbook, engineering overview, screenshots.
- `.github/workflows/ci.yml` — backend/frontend CI plus SQL Server/browser workflow.
- Root guidance: `AGENTS.md`, `README.md`, `KNOWN_ISSUES.md`, `DEVLOG.md`.

## Local commands

```powershell
dotnet build AccessDesk.slnx
dotnet test AccessDesk.slnx
cd frontend
npm ci
npm run build
npm run test:e2e # API and Vite must already be running; Playwright Chromium required
```

Configure SQL Server with `ConnectionStrings__DefaultConnection`; configure JWT signing material through user-secrets or `Jwt__Secret`. Never commit `appsettings.Development.json`, credentials, or signing keys.
