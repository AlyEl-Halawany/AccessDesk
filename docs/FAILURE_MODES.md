# Failure modes

A catalogue of what breaks, what the system actually does when it breaks, how an operator
finds out, and what recovery looks like. Every entry is grounded in the code as of
`feat/transactional-outbox` (`e352d91`); where the honest answer is that the system degrades
badly, the entry says so instead of describing the design's intent.

Two rules for reading this document:

- "What it does now" is behaviour, not aspiration. If a mechanism exists only in a comment, it
  is called out.
- Detection is what an operator can actually observe today: a health payload, a metric, a log
  line, a response code, or a SQL query. Where a signal is misleading, that is stated.

## The shared state map

Three different concerns ride on one store (`IDistributedStateStore`), which is why "Redis is
down" is not one failure mode but five. Keys, all prefixed by `DistributedState:KeyPrefix`
(default `accessdesk:`):

| Key | Written by | TTL | Read on the hot path |
| --- | --- | --- | --- |
| `auth:token-version:{userId}` | `TokenRevocationStore` | 1440 min (`TokenRevocationEntryTtlMinutes`) | every authenticated request |
| `auth:session:{sessionId:N}` | `TokenRevocationStore` | session lifetime, or 1440 min for `revoked` | every authenticated request that carries `sid` |
| `ratelimit:{policy}:{partition}` | `RedisDistributedStateStore` fixed-window script | one window (60 s) | every request that hits a policy |
| `audit:chain-lock` | `DistributedAuditChainGate` | 30 s, renewed every 10 s | every governance write that appends an audit row |
| `mfa:challenge:{id}` | `MfaChallengeStore` | 300 s (`ChallengeTtlSeconds`) | MFA sign-in only |
| `health:ping` | readiness probe | none | `/health/ready` |

Revocation reads are a single `MGET` for the version key and the session key, so the hot path
costs one round trip, not two. The audit lock is acquired with `SET NX PX`, renewed and
released with Lua compare-and-set scripts. Rate limiting is `INCR` + `PEXPIRE` in one script.

---

## 1. Redis unreachable

Five operations fail in four different ways. There is no single answer, and two of them are
deliberately fail-open.

### 1a. Revocation read (token validation)

**What it does now.** `TokenRevocationStore.GetAccessTokenStateAsync` catches
`DistributedStateUnavailableException`, logs a warning, and reads the answer from SQL Server
instead: `ApplicationUser.TokenVersion` and `DeactivatedAt` for the version, `UserSessions` for
the session verdict. The answer stays correct and the cost becomes one query per authenticated
request. The SQL answer is written back to the store, and that write failing is swallowed,
because serving the SQL answer was the point.

If SQL Server is also unreachable, the exception escapes into `JwtBearerEvents.OnTokenValidated`,
which calls `context.Fail("Revocation state is unavailable; the token cannot be validated.")`.
The result is a 401, not a 500. A token whose revocation state cannot be checked is not
accepted.

**How you detect it.** `/health/ready` reports `distributed_state: Unhealthy` with
`canServeGovernanceTraffic: false` and the description naming which operations fail closed.
Log lines: `Shared state is unavailable while validating a token for user {UserId}; falling back
to SQL` and `Shared state is unavailable while checking token revocation for user {UserId};
falling back to SQL`. Latency rises by roughly the configured Redis timeouts per request
(`ConnectTimeout` and `SyncTimeout` are both 2 s), because a call that finds the connection down
attempts a reconnect and then a command that cannot be served.

**How you recover.** Fix Redis, or point `DistributedState:RedisConnectionString` at a working
server and restart. No data is lost: the durable values are in SQL and the store repopulates on
first use. Nothing needs replaying.

**Note.** If both Redis and SQL are down, operators see a wave of 401s rather than 503s. That
is correct behaviour and it looks exactly like a mass logout, so check `/health/ready` before
believing a user report.

### 1b. Revocation write

