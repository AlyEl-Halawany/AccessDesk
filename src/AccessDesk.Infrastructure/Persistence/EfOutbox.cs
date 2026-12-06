using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Stages outbox rows on the active context. Nothing is written here: the row joins the
/// pending change set, so the next <c>SaveChanges</c> inserts it inside whatever transaction
/// the caller is in. Written against <see cref="DbContext"/> so the same code can be
/// exercised against a real relational engine in tests.
/// </summary>
public sealed class EfOutbox : IOutbox
{
    private readonly DbContext _db;
    private readonly IOutboxSerializer _serializer;

    public EfOutbox(DbContext db, IOutboxSerializer serializer)
    {
        _db = db;
        _serializer = serializer;
    }

    public void Enqueue(object message)
    {
        var envelope = _serializer.Serialize(message);
        _db.Set<OutboxMessage>().Add(
            OutboxMessage.Create(envelope.EventType, envelope.Payload, envelope.OccurredAt, DateTime.UtcNow));
    }
}

/// <summary>
/// Reads and stages delivery receipts on the active context. The receipt is staged, not
/// saved, so a handler can commit it in the same transaction as the side effect it authorizes.
/// </summary>
public sealed class EfDeliveryReceiptStore : IDeliveryReceiptStore
{
    private readonly DbContext _db;

    public EfDeliveryReceiptStore(DbContext db) => _db = db;

    public Task<bool> HasReceiptAsync(long outboxMessageId, string handlerName, CancellationToken ct = default) =>
        _db.Set<OutboxDeliveryReceipt>()
            .AsNoTracking()
            .AnyAsync(r => r.OutboxMessageId == outboxMessageId && r.HandlerName == handlerName, ct);

    public void Record(long outboxMessageId, string handlerName) =>
        _db.Set<OutboxDeliveryReceipt>().Add(
            OutboxDeliveryReceipt.Record(outboxMessageId, handlerName, DateTime.UtcNow));
}
