# Migration: single node to multi-instance

An operator's procedure for going from one API instance with process-local state to two or more
instances sharing Redis. It is a sequence of steps with a check between each; if a check fails,
stop and fix it before the next step. The design behind it is in
[`MULTI_INSTANCE.md`](MULTI_INSTANCE.md); this document is the order of operations.

**What changes.** Revocation, rate limiting and audit sequencing move from process-local state to
`IDistributedStateStore`. Nothing else changes: the database is the same database, the schema is
unchanged, and no data is copied anywhere.

**What does not change, and must not.** SQL Server stays the only source of truth. Redis holds
decisions, counters and one lease. If Redis is lost, correctness survives and latency does not.

---

## Step 0: baseline, before touching anything

You need a starting point that you can prove is intact afterwards.

```bash
# 1. The chain is valid now. Record the numbers.
curl -s -H "Authorization: Bearer $ADMIN_TOKEN" \
  http://<instance>/api/audit-logs/verify | tee /tmp/chain-before.json | jq

# 2. The outbox is drained now.
sqlcmd -S <server> -U sa -P "$MSSQL_SA_PASSWORD" -C -d AccessDeskDb -Q \
  "SELECT Status, COUNT(*) FROM OutboxMessages GROUP BY Status;"

# 3. Readiness is what you think it is.
curl -s http://<instance>/health/ready | jq '.status, (.checks[] | {name, status})'
```

Expected at this point: `isValid: true`, `DeadLettered = 0`, `distributed_state: Degraded` with
`backend: in-memory`. That Degraded is correct for one instance; it is the thing this migration
removes.

Take a database backup. Not because the migration changes data (it does not), but because every
step after this one is easier to reason about with a restore point.

---

## Step 1: stand up Redis

Any Redis 6+ will do. What matters operationally:

| Setting | Value | Why |
| --- | --- | --- |
| Reachability | private network only | write access to Redis is an authorization input; see `THREAT_MODEL.md` T9 |
| Auth | `requirepass` (or ACLs) | same reason; the Compose file does not set one and must not be copied as-is |
| `maxmemory-policy` | `noeviction` | eviction of `audit:chain-lock` or an `auth:*` key is survivable but noisy; `allkeys-lru` under pressure will evict exactly those |
| Persistence | `appendonly yes` | not required for correctness, but it turns a restart into a non-event |
| Topology | single instance or a proxy in front of a cluster | `GetStringsAsync` issues one `MGET` over two keys; on Redis Cluster those keys hash to different slots and the command fails with `CROSSSLOT`. Redis Cluster is not supported as-is. |
| Max clients | above `instances × 50` | one connection multiplexer per instance, but headroom is cheap |

```bash
redis-cli -h <host> -a "$REDIS_PASSWORD" PING            # PONG
redis-cli -h <host> -a "$REDIS_PASSWORD" CONFIG GET maxmemory-policy
```

**Check:** `PING` answers and the policy is not an eviction policy you did not choose.

---

## Step 2: point the existing instance at Redis and restart it

```bash
export DistributedState__RedisConnectionString='<host>:6379,password=...,ssl=true'
# optional, defaults shown
export DistributedState__KeyPrefix='accessdesk:'
export DistributedState__AuditChainLeaseSeconds='30'
export DistributedState__AuditChainAcquireTimeoutSeconds='10'
export DistributedState__TokenRevocationEntryTtlMinutes='1440'
```

Restart the one instance. Nothing else changes; there is still exactly one instance.

```bash
curl -s http://<instance>/health/ready | jq '.checks[] | select(.name=="distributed_state")'
# expect: status Healthy, data.backend "redis", data.sharedAcrossProcesses true,
#         data.canServeGovernanceTraffic true, data.scalable true
```

**Check:** Healthy, `backend: redis`. If it says Unhealthy, the connection string is wrong or
Redis is not reachable from the instance; do not continue.

Smoke test while still single-instance, because a shared-state bug is much easier to read with one
instance than with two:

1. Sign in. `GET /api/auth/sessions` lists one session.
2. Submit a request, approve it twice. It reaches `Approved`.
3. `GET /api/audit-logs/verify` is still `isValid: true` and `totalRecords` grew.
4. `POST /api/auth/revoke-sessions`, then call `GET /api/auth/me` with the old token: 401.
5. Sign in again and check the keys exist:

