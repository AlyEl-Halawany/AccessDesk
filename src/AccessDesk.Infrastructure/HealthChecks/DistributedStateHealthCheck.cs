using AccessDesk.Application.Common.Interfaces;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AccessDesk.Infrastructure.HealthChecks;

/// <summary>
/// Separates "the process is alive" from "this instance can still serve governance traffic
/// correctly".
/// <para>
/// Liveness answers the first question and stays green while the process runs; restarting it
/// would not help. Readiness answers the second, and that depends on shared state:
/// </para>
/// <list type="bullet">
/// <item><description><b>Degraded</b> when the store is process-local. The instance works, but
/// revocation, rate limiting and audit sequencing are only correct for a single instance, so a
/// load balancer must not be pointed at a second one.</description></item>
/// <item><description><b>Unhealthy</b> when the store is configured but unreachable. Audit
/// appends and login throttling fail closed, so this instance refuses work it cannot do
/// correctly rather than doing it wrongly.</description></item>
/// </list>
/// </summary>
public sealed class DistributedStateHealthCheck : IHealthCheck
{
    private readonly IDistributedStateStore _store;

    public DistributedStateHealthCheck(IDistributedStateStore store) => _store = store;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>
        {
            ["backend"] = _store.BackendName,
            ["sharedAcrossProcesses"] = _store.IsSharedAcrossProcesses
        };

        if (!_store.IsSharedAcrossProcesses)
        {
            data["canServeGovernanceTraffic"] = true;
            data["scalable"] = false;

            return HealthCheckResult.Degraded(
                "Shared state is process-local: revocation, rate limiting and audit sequencing " +
                "are only correct for a single instance. Configure DistributedState:RedisConnectionString " +
                "before running more than one.",
                data: data);
        }

        try
        {
            await _store.PingAsync(cancellationToken);
            data["canServeGovernanceTraffic"] = true;
            data["scalable"] = true;

            return HealthCheckResult.Healthy(
                $"Shared state reachable at the {_store.BackendName} backend.", data);
        }
        catch (Exception ex)
        {
            data["canServeGovernanceTraffic"] = false;
            data["scalable"] = true;

            return HealthCheckResult.Unhealthy(
                "Shared state is unreachable. Audit appends and login throttling fail closed and " +
                "token revocation falls back to SQL Server.",
                ex,
                data);
        }
    }
}
