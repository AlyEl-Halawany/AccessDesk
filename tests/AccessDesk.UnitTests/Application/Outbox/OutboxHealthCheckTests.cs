using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.HealthChecks;

namespace AccessDesk.UnitTests.Application.Outbox;

public class OutboxHealthCheckTests
{
    private readonly OutboxWorkerState _state = new();
    private readonly OutboxProcessingOptions _options = new() { LagThreshold = TimeSpan.FromMinutes(5) };

    private OutboxHealthCheck CreateCheck() => new(_state, Options.Create(_options));

    [Fact]
    public async Task ReportsHealthy_WhenTheQueueIsDraining()
    {
        _state.RecordCycle(new OutboxStatistics(0, 0, 0, 12, null));

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Data["processed"].Should().Be(12);
    }

    [Fact]
    public async Task ReportsDegraded_WhenDeadLettersExist()
    {
        _state.RecordCycle(new OutboxStatistics(0, 0, 2, 12, null));

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("dead-lettered");
        result.Data["deadLettered"].Should().Be(2);
    }

    [Fact]
    public async Task ReportsDegraded_WhenTheOldestMessageIsOlderThanTheLagThreshold()
    {
        _state.RecordCycle(new OutboxStatistics(
            PendingCount: 4,
            DueCount: 4,
            DeadLetteredCount: 0,
            ProcessedCount: 10,
            OldestPendingAt: DateTime.UtcNow.AddMinutes(-45)));

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("lagging");
        ((long)result.Data["lagSeconds"]).Should().BeGreaterThan(600);
    }

    [Fact]
    public async Task ReportsDegraded_WhenTheProcessorHasNeverCompletedACycleAndRecordedAnError()
    {
        _state.RecordFailure("database is unreachable");

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("database is unreachable");
    }
}
