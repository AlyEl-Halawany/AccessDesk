using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Distributed;

/// <summary>
/// Settings for the shared state that keeps several API instances consistent: token
/// revocation versions, rate-limit counters and the audit-chain lock.
/// </summary>
public sealed class DistributedStateOptions
{
    public const string SectionName = "DistributedState";

    /// <summary>
    /// Redis connection string, for example <c>localhost:6379</c> or
    /// <c>redis:6379,password=...,ssl=false</c>. Empty means the instance runs with
    /// process-local state and must not be scaled out.
    /// </summary>
    public string RedisConnectionString { get; set; } = string.Empty;

    /// <summary>Prefix applied to every key so one Redis database can host several deployments.</summary>
    public string KeyPrefix { get; set; } = "accessdesk:";

    /// <summary>
    /// Lease on the audit-chain lock. It is renewed while held, so this only has to outlive a
    /// renewal round trip, not the whole transaction.
    /// </summary>
    public int AuditChainLeaseSeconds { get; set; } = 30;

    /// <summary>How long a writer waits for the audit-chain lock before failing closed.</summary>
    public int AuditChainAcquireTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Lifetime of a cached token-version entry. SQL Server stays the durable backstop, so an
    /// expired entry costs one query, not a lost revocation.
    /// </summary>
    public int TokenRevocationEntryTtlMinutes { get; set; } = 60 * 24;
}
