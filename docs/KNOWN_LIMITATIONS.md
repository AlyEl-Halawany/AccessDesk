# Known limitations

Worst first. Each entry says what it is, and what it would take to fix. Everything here was checked
against the code on `main` at `d3ed24c`.

## 1. Nothing outside the database anchors the audit chain

The chain proves internal consistency. It does not prove the database was not rewritten, because
every hash lives in the same table as the rows it protects. A DBA with write access can rebuild the
chain from `GENESIS` and `GET /api/audit-logs/verify` will report `isValid: true`. The row-level
protections (`AccessDeskDbContext` refuses updates and deletes, the chain is sealed in the same
transaction as the change) stop everything except someone with direct SQL access.

**To fix:** ship each sealed hash to storage the application cannot rewrite (S3 with object lock, or
an append-only syslog target), and compare the local head against it on a schedule.

## 2. The refresh token is in `localStorage`

`frontend/src/api/client.ts` reads and writes `accessToken` and `refreshToken` in `localStorage`.
Any script that runs on the page reads both, so one XSS is a seven-day refresh token and a silent
session that survives a password change.

**To fix:** move the refresh token to an `HttpOnly`, `Secure`, `SameSite=Strict` cookie and add a
CSRF token for the refresh and logout calls. The API already sets `Content-Security-Policy` and
`X-Frame-Options: DENY`, which narrows the attack but does not close it.

## 3. The audit chain lock has no fencing token

`DistributedAuditChainGate` holds a 30 s Redis lease and renews it every 10 s. If the holder is alive
but stuck (a hung `SaveChanges`, a lock wait on SQL), it keeps renewing and every other governance
write in the deployment gets a 503 after 10 s of retrying. One slow request blocks all of them until
it finishes.

**To fix:** a fencing token the database checks (a monotonic lease number written into the audit row
and validated by a constraint or a trigger), which lets a new writer take over without waiting for
the stuck one to be killed by hand.

## 4. A revocation whose publish failed is invisible for 24 hours

`EndAllSessionsAsync`, `RevokeForReuseAsync` and the leaver commit the revocation rows and then
publish to shared state. If the publish fails, the log gets a warning and the call still returns 200.
Other instances keep their cached version entry, and a cached entry is trusted without consulting
SQL, so they keep accepting tokens the account owner has already revoked until
`TokenRevocationEntryTtlMinutes` (1440) expires. Deleting the key by hand closes the window; nothing
automates it.

**To fix:** publish first and fail the call when the publish fails, or add a short version-entry TTL
with a background refresh. Both trade availability for latency, which is why the current order was
chosen.

## 5. No second-factor recovery path

There are no recovery codes and no alternate factor. TOTP is the only second factor
(`MfaService`), and the secret is stored on the user row. A user who loses the authenticator and the
enrolment secret needs an administrator to clear MFA on the account. There is no self-service path
and no break-glass account documented.

**To fix:** generate ten single-use recovery codes at enrolment, store their hashes, and add an admin
endpoint that resets MFA with its own audit action.

## 6. One SQL Server, migrated at startup, with an unleased backfill

There is no failover, no read replica and no connection retry policy. `Database.MigrateAsync()` runs
at startup, so a migration that needs an exclusive lock is applied by whichever instance starts
first, while the others crash-loop. `AuditLogChainInitializer.BackfillLegacyRowsAsync` takes a
`SERIALIZABLE` transaction but not the chain lease, so it must not run on two instances at once. The
only protection is the instruction in `docs/MIGRATION.md`.

**To fix:** migrate as a separate step in the pipeline, gate startup on a schema version instead of
applying it, and take the chain lease around the backfill.

## 7. Delivery capacity is the web tier's spare time

The outbox processor runs inside the API process (`OutboxProcessor` as a hosted service), one loop
per instance, 20 messages per 5-second poll. That is 240 messages a minute per instance, about
345,600 a day, shared with request handling. Scaling delivery means scaling web instances, and
taking an instance out of rotation also removes its delivery capacity.

**To fix:** move the processor into its own deployable with its own scaling rule. The store interface
(`IOutboxStore`) already separates claiming from the loop, so the change is a new host, not a
rewrite.

## 8. Chain verification loads the whole table

`AuditLogRepository.VerifyIntegrityAsync` does `ToListAsync()` over every audit row and verifies in
memory. At 100,000 rows that is a few seconds and a few hundred megabytes; at a million it is a
timeout or an OOM on a small instance.

**To fix:** stream the rows in sequence order with `AsAsyncEnumerable`, or verify a range and keep a
stored checkpoint hash per block of 10,000.

## 9. Grants expire hourly

`AccessExpiryService` runs on a one-hour interval. A grant whose `ExpiresAt` is 09:05 can stand until
10:00. A grant that fails its 3 in-cycle attempts stands until the next cycle after that.

**To fix:** a shorter interval, or compute the next expiry time and sleep until then instead of
polling.

## 10. Audit search pages with `OFFSET`

`GET /api/audit-logs` takes `page` and `pageSize` (max 200) and translates to `Skip`/`Take`. Page
5,000 is a scan of 1,000,000 rows. There is no keyset option and no cap on `page`.

