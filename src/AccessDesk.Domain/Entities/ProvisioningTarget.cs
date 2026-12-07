using AccessDesk.Domain.Common;
using AccessDesk.Domain.Exceptions;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// One downstream system AccessDesk provisions people into over SCIM 2.0.
///
/// The target owns no credentials. <see cref="CredentialReference"/> names the configuration
/// entry that holds the bearer token (an environment variable or a secret store key), so a
/// database dump cannot be replayed against a live target and rotating the token needs no
/// migration.
/// </summary>
public class ProvisioningTarget : BaseEntity
{
    public const int MaxNameLength = 120;
    public const int MaxBaseUrlLength = 500;
    public const int MaxGroupNameLength = 200;

    public string Name { get; set; } = string.Empty;

    /// <summary>The application this target carries access for.</summary>
    public int ApplicationId { get; set; }
    public Application Application { get; set; } = null!;

    /// <summary>Base URI of the target's SCIM 2.0 endpoint, for example <c>https://id.example.com/scim/v2</c>.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Name of the configuration entry that holds the bearer token, for example
    /// <c>Scim:Targets:Payroll:Token</c>. Null means the target accepts anonymous calls, which
    /// only a test double should.
    /// </summary>
    public string? CredentialReference { get; set; }

    /// <summary>The group in the target that represents access to <see cref="Application"/>.</summary>
    public string GroupDisplayName { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    /// <summary>When reconciliation last compared intended state to what the target actually has.</summary>
    public DateTime? LastReconciledAt { get; set; }

    /// <summary>How many drift findings that pass reported. Zero means the target matched.</summary>
    public int LastDriftCount { get; set; }

    /// <summary>
    /// Validates the shape of a target before it is used. Called by the API on create and by the
    /// provisioning handler before it makes a call, because a malformed base URL that reaches the
    /// handler would fail every message for that target and dead-letter the queue.
    /// </summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new DomainException("A provisioning target needs a name.");
        if (Name.Length > MaxNameLength)
            throw new DomainException($"A provisioning target name cannot exceed {MaxNameLength} characters.");
        if (string.IsNullOrWhiteSpace(BaseUrl))
            throw new DomainException("A provisioning target needs a SCIM base URL.");
        if (BaseUrl.Length > MaxBaseUrlLength)
            throw new DomainException($"A SCIM base URL cannot exceed {MaxBaseUrlLength} characters.");
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new DomainException("A SCIM base URL must be an absolute http or https URL.");
        if (string.IsNullOrWhiteSpace(GroupDisplayName))
            throw new DomainException("A provisioning target needs the group that carries its access.");
        if (GroupDisplayName.Length > MaxGroupNameLength)
            throw new DomainException($"A group name cannot exceed {MaxGroupNameLength} characters.");
    }

    public void Disable()
    {
        IsEnabled = false;
        Touch();
    }

    public void RecordReconciliation(DateTime at, int driftCount)
    {
        LastReconciledAt = at;
        LastDriftCount = driftCount;
        Touch();
    }
}

/// <summary>
/// What AccessDesk last saw in one target for one person, and the last operation it successfully
/// applied there.
///
/// This row is the idempotency ledger. <see cref="LastOperationKey"/> is derived from the event
/// that asked for the change, not from the delivery attempt, so a retried message finds its own
/// key already recorded and stops instead of provisioning twice. The observed columns are the
/// left-hand side of reconciliation: they are what the target said, never what we hoped it said.
/// </summary>
public class ProvisionedIdentity : BaseEntity
{
    public const int MaxExternalIdLength = 200;
    public const int MaxUserNameLength = 320;
    public const int MaxObservedGroupsLength = 2000;
    public const int MaxOperationKeyLength = 300;
    public const int MaxErrorLength = 1000;

    public int UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;

    public int ProvisioningTargetId { get; set; }
    public ProvisioningTarget ProvisioningTarget { get; set; } = null!;

    /// <summary>The target's own identifier for the person. Null until the first successful call.</summary>
    public string? ExternalId { get; set; }

    /// <summary>The natural key we provision with, and the filter reconciliation looks the person up by.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>What the target reported for <c>active</c> the last time we read it.</summary>
    public bool ObservedActive { get; set; }

    /// <summary>Comma-separated group display names the target reported, sorted, for stable comparison.</summary>
    public string ObservedGroups { get; set; } = string.Empty;

    public DateTime? ObservedAt { get; set; }

    /// <summary>The idempotency key of the last operation this target accepted.</summary>
    public string? LastOperationKey { get; set; }

    public Enums.ProvisioningOperation? LastOperation { get; set; }
    public DateTime? LastAppliedAt { get; set; }

    /// <summary>The last failure, kept so an operator can see why a person did not land.</summary>
    public string? LastError { get; set; }

    /// <summary>True when this exact operation has already been applied, so a retry must not repeat it.</summary>
    public bool HasApplied(string idempotencyKey) =>
        !string.IsNullOrEmpty(LastOperationKey)
        && string.Equals(LastOperationKey, idempotencyKey, StringComparison.Ordinal);

    public void RecordApplied(
        Enums.ProvisioningOperation operation,
        string idempotencyKey,
        string? externalId,
        bool observedActive,
        IEnumerable<string> observedGroups,
        DateTime at)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new DomainException("A provisioning operation needs an idempotency key.");
        if (idempotencyKey.Length > MaxOperationKeyLength)
            throw new DomainException($"An idempotency key cannot exceed {MaxOperationKeyLength} characters.");

        LastOperation = operation;
        LastOperationKey = idempotencyKey;
        LastAppliedAt = at;
        LastError = null;

        if (!string.IsNullOrWhiteSpace(externalId))
            ExternalId = Truncate(externalId, MaxExternalIdLength);

        RecordObserved(observedActive, observedGroups, at);
    }

    /// <summary>
    /// Stores what the target reported. Reconciliation writes this even when no operation was
    /// applied, because the point of the pass is to record the difference, not to close it.
    /// </summary>
    public void RecordObserved(bool active, IEnumerable<string> groups, DateTime at)
    {
        ObservedActive = active;
        ObservedGroups = Truncate(
            string.Join(',', groups.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).OrderBy(g => g, StringComparer.Ordinal)),
            MaxObservedGroupsLength);
        ObservedAt = at;
        Touch();
    }

    public void RecordFailure(string error)
    {
        LastError = Truncate(error, MaxErrorLength);
        Touch();
    }

    public IReadOnlyList<string> ObservedGroupList() =>
        string.IsNullOrEmpty(ObservedGroups)
            ? []
            : ObservedGroups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
