using AccessDesk.Domain.Common;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// A domain event captured in the same database transaction as the state change that
/// produced it. A crash between the commit and the side effect no longer loses the event:
/// the row is already durable, and the background processor delivers it later.
/// </summary>
public class OutboxMessage
{
    public const int MaxEventTypeLength = 200;
    public const int MaxProcessorIdLength = 100;
    public const int MaxErrorLength = 2000;
    public const int MaxCorrelationIdLength = 64;
    public const int MaxTraceParentLength = 128;

    private OutboxMessage()
    {
    }

    /// <summary>Identity key. Also the idempotency key handlers use to recognise a redelivery.</summary>
    public long Id { get; private set; }

    /// <summary>Stable event name (for example <c>RequestSubmitted</c>) used to pick the handlers.</summary>
    public string EventType { get; private set; } = string.Empty;

    /// <summary>Serialized event body, read back by the handlers.</summary>
    public string Payload { get; private set; } = string.Empty;

    /// <summary>When the domain event happened, as opposed to when the row was written.</summary>
    public DateTime OccurredAt { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public OutboxMessageStatus Status { get; private set; }

    /// <summary>How many delivery attempts have failed so far.</summary>
    public int AttemptCount { get; private set; }

    /// <summary>Earliest time this message may be attempted again; drives the backoff.</summary>
    public DateTime NextAttemptAt { get; private set; }

    public DateTime? ProcessedAt { get; private set; }
    public DateTime? DeadLetteredAt { get; private set; }

    /// <summary>Error from the most recent failed attempt, truncated to a column-friendly length.</summary>
    public string? LastError { get; private set; }

    /// <summary>Identifies the processor holding the current lease; null when unclaimed.</summary>
    public string? LockedBy { get; private set; }

    /// <summary>
    /// The lease expiry. A processor that dies mid-batch leaves rows behind, and once the
    /// lease lapses another processor can claim them, so a crash cannot strand a message.
    /// </summary>
    public DateTime? LockedUntil { get; private set; }

    /// <summary>
    /// The correlation id of the work that produced this message. It is the id the HTTP
    /// request was logged under, so the processor's records for this message join to the
    /// records of the request that queued it: one id for the whole decision.
    /// </summary>
    public string? CorrelationId { get; private set; }

    /// <summary>
    /// The W3C trace parent of the request that queued this message, so the delivery is a
    /// child of the same trace rather than an unrelated one. Null when tracing was off.
    /// </summary>
    public string? TraceParent { get; private set; }

    public bool IsPending => Status == OutboxMessageStatus.Pending;
    public bool IsProcessed => Status == OutboxMessageStatus.Processed;
    public bool IsDeadLettered => Status == OutboxMessageStatus.DeadLettered;

    public static OutboxMessage Create(
        string eventType,
        string payload,
        DateTime occurredAt,
        DateTime now,
        string? correlationId = null,
        string? traceParent = null)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            throw new ArgumentException("An outbox message needs an event type.", nameof(eventType));
        if (eventType.Length > MaxEventTypeLength)
            throw new ArgumentException($"The event type cannot exceed {MaxEventTypeLength} characters.", nameof(eventType));
        ArgumentNullException.ThrowIfNull(payload);

        var created = AsUtc(now);
        return new OutboxMessage
        {
            EventType = eventType,
            Payload = payload,
            OccurredAt = AsUtc(occurredAt),
            CreatedAt = created,
            Status = OutboxMessageStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = created,
            CorrelationId = Truncate(correlationId, MaxCorrelationIdLength),
            TraceParent = Truncate(traceParent, MaxTraceParentLength)
        };
    }

    /// <summary>A pending message whose backoff has elapsed and whose lease is free or expired.</summary>
    public bool CanBeClaimed(DateTime now)
    {
        if (!IsPending)
            return false;

        var at = AsUtc(now);
        return NextAttemptAt <= at && (LockedUntil is null || LockedUntil <= at);
    }

    /// <summary>
    /// Leases the message to one processor until <paramref name="lease"/> elapses.
    /// Returns false when another processor holds a live lease, so two processors that read
    /// the same candidate row cannot both take it.
    /// </summary>
    public bool TryClaim(string processorId, DateTime now, TimeSpan lease)
    {
        if (string.IsNullOrWhiteSpace(processorId))
            throw new ArgumentException("A processor id is required to claim a message.", nameof(processorId));
        if (lease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lease), lease, "The lease must be positive.");
        if (processorId.Length > MaxProcessorIdLength)
            throw new ArgumentException($"The processor id cannot exceed {MaxProcessorIdLength} characters.", nameof(processorId));

        var at = AsUtc(now);
        if (!CanBeClaimed(at))
            return false;

        LockedBy = processorId;
        LockedUntil = at.Add(lease);
        return true;
    }

    /// <summary>Marks every side effect as applied. Idempotent: processing twice keeps the first timestamp.</summary>
    public void MarkProcessed(DateTime now)
    {
        if (IsProcessed)
            return;

        Status = OutboxMessageStatus.Processed;
        ProcessedAt = AsUtc(now);
        LockedBy = null;
        LockedUntil = null;
        LastError = null;
    }

    /// <summary>
    /// Records a failed attempt. The message goes back to Pending with the next backoff slot,
    /// or to DeadLettered once it has used every attempt in the policy.
    /// </summary>
    public void MarkAttemptFailed(string error, DateTime now, OutboxRetryPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var at = AsUtc(now);
        AttemptCount++;
        LastError = Truncate(error);
        LockedBy = null;
        LockedUntil = null;

        if (AttemptCount >= policy.MaxAttempts)
        {
            Status = OutboxMessageStatus.DeadLettered;
            DeadLetteredAt = at;
            return;
        }

        NextAttemptAt = at.Add(policy.DelayFor(AttemptCount));
    }

    /// <summary>
    /// Drops the lease without counting an attempt, for a graceful shutdown mid-batch.
    /// The message stays Pending and becomes claimable immediately.
    /// </summary>
    public void ReleaseLease()
    {
        LockedBy = null;
        LockedUntil = null;
    }

    /// <summary>
    /// Diagnostic metadata is never a reason to refuse a governance write, so an over-long id
    /// is shortened rather than rejected.
    /// </summary>
    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    /// <summary>
    /// Puts a dead-lettered message back in the delivery queue after the cause has been fixed.
    /// <para>
    /// Everything the claim query looks at is reset together, because a replay that only set
    /// the status would hand the processor a row it cannot claim (a live lease) or one that
    /// burns its whole attempt budget on the first failure again. The message keeps its id, so
    /// the handlers' delivery receipts still recognise it and a partially delivered message
    /// completes the rest without repeating what already worked.
    /// </para>
    /// </summary>
    /// <returns>
    /// False when the message is not dead-lettered - already replayed, already delivered, or
    /// never dead-lettered - so a second replay of the same message is refused rather than
    /// restarting a message that is in flight.
    /// </returns>
    public bool Replay(DateTime now)
    {
        if (!IsDeadLettered)
            return false;

        var at = AsUtc(now);
        Status = OutboxMessageStatus.Pending;
        AttemptCount = 0;
        NextAttemptAt = at;
        LockedBy = null;
        LockedUntil = null;
        LastError = null;
        DeadLetteredAt = null;
        return true;
    }

    private static string Truncate(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return "Unknown error.";

        return error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
    }

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
}
