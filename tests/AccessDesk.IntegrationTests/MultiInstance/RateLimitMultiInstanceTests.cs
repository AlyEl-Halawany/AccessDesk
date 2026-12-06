using AccessDesk.Api.RateLimiting;
using AccessDesk.Infrastructure.Distributed;
using System.Threading.RateLimiting;
using FluentAssertions;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// Rate limiting across two instances. The limiters used to be
/// <c>RateLimitPartition.GetFixedWindowLimiter</c>, whose counter is a field in the process, so
/// each instance allowed the full budget and two instances allowed twice the configured limit.
/// </summary>
public class RateLimitMultiInstanceTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const string PartitionKey = "ratelimit:login:ip:203.0.113.7";

    [Fact]
    public async Task Two_instances_together_allow_the_configured_budget_and_no_more()
    {
        // One store, two limiters: the only thing they share is the counter, exactly as two
        // instances share one Redis.
        var store = new InMemoryDistributedStateStore();
        var instanceA = new DistributedFixedWindowRateLimiter(store, PartitionKey, permitLimit: 10, Window, failClosed: true);
        var instanceB = new DistributedFixedWindowRateLimiter(store, PartitionKey, permitLimit: 10, Window, failClosed: true);

        var permitted = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var limiter = attempt % 2 == 0 ? instanceA : instanceB;
            using var lease = await limiter.AcquireAsync(1);
            if (lease.IsAcquired)
                permitted++;
        }

        permitted.Should().Be(10, "the budget is for the deployment, not for each instance");
    }

    [Fact]
    public async Task One_instance_alone_cannot_exceed_the_budget_either()
    {
        var store = new InMemoryDistributedStateStore();
        var limiter = new DistributedFixedWindowRateLimiter(store, PartitionKey, permitLimit: 3, Window, failClosed: true);

        var permitted = 0;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            using var lease = await limiter.AcquireAsync(1);
            if (lease.IsAcquired)
                permitted++;
        }

        permitted.Should().Be(3);
    }

    [Fact]
    public async Task A_refused_request_carries_a_retry_after()
    {
        var store = new InMemoryDistributedStateStore();
        var limiter = new DistributedFixedWindowRateLimiter(store, PartitionKey, permitLimit: 1, Window, failClosed: true);

        using var first = await limiter.AcquireAsync(1);
        using var second = await limiter.AcquireAsync(1);

        first.IsAcquired.Should().BeTrue();
        second.IsAcquired.Should().BeFalse();
        second.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter).Should().BeTrue();
        ((TimeSpan)retryAfter!).Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task Login_limits_fail_closed_when_the_shared_store_is_unreachable()
    {
        var limiter = new DistributedFixedWindowRateLimiter(
            new UnavailableDistributedStateStore(), PartitionKey, permitLimit: 5, Window, failClosed: true);

        using var lease = await limiter.AcquireAsync(1);

        lease.IsAcquired.Should().BeFalse(
            "an unreachable store must not silently remove brute-force protection");
    }

    [Fact]
    public async Task Global_and_write_limits_fail_open_when_the_shared_store_is_unreachable()
    {
        var limiter = new DistributedFixedWindowRateLimiter(
            new UnavailableDistributedStateStore(), PartitionKey, permitLimit: 180, Window, failClosed: false);

        using var lease = await limiter.AcquireAsync(1);

        lease.IsAcquired.Should().BeTrue(
            "load shedding must not take the API down when the store is unreachable");
    }
}
