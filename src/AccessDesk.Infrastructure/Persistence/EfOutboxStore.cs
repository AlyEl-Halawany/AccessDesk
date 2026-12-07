using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Relational implementation of the outbox store.
/// <para>
/// Claiming is a conditional UPDATE per candidate row: it only succeeds while the row is
/// still pending, still due, and not leased by a live processor. Two processors that read the
/// same candidate list therefore cannot both claim a row; the loser's UPDATE matches no rows
/// and it simply moves on. The lease bounds the damage if a processor dies mid-batch.
/// </para>
/// Written against <see cref="DbContext"/> so the same code runs against a real relational
/// engine in tests.
/// </summary>
public sealed class EfOutboxStore : IOutboxStore
{
    private readonly DbContext _db;

    public EfOutboxStore(DbContext db) => _db = db;

    private DbSet<OutboxMessage> Messages => _db.Set<OutboxMessage>();

    public async Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
        string processorId,
        int batchSize,
        DateTime now,
        TimeSpan lease,
        CancellationToken ct = default)
    {
        if (batchSize <= 0)
            return [];

        var candidates = await Messages
            .AsNoTracking()
            .Where(m => m.Status == OutboxMessageStatus.Pending
                        && m.NextAttemptAt <= now
                        && (m.LockedUntil == null || m.LockedUntil <= now))
            .OrderBy(m => m.NextAttemptAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .Select(m => m.Id)
            .ToListAsync(ct);

        var claimed = new List<OutboxMessage>(candidates.Count);
        var lockedUntil = now.Add(lease);

        foreach (var id in candidates)
        {
            var rows = await Messages
                .Where(m => m.Id == id
                            && m.Status == OutboxMessageStatus.Pending
                            && m.NextAttemptAt <= now
                            && (m.LockedUntil == null || m.LockedUntil <= now))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(m => m.LockedBy, processorId)
                    .SetProperty(m => m.LockedUntil, lockedUntil), ct);

            // Zero rows means another processor claimed it between our read and this update.
            if (rows != 1)
                continue;

            var message = await Messages.AsNoTracking().FirstAsync(m => m.Id == id, ct);
            claimed.Add(message);
        }

        return claimed;
    }

    public async Task MarkProcessedAsync(OutboxMessage message, DateTime now, CancellationToken ct = default)
    {
        var tracked = await LoadTrackedAsync(message.Id, ct);
        tracked.MarkProcessed(now);
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkFailedAsync(
        OutboxMessage message,
        string error,
        DateTime now,
        OutboxRetryPolicy policy,
        CancellationToken ct = default)
    {
        var tracked = await LoadTrackedAsync(message.Id, ct);
        tracked.MarkAttemptFailed(error, now, policy);
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(OutboxMessage message, CancellationToken ct = default)
    {
        var tracked = await LoadTrackedAsync(message.Id, ct);
        tracked.ReleaseLease();
        await _db.SaveChangesAsync(ct);
    }

    public Task<OutboxMessage?> FindAsync(long messageId, CancellationToken ct = default) =>
        Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, ct);

    public async Task<IReadOnlyList<OutboxMessage>> GetDeadLetteredAsync(
        int limit, CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        return await Messages
            .AsNoTracking()
            .Where(m => m.Status == OutboxMessageStatus.DeadLettered)
            .OrderByDescending(m => m.DeadLetteredAt)
            .ThenByDescending(m => m.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<bool> ReplayDeadLetterAsync(long messageId, DateTime now, CancellationToken ct = default)
    {
        // The row's status is a concurrency token, so this update only lands while the row is
        // still dead-lettered. Two operators replaying the same message at once therefore
        // produce one replay: the loser's UPDATE matches no rows and EF reports the conflict,
        // which the caller turns into a refusal instead of a second reset.
        var tracked = await Messages.FirstOrDefaultAsync(m => m.Id == messageId, ct);
        if (tracked is null || !tracked.Replay(now))
            return false;

        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<OutboxStatistics> GetStatisticsAsync(DateTime now, CancellationToken ct = default)
    {
        var pending = await Messages.CountAsync(m => m.Status == OutboxMessageStatus.Pending, ct);
        var due = await Messages.CountAsync(
            m => m.Status == OutboxMessageStatus.Pending
                 && m.NextAttemptAt <= now
                 && (m.LockedUntil == null || m.LockedUntil <= now), ct);
        var deadLettered = await Messages.CountAsync(m => m.Status == OutboxMessageStatus.DeadLettered, ct);
        var processed = await Messages.CountAsync(m => m.Status == OutboxMessageStatus.Processed, ct);

        var oldestPendingAt = await Messages
            .Where(m => m.Status == OutboxMessageStatus.Pending)
            .OrderBy(m => m.CreatedAt)
            .Select(m => (DateTime?)m.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return new OutboxStatistics(pending, due, deadLettered, processed, oldestPendingAt);
    }

    /// <summary>
    /// Reloads the row so the state transition is applied to the current database values
    /// rather than to a detached copy read during the claim.
    /// </summary>
    private async Task<OutboxMessage> LoadTrackedAsync(long id, CancellationToken ct)
    {
        var tracked = await Messages.FirstOrDefaultAsync(m => m.Id == id, ct);
        if (tracked is null)
            throw new InvalidOperationException($"Outbox message {id} no longer exists.");
        return tracked;
    }
}
