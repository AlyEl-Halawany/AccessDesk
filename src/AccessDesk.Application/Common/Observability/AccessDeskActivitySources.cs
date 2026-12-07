using System.Diagnostics;

namespace AccessDesk.Application.Common.Observability;

/// <summary>
/// The activity sources this process emits. They are named once, here, because the exporter
/// configuration and the code that starts a span have to agree on the name or the span is
/// created and never exported, which looks exactly like tracing being off.
/// </summary>
public static class AccessDeskActivitySources
{
    /// <summary>Handler spans: one per MediatR request, covering validation and the handler.</summary>
    public const string Application = "AccessDesk.Application";

    /// <summary>Delivery spans: one per outbox message, parented to the request that queued it.</summary>
    public const string Outbox = "AccessDesk.Outbox";

    /// <summary>
    /// Tag that carries the correlation id on every span. It is the join key between a trace and
    /// a log line, and it is the only field a caller can set, so it is named once.
    /// </summary>
    public const string CorrelationTagName = "correlation.id";

    public static readonly ActivitySource ApplicationSource = new(Application, "1.0.0");

    public static readonly ActivitySource OutboxSource = new(Outbox, "1.0.0");
}
