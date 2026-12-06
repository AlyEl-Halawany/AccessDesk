using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Events;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// The main EF Core database context. Enforces append-only AuditLogs and
/// seals hash-chained audit rows atomically before persisting.
/// </summary>
public class AccessDeskDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, int>
{
    private static readonly SemaphoreSlim AuditChainGate = new(1, 1);

    public AccessDeskDbContext(DbContextOptions<AccessDeskDbContext> options) : base(options) { }

    public DbSet<Domain.Entities.Application> Applications => Set<Domain.Entities.Application>();
    public DbSet<AccessRequest> AccessRequests => Set<AccessRequest>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<SodConflict> SodConflicts => Set<SodConflict>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AccessReview> AccessReviews => Set<AccessReview>();
    public DbSet<AccessReviewItem> AccessReviewItems => Set<AccessReviewItem>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<OutboxDeliveryReceipt> OutboxDeliveryReceipts => Set<OutboxDeliveryReceipt>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsureAuditLogsAppendOnly();
        SealPendingAuditLogsSync();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnsureAuditLogsAppendOnly();

        var pendingAudits = ChangeTracker.Entries<AuditLog>()
            .Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity)
            .ToList();

        if (pendingAudits.Count == 0)
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        await AuditChainGate.WaitAsync(cancellationToken);
        try
        {
            var last = await AuditLogs
                .AsNoTracking()
                .OrderByDescending(a => a.SequenceNumber)
                .ThenByDescending(a => a.Id)
                .Select(a => new { a.SequenceNumber, a.RecordHash })
                .FirstOrDefaultAsync(cancellationToken);

            long nextSeq = (last?.SequenceNumber ?? 0) + 1;
            string prevHash = last?.RecordHash ?? AuditLog.GenesisHash;

            foreach (var log in pendingAudits)
            {
                log.SealChain(nextSeq, prevHash);
                nextSeq++;
                prevHash = log.RecordHash;
            }

            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        finally
        {
            AuditChainGate.Release();
        }
    }

    private void SealPendingAuditLogsSync()
    {
        var pendingAudits = ChangeTracker.Entries<AuditLog>()
            .Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity)
            .ToList();

        if (pendingAudits.Count == 0) return;

        AuditChainGate.Wait();
        try
        {
            var last = AuditLogs
                .AsNoTracking()
                .OrderByDescending(a => a.SequenceNumber)
                .ThenByDescending(a => a.Id)
                .Select(a => new { a.SequenceNumber, a.RecordHash })
                .FirstOrDefault();

            long nextSeq = (last?.SequenceNumber ?? 0) + 1;
            string prevHash = last?.RecordHash ?? AuditLog.GenesisHash;

            foreach (var log in pendingAudits)
            {
                log.SealChain(nextSeq, prevHash);
                nextSeq++;
                prevHash = log.RecordHash;
            }
        }
        finally
        {
            AuditChainGate.Release();
        }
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
