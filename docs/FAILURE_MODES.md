# Failure modes

What breaks, what the system does about it, what an operator sees, and what to do. Every entry was
checked against the code on `main` at `d3ed24c`. Where the honest answer is that the system behaves
badly, the entry says so.

Read the "what it does" line as behaviour, not intent. If a mechanism exists only in a comment, the
entry says that too.

![Outbox and dead-letter path](diagrams/outbox.png)

## The shared state map

Four concerns ride on one store (`IDistributedStateStore`), which is why "Redis is down" is five
different failures. Keys are prefixed by `DistributedState:KeyPrefix`, default `accessdesk:`.

| Key | Written by | TTL | Read on |
| --- | --- | --- | --- |
| `auth:token-version:{userId}` | `TokenRevocationStore` | 1440 min (`TokenRevocationEntryTtlMinutes`) | every authenticated request |
| `auth:session:{sessionId:N}` | `TokenRevocationStore` | session lifetime, or 1440 min for a revoked marker | every authenticated request carrying `sid` |
| `ratelimit:{policy}:{partition}` | fixed-window script in the store | one window, 60 s | every request that hits a policy |
| `audit:chain-lock` | `DistributedAuditChainGate` | 30 s, renewed every 10 s | every governance write that appends an audit row |
| `mfa:challenge:{id}` | `MfaChallengeStore` | 300 s (`Authentication:Mfa:ChallengeTtlSeconds`) | second-factor sign-in only |

Token validation reads the version key and the session key in one `MGET`. The audit lock is taken
with `SET NX PX`, renewed and released with compare-and-set scripts. Rate limiting is `INCR` plus
`PEXPIRE` in one script.

## 1. Shared state is unreachable

Five operations fail in four different ways. Two of them are deliberately fail-open.

### 1a. Token validation reads

**What fails.** The store cannot be reached while a request is being authenticated.

**What it does.** `TokenRevocationStore.GetAccessTokenStateAsync` catches
`DistributedStateUnavailableException`, logs a warning, and answers from SQL Server instead:
`ApplicationUser.TokenVersion` and `DeactivatedAt` for the version, `UserSessions` for the session
verdict. The answer stays correct. The cost is one query per authenticated request. The SQL answer
is written back to the store and a failed write is swallowed, because serving the answer was the
point.

If SQL Server is also unreachable the exception reaches `JwtBearerEvents.OnTokenValidated`, which
calls `context.Fail`. The caller gets 401, not 500.

**What an operator sees.** `/health/ready` reports `distributed_state: Unhealthy` with
`canServeGovernanceTraffic: false`. Log lines `Shared state is unavailable while validating a token
for user {UserId}; falling back to SQL`. Latency rises by the store timeouts on each call, and a
wave of 401s that looks like a mass logout.

**What to do.** Restore the store. Nothing needs replaying: the durable values are in SQL and the
store refills on first use. Before believing a "nobody can sign in" report, read `/health/ready`: a
401 storm with `database: Healthy` and `distributed_state: Unhealthy` is this, not an auth bug.

### 1b. Revocation writes

**What fails.** The store cannot be reached when a revocation is being published.

**What it does.** It depends on the call site, and the difference matters.

| Call site | Order | Result |
| --- | --- | --- |
| `AuthController.Login` | version published before the session starts | 503, no session. Password sign-in is unavailable while the store is down |
| `TokenService.EndSessionAsync` (sign-out, `DELETE /api/auth/sessions/{id}`) | session marker written before the rows change | 503, nothing changed, the session survives |
| `TokenService.EndAllSessionsAsync` (`POST /api/auth/revoke-sessions`) | rows commit, then publish | 200. The revocation is real. Other instances keep a stale entry until it expires or is deleted |
| `TokenService.RevokeForReuseAsync` (replay containment) | rows commit, then publish | 401 to the attacker. Same stale-entry window on other instances |
| `JmlController.Leaver` | rows commit, then publish | 200. Same stale-entry window |
| `TokenService.MarkSessionActiveAsync` (session start) | best effort, caught | warning only. Validation falls back to SQL |

