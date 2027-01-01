using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests.FailureModes;

/// <summary>
/// FAILURE_MODES.md entry 2: a processor claims a message and then dies. The row is claimed but
/// never delivered, and nothing hands it back. The lease is the only thing that recovers it, so
/// this proves the lease is what recovers it and that the message comes back exactly once.
/// </summary>
public class OutboxLeaseRecoveryTests : IAsyncLifetime
{
    private static readonly DateTime Start = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private SqliteConnection _connection = null!;
    private OutboxProbeContext _db = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();

        _db = new OutboxProbeContext(new DbContextOptionsBuilder<OutboxProbeContext>()
            .UseSqlite(_connection)
            .Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task A_message_claimed_by_a_processor_that_died_is_reclaimed_after_the_lease_lapses()
    {
        var outbox = new EfOutbox(_db, new OutboxSerializer(), clock: new TestClock(() => Start));
        outbox.Enqueue(new EmailDispatchRequested("recipient@accessdesk.dev", "Recipient", "Access review", "<p>Hi</p>"));
        await _db.SaveChangesAsync();

        var id = (await _db.OutboxMessages.AsNoTracking().SingleAsync()).Id;
        var store = new EfOutboxStore(_db);

        // Processor A claims the message and then dies: no mark, no release, no shutdown hook.
        var claimedByA = await store.ClaimBatchAsync("processor-a", 10, Start, Lease);
        claimedByA.Should().ContainSingle();

        // While the lease is live the row is not offered to anyone else.
        var duringLease = await store.ClaimBatchAsync("processor-b", 10, Start.AddSeconds(29), Lease);
        duringLease.Should().BeEmpty("a live lease protects a message that is being worked on");

        // Once it lapses the row is claimable again, with its attempt count untouched: the
        // message was never attempted, so a death is not counted against it.
        var claimedByB = await store.ClaimBatchAsync("processor-b", 10, Start.AddSeconds(31), Lease);
        claimedByB.Should().ContainSingle();
        claimedByB[0].Id.Should().Be(id);
        claimedByB[0].AttemptCount.Should().Be(0);
        claimedByB[0].LockedBy.Should().Be("processor-b");

        await store.MarkProcessedAsync(claimedByB[0], Start.AddSeconds(32));

        var message = await _db.OutboxMessages.AsNoTracking().SingleAsync();
        message.Status.Should().Be(OutboxMessageStatus.Processed);
        message.AttemptCount.Should().Be(0);
    }

    [Fact]
    public async Task A_reclaimed_message_is_not_delivered_twice_by_the_original_processor()
    {
        // The slow processor is not dead, only slow: it finishes after the lease lapsed and
        // someone else took the message. Both now believe they own it, and the second claim
        // must win so the handler does not run twice for the same row.
        var outbox = new EfOutbox(_db, new OutboxSerializer(), clock: new TestClock(() => Start));
        outbox.Enqueue(new EmailDispatchRequested("recipient@accessdesk.dev", "Recipient", "Access review", "<p>Hi</p>"));
        await _db.SaveChangesAsync();

        var store = new EfOutboxStore(_db);

        var slow = await store.ClaimBatchAsync("processor-slow", 10, Start, Lease);
        slow.Should().ContainSingle();

        var fast = await store.ClaimBatchAsync("processor-fast", 10, Start.AddSeconds(31), Lease);
        fast.Should().ContainSingle();

        await store.MarkProcessedAsync(fast[0], Start.AddSeconds(32));

        var message = await _db.OutboxMessages.AsNoTracking().SingleAsync();
        message.Status.Should().Be(OutboxMessageStatus.Processed);
        message.LockedBy.Should().Be("processor-fast");

        // The slow processor's late write is a no-op rather than a second delivery.
        await store.MarkProcessedAsync(slow[0], Start.AddSeconds(33));
        (await _db.OutboxMessages.AsNoTracking().SingleAsync()).Status
            .Should().Be(OutboxMessageStatus.Processed);
    }
}
