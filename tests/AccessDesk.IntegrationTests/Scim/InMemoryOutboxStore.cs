using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests.Scim;

/// <summary>
/// The real outbox store, minus the one statement the in-memory provider cannot run.
///
/// <see cref="EfOutboxStore.ClaimBatchAsync"/> claims a row with a conditional
/// <c>UPDATE ... WHERE</c>, which is what makes two processors unable to take the same message.
/// The EF InMemory provider does not implement <c>ExecuteUpdate</c>, so this substitutes a tracked
/// claim over the same rows.
///
/// That is a real substitution and it is named rather than hidden: the atomic claim itself is
/// proven against a relational engine in <c>OutboxTransactionTests</c> (SQLite) and
/// <c>SqlServerOutboxTests</c>, and this store is only here so the provisioning tests can drive the
/// real processor - its backoff, its lease, its dead-lettering - against an in-memory database.
/// Everything else in the path is the production implementation.
/// </summary>
public sealed class InMemoryOutboxStore : IOutboxStore
{
    private readonly AccessDeskDbContext _db;

    public InMemoryOutboxStore(AccessDeskDbContext db) => _db = db;

    public async Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
        string processorId, int batchSize, DateTime now, TimeSpan lease, CancellationToken ct = default)
    {
        if (batchSize <= 0)
            return [];

        var candidates = await _db.OutboxMessages
            .Where(m => m.Status == OutboxMessageStatus.Pending
                        && m.NextAttemptAt <= now
                        && (m.LockedUntil == null || m.LockedUntil <= now))
            .OrderBy(m => m.NextAttemptAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .ToListAsync(ct);

        var claimed = new List<OutboxMessage>(candidates.Count);

        foreach (var message in candidates)
        {
            if (message.TryClaim(processorId, now, lease))
                claimed.Add(message);
        }

        await _db.SaveChangesAsync(ct);
        return claimed;
    }

    public async Task MarkProcessedAsync(OutboxMessage message, DateTime now, CancellationToken ct = default)
    {
        var tracked = await LoadAsync(message.Id, ct);
        tracked.MarkProcessed(now);
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkFailedAsync(
        OutboxMessage message, string error, DateTime now, OutboxRetryPolicy policy, CancellationToken ct = default)
    {
        var tracked = await LoadAsync(message.Id, ct);
        tracked.MarkAttemptFailed(error, now, policy);
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(OutboxMessage message, CancellationToken ct = default)
    {
        var tracked = await LoadAsync(message.Id, ct);
        tracked.ReleaseLease();
        await _db.SaveChangesAsync(ct);
    }

    public async Task<OutboxMessage?> FindAsync(long messageId, CancellationToken ct = default) =>
        await _db.OutboxMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, ct);

    public async Task<IReadOnlyList<OutboxMessage>> GetDeadLetteredAsync(int limit, CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        return await _db.OutboxMessages
            .AsNoTracking()
            .Where(m => m.Status == OutboxMessageStatus.DeadLettered)
            .OrderByDescending(m => m.DeadLetteredAt)
            .ThenByDescending(m => m.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<bool> ReplayDeadLetterAsync(long messageId, DateTime now, CancellationToken ct = default)
    {
        var tracked = await _db.OutboxMessages.FirstOrDefaultAsync(m => m.Id == messageId, ct);
        if (tracked is null)
            return false;

        if (!tracked.Replay(now))
            return false;

        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<OutboxStatistics> GetStatisticsAsync(DateTime now, CancellationToken ct = default)
    {
        var pending = await _db.OutboxMessages.CountAsync(m => m.Status == OutboxMessageStatus.Pending, ct);
        var due = await _db.OutboxMessages.CountAsync(
            m => m.Status == OutboxMessageStatus.Pending
                 && m.NextAttemptAt <= now
                 && (m.LockedUntil == null || m.LockedUntil <= now), ct);
        var deadLettered = await _db.OutboxMessages.CountAsync(m => m.Status == OutboxMessageStatus.DeadLettered, ct);
        var processed = await _db.OutboxMessages.CountAsync(m => m.Status == OutboxMessageStatus.Processed, ct);

        var oldest = await _db.OutboxMessages
            .Where(m => m.Status == OutboxMessageStatus.Pending)
            .OrderBy(m => m.CreatedAt)
            .Select(m => (DateTime?)m.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return new OutboxStatistics(pending, due, deadLettered, processed, oldest);
    }

    private async Task<OutboxMessage> LoadAsync(long id, CancellationToken ct) =>
        await _db.OutboxMessages.FirstOrDefaultAsync(m => m.Id == id, ct)
        ?? throw new InvalidOperationException($"Outbox message {id} no longer exists.");
}

/// <summary>
/// The pipeline factory with the in-memory outbox store swapped in, so a test can run the real
/// <c>OutboxProcessor</c> over EF InMemory. See <see cref="InMemoryOutboxStore"/> for what that
/// substitution does and does not prove.
/// </summary>
public sealed class ScimTestFactory(TimeProvider clock) : AccessDeskWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.ConfigureServices(services =>
        {
            // The outbox stamps NextAttemptAt from this clock, so it has to be the one the test
            // drains the outbox with. Without it the row is stamped with the wall clock and the
            // frozen processor never sees it as due.
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(clock);

            services.RemoveAll<IOutboxStore>();
            services.AddScoped<IOutboxStore, InMemoryOutboxStore>();
        });
    }
}
