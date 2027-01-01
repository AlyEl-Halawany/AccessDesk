using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Interfaces;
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
    private readonly ICorrelationContext? _correlation;
    private readonly TimeProvider _clock;

    /// <summary>
    /// <paramref name="clock"/> stamps the row's <c>CreatedAt</c> and <c>NextAttemptAt</c>. It is
    /// a parameter rather than a call to <see cref="DateTime.UtcNow"/> so a test that runs on a
    /// frozen clock enqueues rows that are due in that clock's world; the default is the real
    /// clock, which is what the application uses.
    /// </summary>
    public EfOutbox(
        DbContext db,
        IOutboxSerializer serializer,
        ICorrelationContext? correlation = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _serializer = serializer;
        _correlation = correlation;
        _clock = clock ?? TimeProvider.System;
    }

    public void Enqueue(object message)
    {
        var envelope = _serializer.Serialize(message);

        // The id is captured here, at enqueue time, because this is the moment the row is
        // written inside the request. Reading it later, in the processor, would only recover
        // whatever the background thread happens to be doing.
        _db.Set<OutboxMessage>().Add(OutboxMessage.Create(
            envelope.EventType,
            envelope.Payload,
            envelope.OccurredAt,
            _clock.GetUtcNow().UtcDateTime,
            _correlation?.CorrelationIdOrNull,
            Activity.Current?.Id));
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
