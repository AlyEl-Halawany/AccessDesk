using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.HealthChecks;
using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// Readiness has to answer "can this instance still serve governance traffic correctly", not
/// "is the process running". Liveness keeps answering the second question.
/// </summary>
public class DistributedStateHealthCheckTests
{
    private static Task<HealthCheckResult> CheckAsync(IDistributedStateStore store)
        => new DistributedStateHealthCheck(store).CheckHealthAsync(new HealthCheckContext());

    [Fact]
    public async Task A_process_local_store_is_degraded_and_says_it_cannot_be_scaled_out()
    {
        var result = await CheckAsync(new InMemoryDistributedStateStore());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Data["sharedAcrossProcesses"].Should().Be(false);
        result.Data["scalable"].Should().Be(false);
        result.Data["canServeGovernanceTraffic"].Should().Be(true);
    }

    [Fact]
    public async Task An_unreachable_store_is_unhealthy_and_says_governance_traffic_will_fail_closed()
    {
        var result = await CheckAsync(new UnavailableDistributedStateStore());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Data["canServeGovernanceTraffic"].Should().Be(false);
        result.Description.Should().Contain("fail closed");
    }

    [Fact]
    public async Task A_shared_store_is_healthy()
    {
        var store = new SharedStoreProbe();

        var result = await CheckAsync(store);

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Data["sharedAcrossProcesses"].Should().Be(true);
        result.Data["canServeGovernanceTraffic"].Should().Be(true);
    }

    /// <summary>A store that reports itself shared and answers a ping.</summary>
    private sealed class SharedStoreProbe : IDistributedStateStore
    {
        private readonly InMemoryDistributedStateStore _inner = new();

        public string BackendName => "redis";
        public bool IsSharedAcrossProcesses => true;
        public Task<string?> GetStringAsync(string key, CancellationToken ct = default) => _inner.GetStringAsync(key, ct);
        public Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
            => _inner.GetStringsAsync(keys, ct);
        public Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default)
            => _inner.SetStringAsync(key, value, timeToLive, ct);
        public Task<bool> SetStringIfAbsentAsync(string key, string value, TimeSpan timeToLive, CancellationToken ct = default)
            => _inner.SetStringIfAbsentAsync(key, value, timeToLive, ct);
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => _inner.DeleteAsync(key, ct);
        public Task<bool> DeleteIfValueMatchesAsync(string key, string expectedValue, CancellationToken ct = default)
            => _inner.DeleteIfValueMatchesAsync(key, expectedValue, ct);
        public Task<bool> ExtendIfValueMatchesAsync(string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default)
            => _inner.ExtendIfValueMatchesAsync(key, expectedValue, timeToLive, ct);
        public Task<FixedWindowPermit> IncrementFixedWindowAsync(string key, int permitLimit, TimeSpan window, CancellationToken ct = default)
            => _inner.IncrementFixedWindowAsync(key, permitLimit, window, ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => _inner.PingAsync(ct);
    }
}
