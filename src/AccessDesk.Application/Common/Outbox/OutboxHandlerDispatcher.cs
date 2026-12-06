using AccessDesk.Domain.Entities;

namespace AccessDesk.Application.Common.Outbox;

/// <summary>
/// Routes a claimed message to every handler registered for its event type. A message with
/// no handler is a failure, not a silent success: it would otherwise be marked processed
/// without anyone acting on it.
/// </summary>
public sealed class OutboxHandlerDispatcher
{
    private readonly Dictionary<string, List<IOutboxHandler>> _handlers = new(StringComparer.Ordinal);

    public OutboxHandlerDispatcher(IEnumerable<IOutboxHandler> handlers)
    {
        foreach (var handler in handlers)
        {
            foreach (var eventType in handler.EventTypes)
            {
                if (!_handlers.TryGetValue(eventType, out var registered))
                {
                    registered = [];
                    _handlers[eventType] = registered;
                }

                if (registered.Any(h => h.Name == handler.Name))
                    throw new InvalidOperationException(
                        $"Handler '{handler.Name}' is registered twice for event type '{eventType}'.");

                registered.Add(handler);
            }
        }
    }

    public IReadOnlyList<IOutboxHandler> HandlersFor(string eventType) =>
        _handlers.TryGetValue(eventType, out var handlers) ? handlers : [];
}
