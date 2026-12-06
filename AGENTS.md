# AccessDesk Agent Rules

## Project summary
AccessDesk is an enterprise Identity Governance and Administration (IGA) platform for requesting and governing application access.
It implements two-stage manager/owner approvals, SoD controls, JML lifecycle events, access reviews, expiry, and hash-chained audit logs.
The repository contains a .NET 10 Clean Architecture API and a React 19/TypeScript/Vite frontend.

## Stack
- Backend: .NET 10 (`net10.0`), ASP.NET Core, EF Core 10.0.13, SQL Server, ASP.NET Core Identity, JWT + TokenVersion revocation.
- Application/Ops: MediatR 12.4.1, FluentValidation 11.11.0, Serilog 9.0.0, MailKit 5.0.0, `/health/live`, `/health/ready`, `/metrics`.
- Frontend: React 19.3, TypeScript ~7.0, Vite 8.4, Tailwind 4, TanStack Query 5, React Router 7, Recharts 3.
- Testing: xUnit, Moq 4.20.72, FluentAssertions 7.2.0, WebApplicationFactory, Playwright 1.65.1.

## Architecture and conventions
- Read `HANDOFF.md` and `KNOWN_ISSUES.md` before changing code. Keep `AccessDesk.Domain` independent of EF Core and ASP.NET Core HTTP frameworks.
- Dependency direction: Domain <- Application <- Infrastructure; API references Application and Infrastructure; frontend calls API via JWT.
- Domain owns entities, domain exceptions, domain events, constants (`Roles`, `AuditActions`, `EntityTypes`), and repository/`IUnitOfWork` contracts.
- Application owns MediatR handlers, validators, `ValidationBehavior`, and event handlers. Infrastructure owns EF Core, repositories, auth, mail, metrics, and `AccessExpiryService`.
- Use constants (`Roles.*`, `AuditActions.*`, `EntityTypes.*`) instead of magic strings; keep business transitions and self-approval guards on entities.
- Execute multi-step mutations inside `IUnitOfWork.ExecuteInTransactionAsync` with `CancellationToken` async I/O.
- Never dispatch a domain event from memory after a commit. Raise it on the aggregate, or call `IOutbox.Enqueue` inside the transaction, and let `OutboxProcessor` deliver it. Side effects that can repeat (email, notifications) record an `IDeliveryReceiptStore` receipt keyed by message id.
- Keep `AuditLog` append-only and SHA-256 hash-chained; never add mutation/deletion paths.
- Authorization is a question about a specific principal and a specific resource, answered only by `AccessDesk.Application.Authorization.AccessPolicyCatalog`. Never compare a role name, a manager id or an owner id in a controller or handler, and never read `User.IsInRole` for an authorization decision: add or change a policy, and gate the route with `AccessRoutePolicies`. See `docs/AUTHORIZATION.md`.
- Session and refresh-token rules: one `UserSession` per sign-in, every refresh token belongs to a family (`SessionId` + `Generation`), rotation is a conditional update on `RefreshToken.Version`, and ending a session publishes `auth:session:{id}` before the rows commit. Access tokens carry `sid`; validation reads the token version and the session verdict in one `GetStringsAsync` round trip. See `docs/IDENTITY_AND_SESSIONS.md`.
- Schema delete topology: a cascading foreign key is a decision about what a delete removes, and SQL Server accepts exactly one cascade path from a parent to a table. `RefreshTokens` is reached only through `UserSessions`; its own `UserId` is a reference and stays `NoAction`. Changing a `DeleteBehavior` means regenerating the migration, or amending it in place when it cannot run at all, and editing `SqlServerMigrationCascadePathTests` on purpose. See `docs/IDENTITY_AND_SESSIONS.md`.
- Never keep state that must be consistent across instances in a field, a static, a `ConcurrentDictionary` or a `SemaphoreSlim`. Revocation, rate limiting and audit sequencing go through `IDistributedStateStore` and `IAuditChainGate`; see `docs/MULTI_INSTANCE.md` for the guarantees, the costs and the failure modes.
- Never commit real secrets, signing keys, or `appsettings.Development.json`. Demo seed data runs only in `Development`.

## Commands
- Build & Test: `dotnet build AccessDesk.slnx` and `dotnet test AccessDesk.slnx`
- SQL Server concurrency test: `$env:ACCESSDESK_SQLSERVER_CONNECTION="..."; dotnet test tests/AccessDesk.IntegrationTests`
- API (HTTP): `dotnet run --project src/AccessDesk.Api --launch-profile http` (port `5201`)
- Frontend dev/check/build/E2E: `cd frontend; npm ci; npm run dev` (`5173`), `npm run typecheck`, `npm run build`, `npm run test:e2e`
- Migrations: API startup runs `Database.MigrateAsync()` (non-Testing); CLI: `dotnet ef database update --project src/AccessDesk.Infrastructure --startup-project src/AccessDesk.Api`

## Working agreement
- Run `dotnet build AccessDesk.slnx` and `dotnet test AccessDesk.slnx` (plus `npm run typecheck` and `npm run build` for frontend edits) before every commit.
- Make small, focused commits. Update both `AGENTS.md` and `HANDOFF.md` regularly as you work and at the end of every session.
- Keep all docs factual to verified code and test results; distinguish EF InMemory checks from real SQL Server verification. `docs/TESTING.md` maps each claim to the engine that proves it and names the gated tests that skip without a server. `docs/OUTBOX.md` records which outbox claim is proven against real SQL, which against the fake store, and which is unproven. `docs/MULTI_INSTANCE.md` does the same for the shared-state claims and names what is unproven without a real Redis.
- When behaviour changes, update the document that describes the failure, not only the one that describes the design: `docs/FAILURE_MODES.md` for what happens when a dependency is missing, `docs/RUNBOOK.md` for the operator procedure, and the relevant ADR if a decision changed. A doc that contradicts the code is a defect; the code wins and the doc gets fixed in the same change.
