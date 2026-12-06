using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Coordinates transactional boundaries. Domain events raised by tracked aggregates are
/// written to the outbox as part of the same <c>SaveChanges</c> call as the state change, so
/// the event and the change commit or roll back together and nothing is dispatched from
/// memory after the commit.
/// </summary>
public class EfUnitOfWork : IUnitOfWork
{
    private readonly DbContext _db;
    private readonly IOutbox _outbox;

    public EfUnitOfWork(DbContext db, IOutbox outbox)
    {
        _db = db;
        _outbox = outbox;
    }

    public async Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        CaptureDomainEvents();
        return await _db.SaveChangesAsync(ct);
    }

    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default)
    {
        if (_db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Transactions must be owned by the Unit of Work.");

        IDbContextTransaction? transaction = null;
        try
        {
            if (_db.Database.IsRelational())
                transaction = await _db.Database.BeginTransactionAsync(ct);

            await operation(ct);

            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }
        catch
        {
            if (transaction is not null)
                await transaction.RollbackAsync(ct);
            throw;
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync();

            // The audit-chain lease is taken when the first audit row is sealed and is kept
            // until here on purpose: releasing it at save time would let a second instance
            // read the chain head before this transaction committed, which is exactly how the
            // chain used to fork.
            if (_db is IAuditChainLeaseOwner leaseOwner)
                await leaseOwner.ReleaseAuditChainLeaseAsync();
        }
    }

    /// <summary>
    /// Moves every event raised by a tracked aggregate into the outbox. Runs before the save,
    /// so the rows are part of the same change set and therefore the same transaction.
    /// </summary>
    private void CaptureDomainEvents()
    {
        var aggregates = _db.ChangeTracker
            .Entries<IHasDomainEvents>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToList();

        foreach (var aggregate in aggregates)
        {
            var events = aggregate.DomainEvents.ToList();
            aggregate.ClearDomainEvents();

            foreach (var domainEvent in events)
                _outbox.Enqueue(domainEvent);
        }
    }
}
