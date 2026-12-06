namespace AccessDesk.Domain.Entities;

/// <summary>
/// Proof that one handler already delivered one outbox message. The pair
/// (OutboxMessageId, HandlerName) is unique in the database, so a redelivered message
/// cannot produce the same side effect twice: the second insert loses the race.
/// </summary>
public class OutboxDeliveryReceipt
{
    public const int MaxHandlerNameLength = 100;

    private OutboxDeliveryReceipt()
    {
    }

    public long Id { get; private set; }

    public long OutboxMessageId { get; private set; }

    /// <summary>Stable handler name, for example <c>email</c> or <c>notification</c>.</summary>
    public string HandlerName { get; private set; } = string.Empty;

    public DateTime RecordedAt { get; private set; }

    public static OutboxDeliveryReceipt Record(long outboxMessageId, string handlerName, DateTime now)
    {
        if (outboxMessageId <= 0)
            throw new ArgumentOutOfRangeException(nameof(outboxMessageId), outboxMessageId, "A delivery receipt needs a persisted outbox message.");
        if (string.IsNullOrWhiteSpace(handlerName))
            throw new ArgumentException("A delivery receipt needs a handler name.", nameof(handlerName));
        if (handlerName.Length > MaxHandlerNameLength)
            throw new ArgumentException($"The handler name cannot exceed {MaxHandlerNameLength} characters.", nameof(handlerName));

        return new OutboxDeliveryReceipt
        {
            OutboxMessageId = outboxMessageId,
            HandlerName = handlerName,
            RecordedAt = now.Kind == DateTimeKind.Utc ? now : now.ToUniversalTime()
        };
    }
}
