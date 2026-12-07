using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Persistence.Configurations;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// A probe context that maps only the outbox tables plus one entity that stands in for a
/// domain write. It exists so the real <see cref="EfUnitOfWork"/>, <see cref="EfOutbox"/> and
/// <see cref="EfOutboxStore"/> can run against a real relational engine, with real
/// transactions and a real unique index, on a machine that has no SQL Server.
/// </summary>
public sealed class OutboxProbeContext : DbContext
{
    public OutboxProbeContext(DbContextOptions<OutboxProbeContext> options) : base(options) { }

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<OutboxDeliveryReceipt> OutboxDeliveryReceipts => Set<OutboxDeliveryReceipt>();
    public DbSet<OutboxProbe> Probes => Set<OutboxProbe>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.ApplyConfiguration(new OutboxMessageConfiguration());
        builder.ApplyConfiguration(new OutboxDeliveryReceiptConfiguration());
        builder.Entity<OutboxProbe>().ToTable("OutboxProbes").HasKey(p => p.Id);
    }
}

/// <summary>Stands in for any aggregate write that must commit together with its event.</summary>
public sealed class OutboxProbe
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Proof that the outbox is transactional, deduplicated and claimable against a real
/// relational database.
/// <para>
/// The SQLite tests below run here and now: they exercise the production unit of work, outbox
/// writer and store against real transactions, a real unique index and a real conditional
/// UPDATE. SQLite is not SQL Server, so <see cref="SqlServerOutboxTests"/> repeats the
/// transactional and concurrency claims on SQL Server when a connection string is configured.
/// </para>
/// </summary>
public class OutboxTransactionTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private DbContextOptions<OutboxProbeContext> _options = null!;
    private readonly OutboxSerializer _serializer = new();

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<OutboxProbeContext>()
            .UseSqlite(_connection)
            .Options;

        await using var db = new OutboxProbeContext(_options);
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private (OutboxProbeContext Db, EfUnitOfWork UnitOfWork, EfOutbox Outbox) CreateUnitOfWork()
    {
        var db = new OutboxProbeContext(_options);
        var outbox = new EfOutbox(db, _serializer);
        return (db, new EfUnitOfWork(db, outbox), outbox);
    }

    private static EmailDispatchRequested Invitation() =>
        new("reviewer@accessdesk.dev", "Rita Reviewer", "Access Review Required", "<p>Hello</p>");

    [Fact]
    public async Task A_failure_after_the_domain_write_rolls_the_outbox_row_back_with_it()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var _ = db;

        var write = async () => await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            db.Probes.Add(new OutboxProbe { Name = "the state change" });
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);

            // Inside the transaction both rows exist.
            (await CountProbesAsync(ct)).Should().Be(1);
            (await CountOutboxAsync(ct)).Should().Be(1);

            throw new InvalidOperationException("the process died before the commit");
        });

        await write.Should().ThrowAsync<InvalidOperationException>();

        (await CountProbesAsync()).Should().Be(0, "the domain write rolled back");
        (await CountOutboxAsync()).Should().Be(0, "the event row rolled back with it, so nothing can be delivered for a change that never happened");
    }

    [Fact]
    public async Task A_committed_transaction_persists_the_domain_write_and_its_event_together()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var _ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            db.Probes.Add(new OutboxProbe { Name = "the state change" });
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);
        });

        (await CountProbesAsync()).Should().Be(1);
        (await CountOutboxAsync()).Should().Be(1);
    }

    [Fact]
    public async Task The_delivery_receipt_index_rejects_a_second_receipt_for_the_same_handler()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var __ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);
        });

        var messageId = await db.OutboxMessages.Select(m => m.Id).SingleAsync();

        await using (var first = new OutboxProbeContext(_options))
        {
            first.OutboxDeliveryReceipts.Add(OutboxDeliveryReceipt.Record(messageId, "email", DateTime.UtcNow));
            await first.SaveChangesAsync();
        }

        await using var second = new OutboxProbeContext(_options);
        second.OutboxDeliveryReceipts.Add(OutboxDeliveryReceipt.Record(messageId, "email", DateTime.UtcNow));

        var duplicate = async () => await second.SaveChangesAsync();
        await duplicate.Should().ThrowAsync<DbUpdateException>(
            "the unique index on (message, handler) is what stops a redelivery repeating a side effect");
    }

    [Fact]
    public async Task Claiming_hides_a_message_from_a_second_processor_until_the_lease_expires()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var __ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);
        });

        var now = DateTime.UtcNow;
        var lease = TimeSpan.FromSeconds(30);

        await using var firstContext = new OutboxProbeContext(_options);
        var firstClaim = await new EfOutboxStore(firstContext).ClaimBatchAsync("processor-a", 10, now, lease);

        await using var secondContext = new OutboxProbeContext(_options);
        var secondStore = new EfOutboxStore(secondContext);
        var secondClaim = await secondStore.ClaimBatchAsync("processor-b", 10, now, lease);

        firstClaim.Should().ContainSingle();
        secondClaim.Should().BeEmpty("processor-a holds a live lease on the only due message");

        // Once the lease lapses the message is claimable again, so a crashed processor
        // cannot strand it.
        var afterLease = await secondStore.ClaimBatchAsync("processor-b", 10, now.Add(lease).AddSeconds(1), lease);
        afterLease.Should().ContainSingle();
        afterLease[0].LockedBy.Should().Be("processor-b");
    }

    [Fact]
    public async Task A_dead_lettered_message_is_never_claimed_again()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var __ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);
        });

        var policy = new AccessDesk.Domain.Common.OutboxRetryPolicy(2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        var now = DateTime.UtcNow;

        await using var context = new OutboxProbeContext(_options);
        var store = new EfOutboxStore(context);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var claimed = await store.ClaimBatchAsync("processor-a", 10, now, TimeSpan.FromSeconds(30));
            claimed.Should().ContainSingle();
            await store.MarkFailedAsync(claimed[0], "always broken", now, policy);
            now = now.AddMinutes(1);
        }

        var message = await context.OutboxMessages.AsNoTracking().SingleAsync();
        message.Status.Should().Be(OutboxMessageStatus.DeadLettered);
        message.AttemptCount.Should().Be(2);

        var afterDeadLetter = await store.ClaimBatchAsync("processor-a", 10, now.AddDays(7), TimeSpan.FromSeconds(30));
        afterDeadLetter.Should().BeEmpty();

        var statistics = await store.GetStatisticsAsync(now.AddDays(7));
        statistics.DeadLetteredCount.Should().Be(1);
        statistics.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task A_replayed_dead_letter_is_claimable_again_and_a_second_replay_is_refused()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var __ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);
        });

        var now = DateTime.UtcNow;
        await using var context = new OutboxProbeContext(_options);
        var store = new EfOutboxStore(context);

        var claimed = await store.ClaimBatchAsync("processor-a", 10, now, TimeSpan.FromSeconds(30));
        await store.MarkFailedAsync(
            claimed[0], "the handler could not run", now,
            new AccessDesk.Domain.Common.OutboxRetryPolicy(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)));

        var dead = await context.OutboxMessages.AsNoTracking().SingleAsync();
        dead.IsDeadLettered.Should().BeTrue();

        (await store.ReplayDeadLetterAsync(dead.Id, now.AddMinutes(1))).Should().BeTrue();

        // The reset is only useful if the claim query can take the row again: a replay that
        // leaves the lease or the attempt budget behind hands the processor nothing.
        var reclaimed = await store.ClaimBatchAsync("processor-b", 10, now.AddMinutes(1), TimeSpan.FromSeconds(30));
        reclaimed.Should().ContainSingle();
        reclaimed[0].Id.Should().Be(dead.Id);
        reclaimed[0].AttemptCount.Should().Be(0);

        (await store.ReplayDeadLetterAsync(dead.Id, now.AddMinutes(2)))
            .Should().BeFalse("the message is no longer dead-lettered, so a second replay is refused");
    }

    [Fact]
    public async Task A_replay_that_races_another_replay_loses_instead_of_resetting_the_message_twice()
    {
        var (db, unitOfWork, outbox) = CreateUnitOfWork();
        await using var __ = db;

        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            outbox.Enqueue(Invitation());
            await unitOfWork.SaveChangesAsync(ct);
        });

        var now = DateTime.UtcNow;
        await using var setup = new OutboxProbeContext(_options);
        var store = new EfOutboxStore(setup);
        var claimed = await store.ClaimBatchAsync("processor-a", 10, now, TimeSpan.FromSeconds(30));
        await store.MarkFailedAsync(
            claimed[0], "the handler could not run", now,
            new AccessDesk.Domain.Common.OutboxRetryPolicy(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)));

        var id = (await setup.OutboxMessages.AsNoTracking().SingleAsync()).Id;

        // Both operators read the same dead letter before either of them writes, which is the
        // interleaving two concurrent replays produce. The status is the concurrency token, so
        // the second write is refused rather than resetting a message already back in flight.
        await using var secondOperator = new OutboxProbeContext(_options);
        var asSecondOperatorSawIt = await secondOperator.OutboxMessages.SingleAsync(m => m.Id == id);

        await using var firstOperator = new OutboxProbeContext(_options);
        (await new EfOutboxStore(firstOperator).ReplayDeadLetterAsync(id, now.AddMinutes(1)))
            .Should().BeTrue();

        asSecondOperatorSawIt.Replay(now.AddMinutes(1));
        var secondWrite = async () => await secondOperator.SaveChangesAsync();
        await secondWrite.Should().ThrowAsync<DbUpdateConcurrencyException>();

        await using var verify = new OutboxProbeContext(_options);
        var row = await verify.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == id);
        row.Status.Should().Be(OutboxMessageStatus.Pending);
        row.AttemptCount.Should().Be(0);
    }

    private async Task<int> CountProbesAsync(CancellationToken ct = default)
    {
        await using var db = new OutboxProbeContext(_options);
        return await db.Probes.CountAsync(ct);
    }

    private async Task<int> CountOutboxAsync(CancellationToken ct = default)
    {
        await using var db = new OutboxProbeContext(_options);
        return await db.OutboxMessages.CountAsync(ct);
    }
}