```bash
redis-cli -h <host> -a "$REDIS_PASSWORD" --scan --pattern 'accessdesk:auth:*'
redis-cli -h <host> -a "$REDIS_PASSWORD" TTL accessdesk:auth:token-version:1
```

---

## Step 3: seed revocation state (optional, and usually unnecessary)

There is nothing that *must* be seeded. Both keys are derived from SQL, and a missing entry costs
one query on the user's next request:

- `auth:token-version:{userId}` is written on sign-in, on any revocation, and on the first
  validation that misses.
- `auth:session:{sessionId}` is written at sign-in and on the first validation that misses.

So a fresh Redis plus a running deployment converges by itself, one query per active user, spread
across their own requests. Seed explicitly only if you want to avoid that first-request cost, or
if you are about to add an instance during a peak.

```sql
-- Token versions for every active user, as values the fallback would compute.
SELECT CONCAT('SET accessdesk:auth:token-version:', Id, ' ', TokenVersion, ' EX 86400')
FROM AspNetUsers
WHERE DeactivatedAt IS NULL;

-- Deactivated users: the fallback returns int.MaxValue for these.
SELECT CONCAT('SET accessdesk:auth:token-version:', Id, ' 2147483647 EX 86400')
FROM AspNetUsers
WHERE DeactivatedAt IS NOT NULL;

-- Live sessions, TTL in milliseconds until their absolute expiry.
-- The key uses the guid without dashes (Guid.ToString("N")), so strip them.
SELECT CONCAT('SET accessdesk:auth:session:', REPLACE(CONVERT(varchar(36), Id), '-', ''),
       ' active PX ', DATEDIFF(MILLISECOND, SYSUTCDATETIME(), ExpiresAt))
FROM UserSessions
WHERE RevokedAt IS NULL AND ExpiresAt > SYSUTCDATETIME();
```

Pipe the output into `redis-cli` (mind the key prefix if you changed it). Two rules:

- A session that is revoked in SQL must **not** get an `active` marker. The query above filters on
  `RevokedAt IS NULL`; keep that filter.
- Do not seed `revoked` markers by hand. A missing marker falls back to SQL and produces the same
  answer; a wrong one does not.

**Check:** `redis-cli DBSIZE` is non-zero and a spot-checked key's value matches the row it came
from.

---

## Step 4: add the second instance

Start it the same way, with the same connection string and the same `KeyPrefix`.

```bash
curl -s http://<instance-2>/health/ready | jq '.status, (.checks[] | {name, status})'
```

**Check:** both instances report `distributed_state: Healthy`, `sharedAcrossProcesses: true`, and
`/health/ready` overall `Healthy` (or `Degraded` only on `smtp`, which is unrelated).

### What the audit sequence does when the second instance appears

Nothing special, and that is the design:

- The sequence lives in `AuditLogs.SequenceNumber`, not in memory. There is no per-instance
  counter to merge and no renumbering step.
- Appends are serialised by the lease on `accessdesk:audit:chain-lock`, which is deployment-wide.
  Each writer reads the head, seals the next link and commits while holding it.
- The unique index on `SequenceNumber` is the backstop if a lease ever lapses.
- Sequence numbers are contiguous across both instances. A writer that rolls back does not consume
  a number, because the row was never committed.

The only thing to avoid is running the two instances' **first** startup concurrently on a database
that has never been migrated, or that still has pre-chain audit rows:

- `Database.MigrateAsync()` runs at startup on every instance. Two instances racing the same
  migration is a known way to get a half-applied schema.
- `AuditLogChainInitializer.BackfillLegacyRowsAsync` `UPDATE`s audit rows under `SERIALIZABLE`
  but does not take the chain lease, and it bypasses the append-only guard. It is safe only
  because it runs before the instance serves traffic, on one instance.

So the order is: start instance 1, let it migrate and backfill, confirm it is serving and
`SELECT COUNT(*) FROM AuditLogs WHERE RecordHash = ''` returns 0, then start instance 2.

---

## Step 5: prove the deployment is actually shared

Run each of these; each one has a specific expected answer.

