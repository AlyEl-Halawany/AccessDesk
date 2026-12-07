using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Events;
using AccessDesk.Infrastructure.Distributed;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// The main EF Core database context. Enforces append-only AuditLogs and
/// seals hash-chained audit rows atomically before persisting.
/// <para>
/// The chain is sealed under a lease on a shared lock, not a process-local semaphore, and the
/// lease is held until the write commits. See <see cref="AuditChainSession"/>.
/// </para>
/// </summary>
public class AccessDeskDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, int>, IAuditChainLeaseOwner
{
    private static readonly TimeSpan DefaultAuditChainAcquireTimeout = TimeSpan.FromSeconds(10);

    private readonly AuditChainSession _auditChain;

    /// <summary>
    /// Constructor for contexts built by hand in tests. The default gate is process-local, so a
    /// hand-built context is safe on its own but is not a multi-instance configuration; the
    /// container-built context takes the configured gate instead.
    /// </summary>
    public AccessDeskDbContext(DbContextOptions<AccessDeskDbContext> options)
        : this(options, DefaultAuditChainGate, Options.Create(new DistributedStateOptions()))
    {
    }

    public AccessDeskDbContext(
        DbContextOptions<AccessDeskDbContext> options,
        IAuditChainGate auditChainGate,
        IOptions<DistributedStateOptions> stateOptions)
        : base(options)
    {
        _auditChain = new AuditChainSession(
            auditChainGate,
            TimeSpan.FromSeconds(Math.Max(stateOptions.Value.AuditChainAcquireTimeoutSeconds, 1)));
    }

    private static IAuditChainGate DefaultAuditChainGate { get; } = new DistributedAuditChainGate(
        InMemoryDistributedStateStore.Shared,
        new DistributedStateOptions(),
        NullLogger<DistributedAuditChainGate>.Instance);

    public DbSet<Domain.Entities.Application> Applications => Set<Domain.Entities.Application>();
    public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<SodConflict> SodConflicts => Set<SodConflict>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AccessReview> AccessReviews => Set<AccessReview>();
    public DbSet<AccessReviewItem> AccessReviewItems => Set<AccessReviewItem>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<OutboxDeliveryReceipt> OutboxDeliveryReceipts => Set<OutboxDeliveryReceipt>();
    public DbSet<ProvisioningTarget> ProvisioningTargets => Set<ProvisioningTarget>();
    public DbSet<ProvisionedIdentity> ProvisionedIdentities => Set<ProvisionedIdentity>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsureAuditLogsAppendOnly();
        return _auditChain.SaveChanges(this, () => base.SaveChanges(acceptAllChangesOnSuccess));
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnsureAuditLogsAppendOnly();
        return _auditChain.SaveChangesAsync(
            this, () => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken), cancellationToken);
    }

    public Task ReleaseAuditChainLeaseAsync() => _auditChain.ReleaseAuditChainLeaseAsync();

    public override void Dispose()
    {
        _auditChain.ReleaseAuditChainLeaseAsync().GetAwaiter().GetResult();
        base.Dispose();
    }

    public override async ValueTask DisposeAsync()
    {
        await _auditChain.ReleaseAuditChainLeaseAsync();
        await base.DisposeAsync();
    }

    private void EnsureAuditLogsAppendOnly()
    {
        if (ChangeTracker.Entries<AuditLog>().Any(entry =>
                entry.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit log entries are append-only and cannot be modified or deleted.");
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            if (typeof(IHasDomainEvents).IsAssignableFrom(entityType.ClrType))
            {
                builder.Entity(entityType.ClrType).Ignore(nameof(IHasDomainEvents.DomainEvents));
            }
        }

        builder.ApplyConfigurationsFromAssembly(typeof(AccessDeskDbContext).Assembly);
    }
}
