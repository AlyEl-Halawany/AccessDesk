using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Events;

namespace AccessDesk.Application.Common.Outbox;

/// <summary>A serialized message ready to be written to the outbox.</summary>
public sealed record OutboxEnvelope(string EventType, string Payload, DateTime OccurredAt);

/// <summary>
/// Records a message in the outbox. The row is staged on the current unit of work and is
/// persisted by the next <c>SaveChanges</c>, which is what puts it inside the same
/// transaction as the state change that produced it.
/// </summary>
public interface IOutbox
{
    /// <summary>Stages a domain event or an integration message for durable delivery.</summary>
    void Enqueue(object message);
}

public interface IOutboxSerializer
{
    OutboxEnvelope Serialize(object message);

    T Deserialize<T>(string payload) where T : class;

    bool IsKnownEventType(string eventType);
}

/// <summary>
/// A queued message as the processor sees it. Handlers read the payload through
/// <see cref="IOutboxSerializer"/> and use <see cref="Id"/> as their idempotency key.
/// </summary>
public interface IOutboxHandler
{
    /// <summary>Stable name recorded on the delivery receipt; changing it re-runs the handler once.</summary>
    string Name { get; }

    /// <summary>The event types this handler consumes.</summary>
    IReadOnlyCollection<string> EventTypes { get; }

    Task HandleAsync(OutboxMessage message, CancellationToken ct = default);
}

/// <summary>
/// Proves a handler already delivered a message. The (message, handler) pair is unique in
/// the database, so a redelivered message cannot repeat a side effect.
/// </summary>
public interface IDeliveryReceiptStore
{
    Task<bool> HasReceiptAsync(long outboxMessageId, string handlerName, CancellationToken ct = default);

    /// <summary>
    /// Stages the receipt on the current unit of work so it commits together with the side
    /// effect it authorizes. Call <c>SaveChanges</c> to make it durable.
    /// </summary>
    void Record(long outboxMessageId, string handlerName);
}

/// <summary>Snapshot of outbox health, used by metrics and the readiness check.</summary>
public sealed record OutboxStatistics(
    int PendingCount,
    int DueCount,
    int DeadLetteredCount,
    int ProcessedCount,
    DateTime? OldestPendingAt)
{
    public static readonly OutboxStatistics Empty = new(0, 0, 0, 0, null);

    /// <summary>Age of the oldest message still waiting to be delivered.</summary>
    public TimeSpan Lag(DateTime now) =>
        OldestPendingAt is null ? TimeSpan.Zero : now - OldestPendingAt.Value;
}

/// <summary>Persistence side of the outbox, used by the background processor.</summary>
public interface IOutboxStore
{
    /// <summary>
    /// Atomically leases up to <paramref name="batchSize"/> due messages to
    /// <paramref name="processorId"/>. A message already leased by a live processor is not
    /// returned, so two processors running at once never take the same row.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
        string processorId,
        int batchSize,
        DateTime now,
        TimeSpan lease,
        CancellationToken ct = default);

    Task MarkProcessedAsync(OutboxMessage message, DateTime now, CancellationToken ct = default);

    Task MarkFailedAsync(
        OutboxMessage message,
        string error,
        DateTime now,
        Domain.Common.OutboxRetryPolicy policy,
        CancellationToken ct = default);

    /// <summary>Drops the lease without counting an attempt (graceful shutdown).</summary>
    Task ReleaseAsync(OutboxMessage message, CancellationToken ct = default);

    Task<OutboxStatistics> GetStatisticsAsync(DateTime now, CancellationToken ct = default);
}
