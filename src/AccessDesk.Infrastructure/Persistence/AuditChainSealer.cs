using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Seals pending audit rows into the hash chain under the distributed chain gate.
/// <para>
/// Sealing has to read the current chain head and write the next link, so it is a
/// read-modify-write across the whole table. The gate makes that atomic between instances;
/// the caller keeps the returned lease until its transaction commits.
/// </para>
/// <para>
/// It is a separate type from <see cref="AccessDeskDbContext"/> so the same production sealing
/// and gating can be driven by a small context that maps only the audit table, which is what
/// lets the concurrency claims be tested against a real relational engine without SQL Server.
/// </para>
/// </summary>
public static class AuditChainSealer
{
    /// <summary>
    /// Seals every audit row the context is about to insert.
    /// </summary>
    /// <param name="heldLease">
    /// The lease the caller already holds, if any. The gate is not re-entrant, so a context that
    /// seals more than once inside one transaction reuses the lease it took the first time.
    /// </param>
    /// <returns>
    /// The held chain lease, or null when there was nothing to seal. The caller must dispose
    /// the lease after its transaction commits or rolls back.
    /// </returns>
    public static async Task<IAsyncDisposable?> SealPendingAsync(
        DbContext db,
        IAuditChainGate gate,
        TimeSpan acquireTimeout,
        CancellationToken ct,
        IAsyncDisposable? heldLease = null)
    {
        var pending = db.ChangeTracker.Entries<AuditLog>()
            .Where(entry => entry.State == EntityState.Added)
            .Select(entry => entry.Entity)
            .ToList();

        if (pending.Count == 0)
            return heldLease;

        var lease = heldLease ?? await gate.AcquireAsync(acquireTimeout, ct);
        try
        {
            var head = await db.Set<AuditLog>()
                .AsNoTracking()
                .OrderByDescending(log => log.SequenceNumber)
                .ThenByDescending(log => log.Id)
                .Select(log => new { log.SequenceNumber, log.RecordHash })
                .FirstOrDefaultAsync(ct);

            var nextSequence = (head?.SequenceNumber ?? 0) + 1;
            var previousHash = head?.RecordHash ?? AuditLog.GenesisHash;

            foreach (var log in pending)
            {
                log.SealChain(nextSequence, previousHash);
                nextSequence++;
                previousHash = log.RecordHash;
            }

            return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }
}
