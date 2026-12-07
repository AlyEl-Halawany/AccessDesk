using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.HealthChecks;

namespace AccessDesk.UnitTests.Application.Outbox;

/// <summary>
/// The readiness signal for the outbox has to separate three different situations, because the
/// response to each is different: late (keep serving), stopped (stop advertising readiness), and
/// poisoned (keep serving, tell a human).
/// </summary>
public class OutboxHealthCheckTests
{
    private readonly OutboxWorkerState _state = new();
    private readonly OutboxProcessingOptions _options = new()
    {
        LagThreshold = TimeSpan.FromMinutes(5),
        LagCriticalThreshold = TimeSpan.FromMinutes(30),
        ProcessorStaleAfter = TimeSpan.FromMinutes(2)
    };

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
    public async Task ReportsDegraded_WhenDeliveryIsLateButStillMoving()
    {
        _state.RecordCycle(new OutboxStatistics(
            PendingCount: 4,
            DueCount: 4,
            DeadLetteredCount: 0,
            ProcessedCount: 10,
            OldestPendingAt: DateTime.UtcNow.AddMinutes(-10)));

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded,
            "a late side effect is not a reason to take the instance out of rotation");
        result.Description.Should().Contain("lagging");
        ((long)result.Data["lagSeconds"]).Should().BeGreaterThan(300);
    }

    [Fact]
    public async Task ReportsUnhealthy_WhenDeliveryHasStoppedRatherThanSlowed()
    {
        _state.RecordCycle(new OutboxStatistics(
            PendingCount: 40,
            DueCount: 40,
            DeadLetteredCount: 0,
            ProcessedCount: 10,
            OldestPendingAt: DateTime.UtcNow.AddMinutes(-45)));

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("stopped making progress");
    }

    [Fact]
    public async Task ReportsDegraded_WhenTheProcessorHasNeverCompletedACycleAndRecordedAnError()
    {
        _state.RecordFailure("database is unreachable");

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("database is unreachable");
    }

    [Fact]
    public async Task ReportsUnhealthy_WhenTheProcessorRanAndThenStopped()
    {
        // The state only moves when a cycle completes, so before this check existed a dead
        // processor left the last good snapshot in place and readiness stayed green.
        _state.ExpectProcessor();
        _state.MarkStarted();
        _state.RecordCycle(new OutboxStatistics(0, 0, 0, 5, null));

        _options.ProcessorStaleAfter = TimeSpan.Zero;

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("has stopped");
    }

    [Fact]
    public async Task ReportsUnhealthy_WhenTheProcessorWasExpectedAndNeverStarted()
    {
        _state.ExpectProcessor();
        _options.ProcessorStaleAfter = TimeSpan.Zero;

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Contain("has not completed a cycle");
    }

    [Fact]
    public async Task DoesNotReportAStoppedProcessor_WhenNoProcessorWasEverRegistered()
    {
        // The test host and any deployment that moved delivery elsewhere have no processor, and
        // readiness must not fail for a component that was never meant to run here.
        _options.ProcessorStaleAfter = TimeSpan.Zero;

        var result = await CreateCheck().CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Healthy);
        result.Data["processorExpected"].Should().Be(false);
    }
}
