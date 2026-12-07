using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Carries the correlation id of the current unit of work across awaits and into the services
/// that run underneath a request.
/// <para>
/// The value lives in an <see cref="AsyncLocal{T}"/>, so it flows into handlers, repository
/// calls and anything else awaited from the request, and it is scoped: when the request ends the
/// previous value is restored. Background work sets its own scope from the id stored on the row
/// it is processing, which is how one id covers a decision from the HTTP request that started
/// it through the outbox message that finished it.
/// </para>
/// </summary>
public sealed class CorrelationContextAccessor : ICorrelationContext
{
    private static readonly AsyncLocal<string?> Current = new();

    public string CorrelationId => Current.Value ?? "system";

    public string? CorrelationIdOrNull => Current.Value;

    public static IDisposable BeginScope(string correlationId)
    {
        var previous = Current.Value;
        Current.Value = correlationId;
        return new ScopeReset(previous);
    }

    private sealed class ScopeReset(string? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
