# Runbook

Organised by symptom. Find the thing you can see, read what it means, run the checks, apply the fix,
confirm it worked. Every symptom here has a longer explanation in
[`FAILURE_MODES.md`](FAILURE_MODES.md); this file is the procedure.

Commands are `bash`. The same flags work in PowerShell except environment variables, which are
`$env:NAME = "value"`.

| Thing | Value |
| --- | --- |
| API base URL | `http://localhost:5201` on the host, `http://localhost:5000` in Compose |
| SQL Server | `sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -d AccessDeskDb` |
| Redis | `redis-cli -u "${ACCESSDESK_REDIS_CONNECTION:-localhost:6379}"` |
| Key prefix | `accessdesk:` (`DistributedState:KeyPrefix`) |
| Logs | stdout (Serilog console) and `logs/accessdesk-<date>.log` |

## Before you touch anything

One instance without Redis is a correct deployment. Two instances without Redis is not: token
revocation, rate limiting and audit sequencing all become per-process, and none of them fail loudly.
`DistributedState:RedisConnectionString` must be set before a second instance exists, and
`/health/ready` must report `backend: redis` and `sharedAcrossProcesses: true` first.

On startup, outside the `Testing` environment, the API runs `Database.MigrateAsync()`, then
`DatabaseSeeder` in `Development`, then `AuditLogChainInitializer.BackfillLegacyRowsAsync`. The
backfill issues `UPDATE`s against `AuditLogs` under a `SERIALIZABLE` transaction but does not take
the chain lease, so it must never run on two instances at once. Start one, wait until it serves,
then start the rest. `docs/MIGRATION.md` has the ordered procedure.

## First sixty seconds

```bash
curl -s localhost:5201/health/live | jq -r .status
curl -s localhost:5201/health/ready | jq '.status, (.checks[] | {name, status, description})'
curl -s localhost:5201/metrics | grep -E '^accessdesk_'
redis-cli -u "${ACCESSDESK_REDIS_CONNECTION:-localhost:6379}" PING
```

Liveness stays green during a Redis outage on purpose: restarting the process does not fix a store
that is down.

| What you see | Means | Entry |
| --- | --- | --- |
| `distributed_state: Unhealthy` | the store is unreachable | §1 |
| `distributed_state: Degraded`, `backend: in-memory` | no store configured, one instance only | §12 |
| `database: Unhealthy`, everything 500 | SQL Server unreachable | §2 |
| writes 503, reads 200 | shared state or the chain lock | §3, §4 |
| 401 on everything | revocation state cannot be read at all | §1 |
| `outbox: Degraded`, `lagSeconds` high | delivery behind | §6 |
| `outbox: Unhealthy`, `lastCycleStartedAt` stale | delivery stopped | §7 |
| `outbox: Degraded`, `deadLettered > 0` | one message will never deliver | §8 |
| `smtp: Degraded` | relay down, workflows unaffected | §11 |
| `expiry_worker: Degraded` | a grant could not be expired | §10 |
| all green, one client gets 409 | two writers raced; not an incident | §5 |

What each health check does not tell you:

| Check | Green means | It does not mean |
| --- | --- | --- |
| `self` | the process answers | anything about dependencies |
| `database` | `CanConnectAsync` returned true | the schema is current, or writes are fast |
| `distributed_state` | the store answers a ping, or the process is using local state (Degraded) | the store has data in it |
| `expiry_worker` | the last cycle finished without dead letters | the worker is running right now |
| `outbox` | a cycle started within 2 minutes, no dead letters, lag under 5 minutes | the processor is still running right now |
| `smtp` | a TCP connection opened within 500 ms | mail will be accepted |

---

## 1. Nobody can sign in

**How you know.** `POST /api/auth/login` returns 429 or 503. Users report being logged out. If it is
401 on every authenticated call, you are in the second half of this entry.

**First three checks.**

1. `redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" PING`. `login` and `auth-refresh` fail closed, so a
   store outage shows up as 429 with a synthetic 30 s `Retry-After`, not as a 500.
2. `curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="distributed_state")'`.
   Expect `Unhealthy`, `canServeGovernanceTraffic: false`, `backend: redis`.
3. `grep -E 'Shared state is unavailable while validating a token|Revocation state is unavailable' logs/accessdesk-*.log | tail`.

