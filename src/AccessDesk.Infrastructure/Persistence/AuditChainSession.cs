using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Owns the audit-chain lease for the lifetime of one unit of work. The context takes the
/// lease when it first seals an audit row and hands it back after the write commits, so the
/// critical section covers the commit and not only the save.
/// </summary>
public interface IAuditChainLeaseOwner
{
    /// <summary>Releases the chain lease if this owner still holds one. Safe to call twice.</summary>
    Task ReleaseAuditChainLeaseAsync();
}

/// <summary>
/// The save path for a context that writes audit rows: seal under the distributed gate, save,
/// and hold the gate until the transaction commits.
/// <para>
/// This is where the previous design went wrong. A process-local semaphore released after
/// <c>SaveChanges</c> returned, but before the unit of work committed, so a second instance
/// could read the chain head while the first one's row was still uncommitted. Two instances
/// then sealed the same sequence number. Keeping the lease until the transaction is over is
/// what makes the chain linear.
/// </para>
/// <para>
/// It is a separate object rather than logic inside the context so that a context which maps
/// only the audit table can drive exactly the same save path in tests.
/// </para>
/// </summary>
public sealed class AuditChainSession : IAuditChainLeaseOwner, IAsyncDisposable
{
    private readonly IAuditChainGate _gate;
    private readonly TimeSpan _acquireTimeout;
    private IAsyncDisposable? _lease;

    public AuditChainSession(IAuditChainGate gate, TimeSpan acquireTimeout)
    {
        _gate = gate;
        _acquireTimeout = acquireTimeout;
    }

    /// <summary>True while this unit of work is holding the chain lease.</summary>
    public bool HoldsLease => _lease is not null;

    public async Task<int> SaveChangesAsync(
        DbContext db, Func<Task<int>> save, CancellationToken ct = default)
    {
        await SealAsync(db, ct);

        try
        {
            return await save();
        }
        finally
        {
            // Inside a unit-of-work transaction the row is not committed yet, so the lease is
            // kept: the unit of work releases it once it commits or rolls back.
            if (db.Database.CurrentTransaction is null)
                await ReleaseAuditChainLeaseAsync();
        }
    }

    public int SaveChanges(DbContext db, Func<int> save)
    {
        SealAsync(db, CancellationToken.None).GetAwaiter().GetResult();

        try
        {
            return save();
        }
        finally
        {
            if (db.Database.CurrentTransaction is null)
                ReleaseAuditChainLeaseAsync().GetAwaiter().GetResult();
        }
    }

    public async Task ReleaseAuditChainLeaseAsync()
    {
        var lease = _lease;
        if (lease is null)
            return;

        _lease = null;
        await lease.DisposeAsync();
    }

    public async ValueTask DisposeAsync() => await ReleaseAuditChainLeaseAsync();

    private async Task SealAsync(DbContext db, CancellationToken ct)
    {
        var lease = await AuditChainSealer.SealPendingAsync(db, _gate, _acquireTimeout, ct, _lease);
        if (lease is not null)
            _lease = lease;
    }
}