`GlobalExceptionMiddleware` maps `DistributedStateUnavailableException` to 503 with
`Retry-After: 5`, so the rows that do throw are honest about being temporary.

The stale-entry window is the part to understand. A cached version is trusted without consulting
SQL, so if the publish failed, another instance keeps the old minimum version until the entry
expires (24 hours by default) or is deleted. The revocation is committed and correct in SQL; the
other instances just do not look at SQL while their entry is present.

**What an operator sees.** 503 on the endpoints in the first two rows, a warning
`Shared state was unavailable on {Method} {Path}`, and `distributed_state: Unhealthy`.

**What to do.** Restore the store and repeat the operation. For a committed revocation whose
publish failed, do not repeat it (a second leaver answers "User is already deactivated"). Delete the
stale keys instead, so the next validation falls back to SQL and finds the truth:

```bash
redis-cli -u "$ACCESSDESK_REDIS_CONNECTION" DEL "accessdesk:auth:token-version:<userId>"
```

Deleting a version key is safe. The next read misses, reads SQL, sees the raised version or
`DeactivatedAt`, and returns `int.MaxValue` for a deactivated account.

### 1c. Rate limiting

**What fails.** The counter store cannot be reached.

**What it does.** Four policies, two decisions. Both are pinned by `RateLimitMultiInstanceTests`.

| Policy | Budget | Store unreachable | Why |
| --- | --- | --- | --- |
| `login` | 5 per minute | fail closed, 429 | unlimited password guessing is not recoverable |
| `auth-refresh` | 15 per minute | fail closed, 429 | same |
| `api-write` | 60 per minute | fail open | sheds load, protects no credential |
| `global` | 180 per minute | fail open | taking the API down to shed load is worse |

The fail-closed refusal carries a synthetic 30 s `Retry-After`.

**What an operator sees.** 429 on `/api/auth/login`, `/api/auth/refresh`, `/api/auth/external` and
`/api/auth/mfa/verify` while other endpoints keep working.
`accessdesk_ratelimit.store_outages_total` counts every decision taken during the outage, so an
outage that lets traffic through does not read as calm traffic.

**What to do.** Restore the store. Nothing to replay. While it is down nobody can sign in.

### 1d. Audit sequencing

**What fails.** The chain lock cannot be acquired because the store is unreachable.

**What it does.** Fails closed and fast. `DistributedAuditChainGate.AcquireAsync` rethrows
`DistributedStateUnavailableException` immediately when the store cannot be reached; the 10 s
`AuditChainAcquireTimeoutSeconds` budget applies only when another writer holds the lock. Every
write that appends an audit row fails with 503 and its transaction rolls back: submission, approval,
rejection, cancellation, SoD resolution, application and rule changes, review decisions, JML, session
administration, MFA records. Reads keep working.

**What an operator sees.** 503 on writes and 200 on reads, which is the signature that separates
this from a database outage. `distributed_state: Unhealthy`. Log line
`Could not connect to the shared state store` or `Shared state command failed for key
'accessdesk:audit:chain-lock'`.

**What to do.** Restore the store. Writes resume immediately and the chain continues from its last
committed row: a failed append consumes no sequence number.

### 1e. MFA challenges

**What fails.** The challenge store is unreachable.

**What it does.** `MfaChallengeStore.IssueAsync` and `RedeemAsync` do not catch. A password-correct
sign-in for an MFA-enabled account returns 503 at challenge issue; `POST /api/auth/mfa/verify`
returns 503 at redemption. Those users cannot sign in. Users without a second factor are unaffected
by this path but still need the store for the version publish (1b).

**What an operator sees.** 503 on `/api/auth/login` for a subset of accounts, and the same
`Shared state was unavailable` warning.

**What to do.** Restore the store. Challenges in flight are lost (they live 5 minutes anyway) and
users sign in again.

### 1f. Readiness

