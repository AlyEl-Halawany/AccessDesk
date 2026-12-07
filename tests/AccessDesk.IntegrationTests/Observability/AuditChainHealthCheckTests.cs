using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.HealthChecks;
using AccessDesk.Infrastructure.Observability;
using AccessDesk.IntegrationTests.MultiInstance;

namespace AccessDesk.IntegrationTests.Observability;

/// <summary>
/// Readiness has to answer "can this instance append to the audit chain", which is a different
/// question from "is the shared store reachable". The two ways an append is blocked are the
/// store being gone and another writer holding the lease, and both are availability failures
/// for governance writes.
/// </summary>
public class AuditChainHealthCheckTests
{
    private static readonly ObservabilityOptions Probe = new() { AuditChainProbeTimeoutSeconds = 1 };

    [Fact]
    public async Task ReportsUnhealthy_WhenTheStoreIsUnreachable()
    {
        var store = new UnavailableDistributedStateStore();
        var check = new AuditChainHealthCheck(
            new ThrowingGate(), store, new AuditChainState(), Options.Create(Probe));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("cannot be sequenced");
        result.Data["canAppend"].Should().Be(false);
    }

    [Fact]
    public async Task ReportsUnhealthy_WhenTheLeaseIsHeldByAWriterThatNeverReleasesIt()
    {
        // The hung-writer failure mode: reads work, every governance write waits and fails.
        var check = new AuditChainHealthCheck(
            new ThrowingGate(),
            new InMemoryDistributedStateStore(),
            new AuditChainState(),
            Options.Create(Probe));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("could not be acquired");
        result.Data["canAppend"].Should().Be(false);
    }

    [Fact]
    public async Task ReportsHealthy_WhenTheLeaseCanBeTaken()
    {
        var store = new InMemoryDistributedStateStore();
        var check = new AuditChainHealthCheck(
            new DistributedAuditChainGate(store, new DistributedStateOptions(), NullLogger<DistributedAuditChainGate>.Instance),
            store,
            new AuditChainState(),
            Options.Create(Probe));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Data["canAppend"].Should().Be(true);
    }

    [Fact]
    public async Task ReportsDegraded_WhenTheLastVerificationFoundTheChainBroken()
    {
        // A broken chain is not an availability failure: appends work, and pulling the instance
        // out of rotation would not repair a hash. It is reported, and the metric alerts.
        var store = new InMemoryDistributedStateStore();
        var state = new AuditChainState();
        state.RecordVerification(isValid: false, brokenAtSequenceNumber: 4812, reason: "RecordHash mismatch");

        var check = new AuditChainHealthCheck(
            new DistributedAuditChainGate(store, new DistributedStateOptions(), NullLogger<DistributedAuditChainGate>.Instance),
            store,
            state,
            Options.Create(Probe));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("4812");
        result.Data["brokenAtSequenceNumber"].Should().Be("4812");
        result.Data["canAppend"].Should().Be(true);
    }

    [Fact]
    public async Task The_probe_does_not_keep_the_lease()
    {
        var store = new InMemoryDistributedStateStore();
        var check = new AuditChainHealthCheck(
            new DistributedAuditChainGate(store, new DistributedStateOptions(), NullLogger<DistributedAuditChainGate>.Instance),
            store,
            new AuditChainState(),
            Options.Create(Probe));

        await check.CheckHealthAsync(new HealthCheckContext());

        // A readiness probe that leaked the lease would block every governance write in the
        // deployment, which is worse than the failure it was checking for.
        (await store.GetStringAsync(DistributedAuditChainGate.LockKey)).Should().BeNull();
    }

    private sealed class ThrowingGate : IAuditChainGate
    {
        public Task<IAsyncDisposable> AcquireAsync(TimeSpan timeout, CancellationToken ct = default)
            => throw new DistributedStateUnavailableException(
                $"Could not acquire the audit chain lock within {timeout.TotalSeconds:0.#}s (test double).");
    }
}
