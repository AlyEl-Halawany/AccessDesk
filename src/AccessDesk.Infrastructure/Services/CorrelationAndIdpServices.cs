using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Services;

public sealed class CorrelationContextAccessor : ICorrelationContext
{
    private static readonly AsyncLocal<string?> Current = new();

    public string CorrelationId => Current.Value ?? "system";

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
