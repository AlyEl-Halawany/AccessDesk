# ADR 0016: Length-Prefixed Audit Fields, With Legacy Records Verified Only Up to the First New One

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

The first audit record format joined its fields with `|` and hashed the result. Any field that can
contain a `|` can then be split differently than it was written: a `Details` value of
`"a|b"` and an `Action` of `"x"` produce the same canonical string as a `Details` of `"a"` and an
`Action` of `"x|b"`. Two different records, one hash. An attacker who can edit a row can move a
field boundary and keep the chain verifying, which is exactly the property a tamper-evident log is
supposed to have.

The format was already in production-shaped use, so a fix had to deal with rows already sealed under
the old rules.

## Options considered

1. **Leave it, and note the weakness.** Zero risk of breaking an existing chain. The forgery stays
   possible for every row, including new ones.
2. **Re-seal every row under the new format at startup.** One format, no legacy path. It rewrites
   the entire audit table, which is the one operation the system is built to make impossible, and
   it needs an exclusive window with no writers.
3. **Re-seal only when verification finds a break.** Then a verification failure becomes an
   opportunity to rewrite evidence. Rejected outright.
4. **Write v2 from now on, and verify v1 rows against the v1 format, but only until the first v2
   row.** Chosen.

## Decision

1. Every record sealed from now on uses v2: each field is length-prefixed (`<length>:<value>`), so no
   field content can move a boundary. The format marker `v2` is the first field.
2. A record sealed under the old rules still verifies, by recomputing its hash the old way.
3. The verifier accepts v1 records only up to the first v2 record in sequence order. Once the chain
   has entered v2, a v1 record appearing later is a break, not a legacy row.
4. `legacyFormatRecords` in the verification report counts how many v1 rows were walked, so an
   operator can see the size of the legacy tail rather than guess at it.
5. `AuditLogChainInitializer` backfills chain fields for rows that predate the chain entirely, under
   a `SERIALIZABLE` transaction, at startup, before the instance serves traffic. It does not re-seal
   rows that already have a hash.

## Consequences

- **Positive.** Field-boundary forgery is closed for every record written from now on, which is every
  record that will matter for the next incident.
- **Positive.** No row is ever rewritten. The one invariant the system protects is preserved.
- **Negative.** The legacy tail keeps its weakness forever. A forgery inside a v1 row, before the
  first v2 row, still verifies. The exposure shrinks with every new record and never reaches zero.
- **Negative.** Two formats live in the verifier permanently. The v1 recomputation path is code that
  must not be deleted, and it is the kind of code that gets deleted by someone tidying up.
- **Negative.** Rule 3 means a v1 row after the first v2 row is reported as a break. That is correct
  for an attacker who copies an old row forward, and it also means a restore of old data into a new
  chain is refused rather than absorbed.

## What it costs

Permanent dual-format verification, a count in the report that will never be zero on an upgraded
database, and an honest admission in `docs/KNOWN_LIMITATIONS.md` that the old rows stay forgeable.
The alternative was rewriting evidence, which is the thing the chain exists to prevent.