`/health/live` stays green throughout, on purpose: restarting the process does not fix a store
outage. `/health/ready` goes Unhealthy with `canServeGovernanceTraffic: false`, which takes the
instance out of rotation, which is correct, because it cannot do the work.

## 2. Shared state loses its data

Flush, eviction, or a failover to an empty replica.

**What fails.** The coordination state is gone; the durable state is not.

| Lost key | Consequence |
| --- | --- |
| `auth:token-version:*` | next validation misses, reads SQL, gets the right answer, repopulates. One query per affected user, once |
| `auth:session:*` | next validation misses, reads the `UserSessions` row. A revoked session stays revoked |
| `ratelimit:*` | every window restarts. An attacker gets the rest of the current minute |
| `audit:chain-lock` | if it was free, the next writer takes it. If it vanished under a live writer, two writers can enter the seal sequence and the unique index on `AuditLogs.SequenceNumber` rejects one commit, which fails that write with 500. The chain does not fork |
| `mfa:challenge:*` | challenges in flight are lost |

**What an operator sees.** No direct signal. Latency from one SQL query per request, rate limiting
that suddenly stops refusing traffic that was being refused, and
`The audit chain lock lease was lost while held; another instance may now be writing the chain` if a
lock was evicted under a live writer.

**What to do.** Nothing. The store is a cache plus a coordination point, not a source of truth.
Compose runs Redis with `--appendonly yes`, so a restart usually restores most of it. There is no
readiness signal that tells an empty store from a healthy one: the probe pings, it does not read
data.

## 3. The outbox is lagging

**What fails.** Delivery is late. Governance writes are unaffected.

**What it does.** Lag is the age of the oldest `Pending` row, computed from `CreatedAt` at the end
of each cycle and published as `accessdesk_outbox_lag_seconds`. Two thresholds:

| Lag | `outbox` check | Why |
| --- | --- | --- |
| over `Outbox:LagThreshold`, default 5 minutes | Degraded | the governance write succeeded, only the side effect is late. The processor lives in this process, so removing the instance from rotation would not make delivery faster, it would turn a slow outbox into an outage |
| over `Outbox:LagCriticalThreshold`, default 30 minutes | Unhealthy | past this the honest reading is "not being delivered". 30 minutes is longer than any transient backlog and short enough that a stopped processor is caught inside one on-call shift |

Liveness never looks at lag. A restart does not fix a slow SMTP server, and a late side effect is
not a dead process.

The usual causes, in order: a handler holding the batch (SMTP timeouts), a saturated database, a
backlog growing faster than 20 messages per 5 seconds per instance, or a target that answers slowly
during provisioning.

**What an operator sees.** `/health/ready`:

```bash
curl -s localhost:5201/health/ready | jq '.checks[] | select(.name=="outbox")'
```

`data.lagSeconds`, `pending`, `due`, `deadLettered`, `oldestPendingAt`, `lastSuccessAt`,
`lastError`. The health numbers are only as fresh as the last completed cycle. The authoritative
read is the table:

```sql
SELECT COUNT(*) AS pending,
       SUM(CASE WHEN NextAttemptAt <= SYSUTCDATETIME() THEN 1 ELSE 0 END) AS due,
       MIN(CreatedAt) AS oldest,
       DATEDIFF(SECOND, MIN(CreatedAt), SYSUTCDATETIME()) AS lag_seconds
FROM OutboxMessages
WHERE Status = 'Pending';
```

**What to do.** If lag is falling, wait. If it is flat, read `LastError` on the oldest rows: it
names the handler exception. `LockedBy` and `LockedUntil` show whether a processor is holding rows
it cannot finish. A row whose lease lapsed is claimable again, so a dead processor self-heals within
2 minutes. Raising `Outbox:BatchSize` or shortening `Outbox:PollInterval` is a throughput change and
needs a restart.

## 4. The outbox processor has stopped

**What fails.** Nothing is delivered at all.

