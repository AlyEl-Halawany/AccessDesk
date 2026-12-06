using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Constants;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// An append-only, hash-chained record of security-relevant actions.
/// Every record hashes its canonical payload plus the previous record's hash,
/// enabling tamper detection for modified, deleted, or reordered rows.
///
/// NOTE: Hash chaining provides tamper evidence, not absolute immutability against
/// a privileged DBA who controls the database and rewrites the full chain.
/// </summary>
public class AuditLog : BaseEntity
{
    public const string GenesisHash = "GENESIS";

    /// <summary>
    /// Canonical payload format for every record sealed from now on. v2 length-prefixes each
    /// field, so a separator inside free text can no longer shift the field boundaries.
    /// </summary>
    public const string HashFormatV2 = "v2";

    /// <summary>Who performed the action. Null means a system/background process did it.</summary>
    public int? ActorId { get; set; }
    public ApplicationUser? Actor { get; set; }

    /// <summary>The name of the action, e.g. "AccessRequest.ApprovedByOwner".</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The type of entity that was changed, e.g. "AccessRequest".</summary>
    public string EntityType { get; set; } = string.Empty;

    /// <summary>The ID of the entity that was changed.</summary>
    public int EntityId { get; set; }

    /// <summary>Outcome of the audited action: Success, Failure, or Blocked.</summary>
    public string Outcome { get; set; } = AuditOutcomes.Success;

    /// <summary>HTTP/background correlation ID linking related events.</summary>
    public string? CorrelationId { get; set; }

    /// <summary>Snapshot of the entity state before the change.</summary>
    public string? OldValues { get; set; }

    /// <summary>Snapshot of the entity state after the change.</summary>
    public string? NewValues { get; set; }

    /// <summary>Extra context, e.g. rejection reason or policy decision.</summary>
    public string? Details { get; set; }

    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>Monotonic chain sequence number (1-based).</summary>
    public long SequenceNumber { get; set; }

    /// <summary>RecordHash of the preceding audit row (or GENESIS for the first entry).</summary>
    public string PreviousHash { get; set; } = GenesisHash;

    /// <summary>SHA-256 hex digest of the canonical payload + PreviousHash.</summary>
    public string RecordHash { get; set; } = string.Empty;

    // Optional: link to the specific access request being acted on
    public int? AccessRequestId { get; set; }
    public AccessRequest? AccessRequest { get; set; }

    /// <summary>Factory method so callers provide required fields consistently.</summary>
    public static AuditLog Create(
        string action,
        string entityType,
        int entityId,
        int? actorId = null,
        string? details = null,
        string? oldValues = null,
        string? newValues = null,
        int? accessRequestId = null,
        string outcome = AuditOutcomes.Success,
        string? correlationId = null)
    {
        var log = new AuditLog
        {
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            ActorId = actorId,
            Outcome = outcome,
            CorrelationId = correlationId,
            Details = details,
            OldValues = oldValues,
            NewValues = newValues,
            AccessRequestId = accessRequestId,
            Timestamp = DateTime.UtcNow
        };
        return log;
    }

    public void SealChain(long sequenceNumber, string previousHash)
    {
        SequenceNumber = sequenceNumber;
        PreviousHash = string.IsNullOrEmpty(previousHash) ? GenesisHash : previousHash;
        RecordHash = ComputeHash();
    }

    /// <summary>
    /// Hash of this record in the current canonical format.
    /// </summary>
    public string ComputeHash()
    {
        var builder = new StringBuilder();
        builder.Append(HashFormatV2).Append(';');

        AppendField(builder, SequenceNumber.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, CanonicalTimestamp());
        AppendField(builder, ActorId?.ToString(CultureInfo.InvariantCulture) ?? "system");
        AppendField(builder, Action);
        AppendField(builder, EntityType);
        AppendField(builder, EntityId.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, Outcome);
        AppendField(builder, CorrelationId);
        AppendField(builder, OldValues);
        AppendField(builder, NewValues);
        AppendField(builder, Details);
        AppendField(builder, AccessRequestId?.ToString(CultureInfo.InvariantCulture));
        AppendField(builder, PreviousHash);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>
    /// Hash of this record in the pre-v2 canonical format, where fields were joined with '|'
    /// and never escaped. A '|' inside a free-text field therefore shifted every following
    /// boundary, so two different payloads could hash the same. Kept only so records sealed
    /// before the format change can still be verified.
    /// </summary>
    public string ComputeLegacyHash()
    {
        var canonical = string.Join("|",
            SequenceNumber.ToString(CultureInfo.InvariantCulture),
            CanonicalTimestamp(),
            ActorId?.ToString(CultureInfo.InvariantCulture) ?? "system",
            Action,
            EntityType,
            EntityId.ToString(CultureInfo.InvariantCulture),
            Outcome,
            CorrelationId ?? string.Empty,
            OldValues ?? string.Empty,
            NewValues ?? string.Empty,
            Details ?? string.Empty,
            AccessRequestId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            PreviousHash);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private string CanonicalTimestamp()
    {
        var utcTimestamp = Timestamp.Kind == DateTimeKind.Local
            ? Timestamp.ToUniversalTime()
            : DateTime.SpecifyKind(Timestamp, DateTimeKind.Utc);
        return utcTimestamp.ToString("O", CultureInfo.InvariantCulture);
    }

    private static void AppendField(StringBuilder builder, string? value)
    {
        var text = value ?? string.Empty;
        builder.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text);
    }
}
