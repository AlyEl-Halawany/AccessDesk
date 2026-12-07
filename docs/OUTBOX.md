# Transactional Outbox

## Why

Domain events used to be dispatched in-process after the commit. A crash between the commit
and the dispatch lost the event silently: the state change was durable, the side effect never
happened, and nothing recorded that it was owed. Review-campaign invitation emails had the same
shape, sent from the request thread after the transaction.

The outbox removes that window. The event is a row in the same database, written by the same
`SaveChanges` call as the state change, and delivered afterwards by a background processor.

## How it works

1. **Capture.** `EfUnitOfWork.SaveChangesAsync` moves every event raised by a tracked aggregate
   into `OutboxMessages` *before* it calls `SaveChanges`. The row and the state change are one
   change set, so they share a transaction. `IOutbox.Enqueue` does the same for messages that
   are not raised by an aggregate (for example an `EmailDispatchRequested`).
2. **Claim.** `EfOutboxStore.ClaimBatchAsync` leases due messages to one processor. Each
   candidate is taken with a conditional `UPDATE` that only matches while the row is still
   pending, still due, and not leased. Two processors that read the same candidate list cannot
   both claim a row; the loser's update matches nothing. The lease (`LockedUntil`) is what
   recovers the row when a processor dies mid-batch.
3. **Deliver.** `OutboxProcessor` runs each claimed message in its own scope, so one failing
   handler cannot poison the rest of the batch. Every handler for the event type runs, then the
   message is marked `Processed`.
4. **Retry.** A handler that throws leaves the message `Pending` with `AttemptCount + 1` and a
   `NextAttemptAt` of `now + base * 2^(attempts-1)`, capped by the policy. Defaults: five
   attempts, 2s base, 5 minute cap.
5. **Dead letter.** Once the attempt budget is spent the message becomes `DeadLettered`. It is
   never claimed again, it stays in the table, it increments
   `accessdesk_outbox_dead_lettered_total`, and it degrades `/health/ready`.

## Idempotency

`OutboxDeliveryReceipts` records one row per (message, handler). The unique index on that pair
is the guarantee: a redelivered message cannot record a second receipt, so the side effect it
authorises happens once.

- **Notifications** are written in the same transaction as their receipt, so the notification
  and the proof of delivery commit together. Exactly once.
- **Emails** send first and record the receipt after. A failed send therefore stays retryable,
  and a redelivery is skipped. The one remaining window is a crash between a successful send
  and the receipt commit, which can repeat an email. SMTP has no idempotency key, and dropping
  mail is the worse failure, so the handler chooses a possible duplicate over a silent loss.
  A transactional email provider with an idempotency key would close it.
- **Counters and logs** (the governance metrics handler) are not transactional, so they record
  a receipt too; otherwise a redelivery would count the event twice.

## Observability

| Signal | Where |
| --- | --- |
| `accessdesk_outbox_processed_total` | `/metrics`, incremented per delivered message |
| `accessdesk_outbox_failed_total` | `/metrics`, incremented per failed attempt |
| `accessdesk_outbox_dead_lettered_total` | `/metrics`, incremented when a message exhausts its attempts |
| `accessdesk_outbox_lag_seconds` | `/metrics`, gauge: age of the oldest undelivered message |
| `outbox` check | `/health/ready`: Degraded on dead letters or lag over `Outbox:LagThreshold` (5 min), Unhealthy past `Outbox:LagCriticalThreshold` (30 min) or when no cycle has started for `Outbox:ProcessorStaleAfter` (2 min) |

Names are the instrument name with dots replaced by underscores. Counters keep the `_total`
suffix because that is the Prometheus convention for a monotonic counter, and every family is
declared at zero, so a fresh instance shows `0` rather than an absent metric. Each instance
reports its own numbers, and the lag and counters in the readiness payload are only as fresh as
that instance's last completed cycle, which is why the outbox table is the authoritative source
in an incident (see
[Failure Modes](FAILURE_MODES.md) entries 3 to 5 and [Runbook](RUNBOOK.md) section 5).

`Outbox:LagThreshold` defaults to five minutes. `Outbox:BatchSize`, `Outbox:PollInterval` and
`Outbox:LeaseDuration` are configurable the same way.