**What it does now.** `SetMinimumValidTokenVersionAsync` and `MarkSessionRevokedAsync` do not
catch. They throw, and the exception propagates to `GlobalExceptionMiddleware`, which turns it
into a **503** titled "Shared state is unavailable." `GlobalExceptionMiddleware` maps
`DistributedStateUnavailableException` to 503 and sets `Retry-After: 5`, because the request was
well formed and the caller did nothing wrong: shared state being unreachable is a temporary
condition, not a server fault, and the retry hint is what lets a client back off instead of
retrying blindly.

The call sites differ in what has already happened when the write fails:

| Call site | State at failure | Result |
| --- | --- | --- |
| `AuthController.Login` (`SetMinimumValidTokenVersionAsync` before the session starts) | nothing written | 503, no session. Password sign-in is unavailable while the store is down. |
| `TokenService.EndSessionAsync` (logout, `DELETE /api/auth/sessions/{id}`) | marker write happens before the row change | 503, nothing changed. The session survives. |
| `TokenService.EndAllSessionsAsync` (`POST /api/auth/revoke-sessions`) | store writes happen before `SaveChanges` | 503, nothing changed. **No** session is revoked. |
| `TokenService.RevokeForReuseAsync` (replay detection) | store writes happen before `SaveChanges` | 503, nothing committed. See entry 8. |
| `JmlController.Leaver` | store write happens **after** the transaction commits | 503 with the deactivation already committed. See entry 8 for the consequence. |
| `TokenService.MarkSessionActiveAsync` (session start) | wrapped in a `try`/`catch` | warning logged, session works, validation falls back to SQL. The one write that is allowed to fail. |

**How you detect it.** 503s on the auth and JML endpoints, with the underlying
`DistributedStateUnavailableException` logged as a warning under `Shared state was unavailable
on {Method} {Path}`. `/health/ready` is Unhealthy at the same time.

**How you recover.** Restore Redis and repeat the operation. For a `Leaver` that returned 503
after committing, do not repeat it: the account is already deactivated and a retry answers
`User is already deactivated`. Instead, re-run the revocation publish by calling
`POST /api/auth/users/{userId}/sessions` cleanup or `POST /api/auth/revoke-sessions` as that
user is not possible, so the operator path is entry 8's "close the window": the store entry is
the only thing missing, and it is repopulated from SQL on the next read after the old entry
expires (up to 24 h) or immediately if the key is deleted by hand:

```bash
redis-cli DEL "accessdesk:auth:token-version:<userId>"
```

That delete is safe: the next read misses, reads SQL, sees `DeactivatedAt`, and returns
`int.MaxValue`.

### 1c. Rate limiting

**What it does now.** Four policies, two decisions, both asserted by tests
(`RateLimitMultiInstanceTests`):

| Policy | Budget | Store unreachable | Why |
| --- | --- | --- | --- |
| `login` | 5/min | fail closed, 429 | unlimited password guessing is not recoverable |
| `auth-refresh` | 15/min | fail closed, 429 | same |
| `api-write` | 60/min | fail open, allowed | sheds load, protects no credential |
| `global` | 180/min | fail open, allowed | taking the API down for load shedding is the worse outcome |

The fail-closed lease carries a synthetic `Retry-After` of 30 s, so a client is told to wait
rather than to retry immediately.

**How you detect it.** 429s on `/api/auth/login`, `/api/auth/refresh`, `/api/auth/external` and
`/api/auth/mfa/verify` while other endpoints keep working. The refusal reason string
("shared state unavailable; failing closed") is only visible through
`RateLimitLease.TryGetMetadata`, not in the HTTP body.

**How you recover.** Restore Redis. Nothing to replay. If the outage is long, note that login
is unavailable for its duration, which means no new sessions anywhere in the deployment.

### 1d. Audit sequencing

**What it does now.** Fails closed, and fast. `DistributedAuditChainGate.AcquireAsync` calls
`SetStringIfAbsentAsync` and rethrows `DistributedStateUnavailableException` immediately; the
10 s `AuditChainAcquireTimeoutSeconds` budget only applies when the lock is *held by someone
else*, not when the store is unreachable.

