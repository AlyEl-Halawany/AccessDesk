using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Observability;

namespace AccessDesk.Infrastructure.HealthChecks;

/// <summary>
/// Answers "can this instance append to the audit chain right now", which is not the same
/// question as "is the shared store reachable".
/// <para>
/// The chain is the evidence for every governance decision, so an instance that cannot append
/// cannot do its job: the write fails closed and the caller gets a 503. Readiness has to say so
/// rather than report the last good cycle. Two things block an append:
/// </para>
/// <list type="bullet">
/// <item><description>the store is unreachable, so no lease can be taken (also reported by the
/// distributed-state check, but this check has to stand alone);</description></item>
/// <item><description>another writer holds the lease and does not release it, which is the
/// hung-writer failure mode: every governance write in the deployment waits and then fails.</description></item>
/// </list>
/// <para>
/// The probe is a real lease acquisition, released immediately. It is retried once, because a
/// healthy write can hold the lease for the length of a transaction and one collision is not an
/// outage.
/// </para>
/// </summary>
public sealed class AuditChainHealthCheck : IHealthCheck
{
    private readonly IAuditChainGate _gate;
    private readonly IDistributedStateStore _store;
    private readonly AuditChainState _state;
    private readonly ObservabilityOptions _options;

    public AuditChainHealthCheck(
        IAuditChainGate gate,
        IDistributedStateStore store,
        AuditChainState state,
        IOptions<ObservabilityOptions> options)
    {
        _gate = gate;
        _store = store;
        _state = state;
        _options = options.Value;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var probeTimeout = TimeSpan.FromSeconds(Math.Max(1, _options.AuditChainProbeTimeoutSeconds));

        var data = new Dictionary<string, object>
        {
            ["probeTimeoutSeconds"] = probeTimeout.TotalSeconds,
            ["lastVerifiedAt"] = _state.LastVerifiedAt?.ToString("O") ?? "never",
            ["lastVerificationValid"] = _state.LastVerificationValid?.ToString() ?? "unknown",
            ["brokenAtSequenceNumber"] = _state.BrokenAtSequenceNumber?.ToString() ?? "none",
            ["lastVerificationReason"] = _state.LastVerificationReason ?? "none"
        };

        try
        {
            await _store.PingAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            data["canAppend"] = false;
            return HealthCheckResult.Unhealthy(
                "The shared state store is unreachable, so the audit chain cannot be sequenced. " +
                "Governance writes fail closed.",
                ex,
                data);
        }

        if (!await CanAcquireLeaseAsync(probeTimeout, cancellationToken))
        {
            data["canAppend"] = false;
            return HealthCheckResult.Unhealthy(
                $"The audit chain lease could not be acquired within {probeTimeout.TotalSeconds:0.#}s twice. " +
                "Appends are blocked, so governance writes are failing.",
                data: data);
        }

        data["canAppend"] = true;

        if (_state.LastVerificationValid == false)
        {
            return HealthCheckResult.Degraded(
                $"The audit chain failed its last verification at sequence {_state.BrokenAtSequenceNumber?.ToString() ?? "unknown"}: " +
                $"{_state.LastVerificationReason ?? "no reason recorded"}. Appends still work; the evidence does not.",
                data: data);
        }

        return HealthCheckResult.Healthy("The audit chain can be appended to.", data);
    }

    private async Task<bool> CanAcquireLeaseAsync(TimeSpan timeout, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await using var lease = await _gate.AcquireAsync(timeout, ct);
                return true;
            }
            catch (DistributedStateUnavailableException) when (attempt == 0)
            {
                // One collision with a live writer is ordinary; two in a row is a blocked path.
            }
            catch (DistributedStateUnavailableException)
            {
                return false;
            }
        }

        return false;
    }
}
