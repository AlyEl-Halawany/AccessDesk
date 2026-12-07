# Working in this repository

Conventions, the rules that are easy to break by accident, and the commands that
actually work. Read this before changing anything; `docs/` explains the reasoning.

## What this is

Access governance: requests, two-stage manager/owner approval, separation-of-duties rules,
joiner/mover/leaver events, certification campaigns, expiry, provisioning over SCIM, and a
hash-chained audit log. .NET 10 API, React 19 SPA, SQL Server, Redis for the state that has to agree
across instances.

## Stack, as it actually is

- **Backend:** .NET 10 (`net10.0`), ASP.NET Core, EF Core 10.0.13, SQL Server, ASP.NET Core
  Identity, JWT with a token version and a session id, MediatR, FluentValidation, Serilog, MailKit,
  StackExchange.Redis 3.5, OpenTelemetry.
- **Frontend:** React 19, TypeScript ~7.0, Vite 8, TanStack Query 5, React Router 7, axios,
  Playwright for e2e. No Tailwind, no Recharts, no icon library: the styles are plain CSS in
  `frontend/src/styles`.
- **Tests:** xUnit, Moq, FluentAssertions, `WebApplicationFactory`, Playwright.

## Architecture

- Domain <- Application <- Infrastructure; the API references Application and Infrastructure.
- Domain owns entities, domain exceptions, domain events, the constants (`Roles`, `AuditActions`,
  `EntityTypes`) and the repository / `IUnitOfWork` contracts. It has no EF Core and no HTTP.
- Application owns MediatR handlers, validators, `ValidationBehavior`, the outbox handlers and the
  provisioning logic. Infrastructure owns EF Core, repositories, auth, mail, metrics, health checks
  and the expiry worker.
- Use the constants. Keep state transitions and the self-approval guard on the entities.
- Multi-step mutations go inside `IUnitOfWork.ExecuteInTransactionAsync`, with a
  `CancellationToken` and async I/O.

## Rules that are easy to break

- **Never dispatch a domain event after a commit.** Raise it on the aggregate or enqueue it inside
  the transaction and let `OutboxProcessor` deliver it. Handlers that can repeat record an
  `IDeliveryReceiptStore` receipt keyed by the message id.
- **`AuditLog` is append-only.** No update path, no delete path, no exception. The chain is sealed
  under a lease that is held until the transaction commits (ADR 0008), and the record format is
  length-prefixed (ADR 0016).
- **Authorization is a question about a principal and a resource, answered only by
  `AccessDesk.Application.Authorization.AccessPolicyCatalog`.** Never compare a role name, a manager
  id or an owner id in a controller or handler, and never use `User.IsInRole` for a decision. Add or
  change a policy, then gate the route with `AccessRoutePolicies`. See `docs/AUTHORIZATION.md`.
- **Sessions and refresh tokens:** one `UserSession` per sign-in, every refresh token belongs to a
  family (`SessionId` + `Generation`), rotation is a conditional update on `RefreshToken.Version`,
  and ending a session writes `auth:session:{id}` before the rows commit. Access tokens carry `sid`.
  See `docs/IDENTITY_AND_SESSIONS.md`.
- **Delete topology:** SQL Server allows one cascade path from a parent to a table. `RefreshTokens`
  is reached only through `UserSessions`; its own `UserId` is `NO ACTION`. Changing a
  `DeleteBehavior` means regenerating the migration and editing `SqlServerMigrationCascadePathTests`
  on purpose.
- **No cross-instance state in a field, a static, a `ConcurrentDictionary` or a `SemaphoreSlim`.**
  Revocation, rate limiting and audit sequencing go through `IDistributedStateStore` and
  `IAuditChainGate`. See `docs/MULTI_INSTANCE.md`.
- **Never commit secrets, signing keys or `appsettings.Development.json`.** Seed data runs only in
  `Development`.

## Commands

```bash
dotnet build AccessDesk.slnx
dotnet test AccessDesk.slnx
ACCESSDESK_SQLSERVER_CONNECTION='...' dotnet test tests/AccessDesk.IntegrationTests
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5201 \
  dotnet run --project src/AccessDesk.Api          # there is no launchSettings.json
cd frontend && npm ci && npm run dev               # http://localhost:5173
cd frontend && npm run typecheck && npm run build && npm run test:e2e
dotnet ef database update --project src/AccessDesk.Infrastructure --startup-project src/AccessDesk.Api
```

Startup runs `Database.MigrateAsync()` outside `Testing`, then `DatabaseSeeder` in `Development`,
then the audit chain backfill. The backfill does not take the chain lease, so never start two
instances against a database that has not been backfilled. See `docs/MIGRATION.md`.

## Conventions

- `dotnet build` and `dotnet test` pass before a commit lands, and for frontend edits so does
  `npm run typecheck && npm run build`. CI enforces it, but the round trip through CI is slower
  than the one on your machine.
- Small, focused commits with a message that says what changed and why.
- Keep docs factual and traceable to a file. `docs/TESTING.md` maps each claim to the engine that
  proves it; `docs/KNOWN_LIMITATIONS.md` says what is not proven.
- When behaviour changes, update the document that describes the failure, not only the one that
  describes the design: `docs/FAILURE_MODES.md` for what happens when a dependency is missing,
  `docs/RUNBOOK.md` for the procedure, and the ADR if a decision changed. A doc that contradicts the
  code is a defect: the code wins, and the doc is fixed in the same change.
