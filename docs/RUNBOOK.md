# Operations Runbook

What breaks, how you know, what you do. Commands are `bash`; the same flags work in PowerShell
except for environment variables, which are `$env:NAME = "value"`.

Assumptions used throughout:

| Thing | Value |
| --- | --- |
| API base URL | `http://localhost:5201` (Compose: `http://localhost:5000`) |
| SQL Server | `sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -d AccessDeskDb` |
| Redis | `redis-cli -u "${ACCESSDESK_REDIS_CONNECTION:-localhost:6379}"` |
| Key prefix | `accessdesk:` (`DistributedState:KeyPrefix`) |
| Logs | stdout (Serilog console) and `logs/accessdesk-<date>.log` |

Every failure mode here has a longer treatment in [`FAILURE_MODES.md`](FAILURE_MODES.md). This
document is the procedure; that one is the explanation.

---

## 1. First sixty seconds of any incident

Four checks, in this order. They separate the failure classes from each other.

```bash
# 1. Is the process alive? Stays green during a Redis outage on purpose.
curl -s localhost:5201/health/live | jq -r .status

# 2. Can it do its job? This is the one that matters.
curl -s localhost:5201/health/ready | jq '.status, (.checks[] | {name, status, description})'

# 3. What has it been doing? Per-process counters; each instance has its own.
curl -s localhost:5201/metrics | grep -E '^accessdesk_'

# 4. Is the shared store reachable at all?
redis-cli -u "${ACCESSDESK_REDIS_CONNECTION:-localhost:6379}" PING
```

Reading the result:

| Symptom | Means | Go to |
| --- | --- | --- |
| `distributed_state: Unhealthy` | Redis unreachable | §3 |
| `distributed_state: Degraded`, `backend: in-memory` | no Redis configured; single instance only | §2 |
| `database: Unhealthy` | SQL Server unreachable | §7 |
| `outbox: Degraded` with `deadLettered > 0` | poison message | §5 |
| `outbox: Degraded` with `lagSeconds` high | delivery behind | §5 |
| `outbox: Unhealthy` with `lagSeconds` past the critical threshold, or a stale `lastCycleStartedAt` | delivery stopped, not slowed | §5 |
| `smtp: Degraded` | mail relay down; workflows unaffected | §9 |
| `expiry_worker: Degraded` | expiry cycle failing or dead-lettering | §9 |
| all green but writes 500 | read the log for the exception class | §3, §6 |

---

## 2. Startup and the one rule about instances

```bash
export MSSQL_SA_PASSWORD='...'
export JWT_SECRET='...'            # >= 32 bytes, or the API refuses to start
export ConnectionStrings__DefaultConnection='Server=localhost,1433;Database=AccessDeskDb;User Id=sa;Password=...;TrustServerCertificate=True;MultipleActiveResultSets=true'
export DistributedState__RedisConnectionString='localhost:6379'

dotnet run --project src/AccessDesk.Api --launch-profile http
```

On startup, and only outside the `Testing` environment, the API runs
`Database.MigrateAsync()`, then `DatabaseSeeder` in `Development`, then
`AuditLogChainInitializer.BackfillLegacyRowsAsync`. The backfill issues `UPDATE`s against
`AuditLogs` and takes a `SERIALIZABLE` transaction but **not** the chain lease, so it must never
run on two instances at once. Start one instance, confirm it is serving, then start the rest.
`docs/MIGRATION.md` sequences this properly.

**The rule.** One instance without Redis is a correct deployment. Two instances without Redis is
not: revocation, rate limiting and audit sequencing all become per-process. `DistributedState`
must be configured before a second instance exists, and `/health/ready` must report
`backend: redis` and `sharedAcrossProcesses: true` first.

### Health checks, and what each one does not tell you

| Check | Tag | Green means | It does not mean |
| --- | --- | --- | --- |
| `self` | live | the process answers | anything about dependencies |
| `database` | ready | `CanConnectAsync` returned true | the schema is current, or writes are fast |
| `distributed_state` | ready | store reachable, or process-local (Degraded) | the store has data in it |
| `expiry_worker` | ready | last cycle completed without dead letters | the worker is running right now |
| `outbox` | ready | a cycle started within `ProcessorStaleAfter`, no dead letters, lag under the degraded threshold | the processor is still running (see §5) |
| `smtp` | ready | TCP connect to the relay succeeded | mail will be accepted |

