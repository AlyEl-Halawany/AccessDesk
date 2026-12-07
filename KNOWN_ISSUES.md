# Known Issues and Limitations

1. **The `api` healthcheck calls a binary the image does not have.** `docker-compose.yml` parses and starts now that the duplicated `redis` block is gone (`f9ccf75`), but the healthcheck runs `curl -sf http://localhost:8080/health/live` and the `mcr.microsoft.com/dotnet/aspnet:10.0` runtime image ships no `curl`, so the container reports unhealthy forever. Nothing gates on it, so it is cosmetic. Introduced in `70f32c8`.
2. **Redis-backed shared state is proven against a test double, not a server.** `TokenRevocationStore`, the rate limiters and the audit-chain gate now run on `IDistributedStateStore` (Redis in deployment, an in-process store otherwise), and the multi-instance claims are proven with two service containers over one shared store. The Redis implementation itself - Lua scripts, TTLs, failover - is only covered by `RedisMultiInstanceTests`, which is skipped unless `ACCESSDESK_REDIS_CONNECTION` is set. See `docs/MULTI_INSTANCE.md`.
3. **Audit hash chaining is tamper-evident, not DBA-proof.** `GET /api/audit-logs/verify` detects out-of-band modifications, deletions, or reordering, but a privileged DBA could rewrite the entire chain from `GENESIS`. External WORM/SIEM log shipping is required for strict non-repudiation.
4. **MailHog is optional locally.** If no SMTP server is listening at `localhost:1025`, `/health/ready` reports `smtp: Degraded` and email dispatch logs a warning without blocking access workflows or review campaigns.
5. **Frontend JavaScript bundle size advisory.** `npm run build` succeeds cleanly with Vite's advisory that the single minified chunk (~838 kB) exceeds 500 kB due to Recharts; route-level `React.lazy()` code splitting can reduce initial bundle size.
6. **External OIDC provider validation is an abstraction seam.** `IExternalIdentityProvider` and `OidcSettings` define the external IdP contract (`GET /api/auth/providers`), pending binding to a live Entra ID/Okta tenant.
7. **Outbox delivery is at-least-once for email.** A crash between a successful SMTP send and the delivery-receipt commit can repeat one email. Notifications are exactly-once because their receipt commits with the row. A transactional email provider with an idempotency key would close the email window.
8. ~~**No dead-letter replay endpoint.**~~ **Closed on `fix/production-gaps`.** `GET /api/outbox/dead-letters` lists dead letters and `POST /api/outbox/dead-letters/{id}/replay` puts one back in the queue. Both go through the existing policy layer (`ViewOutboxDeadLetters`, `ReplayOutboxDeadLetter`, SecurityAdmin only), and a replay is written to the audit chain with the acting principal, the message id and the dead-letter reason it recovered from. The transition is a conditional update, so a second replay is refused with a 409 whose `ProblemDetails` body names the message.
9. **Historical Compose commit.** Early git commit `e04df7a` contained development-only Compose fallback values; current `docker-compose.yml` requires explicit environment variables. No production secrets exist in the repository.
10. ~~**The Redis implementation is not exercised in CI.**~~ **Closed on `fix/production-gaps`.** The `backend` job now starts a `redis:7-alpine` service with a health check and sets `ACCESSDESK_REDIS_CONNECTION` and `DistributedState__RedisConnectionString` for the integration step, so `RedisMultiInstanceTests` run there. Running them locally against a real `redis-server` found a defect the in-process double had hidden: releasing an audit-chain lease was not idempotent, so the second dispose of a lease threw. Fixed in `6dea851`.
11. **Authorization rules are code, not configuration.** Every route gate and resource check comes from one policy catalogue (`docs/adr/0011-resource-aware-authorization.md`), so a new endpoint cannot be added without naming its policy. Changing a rule still means a deploy. The rules are proved against EF InMemory and resource snapshots, and nothing runs against SQL Server. A role change concurrent with a decision is now covered in part: `RoleChangeDecisionTests` races a manager decision against a mover that changes the manager relationship, and asserts one approval at most, no approval once the standing is gone, and an actor on every audit row. It runs on the in-memory provider, which raises no row-version conflict, so it proves the outcome rules and not the locking.

## Defects found while writing the documentation (2026-12-07)

Found by reading the code on `feat/transactional-outbox` (`e352d91`) during the documentation
pass, then fixed on `fix/defects` in commits `f9ccf75` through `d48180e`. Each is recorded in the
appropriate document as well, and the entries below describe what was wrong before the fix.

1. **`docker-compose.yml` is invalid YAML.** The `api` service's `depends_on` contains a second
   `redis` service definition and a stray `condition: service_started` under `mailhog`. A YAML
   parser fails on the file. See `docs/RUNBOOK.md` section 11.
2. **The SPA is served without security headers.** `frontend/nginx.conf` sets no CSP, no
   `X-Frame-Options`, no HSTS. The API sets them on its own responses, but the document that
   holds the tokens in `localStorage` is served by nginx. See `docs/THREAT_MODEL.md` T5.
