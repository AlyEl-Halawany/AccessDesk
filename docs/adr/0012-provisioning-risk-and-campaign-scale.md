# ADR 0012: Provisioning over SCIM, Explainable Risk, and Certification That Survives Volume

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

Three governance questions had demo-grade answers:

- A joiner, mover or leaver changed rows in AccessDesk and nothing downstream. The product said
  the person had access without knowing whether the application did.
- A certification campaign worked at seed size. It could not be scoped, decided in bulk, or
  closed with items outstanding, and a closed campaign could not be reopened.
- The security administrator's queue was sorted by a fixed column, so the worst entitlement was
  wherever its id put it, with no statement of why.

## Decisions

1. **Provisioning rides the existing outbox, not a scheduler of its own.** A lifecycle change is a
   durable row before the first HTTP call. The processor's backoff, lease and dead-lettering then
   apply unchanged, and there is no second, weaker path into a target: an operator's resync
   enqueues the same message.
2. **Idempotency comes from the event, not the attempt.** Each plan carries a key derived from the
   event that asked for the change (`joiner:{userId}`, `request-approved:{requestId}`), recorded
   on the link row per target. A retry recomputes the same key and skips. Two further guards cover
   what a key cannot: the delivery receipt for a redelivery, and a lookup by `userName` before
   every create, so a target that already holds the person is adopted instead of duplicated when
   the earlier 2xx was lost.
3. **A receipt means delivered, never attempted.** A failed attempt writes no receipt; the
   per-target key is what stops an already-applied target from repeating. Writing the receipt on
   failure made every retry a silent no-op, which the provisioning tests caught.
4. **Reconciliation reports, it does not correct.** Findings name intended and actual state per
   person (`MissingInTarget`, `GroupMembershipMissing`, `UnexpectedlyInactive`, `UnmanagedInTarget`).
   Correcting silently would make the target's state unobservable and hide a target that ignores
   writes.
5. **Observed state is read back, not assumed.** Every write is followed by a read, and the link
   row records what the target said. A target that answers 200 and applies nothing is recorded as
   it reported, and shows up as drift.
6. **A campaign is scoped at creation** (all active grants, one application, one manager's team),
   because a campaign that selects "whatever was approved that day" cannot be re-run.
7. **Bulk decisions are all-or-nothing on permission, skip-not-fail on races.** Every item is
   authorized before any is written; an already-decided item is skipped with a reason, because
   failing a 2000-item batch for one race makes the batch unretryable.
8. **Silence is not consent.** Closing a campaign with `RevokeOnNonResponse` revokes every
   undecided item and ends the underlying grant. Reopening keeps every decision already made.
9. **Risk is five weighted whole-point inputs that sum to 100** (privilege 30, separation of duties
   25, time to expiry 15, dormancy 20, trust boundary 10). Rounding is per factor with midpoint
   away from zero, so the score is the sum of the points shown. Every factor is always returned,
   including zeros, with the input it read, the weight, the normalised value and a sentence.

## Consequences

- A target outage delays provisioning instead of losing it; a target that lies is visible as drift
  rather than as success.
- The queue's order can be argued with: a reviewer disagrees with an input, not with a number.
- The dormancy input is the account's last sign-in, which is a proxy. AccessDesk cannot see use of
  the downstream application, and the queue says so on the page.
- A bulk decision holds its batch in memory, bounded by the 5000 item cap; above it the client pages.
- Nothing here proves a real SCIM server. The tests prove the client, the retry and the state
  machine against a server that can refuse, lag and lie; a vendor's quirks are still a vendor's.
