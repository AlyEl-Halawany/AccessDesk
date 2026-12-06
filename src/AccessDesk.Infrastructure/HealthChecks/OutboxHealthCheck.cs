using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Infrastructure.BackgroundServices;

namespace AccessDesk.Infrastructure.HealthChecks;

/// <summary>
/// Readiness signal for the outbox. Undelivered work that keeps ageing, or any message that
/// exhausted its attempts, means side effects are not reaching people, so the instance should
/// not keep advertising itself as fully ready.
/// </summary>
public sealed class OutboxHealthCheck : IHealthCheck
{
    private readonly OutboxWorkerState _state;
    private readonly OutboxProcessingOptions _options;

    public OutboxHealthCheck(OutboxWorkerState state, IOptions<OutboxProcessingOptions> options)
    {
        _state = state;
        _options = options.Value;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var statistics = _state.Statistics;
        var lag = statistics.Lag(DateTime.UtcNow);

        var data = new Dictionary<string, object>
        {
            ["pending"] = statistics.PendingCount,
            ["due"] = statistics.DueCount,
            ["processed"] = statistics.ProcessedCount,
            ["deadLettered"] = statistics.DeadLetteredCount,
            ["lagSeconds"] = (long)lag.TotalSeconds,
            ["oldestPendingAt"] = statistics.OldestPendingAt?.ToString("O") ?? "none",
            ["lastSuccessAt"] = _state.LastSuccessAt?.ToString("O") ?? "never",
            ["lastError"] = _state.LastError ?? "none"
        };

        if (statistics.DeadLetteredCount > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"{statistics.DeadLetteredCount} outbox message(s) are dead-lettered and need attention.",
                data: data));
        }

        if (lag > _options.LagThreshold)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"Outbox is lagging: the oldest undelivered message is {(long)lag.TotalSeconds}s old " +
                $"(threshold {(long)_options.LagThreshold.TotalSeconds}s).",
                data: data));
        }

        if (_state.LastSuccessAt is null && _state.LastError is not null)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"The outbox processor has not completed a cycle: {_state.LastError}",
                data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy("Outbox is draining.", data));
    }
}
