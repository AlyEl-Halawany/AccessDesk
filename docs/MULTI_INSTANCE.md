# Multi-instance consistency

## Why this exists

Three pieces of state used to live in the process:

| State | Was | Consequence with two instances |
| --- | --- | --- |
| `TokenRevocationStore` | `ConcurrentDictionary` with a two-minute TTL, SQL on miss | A token revoked on instance A was still accepted by instance B until B's cache entry expired. A leaver marked `int.MaxValue` on A was simply not revoked on B. |
| Rate limiting | `RateLimitPartition.GetFixedWindowLimiter` per policy | Each instance kept its own counter, so N instances allowed N times the configured budget. Five instances meant 25 login attempts a minute instead of 5. |
| `AuditChainGate` | a static `SemaphoreSlim`, released when `SaveChanges` returned | Two instances could read the same chain head, seal the same sequence number, and either collide on the unique index or link the same predecessor. The chain stopped being linear. |

All three now run against `IDistributedStateStore`. Redis backs it in deployment; the in-process
implementation backs it for a single instance.

## The shape of the fix

```
Domain / Application          Infrastructure                      API
------------------------      ------------------------------      ------------------------
ITokenRevocationStore   <-    TokenRevocationStore (SQL backstop)
IAuditChainGate         <-    DistributedAuditChainGate
IDistributedStateStore  <-    RedisDistributedStateStore
                              InMemoryDistributedStateStore       DistributedFixedWindowRateLimiter
```

The domain and application layers depend only on the interfaces. Redis appears in exactly one
file, `RedisDistributedStateStore`, and nothing outside Infrastructure knows which backend is in
use except the readiness probe, which reports it.

Every primitive the callers need is a single round trip on the store, because a decision that
takes two round trips cannot be made atomically by two processes:

| Primitive | Redis | Used by |
| --- | --- | --- |
| `SetStringIfAbsentAsync` | `SET key value PX ttl NX` | audit chain lock acquisition |
| `DeleteIfValueMatchesAsync` | Lua: `GET` + `DEL` | audit chain lock release |
| `ExtendIfValueMatchesAsync` | Lua: `GET` + `PEXPIRE` | audit chain lock renewal |
| `IncrementFixedWindowAsync` | Lua: `INCR` + `PEXPIRE` + `PTTL` | rate limiting |
| `GetStringAsync` / `SetStringAsync` | `GET` / `SET` | token revocation |

## The consistency model, operation by operation

### Token revocation: linearizable read, fail closed

- **Guarantee.** A revocation written by any instance is visible to every other instance on its
  next token validation. There is no local cache in front of the shared store, so the window in
  which a revoked token is still accepted is one Redis round trip, not a TTL.
- **Cost.** One Redis read per authenticated request, plus the round trip for a miss that falls
  back to SQL. That is the price of the guarantee; a local cache would reintroduce exactly the
  staleness this change removes.
- **When Redis is unavailable.** The read falls back to SQL Server, which holds `TokenVersion`
  and `DeactivatedAt` and is committed before the store is told. The answer stays correct, and
  the cost is one query per request. If SQL is unreachable too, `JwtBearer` fails the token: a
  token whose revocation state cannot be checked is not accepted.
- **When a revocation write fails.** `SetMinimumValidTokenVersionAsync` throws and the endpoint
  returns an error. The API never reports "all sessions invalidated" when the revocation did
  not propagate. Because the SQL row is already updated, the fallback path still denies the
  token, so the failure is safe rather than silent.

### Rate limiting: shared fixed window, fail closed for credentials

- **Guarantee.** The configured budget is the budget for the deployment. Two instances together
  allow `PermitLimit` requests per window and no more.
- **Cost.** One Redis increment per request that hits a policy. The window starts at the first
  request in it and resets from the key's TTL, so it is a fixed window anchored on first use,
  not a sliding one. Bursts can straddle a window boundary, which is the same behaviour the
  previous limiter had.
- **When Redis is unavailable.** `login` and `auth-refresh` fail closed and answer 429: an
  unreachable store must not remove brute-force protection, because a guessed password is
  permanent. `api-write` and the global limiter fail open: they shed load rather than protect a
  credential, and taking the API down for them is the worse outcome. Both choices are in the
  policy registration in `Program.cs` and are asserted by tests.

