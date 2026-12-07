using System.Collections.Concurrent;
using System.Reflection;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;

namespace AccessDesk.UnitTests.Application.Outbox;

/// <summary>
/// In-memory outbox store that models the relational behaviour the processor depends on:
/// claiming is atomic per row, a live lease hides a row from every other processor, and
/// transitions apply to the stored row. It is not the database proof: the conditional UPDATE
/// this fake imitates with a lock is exercised against real SQL in OutboxTransactionTests.
/// </summary>
internal sealed class FakeOutboxStore : IOutboxStore
{
    private readonly object _gate = new();
    private readonly List<OutboxMessage> _messages = [];
    private long _nextId = 1;

    public void Seed(params OutboxMessage[] messages)
    {
        lock (_gate)
        {
            foreach (var message in messages)
            {
                // The database generates this key; the fake does the same thing explicitly.
                typeof(OutboxMessage)
                    .GetProperty(nameof(OutboxMessage.Id), BindingFlags.Public | BindingFlags.Instance)!
                    .SetValue(message, _nextId++);
                _messages.Add(message);
            }
        }
    }

    public IReadOnlyList<OutboxMessage> Snapshot()
    {
        lock (_gate)
        {
            return _messages.ToList();
        }
    }

    public Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
        string processorId, int batchSize, DateTime now, TimeSpan lease, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var claimed = _messages
                .Where(m => m.CanBeClaimed(now))
                .OrderBy(m => m.NextAttemptAt)
                .ThenBy(m => m.Id)
                .Take(batchSize)
                .Where(m => m.TryClaim(processorId, now, lease))
                .ToList();

            return Task.FromResult<IReadOnlyList<OutboxMessage>>(claimed);
        }
    }

    public Task MarkProcessedAsync(OutboxMessage message, DateTime now, CancellationToken ct = default)
    {
        lock (_gate)
        {
            message.MarkProcessed(now);
        }

        return Task.CompletedTask;
    }

    public Task MarkFailedAsync(
        OutboxMessage message, string error, DateTime now, OutboxRetryPolicy policy, CancellationToken ct = default)
    {
        lock (_gate)
        {
            message.MarkAttemptFailed(error, now, policy);
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(OutboxMessage message, CancellationToken ct = default)
    {
        lock (_gate)
        {
            message.ReleaseLease();
        }

        return Task.CompletedTask;
    }

    public Task<OutboxMessage?> FindAsync(long messageId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_messages.FirstOrDefault(m => m.Id == messageId));
        }
    }

    public Task<IReadOnlyList<OutboxMessage>> GetDeadLetteredAsync(int limit, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IReadOnlyList<OutboxMessage> dead = _messages
                .Where(m => m.IsDeadLettered)
                .OrderByDescending(m => m.DeadLetteredAt)
                .Take(limit)
                .ToList();
            return Task.FromResult(dead);
        }
    }

    public Task<bool> ReplayDeadLetterAsync(long messageId, DateTime now, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var message = _messages.FirstOrDefault(m => m.Id == messageId);
            return Task.FromResult(message?.Replay(now) ?? false);
        }
    }

    public Task<OutboxStatistics> GetStatisticsAsync(DateTime now, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var pending = _messages.Where(m => m.IsPending).ToList();
            return Task.FromResult(new OutboxStatistics(
                PendingCount: pending.Count,
                DueCount: pending.Count(m => m.CanBeClaimed(now)),
                DeadLetteredCount: _messages.Count(m => m.IsDeadLettered),
                ProcessedCount: _messages.Count(m => m.IsProcessed),
                OldestPendingAt: pending.Count == 0 ? null : pending.Min(m => m.CreatedAt)));
        }
    }
}

/// <summary>Counts deliveries per message id so a double delivery is visible.</summary>
internal sealed class RecordingOutboxHandler : IOutboxHandler
{
    private readonly ConcurrentDictionary<long, int> _deliveries = new();
    private readonly Func<OutboxMessage, Task> _behavior;

    public RecordingOutboxHandler(string name, string eventType, Func<OutboxMessage, Task>? behavior = null)
    {
        Name = name;
        EventTypes = [eventType];
        _behavior = behavior ?? (_ => Task.CompletedTask);
    }

    public string Name { get; }

    public IReadOnlyCollection<string> EventTypes { get; }

    public int DeliveryCount => _deliveries.Values.Sum();

    public int DeliveriesFor(long messageId) => _deliveries.TryGetValue(messageId, out var count) ? count : 0;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct = default)
    {
        _deliveries.AddOrUpdate(message.Id, 1, (_, existing) => existing + 1);
        await _behavior(message);
    }
}

/// <summary>
/// Models the unique index on (message, handler): recording the same receipt twice fails,
/// exactly as a second insert would in the database.
/// </summary>
internal sealed class FakeDeliveryReceiptStore : IDeliveryReceiptStore
{
    private readonly HashSet<(long MessageId, string Handler)> _receipts = [];

    public Task<bool> HasReceiptAsync(long outboxMessageId, string handlerName, CancellationToken ct = default) =>
        Task.FromResult(_receipts.Contains((outboxMessageId, handlerName)));

    public void Record(long outboxMessageId, string handlerName)
    {
        if (!_receipts.Add((outboxMessageId, handlerName)))
            throw new InvalidOperationException(
                $"A delivery receipt already exists for message {outboxMessageId} and handler '{handlerName}'.");
    }
}

/// <summary>Captures the metric calls the outbox makes.</summary>
internal sealed class RecordingMetrics : IAccessDeskMetrics
{
    public int Submitted { get; private set; }
    public int Processed { get; private set; }
    public int Failed { get; private set; }
    public int DeadLettered { get; private set; }
    public TimeSpan LastLag { get; private set; }

    public void RecordRequestSubmitted(string level, bool hasSodConflict) => Submitted++;
    public void RecordRequestApproved(bool isFinalOwnerApproval) { }
    public void RecordRequestRejected(bool isManagerStage) { }
    public void RecordSodConflict(bool isBlocking) { }
    public void RecordAccessExpired(int count = 1) { }
    public void RecordExpiryWorkerFailure() { }

    public void RecordOutboxProcessed(int count = 1) => Processed += count;
    public void RecordOutboxFailed(int count = 1) => Failed += count;
    public void RecordOutboxDeadLettered(int count = 1) => DeadLettered += count;
    public void RecordOutboxLag(TimeSpan lag) => LastLag = lag;

    public void RecordHttpRequest(string method, string routeTemplate, int statusCode, double elapsedSeconds) { }
    public void RecordAuthFailure(string reason) { }
    public void RecordRateLimitRejection(string policy, string reason) { }
    public void RecordRateLimitStoreOutage(string policy, bool failedClosed) { }
    public void RecordAuditChainVerification(bool isValid) { }
    public void SetActiveSessions(long count) { }
}
