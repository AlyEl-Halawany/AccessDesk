# ADR 0013: Replaying a Dead Letter Is an Audited Endpoint, Not an UPDATE

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

A dead letter is the one state where governance has committed and a side effect has not happened.
The grant exists, the audit row exists, the notification was never sent. Until this decision the
only way out was a hand-written `UPDATE` in the runbook: reset `Status`, `AttemptCount`,
`NextAttemptAt`, `LockedBy`, `LockedUntil`, `LastError` and `DeadLetteredAt`, from SSMS, by whoever
was on call.

That is a governance action taken outside the governance system. It changes what the system will do
next, it has no principal, and it leaves no audit row. It is also easy to get wrong: a statement
that resets the attempt budget but not the lease leaves a row that is `Pending` and unclaimable,
which looks identical to a stopped processor.

## Options considered

1. **Keep the manual statement and document it better.** Zero code. But the one recovery path in
   the product stays invisible to the audit chain, and "who replayed this message and when" has no
   answer.
2. **Retry forever.** Remove dead-lettering and let the backoff cap at 5 minutes indefinitely. Then
   nothing needs replaying. Rejected: a message whose handler can never succeed occupies the
   processor's batch budget forever, and the poison case is exactly the one that must stop.
3. **A background reconciler that replays dead letters on a schedule.** Rejected: it re-runs a
   handler whose cause nobody has fixed, burns the budget, and hides the decision from an operator.
4. **An endpoint that resets the row and writes the audit row in the same transaction.** Chosen.

## Decision

1. `POST /api/outbox/dead-letters/{id}/replay` resets the message and appends
   `OutboxDeadLetterReplayed` inside one transaction (`EfUnitOfWork.ExecuteInTransactionAsync`).
   Either both happen or neither does.
2. The reset is a conditional update that only matches a row still in `DeadLettered`. Two operators
   replaying at once produce one replay and one 409, and the loser's audit row rolls back with its
   failed update, so a refused replay leaves no trace to reconcile.
3. The audit row records the principal, the message id, the event type, the attempt count and the
   `LastError` it recovered from. The error text is the reason the replay is justified; leaving it
   out would make the audit trail say "someone replayed something".
4. `GET /api/outbox/dead-letters` returns the queue, `limit` defaulting to 50 and clamped to 200.
5. Both endpoints are gated on `SecurityAdmin`, through the policy catalog rather than an
   `[Authorize(Roles=...)]` attribute, so the reason for the restriction is stated where every other
   access rule is stated. The replay carries the `api-write` rate limit.
6. The manual `UPDATE` stays in the runbook for the case where the API is down, with a line saying
   it is unaudited and must be recorded in the incident.

## Consequences

- **Positive.** The recovery path is now attributable. An incident review can see who replayed the
  message, when, and what error they decided was fixed.
- **Positive.** Replay is idempotent in the way that matters: a second call is refused rather than
  resetting a message that is already in flight.
- **Negative.** Replay is a privileged action on a delivery queue, so a security administrator can
  now cause a side effect to be attempted again. The permission is deliberately narrow and the audit
  row names them, but the capability did not exist before.
- **Negative.** The endpoint re-runs the handler. A message that was partially delivered finishes
  the rest through the delivery receipts, except email, where a crash between the send and the
  receipt commit still repeats one message.
- **Negative.** Two recovery paths now exist, and only one is audited. A team that reaches for SQL
  under pressure gets the unaudited one.

## What it costs

One more privileged endpoint to keep working, one more permission in the catalog, and a permanent
split between the audited path and the fallback. The split is the honest part: an API that is down
cannot audit, and pretending otherwise would have meant removing the fallback and leaving an
operator with nothing.