### Audit chain: mutual exclusion held to commit, fail closed

- **Guarantee.** Appends are serialized across instances by a lease on one key. A writer reads
  the chain head, seals the next link, writes and commits while holding the lease, so no two
  writers can be inside that sequence at once. Sequence numbers are unique and contiguous and
  the chain stays linear and verifiable.
- **Cost.** Governance writes that carry an audit row are serialized across the deployment for
  the length of their transaction. That is inherent to a single linear hash chain, not a
  property of this implementation: any design that keeps one chain per deployment has one
  append point. Measured scope: the transaction is a single `SaveChanges` in the handlers, so
  the serialized section is milliseconds.
- **Lease mechanics.** The lease is 30 seconds and is renewed every 10 while held, so it only
  has to survive one renewal round trip rather than a whole transaction. If a writer stalls past
  its lease the next writer takes over; the stalled writer's release is a compare-and-delete, so
  it cannot release a lock it no longer owns.
- **When Redis is unavailable.** The append fails closed: `DistributedStateUnavailableException`
  after `AuditChainAcquireTimeoutSeconds` (10 by default), and the write is refused. Writing
  without coordination would fork the chain, which is the failure this change exists to prevent.

## Rejected alternatives

- **SQL Server `SEQUENCE` for the audit sequence number.** Removes the collision but not the
  fork: the sequence number would be unique, yet the predecessor hash still has to be read from
  the previous row, which may not be committed. It also leaves the read-modify-write of the head
  unguarded, and it makes the audit path depend on the same database that is being audited.
- **Optimistic insert with retry on the unique index.** Works until it doesn't: a losing writer
  retries against a head that may have changed again, and under sustained contention the retry
  loop turns a governance write into a latency spike. It also leaves a window where a committed
  row links a predecessor that was rolled back.
- **A local cache in front of the revocation store, with pub/sub invalidation.** Faster on the
  hot path, but the failure mode is silent: a missed pub/sub message means a revoked token is
  accepted. Redis pub/sub is not durable, so the miss is not hypothetical.
- **Sliding-window or token-bucket limiting in Redis.** More accurate at boundaries and more
  state to keep: a sorted set per partition, a cleanup policy and more script surface. The
  policies here are coarse abuse controls, and a fixed window per minute is enough for them.
- **An in-process lock plus a database advisory lock (for example `sp_getapplock`).** Ties
  correctness to the database being up and reachable for every governance write, and SQL Server
  app locks are per-database, so a read replica or a second database would silently stop
  coordinating.
- **A dedicated sequencing service.** The right answer at a much larger scale: one service owns
  the chain, writers ask it for a link. It adds a deployable, a client and another failure mode
  for a platform that runs two to five instances today.

## Health checks

`/health/live` answers "is the process running" and stays green during a Redis outage: restarting
the process would not help.

`/health/ready` includes `distributed_state`, which answers "can this instance still serve
governance traffic correctly":

| State | Status | Payload |
| --- | --- | --- |
| Redis configured and reachable | Healthy | `backend: redis`, `sharedAcrossProcesses: true`, `canServeGovernanceTraffic: true` |
| No Redis configured | Degraded | `backend: in-memory`, `sharedAcrossProcesses: false`, `scalable: false` |
| Redis configured but unreachable | Unhealthy | `canServeGovernanceTraffic: false`, description names the operations that fail closed |

The Degraded case is deliberate. A single instance with process-local state is a correct
deployment; a second instance behind the same load balancer is not, and the payload says which
one it is looking at.

## What is proven, and where

