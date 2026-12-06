using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Domain.Common;

/// <summary>
/// Walks a hash chain and reports the first place it breaks: a sequence gap, a predecessor
/// link that does not match, or a record whose hash no longer matches its payload.
/// <para>
/// It is a pure function over the rows so the same check runs wherever the chain is read,
/// including against a database that is not the production one.
/// </para>
/// </summary>
public static class AuditChainVerifier
{
    /// <summary>
    /// Verifies rows that are already ordered by sequence number.
    /// </summary>
    public static AuditIntegrityReport Verify(IReadOnlyList<AuditLog> orderedRecords)
    {
        if (orderedRecords.Count == 0)
            return new AuditIntegrityReport(true, 0, null, null, null);

        long expectedSequence = 1;
        var expectedPreviousHash = AuditLog.GenesisHash;
        // Rows sealed before the v2 canonical format still verify against the legacy payload,
        // but only up to the first v2 row: from there on a legacy hash is not accepted, so a
        // field-boundary forgery cannot hide in the part of the chain written after the fix.
        var legacyFormatAllowed = true;
        var legacyFormatRecords = 0;

        foreach (var record in orderedRecords)
        {
            if (record.SequenceNumber != expectedSequence)
            {
                return new AuditIntegrityReport(
                    false,
                    orderedRecords.Count,
                    record.Id,
                    record.SequenceNumber,
                    $"Sequence gap or reordering detected: expected {expectedSequence}, found {record.SequenceNumber}.");
            }

            if (!string.Equals(record.PreviousHash, expectedPreviousHash, StringComparison.Ordinal))
            {
                return new AuditIntegrityReport(
                    false,
                    orderedRecords.Count,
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
                    orderedRecords.Count,
                    record.Id,
                    record.SequenceNumber,
                    "RecordHash mismatch detected (audit payload was modified after creation).");
            }

            expectedSequence++;
            expectedPreviousHash = record.RecordHash;
        }

        return new AuditIntegrityReport(true, orderedRecords.Count, null, null, null, legacyFormatRecords);
    }
}