Every write that appends an audit row therefore fails: request submission, approval, rejection,
cancellation, SoD resolution, application and SoD-rule changes, review decisions, JML, session
administration, MFA success and failure records, and the leaver. Reads keep working. The API
returns 503 for the write, and the transaction rolls back, so no state change happens without
its audit row. That is the trade: governance writes stop rather than commit unsequenced.

Two knock-on effects worth knowing:

- `MfaService.CompleteAsync` writes `Security.MfaSucceeded` in a *second* save after the session
  has committed. If that save fails, the user has a working session and no audit record of the
  factor being satisfied. The session is real; the evidence is missing.
- `TokenService.RevokeForReuseAsync` and `EndAllSessionsAsync` publish to the store before they
  save, so a store outage also blocks the security response itself (entry 8).

**How you detect it.** 503s on every write endpoint, `accessdesk_http_requests_total{status="503"}`
climbing, and log lines containing `Could not connect to the shared state store (Redis)` or
`Shared state command failed for key 'accessdesk:audit:chain-lock'`. `/health/ready` Unhealthy.
Reads (`GET`) keep returning 200, which is the signature that separates this from a database
outage.

**How you recover.** Restore Redis. Writes resume immediately, and the chain continues from its
last committed row; sequence numbers are not consumed by a failed append.

### 1e. MFA challenges

**What it does now.** `MfaChallengeStore.IssueAsync` and `RedeemAsync` do not catch. A
password-correct sign-in for an MFA-enabled account returns 503 at challenge issue; a
`POST /api/auth/mfa/verify` returns 503 at redemption. MFA-enabled users cannot sign in at all
while the store is down. Non-MFA users are unaffected by this path, but see 1b: password login
still needs the store.

**How you detect it.** 503s on `/api/auth/login` for a subset of users only, plus the same
`Shared state was unavailable on {Method} {Path}` warning.

**How you recover.** Restore Redis. In-flight challenges are lost (5-minute TTL anyway); users
sign in again.

### 1f. Readiness

`/health/live` stays green throughout, deliberately: restarting the process would not fix a
Redis outage. `/health/ready` goes Unhealthy with
`canServeGovernanceTraffic: false`. A load balancer that honours readiness removes the instance
from rotation, which for this failure is the correct outcome: the instance cannot do the work.

---

## 2. Redis loses its data (flush, eviction, failover to an empty replica)

**What it does now.** Correctness survives; cost and rate limits do not.

| Lost key | Consequence |
| --- | --- |
| `auth:token-version:*` | Next validation misses, reads SQL, gets the right answer, repopulates. One query per affected user, once. A revoked token stays revoked because SQL holds `TokenVersion` and `DeactivatedAt`. |
| `auth:session:*` | Next validation misses, reads the `UserSessions` row. A revoked session stays revoked. |
| `ratelimit:*` | Every window restarts. An attacker gets a fresh budget for the remainder of the current minute. No permanent effect. |
| `audit:chain-lock` | If it was not held, the next writer takes it normally. If it *was* held and the key vanishes mid-transaction, a second writer can enter the read-head/seal/commit sequence; the unique index on `AuditLogs.SequenceNumber` rejects one of the two commits and that writer's governance write fails with a 503. The chain does not fork. |
| `mfa:challenge:*` | Challenges in flight are lost. Users restart sign-in. |

**How you detect it.** No direct signal. Watch for a burst of single SQL queries per request
(latency, `Microsoft.EntityFrameworkCore` logs at Information are off by default, so use
`/metrics` latency or a database-side query counter), a sudden return of rate limiting for
traffic that was being refused, and `The audit chain lock lease was lost while held; another
instance may now be writing the chain` if a lock was evicted under a live writer.

**How you recover.** Nothing to do. The store is a cache plus a coordination point, not a source
of truth. If Redis was configured with persistence (the Compose service runs
`--appendonly yes`) a restart usually restores most of it anyway.

**What is not covered.** There is no readiness signal that distinguishes "empty Redis" from
"healthy Redis". An empty store looks healthy, because `PingAsync` does a `GET` on
`health:ping` and ignores the result.

---

## 3. Outbox processor lagging

**What it does now.** Delivery continues, just late. Lag is the age of the oldest row still
`Pending`, computed from `OutboxMessages.CreatedAt` in each cycle, and it is read against two
thresholds:

