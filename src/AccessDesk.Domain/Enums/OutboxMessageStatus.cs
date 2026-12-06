namespace AccessDesk.Domain.Enums;

/// <summary>
/// The delivery state of an outbox message.
///   Pending      - recorded, not yet processed; a claim leases it to one processor.
///   Processed    - every handler applied its side effect successfully.
///   DeadLettered - exhausted the configured attempts; no longer retried, kept for inspection.
/// A message is never deleted, so dead letters stay observable and can be replayed by hand.
/// </summary>
public enum OutboxMessageStatus
{
    Pending,
    Processed,
    DeadLettered
}
