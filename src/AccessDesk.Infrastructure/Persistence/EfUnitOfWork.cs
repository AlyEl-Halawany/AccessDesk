using MediatR;
using Microsoft.EntityFrameworkCore;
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
    private readonly IPublisher _publisher;

    public EfUnitOfWork(AccessDeskDbContext db, IPublisher publisher)
    {
        _db = db;
        _publisher = publisher;
    }

    public async Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        var result = await _db.SaveChangesAsync(ct);
        await DispatchDomainEventsAsync(ct);
        return result;
    }

    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default)
    {
        if (!_db.Database.IsRelational() || _db.Database.CurrentTransaction is not null)
        {
            await operation(ct);
            await DispatchDomainEventsAsync(ct);
            return;
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            await operation(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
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
                await _publisher.Publish(domainEvent, ct);
        }
    }
}
