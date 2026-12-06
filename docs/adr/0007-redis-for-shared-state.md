# ADR 0007: Redis for Shared State, Not a SQL Sequence and Not Optimistic Retry

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

Three pieces of state were held in the process and were wrong the moment a second instance
existed:

| State | Was | What two instances did |
| --- | --- | --- |
| Token revocation | `ConcurrentDictionary` with a two-minute TTL, SQL on miss | A token revoked on A was accepted by B until B's entry expired. A leaver marked `int.MaxValue` on A was simply not revoked on B. |
| Rate limiting | `RateLimitPartition.GetFixedWindowLimiter` | Each instance kept its own counter, so N instances allowed N times the configured budget. Five instances meant 25 login attempts a minute instead of 5. |
| Audit sequencing | a static `SemaphoreSlim`, released when `SaveChanges` returned | Two instances read the same chain head, sealed the same sequence number, and either collided on the unique index or linked the same predecessor. |

The three need different primitives: an atomic compare-and-set with a TTL, an atomic counter
with a TTL, and a mutually exclusive lease with renewal. That is a short list, and it is
exactly what a single-node key-value store does well.

## Decision

One `IDistributedStateStore` with eight methods, backed by Redis in deployment and by an
in-process implementation otherwise. Every primitive that has to be atomic is one command or one
Lua script, so the decision is made inside the store:

| Primitive | Redis | Used by |
| --- | --- | --- |
| `SetStringIfAbsentAsync` | `SET key value PX ttl NX` | audit chain lock acquisition |
| `DeleteIfValueMatchesAsync` | Lua `GET` + `DEL` | audit lock release, MFA challenge redemption |
| `ExtendIfValueMatchesAsync` | Lua `GET` + `PEXPIRE` | audit lock renewal |
| `IncrementFixedWindowAsync` | Lua `INCR` + `PEXPIRE` + `PTTL` | rate limiting |
| `GetStringsAsync` | `MGET` | token version plus session verdict in one round trip |

Redis appears in exactly one file. Nothing outside Infrastructure knows which backend is in use
except the readiness probe, which reports it.

SQL Server stays the durable source of truth for everything that must survive: token versions,
deactivation, sessions, audit rows. Redis holds decisions and leases, not facts.

## Alternatives considered

1. **A SQL Server `SEQUENCE` for the audit sequence number.** Removes the collision, not the
   fork: the number would be unique, but the predecessor hash still has to be read from the
   previous row, which may not be committed. It also leaves the read-modify-write of the head
   unguarded, and it makes the audit path depend on the same database being audited.
2. **Optimistic insert with retry on the unique index.** Works until it does not: the losing
   writer retries against a head that may have changed again, and under contention the retry
   loop turns a governance write into a latency spike. It also leaves a window where a committed
   row links a predecessor that was rolled back.
3. **`sp_getapplock` (a database advisory lock).** Ties correctness to the database being
   reachable for every governance write, and SQL Server app locks are per-database, so a read
   replica or a second database silently stops coordinating.
4. **A local cache in front of the revocation store with pub/sub invalidation.** Faster on the
   hot path, but the failure mode is silent: a missed message means a revoked token is accepted,
   and Redis pub/sub is not durable. Rejected in ADR 0009 as well, from the other direction.
5. **Sliding-window or token-bucket limiting in Redis.** More accurate at boundaries, more state
   to keep: a sorted set per partition, a cleanup policy, more script surface. These policies
   are coarse abuse controls; a fixed window per minute is enough.
6. **A dedicated sequencing service.** The right answer at a much larger scale: one service owns
   the chain and writers ask it for a link. It adds a deployable, a client and another failure
   mode for a platform that runs two to five instances.
7. **Sticky sessions and per-instance state.** Rejected: it makes correctness depend on the load
   balancer, and it cannot express "this token is revoked everywhere".

## Consequences

- **Positive.** The configured budget is the deployment's budget; a revocation is visible to
  every instance on its next validation; the chain has one append point.
- **Positive.** The store is swappable and the swap is one registration. Two service containers
  sharing an in-process store is a working test harness, which is how most of these claims are
  proven.
- **Negative.** Redis is now on the hot path of every authenticated request and every governance
  write. That is a new availability dependency, taken deliberately, and `docs/FAILURE_MODES.md`
  entry 1 is the bill for it.
- **Negative.** The in-process implementation is correct for one instance and *silently* wrong
  for two. Readiness reports `Degraded` rather than healthy when it is in use, which is the only
  thing standing between an operator and a broken scale-out.
- **Negative.** The Redis implementation itself (the Lua scripts, TTL behaviour under eviction,
  failover) is only covered by `RedisMultiInstanceTests`, which skips without a server. Until it
  runs against a real Redis, treat Redis-specific behaviour as unverified. See
  `docs/MULTI_INSTANCE.md`.