**What it does.** `OutboxHealthCheck` reports Unhealthy when a processor is expected in this host
and no cycle has started for `Outbox:ProcessorStaleAfter` (2 minutes), measured from
`LastRunStartedAt` and, before the first cycle, from the worker state's creation time so a probe
during startup does not call a starting worker a dead one. The cycle loop catches every exception
and continues, so a permanently failing cycle is lag (entry 3), not this. The loop only exits on
shutdown.

Before that check existed the state was only written when a cycle completed, so a dead processor
left the last good snapshot in place and readiness stayed green. Only the liveness question is
answered from the cycle start time; the lag and dead-letter branches still read the snapshot.

**What an operator sees.** `outbox: Unhealthy` with `data.processorExpected: true`,
`data.lastCycleStartedAt` older than 2 minutes, and this from the data side, run twice a minute
apart:

```sql
SELECT Status, COUNT(*) AS n, MIN(CreatedAt) AS oldest, MAX(ProcessedAt) AS last_processed
FROM OutboxMessages GROUP BY Status;
```

`last_processed` frozen while `Pending` grows is the definition of stopped.

**What to do.** Restart the API instance. Claiming is conditional on `Status = Pending AND
NextAttemptAt <= now AND (LockedUntil IS NULL OR LockedUntil <= now)`, so rows leased by the dead
process are picked up once their 2-minute lease lapses. At most one batch is redelivered, and the
delivery receipts make that idempotent except for email (entry 13).

There is no separate worker process and no leader election, so readiness is the only heartbeat. If
delivery ever moves out of the API process, the check has to move with it: `ExpectProcessor()` is
per host, and a host that does not run a processor reports `processorExpected: false` rather than a
false alarm.

## 5. A poison message reaches dead letter

**What fails.** One message can never be delivered.

**What it does.** After 5 failed attempts (`Outbox:RetryPolicy:MaxAttempts`) the row becomes
`DeadLettered`. Backoff is 2 s, 4 s, 8 s, 16 s (base 2 s, doubling, 5-minute cap), so a poison
message burns about 30 seconds and then stops. It is never claimed again, keeps `LastError`,
`AttemptCount` and `DeadLetteredAt`, and increments `accessdesk.outbox.dead_lettered_total`.
Readiness reports `outbox: Degraded` for as long as any dead letter exists, not Unhealthy: one
undeliverable side effect is not a reason to take the instance out of rotation.

Typical causes: an `EventType` with no registered handler (a renamed CLR type, or a row written by
an older version), a payload that no longer deserializes, one recipient the SMTP relay rejects, or a
provisioning target that stays down.

**What an operator sees.**

```sql
SELECT Id, EventType, AttemptCount, DeadLetteredAt, LEFT(LastError, 300) AS error
FROM OutboxMessages WHERE Status = 'DeadLettered' ORDER BY DeadLetteredAt DESC;
```

Log line at dead-letter time: `Outbox message {MessageId} ({EventType}) dead-lettered after
{Attempts} attempt(s)`, at Error with the exception attached.

**What to do.** Fix the cause first. Replaying into the same broken handler burns the budget again.
Then replay it through the API as a SecurityAdmin:

```bash
curl -s -X POST localhost:5201/api/outbox/dead-letters/1234/replay -H "Authorization: Bearer $TOKEN" | jq
```

The endpoint resets status, attempts, lease, `LastError` and the dead-letter stamp in one
transaction with an `OutboxDeadLetterReplayed` audit row naming the principal, the message id and the
error it recovered from. A second replay is 409 and writes nothing. Handlers that already recorded a
receipt are skipped, so a partially delivered message finishes the rest without repeating what
worked.

The manual `UPDATE` in the runbook is the fallback when the API is down. It leaves no audit row.

## 6. Two people approve the same request at once

**What fails.** Two approvers, or one approver double-clicking, act on the same row.

**What it does.** One wins, the other is refused, and the mechanism is `AccessRequest.RowVersion`
(a SQL Server `rowversion`), not a lock. Both handlers read `PendingManager`, both check standing,
both call `ApproveByManager`, both append an audit row, both save. The first `UPDATE` changes the
version; the second matches zero rows, EF raises `DbUpdateConcurrencyException`, and
`GlobalExceptionMiddleware` answers 409 with `application/problem+json`. The loser's transaction
rolls back, including its audit row, so there is exactly one approval record and one notification.