| Lag | `outbox` check on `/health/ready` | Why |
| --- | --- | --- |
| above `Outbox:LagThreshold` (default 5 minutes) | **Degraded** | The governance write succeeded; only the side effect is late. |
| above `Outbox:LagCriticalThreshold` (default 30 minutes) | **Unhealthy** | Delivery has stopped rather than slowed, and the instance should stop advertising itself as ready. |

The split is deliberate, and it is the answer to "should readiness fail when the outbox lags".
Readiness that fails at five minutes takes a healthy instance out of rotation for a transient
backlog, and because the processor runs inside this process, removing the instance does not make
delivery any faster: it turns a slow outbox into an outage. Thirty minutes is long enough that
the backlog is no longer transient and short enough that a stopped processor is caught inside one
on-call shift. Liveness never looks at lag at all: a restart would not fix a downstream SMTP
server, and a late side effect is not a dead process.

Causes in practice, in order of likelihood: a slow handler holding the batch, a saturated
database, a growing batch backlog because `BatchSize` (20) is small and claiming costs two round
trips per message, or a downstream SMTP server timing out.

**How you detect it.** `/health/ready`:

```bash
curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="outbox") | {status, description, data}'
```

`data.lagSeconds`, `data.pending`, `data.due`, `data.oldestPendingAt`, `data.lastSuccessAt`,
`data.lastError`. Metrics: `accessdesk_outbox_lag_seconds` (gauge) and
`accessdesk_outbox_processed_total` (counter). Authoritative check, because the health payload is only
as fresh as the last cycle:

```sql
SELECT
  COUNT(*) AS pending,
  SUM(CASE WHEN NextAttemptAt <= SYSUTCDATETIME() THEN 1 ELSE 0 END) AS due,
  MIN(CreatedAt) AS oldest,
  DATEDIFF(SECOND, MIN(CreatedAt), SYSUTCDATETIME()) AS lag_seconds
FROM OutboxMessages
WHERE Status = 'Pending';
```

**How you recover.** If lag is falling, wait. If it is flat, find out why: `LastError` on the
oldest rows names the handler exception, and `LockedBy`/`LockedUntil` show whether a processor
is holding rows it cannot finish. A row whose lease is expired is claimable again, so a stuck
processor self-heals when the lease lapses (2 minutes). Raising `Outbox:BatchSize` or
`Outbox:PollInterval` needs a restart and is a throughput change, not a repair.

---

## 4. Outbox processor stopped

**What it does now.** Nothing is delivered. Readiness is the in-product signal that catches it,
and it catches it because the check stopped trusting the last completed cycle.

- `OutboxProcessor` is registered as a hosted service in the API process
  (`Program.cs`, skipped only in the `Testing` environment). If the API is up, a processor is
  expected to be running, and `OutboxWorkerState.ExpectProcessor()` records that expectation. If
  the API is down there is no processor, but then nothing is serving traffic either.
- The loop catches every exception from a cycle and continues (`Outbox cycle failed`), so the
  loop only exits on shutdown. A permanently failing cycle keeps the loop alive and keeps
  retrying at `PollInterval`; that is entry 3 (lag), not this one.
- `OutboxHealthCheck` reports **Unhealthy** when a processor is expected and no cycle has
  *started* for longer than `Outbox:ProcessorStaleAfter` (default 2 minutes), measured from
  `LastRunStartedAt` and, before the first cycle, from the worker state's creation time so a
  probe landing during startup does not call a starting worker a dead one.
  `data.processorExpected`, `data.lastCycleStartedAt` and `data.lastSuccessAt` in the payload show
  which branch decided.
- Before that check existed the state was only updated when a cycle *completed*, so a dead
  processor left the last good snapshot in place and readiness stayed green indefinitely. The
  snapshot is still what the lag and dead-letter branches read; only the liveness question is
  answered from the cycle start time.
- Liveness stays green: a stopped in-process worker is not fixed by restarting the process, and
  the instance still serves reads. Readiness is what takes it out of rotation.

Detect it from `/health/ready`; the SQL below is how you confirm it from the data side:

