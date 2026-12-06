using Microsoft.EntityFrameworkCore;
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

        if (records.Count == 0)
            return new AuditIntegrityReport(true, 0, null, null, null);

        long expectedSequence = 1;
        string expectedPreviousHash = AuditLog.GenesisHash;
        // Rows sealed before the v2 canonical format still verify against the legacy payload,
        // but only up to the first v2 row: from there on a legacy hash is not accepted, so a
        // field-boundary forgery cannot hide in the part of the chain written after the fix.
        var legacyFormatAllowed = true;
        var legacyFormatRecords = 0;

        foreach (var record in records)
        {
            if (record.SequenceNumber != expectedSequence)
            {
                return new AuditIntegrityReport(
                    false,
                    records.Count,
                    record.Id,
                    record.SequenceNumber,
                    $"Sequence gap or reordering detected: expected {expectedSequence}, found {record.SequenceNumber}.");
            }

            if (!string.Equals(record.PreviousHash, expectedPreviousHash, StringComparison.Ordinal))
            {
                return new AuditIntegrityReport(
                    false,
                    records.Count,
                    record.Id,
                    record.SequenceNumber,
                    "PreviousHash mismatch detected (possible deletion or reordering).");
            }

            if (string.Equals(record.RecordHash, record.ComputeHash(), StringComparison.Ordinal))
            {
                legacyFormatAllowed = false;
            }
            else if (legacyFormatAllowed
                     && string.Equals(record.RecordHash, record.ComputeLegacyHash(), StringComparison.Ordinal))
            {
                legacyFormatRecords++;
            }
            else
            {
                return new AuditIntegrityReport(
                    false,
                    records.Count,
                    record.Id,
                    record.SequenceNumber,
                    "RecordHash mismatch detected (audit payload was modified after creation).");
            }

            expectedSequence++;
            expectedPreviousHash = record.RecordHash;
        }

        return new AuditIntegrityReport(true, records.Count, null, null, null, legacyFormatRecords);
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