| Claim | Proven by | Backing store |
| --- | --- | --- |
| A version revoked on instance A is rejected by instance B | `TokenRevocationMultiInstanceTests.A_token_revoked_on_one_instance_is_rejected_by_the_other` | In-memory double, two containers, one database |
| A deactivated user is denied by both instances | `TokenRevocationMultiInstanceTests.A_deactivated_user_is_denied_by_every_instance` | In-memory double |
| An unreachable store falls back to SQL instead of failing open | `TokenRevocationMultiInstanceTests.An_unreachable_shared_store_falls_back_to_the_durable_backstop` | Unavailable-store double |
| Two instances cannot take the same audit sequence number | `AuditChainMultiInstanceTests.Two_instances_appending_at_once_never_share_a_sequence_number` | In-memory double, SQLite with real transactions and a real unique index |
| The chain stays linear and verifiable under concurrent writers | `AuditChainMultiInstanceTests.The_chain_stays_linear_and_verifiable_after_concurrent_writers` | as above |
| Both instances read the same intact chain | `AuditChainMultiInstanceTests.Every_instance_reads_the_same_linear_chain` | as above |
| The chain lease outlives the save and is released only after the commit | `AuditChainMultiInstanceTests.A_writer_holds_the_chain_lease_until_its_transaction_commits` | as above |
| Two instances together allow the configured budget and no more | `RateLimitMultiInstanceTests.Two_instances_together_allow_the_configured_budget_and_no_more` | In-memory double, two limiters |
| Login fails closed and the global limit fails open when the store is down | `RateLimitMultiInstanceTests` (two cases) | Unavailable-store double |
| Readiness separates process-local, reachable and unreachable shared state | `DistributedStateHealthCheckTests` | In-memory and unavailable doubles |
| The store contract (compare-and-delete, compare-and-extend, atomic window) | `InMemoryDistributedStateStoreTests` | In-memory double |
| Releasing a chain lease twice is a no-op | `RedisMultiInstanceTests` | Real Redis |
| The expiry worker claims a grant before expiring it, and a lost claim is a skip, not a dead letter | `AccessExpiryServiceTests`, `ExpiryClaimTransactionTests` | Compare-and-set double, and SQLite with the real claim |
| All of the above against a real Redis | `RedisMultiInstanceTests` | Real Redis; runs in CI, skipped without `ACCESSDESK_REDIS_CONNECTION` |

Two API instances over one SQL Server and one Redis - concurrent approval of one request,
concurrent leaver revocation, concurrent audit writes against the chain, revocation crossing
instances - is **not** in this suite. It was deliberately left unbuilt: the branch was written on
a machine with no SQL Server, so the suite could not be compiled and run before hand-over, and an
unexecuted suite was worth less than the tests above. CI has not run it either. Everything in the
table above did run.

### What the double does not prove

The double is `InMemoryDistributedStateStore`: one lock around a dictionary, shared by two
service containers in one process. It proves the coordination logic - the read-modify-write
ordering, the lease lifetime, the key layout, the fail-closed decisions - across two
independent containers that share nothing but the store.

It does **not** prove anything about Redis itself:

- that the Lua scripts are accepted and behave as written;
- that `SET NX PX` and `PEXPIRE` are atomic under real network concurrency;
- that TTL expiry, key eviction under memory pressure, failover to a replica, or a cluster
  reshard behave as the model assumes;
- that the connection handling recovers from a real outage.

Those claims are covered by `RedisMultiInstanceTests`, which runs the same scenarios against a
real server and is skipped here because this machine has no Redis. Until it has been run on a
host with Redis, treat the Redis-specific behaviour as unverified.

The two-container model also does not prove behaviour under real network partitions or clock
skew between hosts; the lease uses the store's clock, not the caller's, which is why renewal is
a compare-and-extend rather than a local timer.

## Operating notes

- Keys are prefixed with `DistributedState:KeyPrefix` (default `accessdesk:`), so one Redis
  database can host several deployments. Key families: `auth:token-version:{userId}`,
  `ratelimit:{policy}:{partition}`, `audit:chain-lock`.
- Revocation entries carry a 24-hour TTL (`TokenRevocationEntryTtlMinutes`). Losing one costs a
  SQL read, never a missed revocation.
- Rate-limit keys expire with their window, so they are self-cleaning.
- Redis is not a source of truth for anything that must survive: SQL Server holds token versions
  and the audit rows. Flushing Redis costs latency, not correctness, except for rate-limit
  counters, which restart their windows.
- Scale-out checklist: set `DistributedState:RedisConnectionString`, confirm `/health/ready`
  reports `backend: redis` and `sharedAcrossProcesses: true`, and only then add instances.
