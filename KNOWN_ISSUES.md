# Known Issues and Limitations

1. **Docker Compose is not runtime-verified on this local Windows host.** Docker Desktop is not installed locally, so `docker compose up --build` has not been executed end-to-end on this machine (SQL Server 2022, API, and Playwright E2E are verified via GitHub Actions and local SQL Server Express).
2. **Redis-backed shared state is proven against a test double, not a server.** `TokenRevocationStore`, the rate limiters and the audit-chain gate now run on `IDistributedStateStore` (Redis in deployment, an in-process store otherwise), and the multi-instance claims are proven with two service containers over one shared store. The Redis implementation itself - Lua scripts, TTLs, failover - is only covered by `RedisMultiInstanceTests`, which is skipped unless `ACCESSDESK_REDIS_CONNECTION` is set. See `docs/MULTI_INSTANCE.md`.
3. **Audit hash chaining is tamper-evident, not DBA-proof.** `GET /api/audit-logs/verify` detects out-of-band modifications, deletions, or reordering, but a privileged DBA could rewrite the entire chain from `GENESIS`. External WORM/SIEM log shipping is required for strict non-repudiation.
4. **MailHog is optional locally.** If no SMTP server is listening at `localhost:1025`, `/health/ready` reports `smtp: Degraded` and email dispatch logs a warning without blocking access workflows or review campaigns.
5. **Frontend JavaScript bundle size advisory.** `npm run build` succeeds cleanly with Vite's advisory that the single minified chunk (~838 kB) exceeds 500 kB due to Recharts; route-level `React.lazy()` code splitting can reduce initial bundle size.
6. **External OIDC provider validation is an abstraction seam.** `IExternalIdentityProvider` and `OidcSettings` define the external IdP contract (`GET /api/auth/providers`), pending binding to a live Entra ID/Okta tenant.
7. **Outbox delivery is at-least-once for email.** A crash between a successful SMTP send and the delivery-receipt commit can repeat one email. Notifications are exactly-once because their receipt commits with the row. A transactional email provider with an idempotency key would close the email window.
8. **No dead-letter replay endpoint.** Dead-lettered outbox messages are visible through `/metrics`, `/health/ready` and the table itself, but replaying one means setting its status back to `Pending` by hand.
9. **Historical Compose commit.** Early git commit `e04df7a` contained development-only Compose fallback values; current `docker-compose.yml` requires explicit environment variables. No production secrets exist in the repository.

## Verified State (2026-12-07, outbox work)

- `dotnet build AccessDesk.slnx`: 0 warnings, 0 errors (.NET SDK 10.0.404, Linux).
- `dotnet test AccessDesk.slnx` without SQL Server: 74 unit tests and 28 integration tests passed, 3 skipped (the SQL Server gated ones).
- The `AddTransactionalOutbox` migration was generated but not applied to a live SQL Server from this host.

## Verified State (2026-12-03)

- `dotnet build AccessDesk.slnx`: 0 warnings, 0 errors.
- `dotnet test AccessDesk.slnx` (with `ACCESSDESK_SQLSERVER_CONNECTION` targeting `localhost\SQLEXPRESS`): 30 unit tests and 22 integration tests (including `SqlServerConcurrencyTests` and audit tamper detection) passed.
- EF Core migration `AuditHashChainTokenVersionAndSoftDelete` applied cleanly to `localhost\SQLEXPRESS` (`AccessDeskDb`).
- `frontend`: `npm run typecheck` and `npm run build` succeeded cleanly.
- Playwright E2E workflow (`npm run test:e2e`) and screenshot capture (`npm run capture:screenshots`) verified against the live API and SQL Server Express.