---

## 3. Redis is unreachable

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" PING          # expect: PONG
curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="distributed_state")'
```

Expected payload while it is down: `Unhealthy`, `canServeGovernanceTraffic: false`,
`backend: redis`, description naming the operations that fail closed.

What is broken, in the order a user notices it:

1. **Sign-in is gone.** `login` and `auth-refresh` fail closed with 429 (a synthetic 30 s
   `Retry-After`), and password sign-in would fail with 500 anyway at the version publish.
2. **Every governance write fails** with 500, because the audit chain cannot be sequenced. Reads
   keep working.
3. **Token validation still works**, via the SQL fallback, one query per request. Expect latency
   to rise by roughly the Redis timeouts (2 s connect, 2 s sync) per call while the client keeps
   retrying a dead endpoint.

Recovery is "fix Redis". Nothing needs replaying: the durable values live in SQL.

```bash
# After it is back, confirm the fallback has stopped and the cache has refilled.
curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="distributed_state")'
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" --scan --pattern 'accessdesk:auth:*' | head
```

If a `Leaver` call returned 500 *after* its transaction committed (the deactivation is done, the
publish is not), close the window by dropping the stale entry so the next read falls back to SQL:

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" DEL "accessdesk:auth:token-version:<userId>"
```

Do not re-run the leaver: it answers `User is already deactivated`.

---

## 4. Redis came back empty

Flush, eviction, or a failover to an empty replica. Correctness is intact; budgets and locks
restart.

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" DBSIZE
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" --scan --pattern 'accessdesk:*' | wc -l
```

Nothing to do. Expect one SQL query per user on their next request, a fresh rate-limit window for
everyone, and no missed revocation: `TokenVersion` and `DeactivatedAt` are the truth.

The one case worth watching: if the `audit:chain-lock` key vanished under a live writer, that
writer's commit may fail on the unique index for `AuditLogs.SequenceNumber`. Symptom is a single
500 on a governance write plus a `DbUpdateException` for the unique index in the log. The chain
is still valid; check with §6.

---

## 5. Outbox: lag, stopped processor, dead letters

### Is it moving?

```sql
SELECT Status, COUNT(*) AS n, MIN(CreatedAt) AS oldest, MAX(ProcessedAt) AS last_processed
FROM OutboxMessages
GROUP BY Status;
```

Run it twice, a minute apart. `last_processed` advancing means it is draining; falling behind
means it is slow; frozen with `Pending` growing means it is stopped.

```sql
-- Rows leased by a processor that never finished them.
SELECT Id, EventType, AttemptCount, LockedBy, LockedUntil
FROM OutboxMessages
WHERE Status = 'Pending' AND LockedUntil < SYSUTCDATETIME();
```

A lapsed lease is claimable again, so those rows self-heal within the lease duration (2 minutes).
If they persist, no processor is running: restart the API instance. Claiming is conditional, so a
restart cannot double-deliver a row that another instance still holds.

`/health/ready` reports the **last completed cycle** for lag and counters, so those numbers can be
stale; the check no longer trusts that snapshot for liveness, and reports `outbox: Unhealthy` when
no cycle has *started* for `Outbox:ProcessorStaleAfter` (2 minutes). Use the table when you want
the numbers rather than the verdict.

### A poison message

```sql
SELECT Id, EventType, AttemptCount, DeadLetteredAt, LEFT(LastError, 300) AS error
FROM OutboxMessages
WHERE Status = 'DeadLettered'
ORDER BY DeadLetteredAt DESC;
```

`LastError` is the handler's exception message. The usual causes: an `EventType` with no
registered handler (a renamed CLR type), a payload that no longer deserializes, one recipient the
SMTP relay rejects, or a notification that cannot resolve a security admin.

Fix the cause first. Then replay it through the API, signed in as a SecurityAdmin:

```bash
TOKEN=...   # a SecurityAdmin access token
curl -s -X POST localhost:5201/api/outbox/dead-letters/1234/replay \
  -H "Authorization: Bearer $TOKEN" | jq
```

What is waiting:

```bash
curl -s "localhost:5201/api/outbox/dead-letters?pageSize=50" \
  -H "Authorization: Bearer $TOKEN" | jq '.items[] | {id, eventType, attemptCount, deadLetteredAt}'
