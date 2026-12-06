using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Distributed;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Shared state that answers everything except writes to the session markers.
/// <para>
/// The markers are the publish a revocation makes once its rows are committed, so a store that
/// fails on them is the case that shows whether a completed revocation can be undone by the
/// store being down. Locking, token versions and reads keep working, which is what separates
/// "the publish failed" from "nothing works at all".
/// </para>
/// </summary>
public sealed class SessionMarkerFailingStore : IDistributedStateStore
{
    private const string SessionMarkerPrefix = "auth:session:";

    private readonly InMemoryDistributedStateStore _inner = new();

    /// <summary>How many session-marker writes were refused, so a test can tell the path ran.</summary>
    public int RefusedSessionMarkerWrites { get; private set; }

    public string BackendName => "in-memory (session markers unavailable)";

    public bool IsSharedAcrossProcesses => false;

    public Task<string?> GetStringAsync(string key, CancellationToken ct = default)
        => _inner.GetStringAsync(key, ct);

    public Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(
        IReadOnlyCollection<string> keys, CancellationToken ct = default)
        => _inner.GetStringsAsync(keys, ct);

    public Task SetStringAsync(
        string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        if (key.StartsWith(SessionMarkerPrefix, StringComparison.Ordinal))
        {
            RefusedSessionMarkerWrites++;
            throw new DistributedStateUnavailableException(
                "The session marker key space is unreachable.");
        }

        return _inner.SetStringAsync(key, value, timeToLive, ct);
    }

    public Task<bool> SetStringIfAbsentAsync(
        string key, string value, TimeSpan timeToLive, CancellationToken ct = default)
        => _inner.SetStringIfAbsentAsync(key, value, timeToLive, ct);

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
        => _inner.DeleteAsync(key, ct);

    public Task<bool> DeleteIfValueMatchesAsync(
        string key, string expectedValue, CancellationToken ct = default)
        => _inner.DeleteIfValueMatchesAsync(key, expectedValue, ct);

    public Task<bool> ExtendIfValueMatchesAsync(
        string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default)
        => _inner.ExtendIfValueMatchesAsync(key, expectedValue, timeToLive, ct);

    public Task<FixedWindowPermit> IncrementFixedWindowAsync(
        string key, int permitLimit, TimeSpan window, CancellationToken ct = default)
        => _inner.IncrementFixedWindowAsync(key, permitLimit, window, ct);

    public Task<bool> PingAsync(CancellationToken ct = default) => _inner.PingAsync(ct);
}
