using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.HealthChecks;
using AccessDesk.IntegrationTests.MultiInstance;

namespace AccessDesk.IntegrationTests.FailureModes;

/// <summary>
/// FAILURE_MODES.md entries 1, 1f and 9: the shared store is the coordination point, so losing
/// it is several failures at once, and getting it back has to be enough to recover.
/// </summary>
public class DistributedStateOutageTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private DbContextOptions<AuditChainProbeContext> _options = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<AuditChainProbeContext>()
            .UseSqlite(_connection)
            .Options;

        await using var db = Context(new InMemoryDistributedStateStore());
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task A_writer_that_died_holding_the_lease_does_not_block_the_next_writer()
    {
        var store = new InMemoryDistributedStateStore();
        var gate = new DistributedAuditChainGate(store, new DistributedStateOptions(), NullLogger());

        // A process died while holding the lease: the key is there, nothing renews it, and it
        // expires on its own. This is what the dead holder left behind.
        await store.SetStringIfAbsentAsync(
            DistributedAuditChainGate.LockKey, "dead-holder", TimeSpan.FromMilliseconds(200));
        await Task.Delay(350);

        // The next writer takes the lease, appends, and the chain is still linear.
        await using (var db = Context(store, gate))
        {
            await db.AuditLogs.AddAsync(AuditLog.Create("FailureMode.AfterDeadHolder", "AuditProbe", 1));
            await db.SaveChangesAsync();

            await db.AuditLogs.AddAsync(AuditLog.Create("FailureMode.AfterDeadHolder", "AuditProbe", 2));
            await db.SaveChangesAsync();
        }

        await using var read = Context(store, gate);
        var rows = await read.AuditLogs.AsNoTracking().OrderBy(log => log.SequenceNumber).ToListAsync();

        rows.Select(log => log.SequenceNumber).Should().BeEquivalentTo([1L, 2L]);
        AuditChainVerifier.Verify(rows).IsValid.Should().BeTrue("a lapsed lease is not a fork");
    }

    [Fact]
    public async Task Readiness_fails_while_the_store_is_down_and_recovers_when_it_returns()
    {
        var store = new ToggleableStore(new InMemoryDistributedStateStore());
        var check = new DistributedStateHealthCheck(store);

        store.Down = true;
        var during = await check.CheckHealthAsync(new HealthCheckContext());
        during.Status.Should().Be(HealthStatus.Unhealthy);
        during.Data["canServeGovernanceTraffic"].Should().Be(false);

        store.Down = false;
        var after = await check.CheckHealthAsync(new HealthCheckContext());
        after.Status.Should().Be(HealthStatus.Healthy);
        after.Data["canServeGovernanceTraffic"].Should().Be(true);
    }

    [Fact]
    public async Task A_write_attempted_while_the_store_is_down_leaves_nothing_behind()
    {
        // Audit appends fail closed: no lease, no row, and the state change it belonged to never
        // commits either.
        var store = new ToggleableStore(new InMemoryDistributedStateStore()) { Down = true };
        var gate = new DistributedAuditChainGate(store, new DistributedStateOptions(), NullLogger());

        await using (var db = Context(store, gate))
        {
            await db.AuditLogs.AddAsync(AuditLog.Create("FailureMode.StoreDown", "AuditProbe", 1));

            var act = async () => await db.SaveChangesAsync();
            await act.Should().ThrowAsync<DistributedStateUnavailableException>();
        }

        await using var read = Context(new InMemoryDistributedStateStore());
        (await read.AuditLogs.AsNoTracking().CountAsync()).Should().Be(0);
    }

    private AuditChainProbeContext Context(IDistributedStateStore store, IAuditChainGate? gate = null)
        => new(_options, gate ?? new DistributedAuditChainGate(store, new DistributedStateOptions(), NullLogger()),
            Options.Create(new DistributedStateOptions()));

    private static Microsoft.Extensions.Logging.ILogger<DistributedAuditChainGate> NullLogger()
        => Microsoft.Extensions.Logging.Abstractions.NullLogger<DistributedAuditChainGate>.Instance;

    /// <summary>A store that can be taken away and given back, the way Redis can.</summary>
    private sealed class ToggleableStore(IDistributedStateStore inner) : IDistributedStateStore
    {
        public bool Down { get; set; }

        public string BackendName => inner.BackendName;

        // Stands in for Redis: shared across processes, and reachable or not on demand.
        public bool IsSharedAcrossProcesses => true;

        private static DistributedStateUnavailableException Unavailable()
            => new("The shared state store is unavailable (test double).");

        private Task<T> Guard<T>(Func<Task<T>> operation) =>
            Down ? throw Unavailable() : operation();

        private Task Guard(Func<Task> operation) =>
            Down ? throw Unavailable() : operation();

        public Task<string?> GetStringAsync(string key, CancellationToken ct = default)
            => Guard(() => inner.GetStringAsync(key, ct));

        public Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(
            IReadOnlyCollection<string> keys, CancellationToken ct = default)
            => Guard(() => inner.GetStringsAsync(keys, ct));

        public Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default)
            => Guard(() => inner.SetStringAsync(key, value, timeToLive, ct));

        public Task<bool> SetStringIfAbsentAsync(string key, string value, TimeSpan timeToLive, CancellationToken ct = default)
            => Guard(() => inner.SetStringIfAbsentAsync(key, value, timeToLive, ct));

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
            => Guard(() => inner.DeleteAsync(key, ct));

        public Task<bool> DeleteIfValueMatchesAsync(string key, string expectedValue, CancellationToken ct = default)
            => Guard(() => inner.DeleteIfValueMatchesAsync(key, expectedValue, ct));

        public Task<bool> ExtendIfValueMatchesAsync(string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default)
            => Guard(() => inner.ExtendIfValueMatchesAsync(key, expectedValue, timeToLive, ct));

        public Task<FixedWindowPermit> IncrementFixedWindowAsync(string key, int permitLimit, TimeSpan window, CancellationToken ct = default)
            => Guard(() => inner.IncrementFixedWindowAsync(key, permitLimit, window, ct));

        public Task<bool> PingAsync(CancellationToken ct = default)
            => Guard(() => inner.PingAsync(ct));
    }
}
