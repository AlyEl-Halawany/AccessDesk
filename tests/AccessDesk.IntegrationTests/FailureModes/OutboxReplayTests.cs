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
/// FAILURE_MODES.md entry 5: a poison message dead-letters, and the documented recovery is a
/// manual <c>UPDATE</c>. That procedure is only a recovery if it actually works on a real
/// relational engine, and only safe if replaying the same message twice does nothing.
/// <para>
/// The engine here is SQLite with real transactions and a real unique index. The statement is
/// the one in docs/RUNBOOK.md section 5, with the timestamp parameterised because SQLite has no
/// <c>SYSUTCDATETIME()</c>.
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

        // The documented recovery, verbatim except for the clock function.
        var replayed = await ReplayAsync(id);
        replayed.Should().Be(1, "the row is Pending again and claimable");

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

        (await ReplayAsync(id)).Should().Be(1);
        await Processor(working).RunCycleAsync();
        working.DeliveryCount.Should().Be(1);

        // A second operator (or the same one, twice) runs the same statement. The WHERE clause
        // matches nothing, so the delivered message is not pushed back into the queue and the
        // side effect is not repeated.
        (await ReplayAsync(id)).Should().Be(0);
        (await StatusAsync(id)).Should().Be(OutboxMessageStatus.Processed);

        await Processor(working).RunCycleAsync();
        working.DeliveryCount.Should().Be(1, "a replayed-and-delivered message stays delivered");
    }

    private async Task<long> SeedAsync()
    {
        var outbox = new EfOutbox(_db, new OutboxSerializer());
        outbox.Enqueue(new AccessDesk.Application.Common.Outbox.Messages.EmailDispatchRequested(
            "recipient@accessdesk.dev", "Recipient", "Access review", "<p>Hello</p>"));
        await _db.SaveChangesAsync();

        var message = await _db.OutboxMessages.SingleAsync();
        return message.Id;
    }

    private async Task<int> ReplayAsync(long id) =>
        await _db.Database.ExecuteSqlRawAsync(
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
