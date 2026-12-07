using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// A context that maps just the access request and the expiry claim, so the real
/// <see cref="EfAccessRequestExpiryStore"/> can run against a real relational engine - real
/// transactions, a real conditional UPDATE - on a machine with no SQL Server.
/// </summary>
public sealed class ExpiryProbeContext : DbContext
{
    public ExpiryProbeContext(DbContextOptions<ExpiryProbeContext> options) : base(options) { }

    public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<AccessRequest>(entity =>
        {
            entity.ToTable("AccessRequests");
            entity.HasKey(r => r.Id);
            entity.Ignore(r => r.RowVersion);
            entity.Ignore(r => r.ExpiresAt);
            entity.Ignore(r => r.Requester);
            entity.Ignore(r => r.Application);
            entity.Ignore(r => r.ManagerApprover);
            entity.Ignore(r => r.OwnerApprover);
            entity.Ignore(r => r.AuditLogs);
            entity.Property(r => r.Status).HasConversion<string>().HasMaxLength(50);
            entity.Property(r => r.RequestedLevel).HasConversion<string>().HasMaxLength(20);
            entity.Property(r => r.Justification).HasMaxLength(2000);
            entity.Property(r => r.ExpiryClaimedBy).HasMaxLength(100);
        });
    }
}

/// <summary>
/// The claim that makes expiration safe across instances, against a real relational engine.
/// Two instances run the expiry worker, so both read the same candidate list; the claim is what
/// stops them expiring one grant twice.
/// </summary>
public class ExpiryClaimTransactionTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private DbContextOptions<ExpiryProbeContext> _options = null!;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<ExpiryProbeContext>().UseSqlite(_connection).Options;

        await using var db = new ExpiryProbeContext(_options);
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private async Task<int> SeedGrantAsync(RequestStatus status = RequestStatus.Approved)
    {
        await using var db = new ExpiryProbeContext(_options);
        var request = AccessRequest.Create(
            requesterId: 4,
            applicationId: 1,
            AccessLevel.Read,
            "Expiry claim probe grant that has already run out of time.",
            durationDays: 1);
        request.ApproveByManager(2);
        request.ApproveByOwner(3);

        if (status != RequestStatus.Approved)
            request.Cancel();

        db.AccessRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private async Task<AccessRequest> ReadAsync(int id)
    {
        await using var db = new ExpiryProbeContext(_options);
        return await db.AccessRequests.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    [Fact]
    public async Task A_grant_claimed_by_one_worker_cannot_be_claimed_by_another()
    {
        var id = await SeedGrantAsync();
        var now = DateTime.UtcNow;

        await using var firstContext = new ExpiryProbeContext(_options);
        await using var secondContext = new ExpiryProbeContext(_options);
        var first = new EfAccessRequestExpiryStore(firstContext);
        var second = new EfAccessRequestExpiryStore(secondContext);

        (await first.TryClaimAsync(id, "worker-a", now, Lease)).Should().BeTrue();
        (await second.TryClaimAsync(id, "worker-b", now, Lease))
            .Should().BeFalse("worker-a holds a live claim on the only expired grant");

        var grant = await ReadAsync(id);
        grant.ExpiryClaimedBy.Should().Be("worker-a");
        grant.ExpiryClaimedUntil.Should().Be(now.Add(Lease));
    }

    [Fact]
    public async Task A_claim_that_lapsed_can_be_taken_by_another_worker()
    {
        var id = await SeedGrantAsync();
        var now = DateTime.UtcNow;

        await using var firstContext = new ExpiryProbeContext(_options);
        (await new EfAccessRequestExpiryStore(firstContext).TryClaimAsync(id, "worker-a", now, Lease))
            .Should().BeTrue();

        await using var secondContext = new ExpiryProbeContext(_options);
        var second = new EfAccessRequestExpiryStore(secondContext);

        (await second.TryClaimAsync(id, "worker-b", now.Add(Lease).AddSeconds(1), Lease))
            .Should().BeTrue("a worker that died mid-item must not strand the grant");
        (await ReadAsync(id)).ExpiryClaimedBy.Should().Be("worker-b");
    }

    [Fact]
    public async Task A_grant_that_is_no_longer_approved_cannot_be_claimed()
    {
        var id = await SeedGrantAsync(RequestStatus.Cancelled);

        await using var context = new ExpiryProbeContext(_options);
        (await new EfAccessRequestExpiryStore(context).TryClaimAsync(id, "worker-a", DateTime.UtcNow, Lease))
            .Should().BeFalse("only an approved grant can be expired");
    }

    [Fact]
    public async Task Releasing_a_claim_frees_the_grant_for_the_next_cycle_and_only_for_the_holder()
    {
        var id = await SeedGrantAsync();
        var now = DateTime.UtcNow;

        await using var firstContext = new ExpiryProbeContext(_options);
        var first = new EfAccessRequestExpiryStore(firstContext);
        (await first.TryClaimAsync(id, "worker-a", now, Lease)).Should().BeTrue();

        // A worker that does not hold the claim cannot release it.
        await using var intruderContext = new ExpiryProbeContext(_options);
        await new EfAccessRequestExpiryStore(intruderContext).ReleaseAsync(id, "worker-b");
        (await ReadAsync(id)).ExpiryClaimedBy.Should().Be("worker-a");

        await first.ReleaseAsync(id, "worker-a");
        (await ReadAsync(id)).ExpiryClaimedBy.Should().BeNull();

        await using var secondContext = new ExpiryProbeContext(_options);
        (await new EfAccessRequestExpiryStore(secondContext).TryClaimAsync(id, "worker-b", now, Lease))
            .Should().BeTrue();
    }
}
