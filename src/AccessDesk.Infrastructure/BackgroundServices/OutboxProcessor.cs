using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Observability;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.BackgroundServices;

/// <summary>What the last cycle saw, for readiness and for operators.</summary>
public sealed class OutboxWorkerState
{
    private readonly object _gate = new();

    /// <summary>When this process started, so "never ran" can be told from "has not run yet".</summary>
    public DateTime CreatedAt { get; } = DateTime.UtcNow;

    /// <summary>
    /// True when a processor is registered in this process. A readiness probe must not report
    /// a stopped processor in a host that never had one: the test host and any deployment that
    /// moved delivery elsewhere would fail readiness for a reason that is not a failure.
    /// </summary>
    public bool ProcessorExpected { get; private set; }

    public DateTime? LastRunStartedAt { get; private set; }
    public DateTime? LastSuccessAt { get; private set; }
    public string? LastError { get; private set; }
    public OutboxStatistics Statistics { get; private set; } = OutboxStatistics.Empty;

    /// <summary>Called by the host that registers the processor.</summary>
    public void ExpectProcessor() => ProcessorExpected = true;

    public void MarkStarted()
    {
        lock (_gate)
        {
            LastRunStartedAt = DateTime.UtcNow;
        }
    }

    public void RecordCycle(OutboxStatistics statistics)
    {
        lock (_gate)
        {
            Statistics = statistics;
            LastSuccessAt = DateTime.UtcNow;
            LastError = null;
        }
    }

    public void RecordFailure(string error)
    {
        lock (_gate)
        {
            LastError = error;
        }
    }
}

public sealed record OutboxCycleResult(int Claimed, int Processed, int Failed, int DeadLettered);