**The fix.** Restore the store. Nothing needs replaying: `TokenVersion`, `DeactivatedAt` and
`UserSessions` are the truth and the cache refills on first use.

A 401 storm with `distributed_state: Degraded` or `Unhealthy` and `database: Healthy` is the
revocation fallback failing, not an auth bug. If SQL is also down, `OnTokenValidated` calls
`context.Fail` and every token is refused.

The narrow case that returns 503 instead of 429: the store answered the rate-limit script and then
failed on the version publish at the end of `Login`. Same fix, and the sign-in did not happen.

**Confirm.** `PING` answers `PONG`, `distributed_state` reports `Healthy` with `backend: redis`, and
one login returns 200. Then check the cache refilled:

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" --scan --pattern 'accessdesk:auth:*' | head
```

## 2. Everything fails, reads included

**How you know.** 500s across the board, `database: Unhealthy`, and a restart loops instead of
starting.

**First three checks.**

1. `sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -Q "SELECT 1"`.
2. `curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="database")'`.
3. The startup log: `Database.MigrateAsync()` throws before Kestrel binds, so a crash loop is the
   expected shape until SQL returns.

**The fix.** Restore SQL Server. There is nothing to reconcile afterwards: every write either
committed with its audit row and its outbox row, or never happened. The outbox drains by itself
once the database is back, which is the reason the row is written in the same transaction.

**Confirm.** `database: Healthy`, one read returns 200, and the outbox lag stops growing:

```sql
SELECT Status, COUNT(*) AS n, MAX(ProcessedAt) AS last_processed
FROM OutboxMessages GROUP BY Status;
```

## 3. Writes fail, reads work

**How you know.** Every governance write returns 503 with `Retry-After: 5`. Reads return 200. This
is the signature of the audit chain gate, not of a database problem.

**First three checks.**

1. `curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="distributed_state")'`.
   `Unhealthy` means the store is unreachable and the gate refused immediately.
2. The log line. Two different ones mean two different things:
   `Could not connect to the shared state store` / `Shared state command failed for key
   'accessdesk:audit:chain-lock'` is §1. `Could not acquire the audit chain lock within 10s` is §4.
3. `redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" PTTL accessdesk:audit:chain-lock`.

**The fix.** Store unreachable: restore it. Writes resume at once and the chain continues from its
last committed row, because a refused append consumes no sequence number. If the gate timed out
against a live holder, go to §4.

**Confirm.** One governance write returns 200, and the audit row for it is at the head of the chain:

```sql
SELECT TOP 5 SequenceNumber, Timestamp, Action, ActorId FROM AuditLogs ORDER BY SequenceNumber DESC;
```

## 4. The log says the chain lock could not be acquired

**How you know.** 503 on writes, reads fine, and this line:

```
Could not acquire the audit chain lock within 10s. The append is refused so the chain cannot fork.
```

**First three checks.**

1. `redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" GET accessdesk:audit:chain-lock` and
   `PTTL accessdesk:audit:chain-lock`.
2. `PTTL` counting down and resetting to about 30000 every ~10 s means a live writer is renewing it.
3. Find that writer: it is the oldest in-flight write, and `X-Correlation-Id` in the log identifies
   the request.

**The fix.** Two cases, and they are not the same.

`PTTL` stuck around 30000 and not moving means the holder died. It clears itself in under 30 s and
you should do nothing.