```sql
-- Is anything moving? Run twice, 60 s apart.
SELECT Status, COUNT(*) AS n, MIN(CreatedAt) AS oldest, MAX(ProcessedAt) AS last_processed
FROM OutboxMessages
GROUP BY Status;

-- Rows whose lease expired and were never finished: a processor died mid-batch.
SELECT Id, EventType, AttemptCount, LockedBy, LockedUntil
FROM OutboxMessages
WHERE Status = 'Pending' AND LockedUntil IS NOT NULL AND LockedUntil < SYSUTCDATETIME();
```

`MAX(ProcessedAt)` not advancing while `Pending` grows is the definition of "stopped".

**How you recover.** Restart the API instance. Claiming is conditional on
`Status = Pending AND NextAttemptAt <= now AND (LockedUntil IS NULL OR LockedUntil <= now)`, so
rows leased by the dead process are picked up once their lease lapses (2 minutes). Nothing is
lost; at most one batch is redelivered, and the delivery receipts make redelivery idempotent
except for email (see `docs/OUTBOX.md`).

**What is missing.** There is no separate worker process and no leader election, so the readiness
check is the heartbeat. If a future deployment moves delivery out of the API, the check has to
follow the processor: `ExpectProcessor()` is per-host, and a host that does not run a processor
reports `processorExpected: false` rather than a false alarm.

---

## 5. A poison message sitting in dead letter

**What it does now.** After `Outbox:RetryPolicy:MaxAttempts` (5 by default) failures the row
becomes `DeadLettered`. It is never claimed again, it stays in the table with `LastError`,
`AttemptCount` and `DeadLetteredAt`, it increments `accessdesk_outbox_dead_lettered_total`, and
`/health/ready` reports the `outbox` check as Degraded for as long as it exists. Degraded, not
Unhealthy: the instance keeps serving, because one undeliverable side effect is not a reason to
take the API out of rotation.

Backoff before dead-lettering is 2 s, 4 s, 8 s, 16 s (base 2 s, doubling, 5-minute cap), so a
poison message occupies about 30 seconds of retries and then stops.

Typical poison: an `EventType` with no registered handler (a renamed CLR type, or a message
written by an older version), a payload that no longer deserializes, an SMTP host that rejects
one specific recipient, or a notification handler that cannot resolve a security admin.

**How you detect it.**

```bash
curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="outbox")'
```

```sql
SELECT Id, EventType, AttemptCount, DeadLetteredAt, LEFT(LastError, 300) AS error
FROM OutboxMessages
WHERE Status = 'DeadLettered'
ORDER BY DeadLetteredAt DESC;
```

Log line at dead-letter time: `Outbox message {MessageId} ({EventType}) dead-lettered after
{Attempts} attempt(s)`, logged at Error with the exception attached.

**How you recover.** `POST /api/outbox/dead-letters/{id}/replay` as a SecurityAdmin claims the row,
clears the lease and the dead-letter stamp, resets the attempt budget and writes an
`OutboxDeadLetterReplayed` audit row naming the principal, the message id and the `LastError` it
recovered from. A second replay is a 409 and writes nothing. The manual statement below is the
fallback when the API is down; it must clear the lease as well as the attempt budget or the row is
not claimable:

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

Before replaying, fix the cause. Replaying into the same broken handler just burns the budget
again. Handlers that already recorded a receipt are skipped, so a partially delivered message
completes the rest without repeating what worked.

**Known limitation.** The manual UPDATE is still invisible in `AuditLogs`; the only evidence is the
`ProcessedAt`/`DeadLetteredAt` columns and the processor log. Replay through the endpoint, which is
audited.

---

## 6. Two managers approving the same request in the same millisecond

**What it does now.** One approval wins and the other is refused. The mechanism is
`AccessRequest.RowVersion` (SQL Server `rowversion`, `IsRowVersion()`), not a lock.