3. **No `ForwardedHeaders` middleware.** Rate-limit partitions and session IPs come from
   `HttpContext.Connection.RemoteIpAddress`, which behind the Compose proxy is the proxy for every
   user: one shared login budget, and every session records the same address. See
   `docs/THREAT_MODEL.md` T1.
4. **`JmlController.Leaver` does not publish session markers.** It revokes `UserSessions` rows and
   relies on a post-commit `SetMinimumValidTokenVersionAsync(int.MaxValue)` to close the window.
   If that call fails the endpoint has already committed and answers 500. An earlier draft of this
   entry claimed tokens then stayed valid for 15 minutes; they did not, because the revocation store
   falls back to the SQL session and user rows when a marker is absent. `TokenService` did publish
   the markers on one path and not the other, so the leaver cost every other instance a database
   read per request. See `docs/FAILURE_MODES.md` entry 8.
5. **`DistributedStateUnavailableException` maps to 500.** `GlobalExceptionMiddleware` has no
   mapping for it, so a store outage answers "An unexpected error occurred" instead of 503 with a
   `Retry-After`. Clients cannot tell "try later" from "broken". See
   `docs/FAILURE_MODES.md` entry 1b.
6. **`MfaService.CompleteAsync` writes `Security.MfaSucceeded` in a second transaction**, after the
   session has already committed. A failure there leaves a working session with no audit record
   that the second factor was satisfied.
7. **The outbox metrics have no `_total` suffix** (`accessdesk_outbox_processed`, not
   `accessdesk_outbox_processed_total`) and only appear after the first measurement. The
   documentation claimed the Prometheus convention; the code does not follow it. Docs corrected.
8. **A refresh-token replay cannot complete its containment without Redis.** `RevokeForReuseAsync`
   publishes before it saves and does not catch, so with the store down the replay returns 500 and
   the account-wide revocation never commits. The attacker gains nothing, but the lockdown does not
   happen. See `docs/FAILURE_MODES.md` entry 8.

## Verified State (2026-12-07, `fix/production-gaps`)

Branch `fix/production-gaps`, cut from `729c9ae`.

- `dotnet build AccessDesk.slnx`: 0 errors, 0 warnings.
- `dotnet test` with a real Redis and no SQL Server: **163 unit tests and 96 integration tests passed, 7 skipped** (3 SQL Server, 4 Redis).
- The four Redis-gated tests were run here against `redis-server` 7 on `127.0.0.1:6379`; they were not skipped.

### Locally verified, and CI-only

| Claim | Where it is proven |
| --- | --- |
| Releasing an audit-chain lease is idempotent, and the chain lock admits one instance at a time | Locally, against a real Redis (`RedisMultiInstanceTests`) |
| The store's Lua scripts, `SET NX PX`, compare-and-delete and compare-and-extend behave as written | Locally, against a real Redis |
| The expiry worker claims before it works, skips a lost claim, and gives a claim back when it gives up on a grant | Locally: unit tests over a compare-and-set double, and four SQLite tests over the claim as it is written to a relational store |
| A dead letter can be listed and replayed by a SecurityAdmin, is audited, and a second replay is refused | Locally, integration tests over the real host |
| A decision and a change to the approver's standing leave one coherent outcome | Locally, but on the in-memory provider: the outcome rules, not the locking |
| Two API instances over one SQL Server and one Redis (concurrent approval of one request, concurrent leaver revocation, concurrent audit writes, token revocation crossing instances) | **Not written.** Deliberately not built: this host has no SQL Server, so the suite could not be compiled and run before hand-over, and shipping an unexecuted suite was worth less than the tests above. CI is its first possible execution. |

## Verified State (2026-12-07, cascade-path fix)

- `dotnet build AccessDesk.slnx`: 0 warnings, 0 errors (.NET SDK 10.0.404, Linux).
- `dotnet test` without SQL Server or Redis: 156 unit tests and 81 integration tests passed, 7 skipped (3 SQL Server, 4 Redis).
- CI run 47717939305 failed in "Seed SQL Server and Run Integration + Concurrency Tests" because the `AddUserSessionsAndRefreshTokenFamilies` migration gave `RefreshTokens` two cascade paths from `AspNetUsers` (`FK_RefreshTokens_AspNetUsers_UserId` and `AspNetUsers -> UserSessions -> RefreshTokens`). SQL Server refuses the second one, so no fresh database could build. The migration is amended in place: the direct cascade is dropped before the session path is created, and `RefreshTokens.UserId` is now `ON DELETE NO ACTION`.
- **Anyone who already applied `AddUserSessionsAndRefreshTokenFamilies` locally must recreate their database.** `__EFMigrationsHistory` still holds the old row for it, so the amended migration never runs again and the database keeps the two-path schema.
- The SQL Server gated tests still skip on a host without a server, so the fix was verified by generating the full SQL Server migration script (`dotnet ef migrations script`) and inspecting the DDL, not by applying it. `SqlServerMigrationCascadePathTests` now fails on a second cascade path without a server.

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