The chain lease interacts usefully: the two writes are serialised by it, so the loser seals a
sequence number and then discards it on rollback. Because the lease is held until commit or
rollback, the abandoned number is reused by the next writer and no gap appears.

Same shape for approve racing reject, and for a manager approving while the requester cancels.

**What an operator sees.** A 409 on one client. Nothing in `/metrics` counts 4xx, so there is no
counter; the audit log shows one `AccessRequest.ApprovedByManager` for the request and the 409
carries the losing `X-Correlation-Id`.

**What to do.** Nothing. The client reloads and sees the new state. A repeated 409 on one request
means a client retry loop, which is a client bug.

The honest limit: EF InMemory does not enforce `rowversion`, so this is proven by
`SqlServerConcurrencyTests` against a real server and not by the default test run. On a provider
that ignores the token, both writes would succeed and the second would overwrite the first.

## 7. The audit chain does not verify

**What fails.** The chain is broken, or the check that reads it is wrong.

**What it does.** `GET /api/audit-logs/verify` walks the chain and returns the first break: a
sequence gap, a `PreviousHash` that does not match its predecessor, or a `RecordHash` that no longer
matches the payload. Rows sealed before the v2 canonical format still verify against the legacy
format, but only up to the first v2 row, so a field-boundary forgery cannot hide in the part written
after the fix.

There is no external sink. The audit row commits in the same transaction as the state change it
describes, which is why a governance change cannot be committed without its record. It also means
the evidence lives in one place: a DBA with write access can rewrite the chain from `GENESIS` and
nothing off-box contradicts it. `AuditLogChainInitializer` is the only code path that issues an
`UPDATE` against `AuditLogs` (a one-time backfill for rows that predate the chain) and it runs at
startup before the instance serves traffic.

**What an operator sees.**

```bash
curl -s -H "Authorization: Bearer $ADMIN_TOKEN" localhost:5201/api/audit-logs/verify | jq
# { isValid, totalRecords, brokenAtAuditLogId, brokenAtSequenceNumber, reason, legacyFormatRecords }
```

`legacyFormatRecords` above zero is normal on an upgraded database. `isValid: false` is not.

**What to do.** Treat it as tampering, not as an incident to repair. Compare
`brokenAtSequenceNumber` against backups or a SIEM export. Do not "fix" the chain: no code path may
update an audit row, and `AccessDeskDbContext` throws if one is attempted.

## 8. A refresh token is replayed

**What fails.** The same refresh token is presented twice, which means two parties hold it.

**What it does.** Rotation is a conditional update on `RefreshToken.Version`, so a second
presentation of an already-rotated token is detected. `RevokeForReuseAsync` raises `TokenVersion`,
ends every session of the account, revokes every live refresh token, writes
`Security.RefreshTokenReuseDetected` with outcome `Blocked`, commits, and then publishes the
revocation to shared state.

Two presentations do not trigger it, on purpose. A token revoked without being replaced (sign-out,
ended session, leaver) is a stale client, not an attacker. A presentation inside
`RefreshToken:ReuseGraceSeconds` (default 0) of the rotation is a client double submit. The default
is strict because a false positive signs the user out and is visible, while a missed replay is
silent.

The instance that loses a simultaneous rotation race re-reads the row and classifies it the same
way, so detection does not depend on which instance saw the second presentation.

