using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Observability;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Services;
using AccessDesk.UnitTests.Application.Outbox;

namespace AccessDesk.UnitTests.Observability;

/// <summary>
/// The second half of a decision happens after the request has gone: the outbox processor
/// delivers it on another thread, minutes later, in a different scope. If it logged under its
/// own id, one correlation id would no longer reconstruct a whole decision.
/// </summary>
public class OutboxCorrelationTests
{
    private const string EventType = "RequestSubmitted";
    private static readonly DateTime Start = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    private readonly FakeOutboxStore _store = new();
    private readonly OutboxProcessingOptions _options = new()
    {
        BatchSize = 20,
        LeaseDuration = TimeSpan.FromSeconds(30)
    };

    [Fact]
    public async Task A_handler_runs_under_the_id_the_message_was_queued_with()
    {
        const string correlationId = "6f1c2a9b4d5e4c0f8a7b3d2e1f0a9b8c";
        var accessor = new CorrelationContextAccessor();
        string? seenByHandler = null;

        _store.Seed(OutboxMessage.Create(
            EventType, "{}", Start, Start, correlationId: correlationId));

        var handler = new RecordingOutboxHandler("test", EventType, _ =>
        {
            seenByHandler = accessor.CorrelationIdOrNull;
            return Task.CompletedTask;
        });

        var result = await Processor(accessor, handler).RunCycleAsync();

        result.Processed.Should().Be(1);
        seenByHandler.Should().Be(correlationId);
    }

    [Fact]
    public async Task The_processor_does_not_leave_its_own_scope_behind()
    {
        var accessor = new CorrelationContextAccessor();
        _store.Seed(OutboxMessage.Create(EventType, "{}", Start, Start, correlationId: "scope-check"));

        await Processor(accessor, new RecordingOutboxHandler("test", EventType)).RunCycleAsync();

        accessor.CorrelationIdOrNull.Should().BeNull();
    }

    [Fact]
    public async Task A_message_queued_before_the_id_existed_still_delivers()
    {
        var accessor = new CorrelationContextAccessor();
        string? seenByHandler = "not called";

        _store.Seed(OutboxMessage.Create(EventType, "{}", Start, Start));

        var handler = new RecordingOutboxHandler("test", EventType, _ =>
        {
            seenByHandler = accessor.CorrelationIdOrNull;
            return Task.CompletedTask;
        });

        var result = await Processor(accessor, handler).RunCycleAsync();

        result.Processed.Should().Be(1);
        seenByHandler.Should().BeNull();
    }

    [Fact]
    public async Task Delivery_is_a_child_of_the_trace_that_queued_the_message()
    {
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string parentSpanId = "00f067aa0ba902b7";

        _store.Seed(OutboxMessage.Create(
            EventType,
            "{}",
            Start,
            Start,
            correlationId: "corr-42",
            traceParent: $"00-{traceId}-{parentSpanId}-01"));

        var captured = new List<Activity>();
        using var listener = TracingBehaviorTests.Listen(captured, AccessDeskActivitySources.Outbox);

        await Processor(new CorrelationContextAccessor(), new RecordingOutboxHandler("test", EventType))
            .RunCycleAsync();

        captured.Should().ContainSingle();
        captured[0].TraceId.ToHexString().Should().Be(traceId, "the trace is the one the request started");
        captured[0].ParentSpanId.ToHexString().Should().Be(parentSpanId);
        captured[0].GetTagItem(AccessDeskActivitySources.CorrelationTagName).Should().Be("corr-42");
        captured[0].GetTagItem("outbox.event_type").Should().Be(EventType);
    }

    [Fact]
    public async Task A_message_queued_without_a_trace_still_gets_a_span()
    {
        _store.Seed(OutboxMessage.Create(EventType, "{}", Start, Start, correlationId: "corr-43"));

        var captured = new List<Activity>();
        using var listener = TracingBehaviorTests.Listen(captured, AccessDeskActivitySources.Outbox);

        await Processor(new CorrelationContextAccessor(), new RecordingOutboxHandler("test", EventType))
            .RunCycleAsync();

        captured.Should().ContainSingle();
        captured[0].TraceId.Should().NotBe(default(ActivityTraceId));
    }

    private OutboxProcessor Processor(ICorrelationContext correlation, params IOutboxHandler[] handlers)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(_store);
        services.AddSingleton(new OutboxHandlerDispatcher(handlers));
        var provider = services.BuildServiceProvider();

        return new OutboxProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new OutboxWorkerState(),
            new RecordingMetrics(),
            _options,
            NullLogger<OutboxProcessor>.Instance,
            "processor-a",
            () => Start,
            correlation);
    }
}
