using System.Diagnostics;
using FluentAssertions;
using AccessDesk.Application.Common.Behaviors;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Observability;

namespace AccessDesk.UnitTests.Observability;

/// <summary>
/// A trace has to show the decision, not only the request that carried it. These tests listen
/// on the same source the exporter does, so what they assert is what a collector would receive.
/// </summary>
public class TracingBehaviorTests
{
    [Fact]
    public async Task A_handler_runs_inside_a_span_that_names_the_request_and_the_correlation_id()
    {
        var captured = new List<Activity>();
        using var listener = Listen(captured, AccessDeskActivitySources.Application);
        var behavior = new TracingBehavior<TestCommand, string>(new FakeCorrelation("corr-42"));

        var result = await behavior.Handle(
            new TestCommand(), () => Task.FromResult("done"), CancellationToken.None);

        result.Should().Be("done");
        captured.Should().ContainSingle();
        var span = captured[0];
        span.DisplayName.Should().Be("mediatr TestCommand");
        span.GetTagItem("mediatr.request").Should().Be("TestCommand");
        span.GetTagItem(AccessDeskActivitySources.CorrelationTagName).Should().Be("corr-42");
    }

    [Fact]
    public async Task A_failing_handler_marks_the_span_as_an_error()
    {
        var captured = new List<Activity>();
        using var listener = Listen(captured, AccessDeskActivitySources.Application);
        var behavior = new TracingBehavior<TestCommand, string>(new FakeCorrelation(null));

        var act = async () => await behavior.Handle(
            new TestCommand(), () => throw new InvalidOperationException("approval refused"),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        captured.Should().ContainSingle();
        captured[0].Status.Should().Be(ActivityStatusCode.Error);
        captured[0].Events.Should().ContainSingle(e => e.Name == "exception");
    }

    [Fact]
    public async Task With_nothing_listening_the_handler_still_runs()
    {
        // Tracing off is the default, so the behavior must be free when no collector exists.
        var behavior = new TracingBehavior<TestCommand, string>(new FakeCorrelation(null));

        var result = await behavior.Handle(
            new TestCommand(), () => Task.FromResult("done"), CancellationToken.None);

        result.Should().Be("done");
    }

    internal static ActivityListener Listen(List<Activity> captured, params string[] sourceNames)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => sourceNames.Contains(source.Name),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add
        };

        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    internal sealed record TestCommand;

    private sealed class FakeCorrelation(string? correlationId) : ICorrelationContext
    {
        public string CorrelationId => correlationId ?? "system";

        public string? CorrelationIdOrNull => correlationId;

        public IDisposable BeginScope(string id) => new NoopScope();

        private sealed class NoopScope : IDisposable
        {
            public void Dispose() { }
        }
    }
}
