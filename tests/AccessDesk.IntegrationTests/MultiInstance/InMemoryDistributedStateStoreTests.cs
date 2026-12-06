using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Distributed;
using FluentAssertions;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// The semantics the rest of the code relies on: a store is only useful for revocation, rate
/// limiting and audit sequencing if these hold. The in-memory store is exercised here, and
/// <see cref="RedisDistributedStateStoreTests"/> runs the same contract against a real Redis
/// when <c>ACCESSDESK_REDIS_CONNECTION</c> is set.
/// </summary>
public class InMemoryDistributedStateStoreTests
{
    private readonly InMemoryDistributedStateStore _store = new();

    [Fact]
    public async Task SetIfAbsent_only_succeeds_for_the_first_writer()
    {
        (await _store.SetStringIfAbsentAsync("lock", "first", TimeSpan.FromSeconds(30))).Should().BeTrue();
        (await _store.SetStringIfAbsentAsync("lock", "second", TimeSpan.FromSeconds(30))).Should().BeFalse();

        (await _store.GetStringAsync("lock")).Should().Be("first");
    }

    [Fact]
    public async Task Compare_and_delete_does_not_remove_a_value_it_did_not_issue()
    {
        await _store.SetStringAsync("lock", "owner-a");

        (await _store.DeleteIfValueMatchesAsync("lock", "owner-b")).Should().BeFalse();
        (await _store.GetStringAsync("lock")).Should().Be("owner-a");

        (await _store.DeleteIfValueMatchesAsync("lock", "owner-a")).Should().BeTrue();
        (await _store.GetStringAsync("lock")).Should().BeNull();
    }

    [Fact]
    public async Task Compare_and_extend_only_extends_the_value_it_was_given()
    {
        await _store.SetStringAsync("lock", "owner-a", TimeSpan.FromMilliseconds(200));

        (await _store.ExtendIfValueMatchesAsync("lock", "owner-b", TimeSpan.FromSeconds(30))).Should().BeFalse();
        (await _store.ExtendIfValueMatchesAsync("lock", "owner-a", TimeSpan.FromSeconds(30))).Should().BeTrue();

        await Task.Delay(400);
        (await _store.GetStringAsync("lock")).Should().Be("owner-a", "the renewed lease outlived the original one");
    }

    [Fact]
    public async Task Expired_keys_disappear_on_their_own()
    {
        await _store.SetStringAsync("short", "value", TimeSpan.FromMilliseconds(50));
        await Task.Delay(150);

        (await _store.GetStringAsync("short")).Should().BeNull();
    }

    [Fact]
    public async Task Fixed_window_counter_reports_when_the_window_resets()
    {
        var first = await _store.IncrementFixedWindowAsync("limit", permitLimit: 1, TimeSpan.FromSeconds(30));
        var second = await _store.IncrementFixedWindowAsync("limit", permitLimit: 1, TimeSpan.FromSeconds(30));

        first.IsPermitted.Should().BeTrue();
        second.IsPermitted.Should().BeFalse();
        second.Count.Should().Be(2);
        second.RetryAfter.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }
}
