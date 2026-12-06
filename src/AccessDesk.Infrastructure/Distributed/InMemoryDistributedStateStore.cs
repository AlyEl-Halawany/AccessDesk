using System.Globalization;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Distributed;

/// <summary>
/// In-process implementation of <see cref="IDistributedStateStore"/>.
/// <para>
/// It exists for two reasons. A deployment without a Redis connection still needs revocation,
/// rate limiting and audit sequencing to work correctly for the single instance it runs, and
/// the tests need a backing store that can be shared by two independent service containers
/// without a Redis server on the machine.
/// </para>
/// <para>
/// Every operation runs under one lock. That is deliberate: it mirrors Redis executing each
/// command to completion before starting the next, so the atomicity the callers rely on is
/// real here too, and it keeps the implementation small enough to be obviously correct.
/// </para>
/// <para>
/// The state is process-local. Two processes each get their own copy, which is why
/// <see cref="IsSharedAcrossProcesses"/> is false.
/// </para>
/// </summary>
public sealed class InMemoryDistributedStateStore : IDistributedStateStore
{
    private sealed class Entry
    {
        public string Value = string.Empty;
        public DateTime ExpiresAt = DateTime.MaxValue;
    }

    /// <summary>
    /// Process-wide instance used when nothing else is registered: contexts constructed by
    /// hand in tests, and the default for a deployment with no Redis.
    /// </summary>
    public static InMemoryDistributedStateStore Shared { get; } = new();

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public string BackendName => "in-memory";

    public bool IsSharedAcrossProcesses => false;

    public Task<string?> GetStringAsync(string key, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var entry = Read(key);
            return Task.FromResult(entry?.Value);
        }
    }

    public Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(
        IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, string?>(keys.Count, StringComparer.Ordinal);
            foreach (var key in keys)
                result[key] = Read(key)?.Value;

            return Task.FromResult<IReadOnlyDictionary<string, string?>>(result);
        }
    }

    public Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _entries[key] = new Entry
            {
                Value = value,
                ExpiresAt = timeToLive is { } ttl ? DateTime.UtcNow + ttl : DateTime.MaxValue
            };
            return Task.CompletedTask;
        }
    }

    public Task<bool> SetStringIfAbsentAsync(string key, string value, TimeSpan timeToLive, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Read(key) is not null)
                return Task.FromResult(false);

            _entries[key] = new Entry { Value = value, ExpiresAt = DateTime.UtcNow + timeToLive };
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_entries.Remove(key));
    }

    public Task<bool> DeleteIfValueMatchesAsync(string key, string expectedValue, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var entry = Read(key);
            if (entry is null || !string.Equals(entry.Value, expectedValue, StringComparison.Ordinal))
                return Task.FromResult(false);

            _entries.Remove(key);
            return Task.FromResult(true);
        }
    }

    public Task<bool> ExtendIfValueMatchesAsync(string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var entry = Read(key);
            if (entry is null || !string.Equals(entry.Value, expectedValue, StringComparison.Ordinal))
                return Task.FromResult(false);

            entry.ExpiresAt = DateTime.UtcNow + timeToLive;
            return Task.FromResult(true);
        }
    }

    public Task<FixedWindowPermit> IncrementFixedWindowAsync(
        string key, int permitLimit, TimeSpan window, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var entry = Read(key);
            if (entry is null)
            {
                entry = new Entry { Value = "0", ExpiresAt = now + window };
                _entries[key] = entry;
            }

            var count = long.Parse(entry.Value, CultureInfo.InvariantCulture) + 1;
            entry.Value = count.ToString(CultureInfo.InvariantCulture);

            var retryAfter = entry.ExpiresAt - now;
            if (retryAfter < TimeSpan.Zero)
                retryAfter = TimeSpan.Zero;

            return Task.FromResult(new FixedWindowPermit(count <= permitLimit, count, retryAfter));
        }
    }

    public Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <summary>Drops every key. Only for tests that need a clean store.</summary>
    public void Clear()
    {
        lock (_gate)
            _entries.Clear();
    }

    private Entry? Read(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
            return null;

        if (entry.ExpiresAt <= DateTime.UtcNow)
        {
            _entries.Remove(key);
            return null;
        }

        return entry;
    }
}