`PTTL` renewing means the holder is alive and stuck, and every governance write in the deployment is
blocked behind it for as long as it stays stuck. Cancel the request (a client disconnect cancels it
and releases the lease in the unit of work's `finally`) or restart that instance.

Do not `DEL` the key unless you are certain no writer is mid-transaction. It is the only thing
serialising appends. Deleting it lets two writers seal the same sequence number; the unique index on
`AuditLogs.SequenceNumber` fails one of them with a 500 instead of forking the chain, which is a
worse incident than the one you started with.

**Confirm.** Writes return 200 and `PTTL` reports the key gone or owned by the new writer. The chain
still verifies (§9).

## 5. A request was refused with 409

**How you know.** One client gets `application/problem+json` with status 409 on an approve, reject,
cancel, review decision or application edit.

**First three checks.**

1. Which request, from `X-Correlation-Id` in the response header.
2. `SELECT Id, Status, RowVersion FROM AccessRequests WHERE Id = @id`. The `rowversion` changed,
   which is the whole mechanism.
3. Whether the same client keeps getting 409 on the same row.

**The fix.** Nothing. The loser of an optimistic-concurrency race is refused and its transaction,
including its audit row, rolls back. A repeated 409 from one client is a retry loop in that client.

**Confirm.** Reload the row: one status, one audit row for the transition.

```sql
SELECT SequenceNumber, Timestamp, Action, ActorId FROM AuditLogs
WHERE EntityType = 'AccessRequest' AND EntityId = @id ORDER BY SequenceNumber DESC;
```

## 6. Notifications and provisioning are late

**How you know.** `outbox: Degraded` with `lagSeconds` above 300. Governance writes still return
200. People report approvals they were not emailed about.

**First three checks.**

1. The table, twice a minute apart. `/health/ready` reports the last completed cycle, so its numbers
   can be stale; the table is the state.

   ```sql
   SELECT COUNT(*) AS pending,
          SUM(CASE WHEN NextAttemptAt <= SYSUTCDATETIME() THEN 1 ELSE 0 END) AS due,
          MIN(CreatedAt) AS oldest,
          DATEDIFF(SECOND, MIN(CreatedAt), SYSUTCDATETIME()) AS lag_seconds
   FROM OutboxMessages WHERE Status = 'Pending';
   ```

2. `SELECT TOP 10 Id, EventType, AttemptCount, NextAttemptAt, LEFT(LastError, 300) FROM OutboxMessages
   WHERE Status = 'Pending' ORDER BY CreatedAt;` The handler exception is in `LastError`.
3. Whether the target is slow: SMTP timeouts, a saturated database, a SCIM target answering slowly.

**The fix.** Lag falling on the second read means wait. Lag flat with a repeating `LastError` means
fix the cause, then let it retry. `Outbox:BatchSize` (20) and `Outbox:PollInterval` (5 s) are
throughput settings and need a restart; raising them on a saturated database makes it worse.

**Confirm.** `lag_seconds` falls and `/health/ready` reports `outbox: Healthy`.

## 7. Nothing is being delivered at all

**How you know.** `outbox: Unhealthy` because no cycle has started for 2 minutes
(`Outbox:ProcessorStaleAfter`), or because lag passed 30 minutes (`Outbox:LagCriticalThreshold`).

**First three checks.**

1. `curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="outbox")'`. Read
   `data.processorExpected`, `data.lastCycleStartedAt`, `data.pending`, `data.deadLettered`.
2. The table, twice a minute apart:

   ```sql
   SELECT Status, COUNT(*) AS n, MIN(CreatedAt) AS oldest, MAX(ProcessedAt) AS last_processed
   FROM OutboxMessages GROUP BY Status;
   ```

   `last_processed` frozen while `Pending` grows is a stopped processor.
3. `SELECT Id, EventType, LockedBy, LockedUntil FROM OutboxMessages
   WHERE Status = 'Pending' AND LockedUntil < SYSUTCDATETIME();` A lapsed lease is claimable, so
   these rows self-heal within 2 minutes if a processor is running.

**The fix.** Restart the API instance. Claiming is conditional on
`Status = 'Pending' AND NextAttemptAt <= now AND (LockedUntil IS NULL OR LockedUntil <= now)`, so a
restart cannot double-deliver a row another instance still holds, and rows leased by the dead
process come back once their lease lapses. At most one batch is redelivered.

**Confirm.** `lastCycleStartedAt` moves, `Pending` falls, `outbox` returns to Healthy.

## 8. One message keeps failing

**How you know.** `outbox: Degraded` with `deadLettered > 0`. After 5 attempts (2 s, 4 s, 8 s, 16 s)
the row is `DeadLettered` and nothing will deliver it again.

**First three checks.**

1. What is waiting:

   ```bash
   curl -s "localhost:5201/api/outbox/dead-letters?limit=50" \
     -H "Authorization: Bearer $TOKEN" | jq '.items[] | {id, eventType, attemptCount, deadLetteredAt, lastError}'
   ```

   `limit` defaults to 50 and is clamped to 200. There is no `pageSize` parameter.

2. `LastError`. The usual causes: an `EventType` with no registered handler (a renamed CLR type, or
   a row written by an older version), a payload that no longer deserializes, one recipient the
   relay rejects, or a SCIM target that stays down.
3. Whether the cause is fixed yet. Replaying into the same broken handler burns the budget again.

**The fix.** Fix the cause, then replay through the API as a SecurityAdmin. This is the audited
path: it resets status, attempts, lease, `LastError` and the dead-letter stamp in one transaction
with an `OutboxDeadLetterReplayed` row naming your principal, the message id and the error it
recovered from.

```bash
curl -s -X POST localhost:5201/api/outbox/dead-letters/1234/replay \
  -H "Authorization: Bearer $TOKEN" | jq
```

A second replay answers 409 with a `ProblemDetails` body naming the message and its current status,
and writes nothing. Handlers that already recorded a delivery receipt are skipped, so a partially
delivered message finishes the rest without repeating what worked.

If the API is down, the statement below still works. It is not audited, so record it in the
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

Run it from SSMS, `sqlcmd`, or any other client connection rather than from inside the application:
the processor builds a fresh scope per message, so a statement from another connection cannot leave
the running app holding a stale row.

**Confirm.**

```sql
SELECT Id, Status, AttemptCount, ProcessedAt, LEFT(LastError, 200) AS error
FROM OutboxMessages WHERE Id = @id;
```

`Status` moves to `Processed` and `ProcessedAt` is set. If it dead-letters again with the same
`LastError`, the cause is not fixed.

Email is the one handler that can repeat a message: a crash between a successful send and the
receipt commit sends it twice, because SMTP has no idempotency key.

## 9. The audit chain does not verify

**How you know.** `GET /api/audit-logs/verify` returns `isValid: false`.

**First three checks.**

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

1. `reason`. Sequence gap or reordering, `PreviousHash` mismatch (a deleted or moved row),
   `RecordHash` mismatch (a payload edited after sealing).
2. `legacyFormatRecords`. Non-zero is normal on an upgraded database; rows sealed before the v2
   format verify against the legacy format, and only up to the first v2 row.
3. `brokenAtSequenceNumber` against backups or the SIEM export.

**The fix.** There is none, and that is the point. Treat it as tampering. Do not attempt to repair
the chain: no code path may update an audit row, and `AccessDeskDbContext` throws if one is
attempted. `AuditLogChainInitializer` is the only code that issues an `UPDATE` against `AuditLogs`
and it runs once at startup, before the instance serves traffic.

**Confirm.** Nothing to confirm. The output is the evidence; preserve it before you restart anything,
because a restart re-runs the backfill path.

## 10. A grant past its end date is still active

**How you know.** `expiry_worker: Degraded`, or a user who should have lost access still has it.

**First three checks.**

1. `curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="expiry_worker")'`. Read
   `lastBatchDeadLetterCount`, `lastError`, `lastRunAt`.
2. `accessdesk_expiry_failures` in `/metrics`.
3. The grant: `SELECT Id, Status, EndDate, RowVersion FROM AccessRequests WHERE Id = @id`. The
   worker claims each candidate with a row-version-guarded update and a 5-minute claim, retries that
   one item 3 times (150 ms, 300 ms apart), then releases the claim.

**The fix.** Read the worker log for the request id and the exception. The worker runs hourly, so a
failed item waits for the next cycle. If the row is wedged, expire it through the normal
administrative path rather than an `UPDATE` on `Status`: the audit chain keeps the grant's history,
and deleting the row loses its end.

**Confirm.** The grant is `Expired`, an `AccessRequest.Expired` row is in the audit chain, and
`lastBatchDeadLetterCount` is back to 0 on the next cycle.

## 11. Mail is not arriving

**How you know.** `smtp: Degraded`. Approvals, rejections and review invitations are visible in the
app and absent from inboxes.

**First three checks.**

1. `curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="smtp")'`. The check opens a
   TCP connection with a 500 ms budget and never reports Unhealthy.
2. The relay itself, from the host: `nc -vz <host> <port>`.
3. Dead letters with `EventType = EmailDispatchRequested` (§8).

**The fix.** Restore the relay, then replay the dead letters. Nothing in the governance path waits on
SMTP: an approval does not fail because the relay is down, and the in-app notification is a separate
handler on the same message.

**Confirm.** A fresh approval produces an email, and `smtp` is Healthy.

## 12. Degraded but serving

None of these need an incident and none should page anyone.

| Signal | Meaning | Action |
| --- | --- | --- |
| `distributed_state: Degraded`, `backend: in-memory` | no store configured | correct for one instance; do not add a second |
| `smtp: Degraded` | relay unreachable | fix the relay; notifications queue in the outbox |
| `expiry_worker: Degraded` with `lastBatchDeadLetterCount > 0` | one grant could not be expired | §10 |
| `outbox: Degraded` from lag only | side effects late, not lost | §6 |
| `outbox: Degraded` from dead letters only | one message stuck | §8 |
| one client getting 409 | optimistic concurrency working | §5 |

## 13. Security events

### Suspected refresh-token replay

The account is already contained when this row exists: every session ended, every live refresh
token revoked, `TokenVersion` raised.

```sql
SELECT SequenceNumber, Timestamp, ActorId, Details FROM AuditLogs
WHERE Action = 'Security.RefreshTokenReuseDetected' ORDER BY SequenceNumber DESC;

SELECT Id, UserId, DeviceLabel, IpAddress, LastIpAddress, CreatedAt, RevokedAt, RevokedReason
FROM UserSessions WHERE UserId = @userId ORDER BY CreatedAt DESC;
```

The user signs in again. Then do the part the system cannot: the audit row gives the time, the
session rows give the devices and addresses involved.

If the publish to shared state failed after that commit, other instances keep the old version entry
until it expires (24 hours). Close the window by deleting the key, which forces the next read to
fall back to SQL:

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" DEL "accessdesk:auth:token-version:<userId>"
```

### Revoke everything for one user, now

```bash
# As the user, every session:
curl -s -X POST localhost:5201/api/auth/revoke-sessions -H "Authorization: Bearer $USER_TOKEN"

# As a security admin, one session:
curl -s -X DELETE "localhost:5201/api/auth/users/<userId>/sessions/<sessionId>" \
  -H "Authorization: Bearer $ADMIN_TOKEN"
```

Both are audited (`Security.AllSessionsRevoked`, `Security.SessionRevokedByAdministrator`). The
user's own call writes the revocation rows and then publishes, so it answers 200 even if the publish
fails; the admin's per-session call writes the session marker first and answers 503 if the store is
down, which means the session is still alive and the call should be repeated.

### Signing-key rotation

1. Generate a key of at least 32 bytes in the secret manager. Shorter and the API refuses to start.
2. Update `Jwt:Secret` / `Jwt__Secret` and restart the instances.
3. Every outstanding access token fails signature validation. Clients refresh with a valid refresh
   token, or sign in again.
4. If the key leaked rather than aged, also revoke: refresh tokens are still valid under the new
   key, and an attacker holding one keeps working otherwise.

## 14. Routine governance operations

All of these are in the UI. The API calls are here for scripting and for when the UI is what is
broken.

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

# Offboard: deactivates, expires grants, revokes tokens, kills sessions
curl -s -X POST localhost:5201/api/jml/leaver -H "Authorization: Bearer $ADMIN" \
  -H 'Content-Type: application/json' -d '{"userId":5}'
```

Login is rate limited to 5/min per IP, so a script that signs in on every call starts getting 429s.
Sign in once and reuse the token for its 15 minutes.

The leaver answers 200 once its rows commit. If the publish to shared state then fails it logs a
warning and does not throw, so a 200 from the leaver does not mean every instance has seen it. Do not
re-run it: it answers "User is already deactivated". Delete the user's version key instead.

## 15. Do not

- Do not run two instances without `DistributedState:RedisConnectionString`. It fails quietly.
- Do not `UPDATE` or `DELETE` `AuditLogs`. The context rejects it in code, and a manual statement
  breaks the chain for good.
- Do not delete `accessdesk:audit:chain-lock` while writers are running.
- Do not replay dead letters before fixing the handler, and do not forget to clear `LockedUntil` in
  the manual statement.
- Do not restart the API to "clear" an outbox problem. A restart does not change the table, and the
  table is the state.
- Do not read the Compose `api` container's health status as a signal. Its healthcheck runs `curl`,
  which the `aspnet:10.0` runtime image does not ship, so it reports `unhealthy` forever while the
  API is fine. Nothing gates on it. Use `/health/ready` from the host.

## What in here is read, not run

No .NET SDK, SQL Server or Redis was available where this was written, so the procedures were
checked against the source rather than executed: the status codes come from
`GlobalExceptionMiddleware`, the lease timings from `DistributedAuditChainGate` and
`OutboxProcessingOptions`, the SQL from the entity mappings. A first reader on a real deployment
should expect to correct wording, not behaviour.