Both handlers read the request in `PendingManager`, both check that the caller is the
requester's manager, both call `ApproveByManager`, both append an audit row, both save. The
first `UPDATE` changes the row and the version; the second `UPDATE ... WHERE Id = @id AND
RowVersion = @old` matches zero rows, EF raises `DbUpdateConcurrencyException`, and
`GlobalExceptionMiddleware` maps it to **409 Conflict** with `application/problem+json`. The
loser's transaction rolls back, including its audit row, so there is exactly one approval record
and one notification.

The audit chain lease is not the arbiter here, but it interacts usefully. The two writes are
serialised by it, so whichever runs second seals a sequence number that it then discards when
the row-version check fails. Because the lease is released only after commit or rollback, the
abandoned sequence number is reused by the next writer and no gap appears in the chain.

Same shape for a double-clicked approval from one approver, for approve-racing-reject, and for a
manager approving while the requester cancels.

**How you detect it.** A 409 on one of the two clients. Nothing in `/metrics` counts 4xx, so
there is no counter to watch; the audit log shows a single `AccessRequest.ApprovedByManager`
for the request, and `X-Correlation-Id` on the 409 identifies the losing request.

**How you recover.** Nothing to repair. The client reloads the request and sees the new state.
A 409 is the correct answer to "act on a state you no longer have"; it is not an error to
investigate unless it happens repeatedly for one request, which would mean a client retry loop.

**What is not covered.** EF InMemory does not enforce `rowversion`, so this behaviour is proven
only by `SqlServerConcurrencyTests` against a real server. On a provider that ignores the
concurrency token, both writes would succeed and the second would overwrite the first.

---

## 7. The audit sink is unreachable

**What it does now.** There is no separate sink. The audit row is written by the same
`SaveChanges` as the state change it describes, in the same transaction, on the same SQL Server.
So "the audit sink is unreachable" collapses into entry 10, with one important asymmetry: the
system cannot enter the state where a governance change is committed but its audit record is
missing, because there is no second system to be missing from.

That is a real property, not a slogan: `EfUnitOfWork.SaveChangesAsync` captures domain events
into the outbox and saves the entity, the audit row and the outbox row in one transaction, and
`AuditChainSealer.SealPendingAsync` runs inside that same save.

The consequence of having no external sink is the one in `docs/THREAT_MODEL.md`: a DBA who can
write to the database can rewrite the chain from `GENESIS`, and nothing off-box contradicts it.
Shipping sealed rows to WORM storage or a SIEM is not implemented. `AuditLogChainInitializer` is
the only code path that issues an `UPDATE` against `AuditLogs` (a one-time backfill for rows
predating the chain), and it runs at startup, before the instance serves traffic.

**How you detect it.** As entry 10: `database: Unhealthy`, 500s on writes. Integrity drift, as
opposed to unavailability, is detected by the verify endpoint:

```bash
curl -s -H "Authorization: Bearer $ADMIN_TOKEN" localhost:5201/api/audit-logs/verify | jq
# { isValid, totalRecords, brokenAtAuditLogId, brokenAtSequenceNumber, reason, legacyFormatRecords }
```

**How you recover.** Restore SQL Server. The chain resumes from its last committed row. If
`isValid` is false, that is not an availability incident: compare `brokenAtSequenceNumber`
against external backups or SIEM and treat it as tampering (entry in `docs/RUNBOOK.md`).

---

## 8. A refresh token is stolen and replayed

**What it does now.** The replay is detected and the whole account is locked down, provided the
shared store is reachable.

Rotation is a conditional update on `RefreshToken.Version`. The winner writes a successor
(`Generation + 1`) and revokes the presented token with `ReplacedByTokenHash` set. When the same
token is presented again, `TokenService.HandleRevokedTokenAsync` sees `WasRotated` and calls
`RevokeForReuseAsync`, which raises `TokenVersion`, ends **every** session of the account,
revokes every live refresh token, and writes
`Security.RefreshTokenReuseDetected` with outcome `Blocked`.

Two presentations do not trigger it, on purpose:

- A token revoked **without** being replaced (sign-out, ended session, leaver) is a stale
  client, not an attacker. `RefreshResult.SessionEnded` or `Rejected`, no account-wide action.
- A presentation inside `RefreshToken:ReuseGraceSeconds` (default 0) of the rotation is treated
  as a client double submit. The default is strict: a false positive signs the user out and is
  visible and recoverable, a missed replay is silent.

