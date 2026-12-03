using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Backfills rows created before audit hash chaining was introduced.
/// Called after migrations in every environment, before the API begins serving requests.
/// </summary>
public static class AuditLogChainInitializer
{
    public static async Task BackfillLegacyRowsAsync(
        AccessDeskDbContext db,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!await db.AuditLogs.AnyAsync(log => log.RecordHash == string.Empty, cancellationToken))
            return;

        if (!db.Database.IsRelational())
            throw new InvalidOperationException("Audit-chain backfill requires a relational database provider.");

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);

        if (!await db.AuditLogs.AnyAsync(log => log.RecordHash == string.Empty, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var logs = await db.AuditLogs
            .AsNoTracking()
            .OrderBy(log => log.SequenceNumber)
            .ThenBy(log => log.Id)
            .ToListAsync(cancellationToken);

        var previousHash = AuditLog.GenesisHash;
        long sequenceNumber = 1;
        foreach (var log in logs)
        {
            var outcome = string.IsNullOrEmpty(log.Outcome) ? AuditOutcomes.Success : log.Outcome;
            log.Outcome = outcome;
            log.SealChain(sequenceNumber, previousHash);

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE AuditLogs SET SequenceNumber = {sequenceNumber}, Outcome = {outcome}, PreviousHash = {log.PreviousHash}, RecordHash = {log.RecordHash} WHERE Id = {log.Id}",
                cancellationToken);

            previousHash = log.RecordHash;
            sequenceNumber++;
        }

        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Backfilled hash chain for {Count} legacy audit log record(s)", logs.Count);
    }
}
