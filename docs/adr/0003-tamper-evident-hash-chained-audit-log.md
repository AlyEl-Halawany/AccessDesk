# ADR 0003: Tamper-Evident Hash-Chained Audit Log

- **Status:** Accepted
- **Date:** 2026-12-03

## Context
Governance platforms require reliable evidence of who requested, approved, modified, or revoked access. Application-level `GET`-only endpoints and EF `ChangeTracker` guards prevent normal code paths from editing audit rows, but cannot detect direct SQL tampering (row modification, deletion, or reordering).

## Decision
Each `AuditLog` entry receives a monotonic `SequenceNumber`, `PreviousHash` (linking to the prior entry's `RecordHash`, or `"GENESIS"` for entry 1), and `RecordHash` (SHA-256 over canonical fields: sequence, ISO-8601 UTC timestamp, actor, action, entity, outcome, correlation ID, old/new values, details, and `PreviousHash`). `AccessDeskDbContext` serializes chain sealing under `AuditChainGate` to avoid colliding sequence numbers under concurrent requests. `GET /api/audit-logs/verify` recomputes and validates the entire chain.

## Consequences
- **Positive:** Any post-write alteration, deletion, or sequence gap in `AuditLogs` is detected deterministically by `VerifyIntegrityAsync()`.
- **Honest Limitation:** Hash chaining provides **tamper evidence**, not absolute immutability. A privileged DBA with direct write access could rewrite all rows and recompute hashes from `GENESIS`. True immutability requires shipping logs to external WORM storage, an append-only SIEM, or SQL Server Ledger tables.

## Alternatives Considered
1. **Application-only guards (no hash chain):** Cannot detect direct SQL `UPDATE`/`DELETE` tampering.
2. **External WORM/SIEM sink only:** Stronger against DBAs, but requires external infrastructure unavailable in single-node/Docker setups; best paired with hash chaining in production.

## Later decisions

Two parts of this ADR were changed after it was accepted. The gate is now
`DistributedAuditChainGate` and the lease is held until the transaction commits, which is
ADR 0008. The record format is length-prefixed from ADR 0016 on, and records sealed under the
format described above are verified only up to the first new-format record.