/// <summary>
/// Delivers outbox messages. Each cycle claims a bounded batch, then processes every claimed
/// message in its own scope so one failing handler cannot poison the rest of the batch.
/// A message that throws is rescheduled with exponential backoff and, once its attempt budget
/// is spent, dead-lettered: it stops being retried and stays visible for inspection.
/// </summary>
public class OutboxProcessor : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxWorkerState _state;
    private readonly IAccessDeskMetrics _metrics;
    private readonly OutboxProcessingOptions _options;
    private readonly ILogger<OutboxProcessor> _logger;
    private readonly Func<DateTime> _clock;
    private readonly string _processorId;
    private readonly ICorrelationContext? _correlation;

    public OutboxProcessor(
        IServiceScopeFactory scopeFactory,
        OutboxWorkerState state,
        IAccessDeskMetrics metrics,
        IOptions<OutboxProcessingOptions> options,
        ILogger<OutboxProcessor> logger,
        ICorrelationContext? correlation = null)
        : this(scopeFactory, state, metrics, options.Value, logger, CreateProcessorId(), () => DateTime.UtcNow, correlation)
    {
    }

    public OutboxProcessor(
        IServiceScopeFactory scopeFactory,
        OutboxWorkerState state,
        IAccessDeskMetrics metrics,
        OutboxProcessingOptions options,
        ILogger<OutboxProcessor> logger,
        string processorId,
        Func<DateTime>? clock = null,
        ICorrelationContext? correlation = null)
    {
        _scopeFactory = scopeFactory;
        _state = state;
        _metrics = metrics;
        _options = options;
        _logger = logger;
        _processorId = processorId;
        _clock = clock ?? (() => DateTime.UtcNow);
        _correlation = correlation;
    }

    public string ProcessorId => _processorId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OutboxProcessor {ProcessorId} started", _processorId);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _state.RecordFailure(ex.Message);
                _logger.LogError(ex, "Outbox cycle failed");
            }

            try
            {
                await Task.Delay(_options.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Claims and processes one batch. Public so tests and operators can drive it directly.</summary>
    public async Task<OutboxCycleResult> RunCycleAsync(CancellationToken ct = default)
    {
        _state.MarkStarted();

        using var cycleScope = _scopeFactory.CreateScope();
        var store = cycleScope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var batch = await store.ClaimBatchAsync(_processorId, _options.BatchSize, _clock(), _options.LeaseDuration, ct);

        int processed = 0, failed = 0, deadLettered = 0;
        foreach (var message in batch)
        {
            ct.ThrowIfCancellationRequested();

            var outcome = await ProcessMessageAsync(message, ct);
            switch (outcome)
            {
                case OutboxOutcome.Processed:
                    processed++;
                    break;
                case OutboxOutcome.DeadLettered:
                    deadLettered++;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        var statistics = await store.GetStatisticsAsync(_clock(), ct);
        _state.RecordCycle(statistics);
        _metrics.RecordOutboxLag(statistics.Lag(_clock()));

        return new OutboxCycleResult(batch.Count, processed, failed, deadLettered);
    }

    private async Task<OutboxOutcome> ProcessMessageAsync(OutboxMessage message, CancellationToken ct)
    {
        // Deliver under the id of the request that queued the message, so a handler's records
        // and this processor's records are one trail rather than two. Without it the processor
        // would log "system" and the decision would lose its second half.
        using var correlation = _correlation is null || string.IsNullOrEmpty(message.CorrelationId)
            ? null
            : _correlation.BeginScope(message.CorrelationId);

        // The delivery is a child of the request that queued it, so one trace spans the decision
        // and its side effect even though they happened minutes and threads apart.
        using var activity = StartDeliveryActivity(message);

        // A fresh scope per message: a handler that leaves its context in a bad state cannot
        // affect the next message in the batch.
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxHandlerDispatcher>();

        var handlers = dispatcher.HandlersFor(message.EventType);
        var willDeadLetter = message.AttemptCount + 1 >= _options.RetryPolicy.MaxAttempts;

        try
        {
            if (handlers.Count == 0)
                throw new InvalidOperationException(
                    $"No outbox handler is registered for event type '{message.EventType}'.");

            foreach (var handler in handlers)
                await handler.HandleAsync(message, ct);

            await store.MarkProcessedAsync(message, _clock(), ct);
            _metrics.RecordOutboxProcessed();

            _logger.LogInformation(
                "Outbox message {MessageId} ({EventType}) processed by {HandlerCount} handler(s)",
                message.Id, message.EventType, handlers.Count);

            return OutboxOutcome.Processed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down mid-batch: hand the lease back so the next run picks the message
            // up immediately instead of waiting for the lease to lapse.
            await TryReleaseAsync(store, message);
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            await store.MarkFailedAsync(message, ex.Message, _clock(), _options.RetryPolicy, ct);
            _metrics.RecordOutboxFailed();

            if (willDeadLetter)
            {
                _metrics.RecordOutboxDeadLettered();
                _logger.LogError(ex,
                    "Outbox message {MessageId} ({EventType}) dead-lettered after {Attempts} attempt(s)",
                    message.Id, message.EventType, message.AttemptCount + 1);
                return OutboxOutcome.DeadLettered;
            }

            _logger.LogWarning(ex,
                "Outbox message {MessageId} ({EventType}) failed on attempt {Attempt}/{MaxAttempts}; retrying",
                message.Id, message.EventType, message.AttemptCount + 1, _options.RetryPolicy.MaxAttempts);
            return OutboxOutcome.Failed;
        }
    }

    /// <summary>
    /// A consumer span per message. It is parented to the trace recorded on the row when the
    /// message was queued, so the collector shows one trace for the whole decision rather than
    /// a request trace that ends at the commit.
    /// </summary>
    private static Activity? StartDeliveryActivity(OutboxMessage message)
    {
        var name = "outbox " + message.EventType;

        var activity = !string.IsNullOrWhiteSpace(message.TraceParent)
                       && ActivityContext.TryParse(message.TraceParent, null, out var parent)
            ? AccessDeskActivitySources.OutboxSource.StartActivity(name, ActivityKind.Consumer, parent)
            : AccessDeskActivitySources.OutboxSource.StartActivity(name, ActivityKind.Consumer);

        if (activity is null)
            return null;

        activity.SetTag("outbox.message_id", message.Id);
        activity.SetTag("outbox.event_type", message.EventType);
        activity.SetTag("outbox.attempt", message.AttemptCount + 1);

        if (message.CorrelationId is { Length: > 0 } correlationId)
            activity.SetTag(AccessDeskActivitySources.CorrelationTagName, correlationId);

        return activity;
    }

    private async Task TryReleaseAsync(IOutboxStore store, OutboxMessage message)
    {
        try
        {
            await store.ReleaseAsync(message, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the lease on outbox message {MessageId}", message.Id);
        }
    }

    private static string CreateProcessorId() =>
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    private enum OutboxOutcome
    {
        Processed,
        Failed,
        DeadLettered
    }
}
