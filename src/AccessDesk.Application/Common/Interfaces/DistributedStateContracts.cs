namespace AccessDesk.Application.Common.Interfaces;

/// <summary>
/// The outcome of one increment against a fixed-window counter.
/// </summary>
/// <param name="IsPermitted">Whether the request is inside the window budget.</param>
/// <param name="Count">The counter value after this increment, across every instance.</param>
/// <param name="RetryAfter">How long until the window resets.</param>
public readonly record struct FixedWindowPermit(bool IsPermitted, long Count, TimeSpan RetryAfter);

/// <summary>
/// State that has to be correct when more than one API instance is serving traffic: token
/// revocation versions, rate-limit counters and the audit-chain lock.
/// <para>
/// The primitives are the ones the API needs, not a general cache: an atomic
/// compare-and-delete, an atomic compare-and-extend, and an atomic fixed-window increment.
/// Each one is a single round trip on the backing store, because that is the only way two
/// processes can agree on the result.
/// </para>
/// <para>
/// Redis implements this in deployment. <c>InMemoryDistributedStateStore</c> implements the
/// same contract for a single instance (development, tests, and a deployment that has not
/// been given a Redis connection yet). It is correct, but its state dies with the process, so
/// <see cref="IsSharedAcrossProcesses"/> is false and readiness reports that the instance
/// cannot be scaled out.
/// </para>
/// </summary>
public interface IDistributedStateStore
{
    /// <summary>"redis" or "in-memory"; surfaced on the readiness payload.</summary>
    string BackendName { get; }

    /// <summary>
    /// True only when the store is reachable by every instance. False means the state is
    /// process-local, so revocation, rate limiting and audit sequencing only hold for one
    /// instance.
    /// </summary>
    bool IsSharedAcrossProcesses { get; }

    Task<string?> GetStringAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Reads several keys in one round trip, so a caller that needs more than one answer per
    /// request does not pay one round trip per answer. Every requested key is present in the
    /// result; the value is null when the key does not exist.
    /// </summary>
    Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(
        IReadOnlyCollection<string> keys, CancellationToken ct = default);

    Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default);

    /// <summary>Sets the key only when it does not already exist. This is lock acquisition.</summary>
    Task<bool> SetStringIfAbsentAsync(string key, string value, TimeSpan timeToLive, CancellationToken ct = default);

    Task<bool> DeleteAsync(string key, CancellationToken ct = default);

    /// <summary>Deletes the key only if it still holds <paramref name="expectedValue"/>.</summary>
    Task<bool> DeleteIfValueMatchesAsync(string key, string expectedValue, CancellationToken ct = default);

    /// <summary>Extends the key's lifetime only if it still holds <paramref name="expectedValue"/>.</summary>
    Task<bool> ExtendIfValueMatchesAsync(string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default);

    /// <summary>
    /// Increments a fixed-window counter atomically, starting the window on the first
    /// increment. Every instance calling with the same key shares one budget.
    /// </summary>
    Task<FixedWindowPermit> IncrementFixedWindowAsync(
        string key, int permitLimit, TimeSpan window, CancellationToken ct = default);

    /// <summary>Round-trip check used by the readiness probe.</summary>
    Task<bool> PingAsync(CancellationToken ct = default);
}

/// <summary>
/// Raised when shared state cannot be reached and the operation cannot be served correctly
/// without it. Callers fail closed rather than fall back to process-local behaviour.
/// </summary>
public sealed class DistributedStateUnavailableException : Exception
{
    public DistributedStateUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

/// <summary>
/// Exclusive right to append to the audit hash chain. It is held across the whole
/// read-head / seal / write / commit sequence, so two instances cannot interleave and hand out
/// the same sequence number or link the same predecessor.
/// </summary>
public interface IAuditChainGate
{
    /// <summary>
    /// Acquires the gate, or throws <see cref="DistributedStateUnavailableException"/> when it
    /// cannot be acquired within <paramref name="timeout"/>. Dispose the result to release.
    /// </summary>
    Task<IAsyncDisposable> AcquireAsync(TimeSpan timeout, CancellationToken ct = default);
}
