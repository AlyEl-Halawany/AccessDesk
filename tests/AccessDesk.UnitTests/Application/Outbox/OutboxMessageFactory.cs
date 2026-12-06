using System.Reflection;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Entities;

namespace AccessDesk.UnitTests.Application.Outbox;

/// <summary>
/// Builds outbox rows the way the database would hand them to a handler: serialized payload
/// and a persisted identity, which handlers use as their idempotency key.
/// </summary>
internal static class OutboxMessageFactory
{
    private static long _nextId = 1;

    public static OutboxMessage Persisted(object payload, DateTime? occurredAt = null)
    {
        var serializer = new OutboxSerializer();
        var envelope = serializer.Serialize(payload);
        var message = OutboxMessage.Create(
            envelope.EventType,
            envelope.Payload,
            occurredAt ?? DateTime.UtcNow,
            DateTime.UtcNow);

        typeof(OutboxMessage)
            .GetProperty(nameof(OutboxMessage.Id), BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(message, _nextId++);

        return message;
    }
}