| Check | How | Expect |
| --- | --- | --- |
| Revocation is cross-instance | sign in on instance 1, call `GET /api/auth/me` on instance 2 (200), then `POST /api/auth/revoke-sessions` on instance 1, call instance 2 again | 401 |
| Sessions are cross-instance | sign in on 1, `GET /api/auth/sessions` on 2 | the session appears |
| Rate limiting is one budget | 6 wrong passwords against the **same** partition on alternating instances | the 6th is 429 |
| Audit sequencing is one chain | 20 approvals alternating instances, then verify | `isValid: true`, contiguous sequence numbers |
| Outbox is one queue | submit a request that queues an email, watch both instances' logs | delivered once, by one instance |
| Readiness is honest | `curl /health/ready` on both | both `backend: redis` |

The rate-limit check has a trap: the partition is the client IP for anonymous traffic. If both
instances sit behind the same proxy, every client shares one partition, and one client can
exhaust the budget for everyone. That is a pre-existing defect, not a migration one
(`THREAT_MODEL.md` T1); add `ForwardedHeaders` and a trusted-proxy list before you rely on
per-client budgets.

---

## Rolling back

The rollback is "one instance, no Redis", and it is a supported configuration, not a degraded one.

1. Take instance 2 out of the load balancer and stop it.
2. On the remaining instance, clear `DistributedState:RedisConnectionString` and restart it.
3. Confirm `/health/ready` reports `distributed_state: Degraded`, `backend: in-memory`,
   `scalable: false`. That is the correct single-instance state.

What happens to state:

- **Revocation:** in-memory keys start empty. The first validation per user reads SQL, which is
  authoritative, so a revoked token stays revoked. A deactivated user resolves to `int.MaxValue`
  from `DeactivatedAt`. Nothing is lost.
- **Sessions:** markers are gone; session checks fall back to `UserSessions`. Ending a session
  still revokes its row and writes a local marker, which is enough for one instance.
- **Rate limits:** budgets restart. With one instance the budget is once again per-process, which
  is correct for one process.
- **Audit chain:** unaffected. The lease becomes process-local (`InMemoryDistributedStateStore`
  behind the same gate), which is exactly the pre-migration behaviour and is safe with one writer.

Keep Redis running for a while after the rollback if you intend to roll forward again; the
`auth:*` entries are still valid and the second attempt will be cheaper. If you decommission it,
no data is lost.

**Do not** roll back by deleting keys from Redis while two instances are still running: that
removes the lock that serialises appends.

---

## Post-migration checklist

- [ ] Both instances `distributed_state: Healthy`, `backend: redis`, `sharedAcrossProcesses: true`
- [ ] `GET /api/audit-logs/verify` returns `isValid: true` with a contiguous sequence
- [ ] A revocation on A is a 401 on B, within one request
- [ ] Six bad passwords across both instances produce a 429 on the sixth
- [ ] The outbox drains and `DeadLettered = 0`
- [ ] `AuditLogs` has no rows with an empty `RecordHash` (the backfill completed once)
- [ ] Redis has `requirepass`, a private address, and `maxmemory-policy noeviction`
- [ ] `/metrics` is scraped per instance and the dashboards know they are per-process
- [ ] The on-call runbook links to `FAILURE_MODES.md` entry 1, because the deployment now has a
      Redis dependency it did not have before

## Things that will bite you

- **Two instances without Redis.** Rate limits multiply by instance count, revocation is per
  instance for up to the cache TTL, and the chain can fork. The readiness probe is the only thing
  that tells you, and it says `Degraded`, which a load balancer will happily route to.
- **Redis Cluster.** One `MGET` over `auth:token-version:{id}` and `auth:session:{id}` spans two
  hash slots. It fails closed, which means every authenticated request fails. Use a single
  instance or a proxy.
- **Eviction policy.** `allkeys-lru` under memory pressure will evict `audit:chain-lock` and
  `auth:*` keys. Survivable, noisy, and it will look like a random 500 on a governance write.
- **A shared proxy without `ForwardedHeaders`.** Every client becomes one rate-limit partition and
  every session records the proxy's IP. Not a migration defect, but multi-instance deployments
  are usually behind a proxy, so this is when it starts to matter.
- **Metrics are per-process.** `accessdesk_outbox_lag_seconds` and the counters are in-memory
  singletons. Two instances produce two series; neither is the deployment's total.
