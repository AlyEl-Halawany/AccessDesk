using System.Text.Json;
using System.Text.Json.Serialization;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Application.Provisioning;
using AccessDesk.Domain.Events;

namespace AccessDesk.Application.Common.Outbox;

/// <summary>
/// Serializes outbox messages with an explicit type registry. Names are the CLR type names,
/// so the payload of a queued row stays readable and a message whose type is not registered
/// fails at enqueue time instead of sitting in the outbox forever.
/// </summary>
public sealed class OutboxSerializer : IOutboxSerializer
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Dictionary<string, Type> KnownTypes = new(StringComparer.Ordinal)
    {
        [nameof(RequestSubmittedEvent)] = typeof(RequestSubmittedEvent),
        [nameof(RequestApprovedEvent)] = typeof(RequestApprovedEvent),
        [nameof(RequestRejectedEvent)] = typeof(RequestRejectedEvent),
        [nameof(AccessExpiredEvent)] = typeof(AccessExpiredEvent),
        [nameof(SodConflictDetectedEvent)] = typeof(SodConflictDetectedEvent),
        [nameof(LeaverProcessedEvent)] = typeof(LeaverProcessedEvent),
        [nameof(EmailDispatchRequested)] = typeof(EmailDispatchRequested),
        [nameof(ProvisioningRequested)] = typeof(ProvisioningRequested)
    };

    public OutboxEnvelope Serialize(object message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var type = message.GetType();
        if (!KnownTypes.ContainsKey(type.Name))
            throw new NotSupportedException($"No outbox serializer is registered for {type.Name}.");

        var occurredAt = message is IDomainEvent domainEvent ? domainEvent.OccurredAt : DateTime.UtcNow;
        return new OutboxEnvelope(type.Name, JsonSerializer.Serialize(message, type, Options), occurredAt);
    }

    public T Deserialize<T>(string payload) where T : class
    {
        var message = JsonSerializer.Deserialize<T>(payload, Options);
        return message ?? throw new InvalidOperationException($"The outbox payload is not a valid {typeof(T).Name}.");
    }

    public bool IsKnownEventType(string eventType) => KnownTypes.ContainsKey(eventType);
}