## What is proven, and where

| Claim | Proven by | Engine |
| --- | --- | --- |
| The outbox row rolls back with the domain write | `OutboxTransactionTests.A_failure_after_the_domain_write_rolls_the_outbox_row_back_with_it` | Real relational (SQLite in-memory), real transaction |
| The same claim on the production model | `SqlServerOutboxTests.A_failure_after_the_domain_write_rolls_the_outbox_row_back_with_it` | SQL Server, skipped without `ACCESSDESK_SQLSERVER_CONNECTION` |
| A committed transaction persists both rows | `OutboxTransactionTests.A_committed_transaction_persists_the_domain_write_and_its_event_together` | Real relational (SQLite) |
| A second receipt for the same handler is rejected | `OutboxTransactionTests.The_delivery_receipt_index_rejects_a_second_receipt_for_the_same_handler` | Real relational (SQLite), real unique index |
| A leased message is not handed to a second processor, and is reclaimed after the lease lapses | `OutboxTransactionTests.Claiming_hides_a_message_from_a_second_processor_until_the_lease_expires` | Real relational (SQLite) |
| Two processors claiming simultaneously never take the same row | `SqlServerOutboxTests.Two_processors_claiming_at_the_same_moment_never_take_the_same_row` | SQL Server only, skipped here |
| Dead letters are never claimed again | `OutboxTransactionTests.A_dead_lettered_message_is_never_claimed_again`, `OutboxMessageTests.MarkAttemptFailed_DeadLettersOnTheLastConfiguredAttempt` | Real relational (SQLite) and the entity state machine |
| Backoff, retry and dead-letter after N attempts | `OutboxProcessorTests` | Fake store that models atomic claiming with a lock |
| Two processors never double-process a row | `OutboxProcessorTests.TwoProcessorsRunningAtOnce_DeliverEachMessageExactlyOnce` | Fake store, processor logic |
| A duplicate delivery produces one side effect | `OutboxHandlerIdempotencyTests` | Fake receipt store that models the unique index |
| Readiness degrades on lag and dead letters | `OutboxHealthCheckTests` | Health check logic |
| Readiness fails when the processor stops, and stays green while it is merely behind | `OutboxHealthCheckTests` | Health check logic |
| A message claimed by a processor that died is reclaimed after the lease lapses, once, with its attempt count untouched | `OutboxLeaseRecoveryTests` | Real relational (SQLite), real lease columns |
| The documented dead-letter replay delivers, and a second replay of the same message is a no-op | `OutboxReplayTests` | Real relational (SQLite), real unique index |

| A dead letter can be listed and replayed, and the replay is audited with its principal, its message id and the error it recovered from | `OutboxDeadLetterReplayTests.Replaying_a_dead_letter_returns_it_to_the_queue_and_records_it_on_the_chain` | Integration host over the real pipeline |
| A second replay is refused with a 409 naming the message, and writes no second audit row | `OutboxDeadLetterReplayTests.A_second_replay_of_the_same_message_is_refused` | as above |
| A replay clears the lease and resets the attempt budget, so the processor can claim it immediately | `OutboxDeadLetterReplayTests` (claimability assertions) | as above |

The fake store stands in for atomic claiming, not for the database. The conditional `UPDATE`
that the fake imitates with a lock is exercised against a real relational engine in
`OutboxTransactionTests`, and against SQL Server in `SqlServerOutboxTests`.

## Deliberate limits

- **Replay is one row at a time.** `POST /api/outbox/dead-letters/{id}/replay` takes a single id.
  There is no bulk replay and no filter-based replay: a hundred poison rows is a hundred calls,
  each audited. The procedure is in [Runbook](RUNBOOK.md) section 5.
- **`EventType` is the CLR type name.** Renaming a message type breaks queued rows, which then
  fail as "no handler registered" and dead-letter rather than being silently dropped.
- **Claiming costs two round trips per message** (candidate read plus conditional update). Batch
  sizes are small for that reason; a production tuning pass would move to `UPDATE ... OUTPUT`
  with `READPAST` on SQL Server.
- **The processor is a single poller per instance.** Claim safety makes several instances safe,
  but there is no leader election and no per-event-type concurrency limit.
