using AccessDesk.Api.RateLimiting;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// Skips the test unless a real Redis is configured, in the same style as
/// <see cref="SqlServerFactAttribute"/>.
/// </summary>
public sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ACCESSDESK_REDIS_CONNECTION")))
            Skip = "Set ACCESSDESK_REDIS_CONNECTION to run the Redis integration tests.";
    }
}

/// <summary>
/// The same multi-instance claims as the in-memory suites, but against a real Redis: the
/// scripts, the TTLs and the wire protocol are exercised instead of a stand-in. These are
/// skipped here because this machine has no Redis server.
/// </summary>
public class RedisMultiInstanceTests
{
    private static string ConnectionString =>
        Environment.GetEnvironmentVariable("ACCESSDESK_REDIS_CONNECTION")!;

    private static DistributedStateOptions NewOptions() => new()
    {
        RedisConnectionString = ConnectionString,
        KeyPrefix = $"accessdesk-test-{Guid.NewGuid():N}:",
        AuditChainLeaseSeconds = 30,
        AuditChainAcquireTimeoutSeconds = 5
    };

    private static RedisDistributedStateStore NewStore(DistributedStateOptions options)
        => new(Options.Create(options), NullLogger<RedisDistributedStateStore>.Instance);

    private static DistributedAuditChainGate NewGate(DistributedStateOptions options, IDistributedStateStore store)
        => new(store, options, NullLogger<DistributedAuditChainGate>.Instance);

    private static IServiceProvider NewServiceProvider() =>
        new ServiceCollection().BuildServiceProvider();

    [RedisFact]
    public async Task The_store_satisfies_the_contract_against_a_real_server()
    {
        var options = NewOptions();
        await using var store = NewStore(options);

        (await store.SetStringIfAbsentAsync("lock", "first", TimeSpan.FromSeconds(30))).Should().BeTrue();
        (await store.SetStringIfAbsentAsync("lock", "second", TimeSpan.FromSeconds(30))).Should().BeFalse();
        (await store.DeleteIfValueMatchesAsync("lock", "second")).Should().BeFalse();
        (await store.DeleteIfValueMatchesAsync("lock", "first")).Should().BeTrue();

        var permit = await store.IncrementFixedWindowAsync("window", permitLimit: 1, TimeSpan.FromSeconds(30));
        permit.IsPermitted.Should().BeTrue();
        (await store.IncrementFixedWindowAsync("window", permitLimit: 1, TimeSpan.FromSeconds(30)))
            .IsPermitted.Should().BeFalse();

        (await store.PingAsync()).Should().BeTrue();
    }

    [RedisFact]
    public async Task A_revocation_written_by_one_instance_is_read_by_the_other()
    {
        var options = NewOptions();
        await using var storeA = NewStore(options);
        await using var storeB = NewStore(options);
        var provider = NewServiceProvider();

        var instanceA = new TokenRevocationStore(
            storeA, provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(options),
            NullLogger<TokenRevocationStore>.Instance);
        var instanceB = new TokenRevocationStore(
            storeB, provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(options),
            NullLogger<TokenRevocationStore>.Instance);

        await instanceA.SetMinimumValidTokenVersionAsync(userId: 42, tokenVersion: 9);

        (await instanceB.GetMinimumValidTokenVersionAsync(42)).Should().Be(9);
    }

    [RedisFact]
    public async Task The_chain_lock_admits_one_instance_at_a_time()
    {
        var options = NewOptions();
        await using var storeA = NewStore(options);
        await using var storeB = NewStore(options);
        var gateA = NewGate(options, storeA);
        var gateB = NewGate(options, storeB);

        await using var lease = await gateA.AcquireAsync(TimeSpan.FromSeconds(5));

        var second = async () => await gateB.AcquireAsync(TimeSpan.FromMilliseconds(500));
        await second.Should().ThrowAsync<DistributedStateUnavailableException>();

        await lease.DisposeAsync();
        await using var next = await gateB.AcquireAsync(TimeSpan.FromSeconds(5));
    }

    [RedisFact]
    public async Task Two_instances_share_one_rate_limit_budget()
    {
        var options = NewOptions();
        await using var storeA = NewStore(options);
        await using var storeB = NewStore(options);
        var key = $"{options.KeyPrefix}ratelimit:login:ip:203.0.113.9";

        var instanceA = new DistributedFixedWindowRateLimiter(storeA, key, permitLimit: 10, TimeSpan.FromMinutes(1), failClosed: true);
        var instanceB = new DistributedFixedWindowRateLimiter(storeB, key, permitLimit: 10, TimeSpan.FromMinutes(1), failClosed: true);

        var permitted = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var lease = await (attempt % 2 == 0 ? instanceA : instanceB).AcquireAsync(1);
            if (lease.IsAcquired)
                permitted++;
        }

        permitted.Should().Be(10);
    }
}
