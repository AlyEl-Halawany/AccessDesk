using Microsoft.EntityFrameworkCore;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Infrastructure.Persistence.Repositories;

public class AuditLogRepository : IAuditLogRepository
{
    private readonly AccessDeskDbContext _db;

    public AuditLogRepository(AccessDeskDbContext db)
    {
        _db = db;
    }

    public async Task AddAsync(AuditLog log, CancellationToken ct = default)
        => await _db.AuditLogs.AddAsync(log, ct);

    public async Task<IEnumerable<AuditLog>> SearchAsync(
        string? action = null,
        string? entityType = null,
        int? entityId = null,
        int? actorId = null,
        DateTime? from = null,
        DateTime? to = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        var query = BuildQuery(action, entityType, entityId, actorId, from, to)
            .Include(l => l.Actor);

        return await query
            .OrderByDescending(l => l.SequenceNumber)
            .ThenByDescending(l => l.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);
    }

    public async Task<int> CountAsync(
        string? action = null,
        string? entityType = null,
        int? entityId = null,
        int? actorId = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
        => await BuildQuery(action, entityType, entityId, actorId, from, to).CountAsync(ct);

    public async Task<AuditIntegrityReport> VerifyIntegrityAsync(CancellationToken ct = default)
    {
        var records = await _db.AuditLogs
            .AsNoTracking()
            .OrderBy(l => l.SequenceNumber)
            .ThenBy(l => l.Id)
            .ToListAsync(ct);

        return AuditChainVerifier.Verify(records);
    }

    public async Task SaveChangesAsync(CancellationToken ct = default)
        => await _db.SaveChangesAsync(ct);

    private IQueryable<AuditLog> BuildQuery(
        string? action,
        string? entityType,
        int? entityId,
        int? actorId,
        DateTime? from,
        DateTime? to)
    {
        var query = _db.AuditLogs.AsQueryable();

        if (!string.IsNullOrEmpty(action)) query = query.Where(l => l.Action.Contains(action));
        if (!string.IsNullOrEmpty(entityType)) query = query.Where(l => l.EntityType == entityType);
        if (entityId.HasValue) query = query.Where(l => l.EntityId == entityId);
        if (actorId.HasValue) query = query.Where(l => l.ActorId == actorId);
        if (from.HasValue) query = query.Where(l => l.Timestamp >= from.Value);
        if (to.HasValue) query = query.Where(l => l.Timestamp <= to.Value);

        return query;
    }
}
