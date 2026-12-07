using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Infrastructure.BackgroundServices;

namespace AccessDesk.Infrastructure.HealthChecks;

/// <summary>
/// Readiness signal for the outbox: is the work moving, is it late, and has it stopped.
/// <para>
/// The three answers are deliberately different statuses, because the response to each is
/// different and only one of them is a reason to stop sending traffic here:
/// </para>
/// <list type="bullet">
/// <item><description><b>Unhealthy</b> when the processor has not completed a cycle for longer
/// than <see cref="OutboxProcessingOptions.ProcessorStaleAfter"/>, or when the oldest pending
/// message is past <see cref="OutboxProcessingOptions.LagCriticalThreshold"/>. Both mean
/// delivery has stopped rather than slowed.</description></item>
/// <item><description><b>Degraded</b> when delivery is late past
/// <see cref="OutboxProcessingOptions.LagThreshold"/> or a message is dead-lettered. The
/// governance write succeeded; only its side effect is behind, and the processor is in this
/// process, so removing the instance from rotation would not speed it up.</description></item>
/// <item><description><b>Healthy</b> otherwise.</description></item>
/// </list>
/// <para>
/// The stopped-processor check is the one that used to be missing: the state is only updated
/// when a cycle completes, so a dead processor left the last good snapshot in place and
/// readiness stayed green indefinitely.
/// </para>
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
        var now = DateTime.UtcNow;
        var statistics = _state.Statistics;
        var lag = statistics.Lag(now);

        var data = new Dictionary<string, object>
        {
            ["pending"] = statistics.PendingCount,
            ["due"] = statistics.DueCount,
            ["processed"] = statistics.ProcessedCount,
            ["deadLettered"] = statistics.DeadLetteredCount,
            ["lagSeconds"] = (long)lag.TotalSeconds,
            ["lagThresholdSeconds"] = (long)_options.LagThreshold.TotalSeconds,
            ["lagCriticalThresholdSeconds"] = (long)_options.LagCriticalThreshold.TotalSeconds,
            ["oldestPendingAt"] = statistics.OldestPendingAt?.ToString("O") ?? "none",
            ["lastCycleStartedAt"] = _state.LastRunStartedAt?.ToString("O") ?? "never",
            ["lastSuccessAt"] = _state.LastSuccessAt?.ToString("O") ?? "never",
            ["lastError"] = _state.LastError ?? "none",
            ["processorExpected"] = _state.ProcessorExpected
        };

        if (_state.ProcessorExpected && ProcessorIsGone(now))
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                _state.LastRunStartedAt is null
                    ? "The outbox processor has not completed a cycle since this process started. " +
                      "Nothing is being delivered."
                    : $"The outbox processor has not started a cycle since {_state.LastRunStartedAt:O}, " +
                      $"longer than {_options.ProcessorStaleAfter.TotalSeconds:0}s. It has stopped.",
                data: data));
        }

        if (statistics.DeadLetteredCount > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"{statistics.DeadLetteredCount} outbox message(s) are dead-lettered and need attention.",
                data: data));
        }

        if (lag > _options.LagCriticalThreshold)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"Outbox delivery has stopped making progress: the oldest undelivered message is " +
                $"{(long)lag.TotalSeconds}s old (critical threshold " +
                $"{(long)_options.LagCriticalThreshold.TotalSeconds}s).",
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

    /// <summary>
    /// True when a processor should be running and nothing has started a cycle inside the
    /// window. Measured from process start before the first cycle, so a probe that lands in the
    /// first seconds of startup does not call a starting worker a dead one.
    /// </summary>
    private bool ProcessorIsGone(DateTime now)
    {
        var reference = _state.LastRunStartedAt ?? _state.CreatedAt;
        return now - reference > _options.ProcessorStaleAfter;
    }
}