```

The endpoint claims the row, clears the lease, resets the attempt budget and writes
`OutboxDeadLetterReplayed` to the audit chain with your principal, the message id and the
`LastError` it recovered from. A second replay answers 409 with a `ProblemDetails` body naming the
message, and writes nothing.

If the API is down, the manual statement below still works. It is not audited, so record it in the
incident. It must clear the lease as well as the attempt budget, or the row is not claimable:

```sql
UPDATE OutboxMessages
SET Status = 'Pending',
    AttemptCount = 0,
    NextAttemptAt = SYSUTCDATETIME(),
    LockedBy = NULL,
    LockedUntil = NULL,
    LastError = NULL,
    DeadLetteredAt = NULL
WHERE Id = @id AND Status = 'DeadLettered';
```

Run it from psql or SSMS rather than from inside the application: the processor builds a fresh
scope per message, so a statement from another connection cannot leave the running app holding a
stale row.

```sql
-- Confirm it moved.
SELECT Id, Status, AttemptCount, ProcessedAt, LEFT(LastError, 200) AS error
FROM OutboxMessages WHERE Id = @id;
```

Handlers that already recorded a delivery receipt are skipped, so a partially delivered message
finishes the rest without repeating what worked. Email is the exception: a crash between a
successful send and the receipt commit can repeat one message.

**The manual UPDATE is not audited.** Note it in the incident record; the row's `ProcessedAt` and
the processor log are the only evidence. The endpoint above is the audited path.

---

## 6. Audit chain

### Verify it

```bash
TOKEN=$(curl -s -X POST localhost:5201/api/auth/login \
  -H 'Content-Type: application/json' \
  -d '{"email":"admin@accessdesk.dev","password":"Admin@123!"}' | jq -r .accessToken)

curl -s -H "Authorization: Bearer $TOKEN" localhost:5201/api/audit-logs/verify | jq
```

```json
{
  "isValid": true,
  "totalRecords": 4812,
  "brokenAtAuditLogId": null,
  "brokenAtSequenceNumber": null,
  "reason": null,
  "legacyFormatRecords": 0
}
```

`isValid: false` is not an availability incident. `reason` distinguishes the three cases:
sequence gap or reordering, `PreviousHash` mismatch (deletion or reordering), `RecordHash`
mismatch (payload edited after creation). Escalate as tampering and compare
`brokenAtSequenceNumber` against backups or the SIEM export. Do not "fix" the chain: there is no
code path that may update an audit row, and `AccessDeskDbContext` throws if one is attempted.

`legacyFormatRecords` counts rows sealed under the pre-v2 hash format. Non-zero is normal on an
upgraded database; it only ever describes rows written before the format change.

### The chain lock is stuck

Symptom: every governance write returns 500, reads work, and the log contains

```
Could not acquire the audit chain lock within 10s. The append is refused so the chain cannot fork.
```

The lock is `accessdesk:audit:chain-lock`, TTL 30 s, renewed every 10 s while held.

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" GET accessdesk:audit:chain-lock
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" PTTL accessdesk:audit:chain-lock
```

- `PTTL` counting down and resetting every ~10 s means a live writer is renewing it. Find that
  request: it is the oldest in-flight write, identified by `X-Correlation-Id` in the log. Cancel
  it (a client disconnect cancels the request and releases the lease) or restart the instance.
- `PTTL` around 30000 and not moving means the holder died. It clears itself within 30 s.

Do not `DEL` the key unless you are certain no writer is mid-transaction. It is the only thing
serialising appends, and deleting it lets two writers seal the same sequence number; the unique
index then fails one of them rather than forking the chain, but that is a self-inflicted 500.

---

## 7. Database unreachable

```bash
sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -Q "SELECT 1"
curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="database")'
```

Expect `Unhealthy`, 500s on everything that reads or writes, and a startup crash-loop if the API
is restarted while SQL is down (`Database.MigrateAsync` throws before Kestrel starts).

Nothing to reconcile afterwards. Every write either committed with its audit row and its outbox
row, or never happened. Once SQL returns, the outbox drains on its own.

One asymmetry to expect: if Redis is healthy, authenticated requests return 401 rather than 500
once the revocation cache misses, because `OnTokenValidated` refuses a token whose revocation
state it cannot check. That is correct, and it looks like a mass logout. Check the log for
`Revocation state is unavailable` before treating it as an auth bug.

