namespace AccessDesk.Infrastructure.Observability;

/// <summary>Knobs for the observability surface that are not per-request.</summary>
public sealed class ObservabilityOptions
{
    public const string SectionName = "Observability";

    /// <summary>
    /// How long the readiness probe waits for the audit chain lease before calling the append
    /// path blocked. Long enough that a healthy write in flight is not mistaken for a hung one,
    /// short enough that a readiness endpoint still answers.
    /// </summary>
    public int AuditChainProbeTimeoutSeconds { get; set; } = 2;

    /// <summary>
    /// How often the active session count is refreshed for the gauge. A scrape reads the last
    /// value, so scraping never runs a query against the database.
    /// </summary>
    public int SessionCountRefreshSeconds { get; set; } = 30;
}

/// <summary>
/// What the last audit chain verification found, so readiness and an operator can see it
/// without asking the endpoint again.
/// <para>
/// A broken chain is not an availability failure: appends still work, and taking the instance
/// out of rotation would not repair a hash. It is reported as Degraded here and as a counter
/// on <c>/metrics</c>, and the alert on that counter is what wakes someone.
/// </para>
/// </summary>
public sealed class AuditChainState
{
    private readonly object _gate = new();

    public DateTime? LastVerifiedAt { get; private set; }

    public bool? LastVerificationValid { get; private set; }

    public long? BrokenAtSequenceNumber { get; private set; }

    public string? LastVerificationReason { get; private set; }

    public void RecordVerification(bool isValid, long? brokenAtSequenceNumber, string? reason)
    {
        lock (_gate)
        {
            LastVerifiedAt = DateTime.UtcNow;
            LastVerificationValid = isValid;
            BrokenAtSequenceNumber = brokenAtSequenceNumber;
            LastVerificationReason = reason;
        }
    }
}
