using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests.FailureModes;

/// <summary>
/// FAILURE_MODES.md entry 5: a poison message dead-letters, and the recovery is a replay. Two
/// promises are proven here, and they are not the same promise.
/// <para>
/// The first is the one that ships: the audited replay endpoint calls
/// <see cref="EfOutboxStore.ReplayDeadLetterAsync"/>, so a replay goes through the store, and a
/// second replay of the same message is refused by the status guard rather than restarting a
/// message that is already in flight.
/// </para>
/// <para>
/// The second is the fallback: docs/RUNBOOK.md section 5 still tells an on-call engineer to run
/// a manual <c>UPDATE</c> when the endpoint is unavailable. A documented fallback that has never
/// been executed is not a fallback, so that statement has its own test, run as written from its
/// own context, with the timestamp parameterised because SQLite has no <c>SYSUTCDATETIME()</c>.
/// </para>
/// <para>
/// The engine is SQLite with real transactions and a real unique index.
/// </para>
/// </summary>
public class OutboxReplayTests : IAsyncLifetime
{
    private const string EventType = "EmailDispatchRequested";

    private static readonly DateTime Start = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    private SqliteConnection _connection = null!;
    private DbContextOptions<OutboxProbeContext> _options = null!;
    private OutboxProbeContext _db = null!;
    private readonly OutboxProcessingOptions _processingOptions = new()
    {
        BatchSize = 10,
        // Short lease so the harness's second cycle can re-claim a row that failed once: the
        // lease a claim writes is not cleared by the failure, it has to lapse like a real one.
        LeaseDuration = TimeSpan.FromSeconds(1),
        RetryPolicy = new OutboxRetryPolicy(maxAttempts: 2, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30))
    };

    private DateTime _now = Start;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<OutboxProbeContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new OutboxProbeContext(_options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task A_poison_message_dead_letters_and_the_documented_replay_delivers_it()
    {
        var id = await SeedAsync();
        var broken = new RecordingHandler("email", EventType, () => throw new InvalidOperationException("SMTP rejected the recipient"));

        // Two attempts: the first fails and backs off, the second uses the last attempt.
        await Processor(broken).RunCycleAsync();
        _now = _now.AddSeconds(3);
        await Processor(broken).RunCycleAsync();

        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.DeadLettered);
        broken.DeliveryCount.Should().Be(2);

        // The recovery that ships: the audited endpoint replays through the store, which resets
        // the row only while it is still dead-lettered. The endpoint does that in its own request
        // scope, so drop what this long-lived test context holds: the store then reads the row -
        // including the lease the claim wrote - from the database, as the endpoint would.
        _db.ChangeTracker.Clear();
        var replayed = await new EfOutboxStore(_db).ReplayDeadLetterAsync(id, _now);
        replayed.Should().BeTrue("the row is Pending again and claimable");

        var working = new RecordingHandler("email", EventType);
        var result = await Processor(working).RunCycleAsync();

        result.Processed.Should().Be(1);
        working.DeliveryCount.Should().Be(1);
        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.Processed);
    }

    [Fact]
    public async Task A_second_replay_of_the_same_message_is_refused_by_the_status_guard()
    {
        var id = await SeedAsync();
        var broken = new RecordingHandler("email", EventType, () => throw new InvalidOperationException("poison"));
        var working = new RecordingHandler("email", EventType);

        await Processor(broken).RunCycleAsync();
        _now = _now.AddSeconds(3);
        await Processor(broken).RunCycleAsync();

        // Same as above: the replay runs in its own scope, not on top of this context's tracker.
        _db.ChangeTracker.Clear();
        (await new EfOutboxStore(_db).ReplayDeadLetterAsync(id, _now)).Should().BeTrue();
        await Processor(working).RunCycleAsync();
        working.DeliveryCount.Should().Be(1);

        // A second operator (or the same one, twice) asks for the same replay. The status guard
        // refuses it, so the delivered message is not pushed back into the queue and the side
        // effect is not repeated.
        (await new EfOutboxStore(_db).ReplayDeadLetterAsync(id, _now)).Should().BeFalse();
        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.Processed);

        await Processor(working).RunCycleAsync();
        working.DeliveryCount.Should().Be(1, "a replayed-and-delivered message stays delivered");
    }

    [Fact]
    public async Task A_replay_from_a_context_that_already_tracks_the_row_still_clears_the_lease()
    {
        var id = await SeedAsync();
        var broken = new RecordingHandler("email", EventType, () => throw new InvalidOperationException("SMTP rejected the recipient"));

        await Processor(broken).RunCycleAsync();
        _now = _now.AddSeconds(3);
        await Processor(broken).RunCycleAsync();

        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.DeadLettered);

        // Deliberately no ChangeTracker.Clear() here. The context still holds the row from the
        // cycles above, with a lease it believes is already null while the database has the one
        // the last claim wrote. The replay has to write the whole reset anyway: a partial write
        // would leave that lease behind and the message would sit unclaimable until it lapsed.
        (await new EfOutboxStore(_db).ReplayDeadLetterAsync(id, _now)).Should().BeTrue();

        await using (var verify = new OutboxProbeContext(_options))
        {
            var row = await verify.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == id);
            row.LockedBy.Should().BeNull();
            row.LockedUntil.Should().BeNull();
            row.AttemptCount.Should().Be(0);
            row.Status.Should().Be(OutboxMessageStatus.Pending);
        }

        var working = new RecordingHandler("email", EventType);
        var result = await Processor(working).RunCycleAsync();

        result.Processed.Should().Be(1);
        working.DeliveryCount.Should().Be(1);
        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.Processed);
    }

    [Fact]
    public async Task The_documented_manual_replay_statement_still_works()
    {
        var id = await SeedAsync();
        var broken = new RecordingHandler("email", EventType, () => throw new InvalidOperationException("SMTP rejected the recipient"));

        await Processor(broken).RunCycleAsync();
        _now = _now.AddSeconds(3);
        await Processor(broken).RunCycleAsync();

        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.DeadLettered);

        // Run the runbook statement exactly as an operator would: from their own connection,
        // outside the application's change tracker. This is why the test exists separately from
        // the two above - it proves the fallback, not the endpoint.
        await using (var operatorDb = new OutboxProbeContext(_options))
        {
            (await ReplayAsync(operatorDb, id)).Should().Be(1, "the statement matches the dead-lettered row");
        }

        // The application's tracker never saw that UPDATE, so drop what it holds. A real
        // processor cycle builds a fresh scope and reads the row from the database.
        _db.ChangeTracker.Clear();

        var working = new RecordingHandler("email", EventType);
        var result = await Processor(working).RunCycleAsync();

        result.Processed.Should().Be(1);
        working.DeliveryCount.Should().Be(1);
        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.Processed);
    }

    private async Task<long> SeedAsync()
    {
        var outbox = new EfOutbox(_db, new OutboxSerializer(), clock: new TestClock(() => _now));
        outbox.Enqueue(new AccessDesk.Application.Common.Outbox.Messages.EmailDispatchRequested(
            "recipient@accessdesk.dev", "Recipient", "Access review", "<p>Hello</p>"));
        await _db.SaveChangesAsync();

        var message = await _db.OutboxMessages.SingleAsync();
        return message.Id;
    }

    private async Task<int> ReplayAsync(OutboxProbeContext db, long id) =>
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE OutboxMessages
            SET Status = 'Pending',
                AttemptCount = 0,
                NextAttemptAt = @now,
                LockedBy = NULL,
                LockedUntil = NULL,
                LastError = NULL,
                DeadLetteredAt = NULL
            WHERE Id = @id AND Status = 'DeadLettered'
            """,
            new SqliteParameter("@now", _now),
            new SqliteParameter("@id", id));

    private async Task<OutboxMessageStatus> StatusAsync(long id) =>
        (await _db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == id)).Status;

    private OutboxProcessor Processor(params IOutboxHandler[] handlers)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(new EfOutboxStore(_db));
        services.AddSingleton(new OutboxHandlerDispatcher(handlers));
        var provider = services.BuildServiceProvider();

        return new OutboxProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new OutboxWorkerState(),
            new NoopMetrics(),
            _processingOptions,
            NullLogger<OutboxProcessor>.Instance,
            "processor-chaos",
            () => _now);
    }

    private sealed class RecordingHandler(string name, string eventType, Action? behavior = null) : IOutboxHandler
    {
        public int DeliveryCount { get; private set; }

        public string Name => name;

        public IReadOnlyCollection<string> EventTypes => [eventType];

        public Task HandleAsync(OutboxMessage message, CancellationToken ct = default)
        {
            DeliveryCount++;
            behavior?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class NoopMetrics : IAccessDeskMetrics
    {
        public void RecordRequestSubmitted(string level, bool hasSodConflict) { }
        public void RecordRequestApproved(bool isFinalOwnerApproval) { }
        public void RecordRequestRejected(bool isManagerStage) { }
        public void RecordSodConflict(bool isBlocking) { }
        public void RecordAccessExpired(int count = 1) { }
        public void RecordExpiryWorkerFailure() { }
        public void RecordOutboxProcessed(int count = 1) { }
        public void RecordOutboxFailed(int count = 1) { }
        public void RecordOutboxDeadLettered(int count = 1) { }
        public void RecordOutboxLag(TimeSpan lag) { }
        public void RecordHttpRequest(string method, string routeTemplate, int statusCode, double elapsedSeconds) { }
        public void RecordAuthFailure(string reason) { }
        public void RecordRateLimitRejection(string policy, string reason) { }
        public void RecordRateLimitStoreOutage(string policy, bool failedClosed) { }
        public void RecordAuditChainVerification(bool isValid) { }
        public void SetActiveSessions(long count) { }
    }
}