**To fix:** keyset pagination on `(SequenceNumber, Id)`, which the index already supports, and keep
`page` only for the first few pages the UI actually uses.

## 11. Optimistic concurrency is only proven on SQL Server

`AccessRequest.RowVersion` is a `rowversion`, and the 409-on-conflict behaviour depends on the
provider honouring it. EF's in-memory provider does not, so the default `dotnet test` run does not
prove it: `SqlServerConcurrencyTests` does, and CI runs it against a real SQL Server service. Anyone
running the suite on a laptop without SQL Server is not testing that guarantee and may not notice.

**To fix:** nothing to change in the product. Skip those tests explicitly with a message when no SQL
Server is configured, instead of passing silently.

## 12. Rate limiting is a fixed window

Each policy is `INCR` plus `PEXPIRE` over a 60-second window. A client can send the full budget at
the end of one window and the full budget at the start of the next, so the real peak is twice the
stated rate. Login is 5/min per IP, so the peak is 10 in a second at a boundary.

**To fix:** a sliding window or a token bucket in the same Lua script. It costs a sorted set per
partition instead of one counter.

## 13. Email can be delivered twice

The outbox records a delivery receipt per handler, so a retry skips work that already succeeded.
SMTP has no idempotency key, so a crash between a successful send and the receipt commit sends the
message again. Nothing else in the outbox has this problem.

**To fix:** hand the message to a relay that deduplicates on a header (SES, SendGrid, Postal with a
`Message-ID` check), or accept it and say so, which is what this entry is doing.

## 14. Provisioning speaks SCIM 2.0 and nothing else

`HttpScimClient` implements create-or-adopt by `userName`, group membership replace, and
`active = false`/`true`. There is no hard delete, no custom connector, no per-target field mapping,
and no way to describe a target that has no SCIM endpoint. A system without SCIM stays manual.

**To fix:** a connector interface behind `IScimClient` with a second implementation for the system
that actually matters to the customer. Field mapping is the expensive part.

## 15. The SPA has seven end-to-end tests and no unit tests

`frontend/e2e` holds one governance workflow test and six security-header assertions, run by
Playwright in CI. There is no component test runner in `package.json`. A broken page state is caught
by a human or not at all.

**To fix:** Vitest plus Testing Library for the request, approval and review screens, which are the
three places a wrong render costs a wrong decision.

## 16. The risk score is arithmetic, not a model

`RiskScorer` sums weighted integer points over five inputs and bands the total. It is reproducible
and explainable, which is why it was chosen, and it cannot learn. A rule that should be weighted
differently has to be changed in code.

**To fix:** nothing, unless the score is meant to predict something. If it is, the weights need
outcome data this product does not collect.

## 17. The Compose API container is permanently unhealthy

`docker-compose.yml` probes the API with `curl`, which the `aspnet:10.0` runtime image does not
ship, so the container reports `unhealthy` forever. Nothing gates on it, and the API is fine.

**To fix:** install `curl` in the image, or switch the probe to a .NET one-liner against
`/health/live`.

## 18. Without Redis the system degrades silently to one instance

`IDistributedStateStore` falls back to an in-process implementation, and `/health/ready` reports
`distributed_state: Degraded` with `backend: in-memory`. Correct for one instance. Run two and
revocation, rate limiting and audit sequencing are all per-process with no error anywhere: two
instances will both append to the chain and the unique index is the only thing that notices.

**To fix:** refuse to start in a non-Development environment when the store is in-memory and the
instance count is unknown, or at minimum log an error rather than a warning.

---

## What is mocked

| Thing | Stand-in | Where |
| --- | --- | --- |
| Second factor | TOTP is real. `MockSecondFactorVerifier` accepts one configured code when `Authentication:Mfa:Provider` is `Mock`, and the container refuses to build it in Production | `Infrastructure/Services/SecondFactor.cs` |
| SCIM target | `FakeScimServer` is a real HTTP SCIM 2.0 target that can fail, lag behind its own writes, or accept a write and not apply it. Provisioning is tested against it, not against a stub client | `tests/AccessDesk.IntegrationTests/Scim/` |
| Email | MailHog in Compose. `CountingEmailService` counts sends in the idempotency tests | `docker-compose.yml`, `tests/AccessDesk.UnitTests/Application/Outbox/` |
| External IdP | OIDC validation is real and `StubOidcProvider` exercises it. No real provider is configured, so `POST /api/auth/external` against a live IdP has never run | `tests/AccessDesk.IntegrationTests/Oidc/` |
| Shared state | in-process dictionary when no Redis is configured | `DistributedState` |

## What cannot be proven from this repository

- Whether the suite passes. 281 test cases are declared across 65 files; CI runs them against SQL
  Server 2022 and Redis 7 services. Neither exists where this was written, so the count is read from
  the code and the green build is read from `.github/workflows/ci.yml`.
- Whether a real SCIM target accepts what `HttpScimClient` sends. `FakeScimServer` implements the
  parts of RFC 7643/7644 the client uses and deliberately misbehaves; a vendor's implementation may
  differ in the parts it does not.
- Whether SMTP delivery works against a real relay. MailHog accepts anything.
- Whether the Compose stack comes up on a machine without a warm NuGet cache. The first `up`
  restores packages, publishes the API and builds the SPA.
