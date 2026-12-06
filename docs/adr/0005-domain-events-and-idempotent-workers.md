# ADR 0005: Domain Events Through a Transactional Outbox

- **Status:** Accepted (supersedes the earlier "deferred" decision recorded in this file on 2026-12-03)
- **Date:** 2026-12-07

## Context

Governance writes have side effects that are not the write itself: notifications for the next
approver, invitation emails for a review campaign, counters and structured log lines for the
metrics pipeline. The first implementation raised a domain event on the aggregate and dispatched
it through MediatR after the transaction committed.

That has a window nothing can close from inside the process. The commit succeeds, the process
dies, the event is gone: the state change is durable, the side effect never happened, and
nothing records that it was owed. Review-invitation emails had the same shape, sent from the
request thread after the transaction.

There is a second, quieter problem: dispatch after commit also means dispatch *outside* the
transaction, so a handler failure cannot roll anything back, and a retry has no record to retry
from.

## Decision

1. **Every event raised by a tracked aggregate becomes a row in `OutboxMessages` in the same
   `SaveChanges` as the state change.** `EfUnitOfWork.SaveChangesAsync` moves them before it
   saves, so they share the transaction. `IOutbox.Enqueue` does the same for messages not raised
   by an aggregate (`EmailDispatchRequested`).
2. **Nothing is dispatched from memory after the commit.** The outbox row is the record that the
   side effect is owed.
3. **Delivery is a background processor** (`OutboxProcessor`): claim a bounded batch with a
   conditional `UPDATE` per row, process each message in its own scope, mark processed, retry
   with exponential backoff, dead-letter after the attempt budget.
4. **Side effects that can repeat record a delivery receipt** keyed by (message id, handler
   name) with a unique index. A redelivered message cannot record a second receipt, so the
   effect happens once.
5. **Domain types still do not reference MediatR.** `IDomainEvent` stays a plain record; the
   outbox serializer is the only thing that has to know how to write it down.

## Alternatives considered

1. **Keep in-process dispatch and accept the window.** Rejected: a lost notification in an access
   governance workflow is exactly the kind of silent failure that makes a platform untrustworthy,
   and the window is widest precisely when things are going wrong (crashes, deploys, OOM kills).
2. **A message broker (RabbitMQ, Kafka, Azure Service Bus) with a publisher confirm.** The
   correct answer at a larger scale, and it does not solve this problem by itself: publishing
   after the commit still has the crash window, so a broker only helps once the outbox exists to
   feed it. It also adds a deployable and a second delivery semantic to reason about.
3. **Hangfire or Quartz.NET with a SQL store.** Gives retries and a dashboard, at the cost of a
   scheduler's own semantics (recurring jobs, distributed locks, its own tables) for what is one
   queue. Rejected as more machinery than the problem needs, and it would put the retry policy
   behind a framework instead of in `OutboxRetryPolicy`.
4. **Dispatch inside the transaction and accept the coupling.** Rejected: an SMTP call inside a
   database transaction holds a lock across a network round trip to a third party, and a mail
   server that is down would roll back governance writes.
5. **Exactly-once email via a transactional email provider.** Not rejected, deferred: it needs a
   vendor. The current handler chooses a possible duplicate over a silent drop, which is the
   right default for invitations and notifications.
6. **No dead-letter state, retry forever.** Rejected: a poison message would occupy a processor
   slot indefinitely and the failure would never surface as a number an operator can act on.

## Consequences

- **Positive.** The event and the state change commit or roll back together. A crash between
  commit and side effect no longer loses the side effect; the row is durable and the processor
  finds it.
- **Positive.** Failures are visible: attempt counts, `LastError`, dead letters, a lag gauge and
  a readiness check. Retry behaviour is a policy object with unit tests rather than a framework
  setting.
- **Negative.** Delivery is at-least-once, so every handler must be idempotent. Email is the
  weak spot: a crash between a successful send and the receipt commit repeats one message, and
  SMTP has no idempotency key.
- **Negative.** `EventType` is the CLR type name. Renaming a message type makes queued rows fail
  as "no handler registered" and dead-letter rather than being dropped, which is the right
  failure but a migration hazard.
- **Negative.** Claiming costs two round trips per message (candidate read, conditional update),
  which caps throughput and is why `BatchSize` is 20. `UPDATE ... OUTPUT` with `READPAST` on SQL
  Server is the production tuning step and is not implemented.
- **Negative.** A stopped processor is hard to see: readiness reports the last completed cycle.
  Recorded in `docs/FAILURE_MODES.md` entry 4.
