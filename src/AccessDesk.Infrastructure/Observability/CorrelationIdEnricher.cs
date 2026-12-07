using Serilog.Core;
using Serilog.Events;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Observability;

/// <summary>
/// Stamps every log record with the correlation id of the work that produced it.
/// <para>
/// The request pipeline pushes the id itself, but the background workers do not run inside a
/// request: the outbox processor, the expiry worker and the startup tasks log on their own
/// threads. Reading the ambient id here means a record written by a handler invoked from the
/// outbox processor carries the same id as the request that queued the message, without every
/// call site remembering to add it.
/// </para>
/// </summary>
public sealed class CorrelationIdEnricher : ILogEventEnricher
{
    public const string PropertyName = "CorrelationId";

    private readonly ICorrelationContext _correlation;

    public CorrelationIdEnricher(ICorrelationContext correlation) => _correlation = correlation;

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var correlationId = _correlation.CorrelationIdOrNull;
        if (string.IsNullOrEmpty(correlationId))
            return;

        logEvent.AddPropertyIfAbsent(
            propertyFactory.CreateProperty(PropertyName, correlationId, destructureObjects: false));
    }
}