**What an operator sees.** The client gets 401 with "This refresh token was already used. For
safety, all sessions for this account have been revoked." Log line `Refresh token reuse detected for
user {UserId}` at Warning. The audit row:

```sql
SELECT SequenceNumber, Timestamp, ActorId, Details FROM AuditLogs
WHERE Action = 'Security.RefreshTokenReuseDetected' ORDER BY SequenceNumber DESC;
```

**What to do.** The account is contained; the user signs in again. Then find out how the token
leaked: the audit row gives the time, `UserSessions` gives device labels and IPs. If the publish to
shared state failed (1b), other instances keep the old version entry until it expires, so delete the
user's version key to close the window now.

## 9. A writer dies or hangs holding the audit chain lease

**What fails.** The process holding the lease stops making progress.

**What it does.** The lease is `SET audit:chain-lock <token> PX 30000 NX`, renewed every 10 s
(`max(lease/3, 250 ms)`) by a task on the lease object. Three cases:

- **The process dies.** Renewal stops, the key expires within 30 s, the writer's uncommitted rows
  roll back. No sequence number was consumed and no hash link was written. The next writer reads the
  head and seals the next link.
- **The process is alive but stuck** (a hung `SaveChanges`, a lock wait on SQL). Renewal keeps the
  lease alive indefinitely. Every other governance write in the deployment retries for 10 s and then
  fails with 503. This is the bad case: one stuck request blocks every audit-bearing write for as
  long as it is stuck.
- **One renewal fails.** The task logs `Failed to renew the audit chain lock lease` and stops
  retrying. If the lease then lapses under the live writer, a second writer can enter the same
  sequence; the unique index on `AuditLogs.SequenceNumber` rejects one of the commits and that write
  fails with 500 rather than forking the chain. A writer that notices it lost the lease logs
  `The audit chain lock lease was lost while held; another instance may now be writing the chain` and
  carries on, because it cannot undo work already sent to the database.

![Audit chain and lease](diagrams/audit-lease.png)

**What an operator sees.** Writes 503 while reads succeed, and
`Could not acquire the audit chain lock within 10s. The append is refused so the chain cannot fork.`
The holder is the oldest in-flight write; `X-Correlation-Id` identifies it. `GET
/api/audit-logs/verify` still returns `isValid: true`, because nothing was written.

**What to do.** If the holder died, wait up to 30 s. If it is hung, find it and cancel it (a client
disconnect cancels the request, which cancels the token and releases the lease in the unit of work's
`finally`) or restart the instance. Do not delete `audit:chain-lock` by hand unless you are certain
no writer is mid-transaction: it is the only thing serialising appends.

## 10. The database is unreachable

**What fails.** SQL Server.

**What it does.** Almost everything stops, and it stops cleanly, because the transaction is the unit
of work and there is no second write target.

| Surface | Behaviour |
| --- | --- |
| Governance writes | 500. The transaction never opens or rolls back: no partial state, no orphan audit row, no orphan outbox row |
| Reads | 500 for anything that touches SQL |
| `POST /api/auth/login` | 500, Identity reads the user row |
| Authenticated requests | 401 if the revocation answer is not cached in shared state and the SQL fallback throws. 200 then 500 if the store answered and the handler is what fails |
| `AccessExpiryService` | cycle throws, is caught, `expiry_worker` reports Degraded, the loop continues on its 1-hour interval |
| `OutboxProcessor` | cycle throws, is caught (`Outbox cycle failed`), loop continues every 5 s |
| `/health/ready` | `database: Unhealthy` |
| Startup | `Database.MigrateAsync()` throws and the process exits. A crash loop is expected until SQL returns |

**What an operator sees.** `database: Unhealthy`, 500s, `Database connectivity check failed` in the
log. If the symptom is 401s instead, shared state is healthy and the revocation cache is doing its
job: check whether the log says `Revocation state is unavailable`.

**What to do.** Restore SQL Server. The outbox drains by itself once the database is back, which is
the whole point of writing the row in the same transaction: there is no in-memory queue to lose and
nothing to reconcile. Anything that failed during the outage was never accepted.

## 11. A provisioning target is down, or answers 200 and applies nothing

**What fails.** A SCIM target, which is a downstream system this product does not control.

**What it does.** The change is an outbox row before it is an HTTP call, so an outage delays the
work instead of losing it. The handler throws when a target fails, the processor reschedules with the
usual backoff, and after 5 attempts the message is dead-lettered where an operator can see it. No
delivery receipt is written on a failed attempt, so the retry really retries; each target that
already accepted its change recorded the event's idempotency key on its link row, so the retry skips
it. Every create looks the person up by `userName` first, so a target that already holds them is
adopted rather than duplicated, which covers the lost-response case a receipt cannot.

A target that accepts a write and does not apply it is not an outage and cannot be seen in a status
code. The handler reads every write back and records what the target actually said. A reconciliation
pass reports the difference as `MissingInTarget`, `UnexpectedlyActive`, `UnexpectedlyDisabled`,
`GroupMembershipMissing` or `GroupMembershipUnexpected`, with the intended and actual values.

**What an operator sees.** `accessdesk_outbox_lag_seconds` rising, `ProvisioningFailed` audit rows
naming the target and the error, and findings from
`POST /api/provisioning/targets/{id}/reconcile`. Reconciliation never writes to the target: silently
correcting would destroy the evidence of how the two systems diverged.

**What to do.** Fix the target, then replay the dead letter, or resync one person with
`POST /api/provisioning/targets/{id}/identities/{userId}/resync`, which enqueues a fresh message with
a new key.

## 12. The expiry worker cannot expire a grant

**What fails.** One grant cannot be moved from `Approved` to `Expired`.

**What it does.** The worker runs every hour in every instance. It claims each candidate with a
row-version-guarded update (5-minute claim), so two instances cannot expire the same grant. It then
retries that one item 3 times, 150 ms and 300 ms apart, in its own scope. A concurrency conflict is
treated as "someone else moved it" and is not a failure. If all 3 attempts fail, the claim is
released so the next cycle retries, and the item is counted as dead-lettered.

**What an operator sees.** `expiry_worker: Degraded` with `lastBatchDeadLetterCount > 0`, the error
in `lastError`, and `accessdesk_expiry_failures` climbing. The grant stays `Approved` and the person
keeps the access until a later cycle succeeds, which is the part that matters: a failed expiry is an
access that outlives its end date.

**What to do.** Read the worker log for the request id and the exception. If the row is wedged (a
row-version conflict that never clears), inspect it directly and expire it through the normal
administrative path rather than an `UPDATE` on `Status`. Deleting the row is not a fix: the audit
chain keeps the grant's history and loses its end.

## 13. The mail relay is down

**What fails.** SMTP.

**What it does.** Email delivery is an outbox handler. A failed send throws, the message is retried
with backoff, and after 5 attempts it is dead-lettered. Notifications are a different handler on the
same message and still commit, so the in-app notification arrives while the email does not. Nothing
in the governance path waits on SMTP: an approval does not fail because the relay is down.

`SmtpHealthCheck` opens a TCP connection with a 500 ms budget and reports Degraded, never Unhealthy.
Email is a side channel, not a dependency.

**What an operator sees.** `smtp: Degraded`, connection warnings from the email handler, and
eventually dead letters whose `EventType` is `EmailDispatchRequested`.

**What to do.** Restore the relay, then replay the dead letters. Note the duplicate risk from entry
5: a crash between a successful send and the receipt commit repeats one email, because SMTP has no
idempotency key.

## Where this degrades badly

Ordered by how much it should worry an operator.

1. **A hung writer holds the chain lock for the whole deployment.** Availability of every governance
   write is coupled to the slowest in-flight write. No fencing token, no forced break.
2. **A revocation whose publish failed is invisible for up to 24 hours.** The rows are right and the
   other instances do not look at them while a cached version entry exists. Deleting the key is the
   manual fix and nothing automates it.
3. **A stopped processor is caught only by readiness.** No metric carries the heartbeat, so a stack
   that alerts on `/metrics` and not on `/health/ready` misses it.
4. **The expiry worker runs hourly.** A grant that should have ended at 09:05 can stand until 10:00,
   and a grant that fails stands until the next cycle after that.
5. **No external audit sink.** Tamper evidence is only as good as the database's permissions.
6. **Manual dead-letter replay is unaudited.** The endpoint is audited; the `UPDATE` in the runbook
   is not, and it is the one you reach for when the API is down.
