# ADR 0008: The Audit Chain Lease Is Held Until the Transaction Commits

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

Sealing an audit row is a read-modify-write over the whole table: read the head
(`MAX(SequenceNumber)`, its `RecordHash`), compute the next link, insert. Two writers that
interleave inside that sequence produce either a duplicate sequence number or two rows pointing
at the same predecessor, and a chain with two successors is not verifiable.

The first implementation serialised this with a process-local `SemaphoreSlim` and released it
when `SaveChanges` returned. That is the wrong boundary. `SaveChanges` returns before the
transaction commits, so with two instances:

1. A takes the semaphore, reads head N, seals N+1, saves, releases the semaphore.
2. B takes the semaphore, reads head N (A's row is uncommitted and invisible), seals N+1.
3. Both commit. One hits the unique index on `SequenceNumber` and fails; the other wins.

Worse, the loser's failure lands after its governance write was accepted by the handler, and if
A had rolled back instead, B's `PreviousHash` would point at a row that never existed.

## Decision

1. **The lease is taken when the first audit row is sealed and released only after the
   transaction commits or rolls back.** `EfUnitOfWork.ExecuteInTransactionAsync` owns the
   release in its `finally`; `AuditChainSession` keeps the lease when
   `Database.CurrentTransaction` is not null and releases it immediately when it is.
2. **The lease lives in shared state**, so it is a lease between instances, not a lock inside
   one process (`SET NX PX`, compare-and-extend for renewal, compare-and-delete for release).
3. **It is renewed while held** (30 s lease, renewed every 10 s), so it only has to survive one
   renewal round trip rather than a whole transaction.
4. **A release is a compare-and-delete**, so a writer whose lease has already lapsed cannot
   release the lock the new holder owns.
5. **Failure to acquire fails closed.** `DistributedStateUnavailableException` after
   `AuditChainAcquireTimeoutSeconds` (10 s), and the governance write is refused. Writing without
   coordination forks the chain, which is the failure this exists to prevent.

## Alternatives considered

1. **Release at `SaveChanges`, as before.** Rejected: the transaction is the unit that must be
   serialised, because the head only becomes visible at commit.
2. **Serialisable transaction on the audit table instead of a lease.** Closest correct
   alternative: `SERIALIZABLE` plus a range lock on the head row would prevent the interleave
   without a Redis dependency. Rejected because it puts the coordination burden on the database
   being audited (a second database or a read replica stops coordinating) and turns lock waits
   into request latency with no bound and no clear operator signal. `AuditLogChainInitializer`
   does use `SERIALIZABLE` for the one-time backfill, where there is no concurrency to speak of.
3. **Optimistic insert with retry on the unique index.** Rejected: it detects the collision but
   does not prevent the loser from linking a predecessor that was rolled back, and under
   contention the retry loop becomes the latency profile.
4. **A monotonically increasing key in the store as the sequence allocator** (for example
   `INCR`), with the hash link left to the writer. Rejected: it makes numbers unique and the
   chain still forked, because the predecessor is read from the table, not the counter.
5. **A fencing token checked by the database.** The textbook fix for a lease that can lapse: the
   writer's token is written alongside the row and a stale token is rejected. Not implemented.
   The unique index on `SequenceNumber` is the current backstop, and it converts a lapse into a
   failed write rather than a fork.

## Consequences

- **Positive.** Sequence numbers are unique and contiguous and the chain stays linear under
  concurrent writers, which is what `AuditChainMultiInstanceTests` asserts against two containers
  and a real relational engine.
- **Positive.** A writer that dies releases the chain by letting the lease expire, not by
  running cleanup.
- **Negative.** Governance writes that carry an audit row are serialised across the deployment
  for the length of their transaction. That is inherent to one linear chain per deployment, not a
  property of this implementation, and the measured critical section is a single `SaveChanges`.
- **Negative.** Availability of governance writes is coupled to the slowest in-flight write. A
  process that is alive but blocked keeps renewing its lease and blocks every other writer until
  it finishes. See `docs/FAILURE_MODES.md` entry 9.
- **Negative.** The chain now depends on Redis being reachable. With Redis down, no audit row can
  be written, so no governance write can be committed. Fail-closed by design, and the reason
  `/health/ready` reports `canServeGovernanceTraffic: false` when the store is unreachable.
- **Negative.** The renewal task gives up after one failure (it logs and returns). A lease that
  lapses under a live writer is caught by the unique index, not by the lease.
