using Serilog.Core;
using Serilog.Events;

namespace AccessDesk.Infrastructure.Observability;

/// <summary>
/// Wraps the sinks the process actually writes to and redacts each record on the way in, so
/// every sink in the pipeline sees only what <see cref="SensitiveDataRedactor"/> allows.
/// <para>
/// It sits in front of the sinks rather than inside each one: a new sink added later inherits
/// the redaction, and no handler can opt out of it by logging the obvious way.
/// </para>
/// </summary>
public sealed class RedactingSink : ILogEventSink, IDisposable
{
    private readonly ILogEventSink _inner;

    public RedactingSink(ILogEventSink inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        _inner.Emit(SensitiveDataRedactor.Redact(logEvent));
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
