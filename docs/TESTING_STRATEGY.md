# Testing Strategy

AccessDesk tests domain rules, the API pipeline, selected SQL Server behavior, and one browser workflow. The provider and runtime used by each test tier matter: EF Core InMemory tests do not prove relational SQL behavior.

## Unit tests

`tests/AccessDesk.UnitTests` exercises domain transitions, audit hash calculation, validators, SoD rules, and application handlers with mocked dependencies. Run with `dotnet test tests/AccessDesk.UnitTests/AccessDesk.UnitTests.csproj`.

## API integration tests

`tests/AccessDesk.IntegrationTests` uses `WebApplicationFactory<Program>` and EF Core InMemory to exercise HTTP routes, authorization, security middleware, request workflows, audit behavior, and observability endpoints. These tests do not verify SQL constraints, transactions, or rowversion behavior.

Run with `dotnet test tests/AccessDesk.IntegrationTests/AccessDesk.IntegrationTests.csproj`.

## SQL Server test

`SqlServerConcurrencyTests` verifies that a stale approval save raises `DbUpdateConcurrencyException` using SQL Server `rowversion`. It is opt-in locally through `ACCESSDESK_SQLSERVER_CONNECTION`. The `governance-e2e` GitHub Actions job provisions SQL Server 2022, starts the API so migrations and Development seed data are applied, then runs this test against that database.

## Browser end-to-end test

`frontend/e2e/governance-workflow.test.mjs` uses Playwright Chromium against the running Vite SPA and SQL-backed API. It signs in as the seeded employee, submits a request, completes manager and application-owner approvals, and checks the resulting grant in the employee's access page. Run it with `cd frontend && npm ci && npx playwright install chromium && npm run test:e2e` while the API and Vite development server are running. The GitHub Actions `governance-e2e` job provisions SQL Server and runs this flow.

## Screenshot capture

`frontend/capture-screenshots.mjs` captures the UI for the README; it is a visual capture utility, not an assertion-based test. It requires the Development API and Vite app with seeded demo accounts. Compose remains unverified in the current development environment.

## CI boundaries

The `backend` job builds the solution and runs unit plus InMemory-backed integration tests. The `frontend` job runs the TypeScript/Vite production build. The separate `governance-e2e` job exercises SQL Server rowversion and the browser workflow. A passing CI run proves behavior only for these test paths; it does not establish production deployment readiness, multi-instance consistency, or comprehensive authorization coverage.
