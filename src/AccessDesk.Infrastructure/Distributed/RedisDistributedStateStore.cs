using AccessDesk.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace AccessDesk.Infrastructure.Distributed;

/// <summary>
/// Redis-backed <see cref="IDistributedStateStore"/>. This is the store that makes revocation,
/// rate limiting and audit sequencing correct across API instances.
/// <para>
/// Every primitive that has to be atomic is a single command or a single Lua script, so the
/// decision is made inside Redis and both instances see the same answer:
/// </para>
/// <list type="bullet">
/// <item><description>compare-and-delete and compare-and-extend are Lua scripts, so a lock can
/// neither be released nor renewed by a holder whose lease has already lapsed;</description></item>
/// <item><description>the fixed-window counter is INCR plus PEXPIRE in one script, so a window
/// cannot be left without a TTL and the counter and its reset time are read together.</description></item>
/// </list>
/// <para>
/// Connection and command failures surface as <see cref="DistributedStateUnavailableException"/>
/// rather than being retried here: the caller decides whether to fail closed or to serve from
/// its durable backstop.
/// </para>
/// </summary>
public sealed class RedisDistributedStateStore : IDistributedStateStore, IAsyncDisposable
{
    private static readonly LuaScript DeleteIfValueMatchesScript = LuaScript.Prepare(@"
if redis.call('GET', @key) == @value then
  return redis.call('DEL', @key)
end
return 0");

    private static readonly LuaScript ExtendIfValueMatchesScript = LuaScript.Prepare(@"
if redis.call('GET', @key) == @value then
  return redis.call('PEXPIRE', @key, @ttl)
end
return 0");

    private static readonly LuaScript FixedWindowScript = LuaScript.Prepare(@"
local current = redis.call('INCR', @key)
if current == 1 then
  redis.call('PEXPIRE', @key, @window)
end
local ttl = redis.call('PTTL', @key)
if ttl < 0 then
  redis.call('PEXPIRE', @key, @window)
  ttl = tonumber(@window)
end
return {current, ttl}");

    private readonly DistributedStateOptions _options;
    private readonly ILogger<RedisDistributedStateStore> _logger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private IConnectionMultiplexer? _connection;

    public RedisDistributedStateStore(
        IOptions<DistributedStateOptions> options,
        ILogger<RedisDistributedStateStore> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public string BackendName => "redis";

    public bool IsSharedAcrossProcesses => true;

    public async Task<string?> GetStringAsync(string key, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        var value = await ExecuteAsync(() => db.StringGetAsync(Key(key)), key, ct);
        return value.IsNullOrEmpty ? null : value.ToString();
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(
        IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return new Dictionary<string, string?>(StringComparer.Ordinal);

        var db = await GetDatabaseAsync(ct);
        var redisKeys = keys.Select(key => (RedisKey)Key(key)).ToArray();

        // MGET is one round trip for the whole set, which is the point: an authenticated request
        // needs the token version and the session verdict together.
        var values = await ExecuteAsync(() => db.StringGetAsync(redisKeys), keys.First(), ct);

        var result = new Dictionary<string, string?>(keys.Count, StringComparer.Ordinal);
        var index = 0;
        foreach (var key in keys)
        {
            var value = values[index++];
            result[key] = value.IsNullOrEmpty ? null : value.ToString();
        }

        return result;
    }

    public async Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        await ExecuteAsync(
            () => db.StringSetAsync(Key(key), value, timeToLive, When.Always, CommandFlags.None),
            key,
            ct);
    }

    public async Task<bool> SetStringIfAbsentAsync(string key, string value, TimeSpan timeToLive, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        return await ExecuteAsync(
            () => db.StringSetAsync(Key(key), value, timeToLive, When.NotExists, CommandFlags.None),
            key,
            ct);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        return await ExecuteAsync(() => db.KeyDeleteAsync(Key(key)), key, ct);
    }

    public async Task<bool> DeleteIfValueMatchesAsync(string key, string expectedValue, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        return await ExecuteAsync(async () =>
        {
            var result = await DeleteIfValueMatchesScript.EvaluateAsync(
                db, new { key = (RedisKey)Key(key), value = (RedisValue)expectedValue });
            return (long)result == 1;
        }, key, ct);
    }

    public async Task<bool> ExtendIfValueMatchesAsync(string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        return await ExecuteAsync(async () =>
        {
            var result = await ExtendIfValueMatchesScript.EvaluateAsync(db, new
            {
                key = (RedisKey)Key(key),
                value = (RedisValue)expectedValue,
                ttl = (long)timeToLive.TotalMilliseconds
            });
            return (long)result == 1;
        }, key, ct);
    }

    public async Task<FixedWindowPermit> IncrementFixedWindowAsync(
        string key, int permitLimit, TimeSpan window, CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        return await ExecuteAsync(async () =>
        {
            var result = (RedisResult[])(await FixedWindowScript.EvaluateAsync(db, new
            {
                key = (RedisKey)Key(key),
                window = (long)window.TotalMilliseconds
            }))!;

            var count = (long)result[0];
            var ttlMilliseconds = (long)result[1];
            return new FixedWindowPermit(
                count <= permitLimit,
                count,
                TimeSpan.FromMilliseconds(Math.Max(ttlMilliseconds, 0)));
        }, key, ct);
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        var db = await GetDatabaseAsync(ct);
        await ExecuteAsync(() => db.StringGetAsync(Key("health:ping")), "health:ping", ct);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
            await _connection.DisposeAsync();
    }

    private string Key(string key) => _options.KeyPrefix + key;

    private async Task<IDatabase> GetDatabaseAsync(CancellationToken ct)
    {
        var existing = _connection;
        if (existing is { IsConnected: true })
            return existing.GetDatabase();

        await _connectGate.WaitAsync(ct);
        try
        {
            if (_connection is { IsConnected: true })
                return _connection.GetDatabase();

            var configuration = ConfigurationOptions.Parse(_options.RedisConnectionString);
            configuration.AbortOnConnectFail = false;
            configuration.ConnectTimeout = 2000;
            configuration.SyncTimeout = 2000;

            _connection = await ConnectionMultiplexer.ConnectAsync(configuration);
            _logger.LogInformation("Connected to Redis for shared state at {Endpoints}", configuration.EndPoints);
            return _connection.GetDatabase();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DistributedStateUnavailableException(
                "Could not connect to the shared state store (Redis).", ex);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> operation, string key, CancellationToken ct)
    {
        try
        {
            return await operation();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DistributedStateUnavailableException)
        {
            throw new DistributedStateUnavailableException(
                $"Shared state command failed for key '{key}'.", ex);
        }
    }

    private async Task ExecuteAsync(Func<Task> operation, string key, CancellationToken ct)
    {
        await ExecuteAsync<bool>(async () =>
        {
            await operation();
            return true;
        }, key, ct);
    }
}
