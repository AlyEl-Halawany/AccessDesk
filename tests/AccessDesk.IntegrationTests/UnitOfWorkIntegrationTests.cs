using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Events;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

public class UnitOfWorkIntegrationTests
{
    [Fact]
    public async Task ExecuteInTransactionAsync_DispatchesDomainEventsAfterOperationCompletes()
    {
        var options = new DbContextOptionsBuilder<AccessDeskDbContext>()
            .UseInMemoryDatabase($"UnitOfWork_{Guid.NewGuid():N}")
            .Options;
        var publisher = new RecordingDomainEventDispatcher();

        await using var db = new AccessDeskDbContext(options);
        var unitOfWork = new EfUnitOfWork(db, publisher);
        var user = new ApplicationUser { Id = 42, FirstName = "Alex", LastName = "Rivera" };
        user.Deactivate(processedByUserId: 1, revokedAccessCount: 0, revokedTokenCount: 1);
        db.Users.Add(user);

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            await unitOfWork.SaveChangesAsync(ct);
            Assert.Empty(publisher.Published);
        });

        var publishedEvent = Assert.Single(publisher.Published);
        var leaverEvent = Assert.IsType<LeaverProcessedEvent>(publishedEvent);
        Assert.Equal(user.Id, leaverEvent.UserId);
        Assert.Empty(user.DomainEvents);
    }

    private sealed class RecordingDomainEventDispatcher : IDomainEventDispatcher
    {
        public List<IDomainEvent> Published { get; } = [];

        public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
        {
            Published.Add(domainEvent);
            return Task.CompletedTask;
        }
    }
}