---

## 8. Security events

### Suspected refresh-token replay

```sql
SELECT SequenceNumber, Timestamp, ActorId, Details
FROM AuditLogs
WHERE Action = 'Security.RefreshTokenReuseDetected'
ORDER BY SequenceNumber DESC;
```

The account is already contained: every session ended, every live refresh token revoked,
`TokenVersion` raised. The user signs in again. Then do the part the system cannot: the audit row
gives the time, `UserSessions` gives the device labels and IPs involved.

```sql
SELECT Id, UserId, DeviceLabel, IpAddress, LastIpAddress, CreatedAt, RevokedAt, RevokedReason
FROM UserSessions
WHERE UserId = @userId
ORDER BY CreatedAt DESC;
```

### Revoke everything for one user, now

```bash
# As the user:
curl -s -X POST localhost:5201/api/auth/revoke-sessions -H "Authorization: Bearer $USER_TOKEN"

# As a security admin, one session:
curl -s -X DELETE "localhost:5201/api/auth/users/<userId>/sessions/<sessionId>" \
  -H "Authorization: Bearer $ADMIN_TOKEN"
```

Both are audited (`Security.AllSessionsRevoked`, `Security.SessionRevokedByAdministrator`) and
both take effect on the next request on every instance.

### Signing-key rotation

1. Generate a new key of at least 32 bytes in the secret manager.
2. Update `Jwt:Secret` / `Jwt__Secret` and restart the instances.
3. Every outstanding access token fails signature validation immediately; clients refresh
   transparently with a valid refresh token, or re-authenticate.
4. If the key leaked rather than merely aged, do step 3 *and* revoke: the refresh tokens are
   still valid under the new key, and an attacker holding one would otherwise keep working.

---

## 9. Degraded-but-serve

These do not need an incident, and should not page anyone.

| Signal | Meaning | Action |
| --- | --- | --- |
| `smtp: Degraded` | relay unreachable | governance flows continue; review invitations queue in the outbox and are retried; fix the relay |
| `expiry_worker: Degraded` with `lastBatchDeadLetterCount > 0` | a grant could not be expired after 3 attempts | inspect that request; the next cycle retries it |
| `outbox: Degraded` from lag only | side effects are late, not lost | watch `last_processed`; intervene at §5 only if it is frozen |
| `distributed_state: Degraded` | no Redis configured | correct for one instance; do not add a second |

---

## 10. Routine governance operations

All of these are also in the UI; the API calls are here for scripting and for when the UI is the
thing that is broken.

```bash
ADMIN=$(curl -s -X POST localhost:5201/api/auth/login -H 'Content-Type: application/json' \
  -d '{"email":"admin@accessdesk.dev","password":"Admin@123!"}' | jq -r .accessToken)

# Add an application (needs an existing AppOwner user id)
curl -s -X POST localhost:5201/api/applications -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' \
  -d '{"name":"Payroll","description":"HR payroll","ownerId":3}'

# Add a blocking SoD rule between two (application, level) pairs
curl -s -X POST localhost:5201/api/sod-conflicts -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' \
  -d '{"firstApplicationId":1,"firstLevel":"Admin","secondApplicationId":2,"secondLevel":"Admin","riskDescription":"...","isBlocking":true}'

# Offboard (leaver): deactivates, expires grants, revokes tokens, kills sessions
curl -s -X POST localhost:5201/api/jml/leaver -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{"userId":5}'
```

Login is rate limited to 5/min per IP; a script that signs in on every call will start getting
429s. Sign in once and reuse the token until it expires (15 minutes).

---

## 11. Do not

- Do not run two instances without `DistributedState:RedisConnectionString`. It fails quietly, in
  exactly the way the shared-state work existed to prevent.
- Do not `UPDATE` or `DELETE` `AuditLogs`. The context rejects it in code; a manual statement
  breaks the chain and the verify endpoint will say so forever.
- Do not delete `audit:chain-lock` while writers are running.
- Do not replay dead letters before fixing the handler, and do not forget to clear `LockedUntil`.
- Do not restart the API to "clear" an outbox problem; a restart does not change the table, and
  the table is the state.
- Do not treat `docker compose up` as verified: the Compose file in this repository does not
  parse (see `KNOWN_ISSUES.md`).
