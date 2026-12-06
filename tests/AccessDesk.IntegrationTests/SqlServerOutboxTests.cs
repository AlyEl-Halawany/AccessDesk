using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The same transactional and concurrency claims as <see cref="OutboxTransactionTests"/>, run
/// against the production SQL Server model. Skipped unless ACCESSDESK_SQLSERVER_CONNECTION is
/// set, the same way <see cref="SqlServerConcurrencyTests"/> is.
/// </summary>
public class SqlServerOutboxTests
{
    private static DbContextOptions<AccessDeskDbContext> SqlServerOptions() =>
        new DbContextOptionsBuilder<AccessDeskDbContext>()
            .UseSqlServer(Environment.GetEnvironmentVariable("ACCESSDESK_SQLSERVER_CONNECTION")!)
            .Options;

    [SqlServerFact]
    public async Task A_failure_after_the_domain_write_rolls_the_outbox_row_back_with_it()
    {
        var options = SqlServerOptions();
        using var setup = new AccessDeskDbContext(options);
        await setup.Database.MigrateAsync();
        var template = await setup.AccessRequests.OrderBy(r => r.Id).FirstAsync();

        var justification = $"outbox-rollback-{Guid.NewGuid():N}";
        var marker = Guid.NewGuid().ToString("N");
        var serializer = new OutboxSerializer();

        using (var db = new AccessDeskDbContext(options))
        {
            var outbox = new EfOutbox(db, serializer);
            var unitOfWork = new EfUnitOfWork(db, outbox);

            var write = async () => await unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                db.AccessRequests.Add(new AccessRequest
                {
                    RequesterId = template.RequesterId,
                    ApplicationId = template.ApplicationId,
                    RequestedLevel = AccessLevel.Read,
                    Justification = justification,
                    DurationDays = 3,
                    Status = RequestStatus.PendingManager
                });

                outbox.Enqueue(new EmailDispatchRequested(
                    $"probe-{marker}@accessdesk.dev", "Probe", "Probe", "<p>probe</p>"));

                await unitOfWork.SaveChangesAsync(ct);

                throw new InvalidOperationException("the process died before the commit");
            });

            await Assert.ThrowsAsync<InvalidOperationException>(write);
        }

        using var verify = new AccessDeskDbContext(options);
        Assert.False(await verify.AccessRequests.AnyAsync(r => r.Justification == justification));
        Assert.False(await verify.OutboxMessages.AnyAsync(m => m.Payload.Contains(marker)));
    }

    [SqlServerFact]
    public async Task Two_processors_claiming_at_the_same_moment_never_take_the_same_row()
    {
        var options = SqlServerOptions();
        var marker = Guid.NewGuid().ToString("N");

        using (var setup = new AccessDeskDbContext(options))
        {
            await setup.Database.MigrateAsync();
            for (var i = 0; i < 20; i++)
            {
                setup.OutboxMessages.Add(OutboxMessage.Create(
                    nameof(EmailDispatchRequested),
                    $"{{\"toEmail\":\"{marker}-{i}@accessdesk.dev\"}}",
                    DateTime.UtcNow,
                    DateTime.UtcNow));
            }

            await setup.SaveChangesAsync();
        }

        var now = DateTime.UtcNow;
        var lease = TimeSpan.FromMinutes(2);

        await using var firstContext = new AccessDeskDbContext(options);
        await using var secondContext = new AccessDeskDbContext(options);

        var claims = await Task.WhenAll(
            new EfOutboxStore(firstContext).ClaimBatchAsync("processor-a", 20, now, lease),
            new EfOutboxStore(secondContext).ClaimBatchAsync("processor-b", 20, now, lease));

        var claimedIds = claims.SelectMany(c => c).Select(m => m.Id).ToList();

        Assert.Equal(20, claimedIds.Count);
        Assert.Equal(claimedIds.Count, claimedIds.Distinct().Count());

        using var verify = new AccessDeskDbContext(options);
        var rows = await verify.OutboxMessages
            .Where(m => m.EventType == nameof(EmailDispatchRequested) && m.Payload.Contains(marker))
            .ToListAsync();

        Assert.All(rows, row =>
        {
            Assert.NotNull(row.LockedBy);
            Assert.Contains(row.LockedBy, new[] { "processor-a", "processor-b" });
        });
    }
}
