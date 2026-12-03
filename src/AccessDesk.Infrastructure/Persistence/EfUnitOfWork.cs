using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Coordinates transactional boundaries and publishes collected domain events
/// once changes are persisted.
/// </summary>
public class EfUnitOfWork : IUnitOfWork
{
    private readonly AccessDeskDbContext _db;
    private readonly IDomainEventDispatcher _domainEventDispatcher;
    private bool _deferDomainEventDispatch;

    public EfUnitOfWork(AccessDeskDbContext db, IDomainEventDispatcher domainEventDispatcher)
    {
        _db = db;
        _domainEventDispatcher = domainEventDispatcher;
    }

    public async Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        var result = await _db.SaveChangesAsync(ct);
        if (!_deferDomainEventDispatch)
            await DispatchDomainEventsAsync(ct);
        return result;
    }

    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default)
    {
        if (_deferDomainEventDispatch)
        {
            await operation(ct);
            return;
        }

        if (_db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("Transactions must be owned by the Unit of Work.");

        IDbContextTransaction? transaction = null;
        _deferDomainEventDispatch = true;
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
            try
            {
                if (transaction is not null)
                    await transaction.DisposeAsync();
            }
            finally
            {
                _deferDomainEventDispatch = false;
            }
        }

        await DispatchDomainEventsAsync(ct);
    }

    private async Task DispatchDomainEventsAsync(CancellationToken ct)
    {
        while (true)
        {
            var aggregates = _db.ChangeTracker
                .Entries<IHasDomainEvents>()
                .Where(e => e.Entity.DomainEvents.Count > 0)
                .Select(e => e.Entity)
                .ToList();

            if (aggregates.Count == 0)
                break;

            var events = aggregates
                .SelectMany(a => a.DomainEvents)
                .ToList();

            foreach (var aggregate in aggregates)
                aggregate.ClearDomainEvents();

            foreach (var domainEvent in events)
                await _domainEventDispatcher.DispatchAsync(domainEvent, ct);
        }
    }
}
