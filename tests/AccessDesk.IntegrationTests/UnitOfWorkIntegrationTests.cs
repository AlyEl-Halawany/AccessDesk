using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Events;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Wiring tests for the unit of work. These run on the EF InMemory provider, which has no
/// transactions, so they prove only that a raised event becomes an outbox row inside the
/// caller's transaction and is cleared from the aggregate. Atomicity and rollback are proven
/// against a real relational database in <see cref="OutboxTransactionTests"/>.
/// </summary>
public class UnitOfWorkIntegrationTests
{
    private static (AccessDeskDbContext Db, EfUnitOfWork UnitOfWork, OutboxSerializer Serializer) CreateUnitOfWork()
    {
        var options = new DbContextOptionsBuilder<AccessDeskDbContext>()
            .UseInMemoryDatabase($"UnitOfWork_{Guid.NewGuid():N}")
            .Options;

        var db = new AccessDeskDbContext(options);
        var serializer = new OutboxSerializer();
        return (db, new EfUnitOfWork(db, new EfOutbox(db, serializer)), serializer);
    }

    [Fact]
    public async Task SaveChanges_RecordsRaisedDomainEventsInTheOutbox()
    {
        var (db, unitOfWork, serializer) = CreateUnitOfWork();
        await using var _ = db;

        var user = new ApplicationUser { Id = 42, FirstName = "Alex", LastName = "Rivera" };
        user.Deactivate(processedByUserId: 1, revokedAccessCount: 0, revokedTokenCount: 1);

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            db.Users.Add(user);
            await unitOfWork.SaveChangesAsync(ct);

            // The event is already in the outbox inside the transaction; nothing was
            // dispatched from memory before the commit.
            var staged = await db.OutboxMessages.AsNoTracking().SingleAsync(ct);
            staged.EventType.Should().Be(nameof(LeaverProcessedEvent));
        });

        var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
        var payload = serializer.Deserialize<LeaverProcessedEvent>(message.Payload);
        payload.UserId.Should().Be(42);
        payload.RevokedTokenCount.Should().Be(1);
        user.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveChanges_WritesNoOutboxRowWhenNoEventWasRaised()
    {
        var (db, unitOfWork, _) = CreateUnitOfWork();
        await using var __ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            db.Users.Add(new ApplicationUser { Id = 7, FirstName = "Sam", LastName = "Ito" });
            await unitOfWork.SaveChangesAsync(ct);
        });

        (await db.OutboxMessages.AsNoTracking().CountAsync()).Should().Be(0);
    }
}
