using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.BackgroundServices;

namespace AccessDesk.UnitTests.Application.Outbox;

public class OutboxProcessorTests
{
    private const string EventType = "RequestSubmitted";
    private static readonly DateTime Start = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    private readonly FakeOutboxStore _store = new();
    private readonly RecordingMetrics _metrics = new();
    private readonly OutboxProcessingOptions _options = new()
    {
        BatchSize = 20,
        LeaseDuration = TimeSpan.FromSeconds(30),
        RetryPolicy = new OutboxRetryPolicy(maxAttempts: 3, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30))
    };

    private DateTime _now = Start;

    private static OutboxMessage NewMessage() =>
        OutboxMessage.Create(EventType, "{\"requestId\":1}", Start, Start);

    private OutboxProcessor CreateProcessor(string id, params IOutboxHandler[] handlers)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(_store);
        services.AddSingleton(new OutboxHandlerDispatcher(handlers));
        var provider = services.BuildServiceProvider();

        return new OutboxProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new OutboxWorkerState(),
            _metrics,
            _options,
            NullLogger<OutboxProcessor>.Instance,
            id,
            () => _now);
    }

    [Fact]
    public async Task RunCycle_ProcessesADueMessageAndMarksItProcessed()
    {
        var message = NewMessage();
        _store.Seed(message);
        var handler = new RecordingOutboxHandler("test", EventType);

        var result = await CreateProcessor("processor-a", handler).RunCycleAsync();

        result.Should().Be(new OutboxCycleResult(Claimed: 1, Processed: 1, Failed: 0, DeadLettered: 0));
        message.IsProcessed.Should().BeTrue();
        message.ProcessedAt.Should().Be(Start);
        handler.DeliveryCount.Should().Be(1);
        _metrics.Processed.Should().Be(1);
    }

    [Fact]
    public async Task RunCycle_LeavesAMessageAloneUntilItsBackoffElapses()
    {
        var message = NewMessage();
        message.TryClaim("processor-a", Start, TimeSpan.FromSeconds(30));
        message.MarkAttemptFailed("smtp timed out", Start, _options.RetryPolicy);
        _store.Seed(message);
        var handler = new RecordingOutboxHandler("test", EventType);
        var processor = CreateProcessor("processor-a", handler);

        // Still inside the 2 second backoff window.
        _now = Start.AddSeconds(1);
        var early = await processor.RunCycleAsync();
        early.Claimed.Should().Be(0);
        handler.DeliveryCount.Should().Be(0);

        _now = Start.AddSeconds(2);
        var due = await processor.RunCycleAsync();
        due.Processed.Should().Be(1);
        handler.DeliveryCount.Should().Be(1);
    }

    [Fact]
    public async Task RunCycle_ReschedulesAFailedMessageWithExponentialBackoff()
    {
        var message = NewMessage();
        _store.Seed(message);
        var handler = new RecordingOutboxHandler("test", EventType, _ => throw new InvalidOperationException("smtp down"));

        var result = await CreateProcessor("processor-a", handler).RunCycleAsync();

        result.Failed.Should().Be(1);
        result.DeadLettered.Should().Be(0);
        message.IsPending.Should().BeTrue();
        message.AttemptCount.Should().Be(1);
        message.LastError.Should().Be("smtp down");
        message.NextAttemptAt.Should().Be(Start.Add(_options.RetryPolicy.DelayFor(1)));
        _metrics.Failed.Should().Be(1);
        _metrics.DeadLettered.Should().Be(0);
    }

    [Fact]
    public async Task RunCycle_DeadLettersAPoisonMessageAndStopsRetryingIt()
    {
        var message = NewMessage();
        _store.Seed(message);
        var handler = new RecordingOutboxHandler("test", EventType, _ => throw new InvalidOperationException("always broken"));
        var processor = CreateProcessor("processor-a", handler);

        // Three configured attempts, each driven by moving the clock past the backoff.
        for (var attempt = 1; attempt <= _options.RetryPolicy.MaxAttempts; attempt++)
        {
            await processor.RunCycleAsync();
            _now = _now.Add(_options.RetryPolicy.MaxDelay).Add(TimeSpan.FromSeconds(1));
        }

        message.IsDeadLettered.Should().BeTrue();
        message.AttemptCount.Should().Be(_options.RetryPolicy.MaxAttempts);
        message.DeadLetteredAt.Should().NotBeNull();
        handler.DeliveryCount.Should().Be(_options.RetryPolicy.MaxAttempts);
        _metrics.DeadLettered.Should().Be(1);

        // Dead letters are terminal: a day later it is still not retried.
        _now = _now.AddDays(1);
        var later = await processor.RunCycleAsync();
        later.Claimed.Should().Be(0);
        handler.DeliveryCount.Should().Be(_options.RetryPolicy.MaxAttempts);

        var statistics = await _store.GetStatisticsAsync(_now);
        statistics.DeadLetteredCount.Should().Be(1);
        statistics.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task TwoProcessorsRunningAtOnce_DeliverEachMessageExactlyOnce()
    {
        const int messageCount = 40;
        for (var i = 0; i < messageCount; i++)
            _store.Seed(NewMessage());

        var handler = new RecordingOutboxHandler("test", EventType, async _ => await Task.Delay(1));
        var first = CreateProcessor("processor-a", handler);
        var second = CreateProcessor("processor-b", handler);

        var results = await Task.WhenAll(first.RunCycleAsync(), second.RunCycleAsync());

        handler.DeliveryCount.Should().Be(messageCount);
        _store.Snapshot().Should().OnlyContain(m => m.IsProcessed);
        foreach (var message in _store.Snapshot())
            handler.DeliveriesFor(message.Id).Should().Be(1);

        results.Sum(r => r.Processed).Should().Be(messageCount);
    }

    [Fact]
    public async Task RunCycle_DoesNotTakeAMessageAnotherProcessorStillLeases()
    {
        var message = NewMessage();
        _store.Seed(message);
        await _store.ClaimBatchAsync("processor-other", 10, Start, TimeSpan.FromSeconds(30));
        var handler = new RecordingOutboxHandler("test", EventType);

        var result = await CreateProcessor("processor-a", handler).RunCycleAsync();

        result.Claimed.Should().Be(0);
        handler.DeliveryCount.Should().Be(0);
    }

    [Fact]
    public async Task RunCycle_ReclaimsAMessageWhoseLeaseExpired()
    {
        var message = NewMessage();
        _store.Seed(message);
        await _store.ClaimBatchAsync("processor-that-died", 10, Start, TimeSpan.FromSeconds(30));
        var handler = new RecordingOutboxHandler("test", EventType);

        _now = Start.AddSeconds(31);
        var result = await CreateProcessor("processor-a", handler).RunCycleAsync();

        result.Processed.Should().Be(1);
        handler.DeliveryCount.Should().Be(1);
    }

    [Fact]
    public async Task RunCycle_FailsAMessageWithNoRegisteredHandlerInsteadOfDroppingIt()
    {
        _store.Seed(NewMessage());
        var unrelated = new RecordingOutboxHandler("other", "AccessExpiredEvent");

        var result = await CreateProcessor("processor-a", unrelated).RunCycleAsync();

        result.Failed.Should().Be(1);
        _store.Snapshot().Single().LastError.Should().Contain("No outbox handler is registered");
        _store.Snapshot().Single().IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task RunCycle_ReportsLagForUndeliveredMessages()
    {
        _store.Seed(NewMessage());
        var processor = CreateProcessor("processor-a", new RecordingOutboxHandler("test", EventType, _ => throw new InvalidOperationException("down")));

        _now = Start.AddMinutes(10);
        await processor.RunCycleAsync();

        _metrics.LastLag.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(10));
    }
}