The losing side of a simultaneous rotation race re-reads the row and is classified the same way,
so the detection does not depend on which instance saw the second presentation.

**How you detect it.** The client gets 401 with "This refresh token was already used. For safety,
all sessions for this account have been revoked." Log line: `Refresh token reuse detected for
user {UserId}; revoked {SessionCount} session(s) and rotated TokenVersion` at Warning. Audit:

```sql
SELECT SequenceNumber, Timestamp, ActorId, Details
FROM AuditLogs
WHERE Action = 'Security.RefreshTokenReuseDetected'
ORDER BY SequenceNumber DESC;
```

Every session of that user disappears from `GET /api/auth/sessions` and every access token
fails on its next request, on every instance, because the version key is read per request.

**How you recover.** The account is already contained; the user signs in again. Then do the part
the system cannot do: find out how the token leaked. The audit row gives the time and the user,
and `UserSessions` gives the device labels and IPs involved (`LastIpAddress`, `DeviceLabel`).

**Where it degrades badly.** `RevokeForReuseAsync` publishes to the store *before* it saves, and
does not catch. With Redis unreachable the store write throws, nothing is committed, and the
caller gets a 503 instead of a 401. Security still holds, because the presented token was
already revoked by the rotation and no new tokens are issued, but the account-wide revocation
does not happen and the operator sees a 503 where the design promised a lockdown. The fix
belongs in code: publish after commit with the rows as the backstop, or catch the store failure
and still commit the revocation.

**Also degraded.** `JmlController.Leaver` revokes session rows in SQL but never writes the
`auth:session:{id}` markers, unlike `EndAllSessionsAsync`. Its post-commit
`SetMinimumValidTokenVersionAsync(int.MaxValue)` is what closes the gap. If that call fails
(entry 1b), a deactivated user's existing access tokens keep working until they expire, up to
15 minutes, and until the stale version key's TTL lapses (24 h) the SQL fallback is never
consulted. Refresh is already dead in SQL, so no new tokens are issued.

---

## 9. A writer dies while holding the audit chain lease

**What it does now.** The chain stays linear; the deployment stops writing for a while.

The lease is `SET audit:chain-lock <token> PX 30000 NX`, renewed every 10 s
(`max(lease/3, 250 ms)`) by a background task on the lease object. Three cases:

- **The process dies.** The renewal task dies with it and the key expires within 30 s. The
  writer's uncommitted rows roll back with its connection. Nothing was consumed: no sequence
  number, no hash link. The next writer reads the head and seals the next link.
- **The process is alive but blocked** (a hung `SaveChanges`, a lock wait on SQL). The renewal
  task keeps the lease alive indefinitely. Every other governance write in the deployment spins
  in `AcquireAsync` for `AuditChainAcquireTimeoutSeconds` (10 s) and then fails with
  `DistributedStateUnavailableException`, which surfaces as a 503. This is the bad case: one
  stuck request blocks every audit-bearing write in the deployment for as long as it is stuck.
- **The renewal fails once.** The task logs `Failed to renew the audit chain lock lease` and
  returns without retrying. If the lease then lapses under the live writer, a second writer can
  enter the same sequence; the unique index on `AuditLogs.SequenceNumber` rejects one commit and
  that write fails with a 503 rather than forking the chain.

A writer that notices it lost the lease logs
`The audit chain lock lease was lost while held; another instance may now be writing the chain`
and carries on, because it cannot undo work already sent to the database. The database is what
protects the chain at that point, not the lease.

**How you detect it.** Writes failing with 503 while reads succeed, and log lines containing
`Could not acquire the audit chain lock within 10s. The append is refused so the chain cannot
fork.` Correlate the first occurrence with a slow request in the same window: the lease holder
is the request that has been open longest. `GET /api/audit-logs/verify` will still return
`isValid: true`, because nothing was written.

**How you recover.** If the holder died, wait up to 30 s; it clears itself. If the holder is
hung, find it: the stuck request is the one with the oldest `X-Correlation-Id` in the log and a
write that never completed. Cancel it (client disconnect aborts the request, which cancels the
token and releases the lease in `EfUnitOfWork`'s `finally`), or restart the instance. Do not
delete `audit:chain-lock` by hand unless you are certain no writer is mid-transaction: deleting
it removes the only thing serialising appends.

---

## 10. The database is unreachable

**What it does now.** Almost everything stops, and it stops cleanly, because the transaction is
the unit of work and there is no second write target.

| Surface | Behaviour |
| --- | --- |
| Governance writes | 500 (`An unexpected error occurred`). The transaction never opens or rolls back; no partial state, no orphan audit row, no orphan outbox row. |
| Reads | 500 for endpoints that touch SQL. |
| `POST /api/auth/login` | 500 (Identity reads the user row). |
| Authenticated requests | 401 **if** the revocation answer is not cached in Redis and the SQL fallback throws, because `OnTokenValidated` fails the token. 200-then-500 if Redis has the version and the handler is what fails. |
| `AccessExpiryService` | Cycle throws, is caught, `expiry_worker` reports Degraded with the error, the loop continues on its 1-hour interval. |
| `OutboxProcessor` | Cycle throws, is caught (`Outbox cycle failed`), loop continues every 5 s. |
| `/health/ready` | `database: Unhealthy`. |
| Startup | `Database.MigrateAsync()` throws and the process exits. A restart loop is expected until SQL returns. |

**How you detect it.** `database: Unhealthy` on `/health/ready`, 500s, and
`Database connectivity check failed` in the log. If the symptom is 401s instead, Redis is
healthy and the revocation cache is doing its job; check whether the 401 body is
`Revocation state is unavailable` in the log rather than a normal revocation.

**How you recover.** Restore SQL Server. The outbox drains by itself once the database is
reachable, which is the whole point of writing the row in the same transaction: there is no
in-memory queue to lose, and no compensating action to take. Anything that failed during the
outage was never accepted, so there is nothing to reconcile.

---

## 11. A provisioning target is down, or answers 200 and applies nothing

The change is an outbox row before it is an HTTP call, so an outage delays the work rather than
losing it. The handler throws on a failed target, the processor reschedules with the usual
exponential backoff (2s, 4s, 8s, 16s), and after five attempts the message is dead-lettered and
stays visible for replay. No delivery receipt is written on a failed attempt, so the retry really
retries; each target that already accepted its change recorded the event's idempotency key on its
link row, so the retry skips it.

A target that accepts a write and does not apply it is not an outage and cannot be detected by a
status code. The handler reads every write back and records what the target said, so the link row
shows the pre-write state; `POST /api/provisioning/targets/{id}/reconcile` reports it as
`GroupMembershipMissing` or `MissingInTarget` with the intended and actual values. Reconciliation
does not correct it: the operator's answer is a resync for that person, which enqueues the same
outbox message with a fresh key.

What you see: `accessdesk_outbox_pending` rising, `ProvisioningFailed` audit entries naming the
target and the error, and a non-zero `lastDriftCount` on the target row.

## Where this degrades badly

Short list, in order of how much I would worry about it in production:

1. **A hung writer holds the audit chain lock for every other writer.** Availability of
   governance writes is coupled to the slowest in-flight write. No fencing token, no forced
   lease break.
2. **A stopped outbox processor is caught, but only by readiness.** No metric carries the
   heartbeat, so an alerting stack that watches `/metrics` and not `/health/ready` still misses
   it. There is no leader election and no separate worker to check.
3. **Revocation writes fail closed with a 503 and nothing retries them.** The retry hint is
   honest, but the work itself is not queued: a leaver whose version bump failed after commit
   needs an operator, not a retry loop.
4. **The leaver path publishes the session markers late and incompletely.** The version bump
   after commit is the only thing closing the window, and it is the one call that can fail after
   the work is committed.
5. **Replay detection needs the store to finish its job.** It refuses the attacker but cannot
   complete the account lockdown without Redis.
6. **No external audit sink.** Tamper evidence is only as good as the database's own
   permissions.
7. **Manual dead-letter replay is unaudited.** The recovery path leaves no trace in `AuditLogs`.
