using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// Refresh-token families and forced logout across two instances.
/// <para>
/// The two service containers share nothing but one SQLite database (real transactions, a real
/// conditional update) and one <see cref="IDistributedStateStore"/>, which is what a shared
/// Redis is to two real nodes. Every claim below is about the production
/// <see cref="TokenService"/> and the production revocation store, not a reimplementation.
/// </para>
/// </summary>
public class RefreshTokenFamilyMultiInstanceTests
{
    private const string JwtSecret = "MultiInstance-Test-Secret-Key-32-Chars-Minimum!";
    private const int UserId = 101;

    private static readonly SessionContext Laptop =
        new("203.0.113.10", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0 Safari/537.36");

    private static Task<TwoInstanceHarness> CreateHarnessAsync()
        => TwoInstanceHarness.CreateAsync(configureServices: services =>
        {
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<ApplicationRole>()
                .AddEntityFrameworkStores<AuditChainProbeContext>();
            services.Configure<JwtSettings>(options =>
            {
                options.Secret = JwtSecret;
                options.Issuer = "AccessDesk";
                options.Audience = "AccessDesk";
            });
            services.Configure<RefreshTokenOptions>(_ => { });
            services.AddSingleton<ICorrelationContext, CorrelationContextAccessor>();
            services.AddScoped<ITokenRevocationStore, TokenRevocationStore>();
            services.AddScoped<TokenService>();
        });

    private static async Task SeedUserAsync(TwoInstanceHarness harness)
    {
        await using var scope = harness.CreateScope(instanceA: true);
        var db = scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
        db.Users.Add(new ApplicationUser
        {
            Id = UserId,
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@accessdesk.dev",
            UserName = "ada@accessdesk.dev",
            TokenVersion = 1
        });
        await db.SaveChangesAsync();
    }

    private static async Task<T> OnInstanceAsync<T>(
        TwoInstanceHarness harness, bool instanceA, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = harness.CreateScope(instanceA);
        return await work(scope.ServiceProvider);
    }

    /// <summary>
    /// Signs in on the instance, publishing the token version the way the login endpoint does.
    /// </summary>
    private static async Task<IssuedTokens> SignInAsync(TwoInstanceHarness harness, bool instanceA)
    {
        var issued = await OnInstanceAsync(harness, instanceA, async services =>
        {
            var user = await services.GetRequiredService<AuditChainProbeContext>()
                .Users.SingleAsync(u => u.Id == UserId);
            return await services.GetRequiredService<TokenService>().StartSessionAsync(user, Laptop);
        });

        await OnInstanceAsync(harness, instanceA, async services =>
        {
            await services.GetRequiredService<ITokenRevocationStore>()
                .SetMinimumValidTokenVersionAsync(UserId, 1);
            return true;
        });

        return issued;
    }

    [Fact]
    public async Task A_replay_on_one_instance_revokes_the_family_everywhere()
    {
        await using var harness = await CreateHarnessAsync();
        await SeedUserAsync(harness);

        var issued = await SignInAsync(harness, instanceA: true);

        var rotated = await OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<TokenService>().RefreshAsync(issued.RefreshToken, Laptop));

        rotated.Status.Should().Be(RefreshStatus.Rotated);
        var live = rotated.Tokens!;
        live.SessionId.Should().Be(issued.SessionId);

        // Instance B has never seen this user's state; it shares only the database and the store.
        var replay = await OnInstanceAsync(harness, false, services =>
            services.GetRequiredService<TokenService>().RefreshAsync(issued.RefreshToken, Laptop));

        replay.Status.Should().Be(RefreshStatus.ReuseDetected);

        // Instance A's next look at the same session says it is over, and the rotated token is
        // refused there too. No local cache, no waiting for an expiry.
        var state = await OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<ITokenRevocationStore>()
                .GetAccessTokenStateAsync(UserId, live.SessionId));

        state.SessionActive.Should().BeFalse();
        state.MinimumTokenVersion.Should().BeGreaterThan(1);

        var afterReuse = await OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<TokenService>().RefreshAsync(live.RefreshToken, Laptop));

        afterReuse.Status.Should().BeOneOf(RefreshStatus.SessionEnded, RefreshStatus.Rejected);

        // The durable rows agree with the shared verdict.
        var durable = await OnInstanceAsync(harness, false, async services =>
        {
            var db = services.GetRequiredService<AuditChainProbeContext>();
            var session = await db.UserSessions.AsNoTracking().SingleAsync(s => s.Id == issued.SessionId);
            var activeTokens = await db.RefreshTokens.AsNoTracking()
                .CountAsync(t => t.UserId == UserId && t.RevokedAt == null);
            var version = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == UserId)).TokenVersion;
            return (session, activeTokens, version);
        });

        durable.session.RevokedAt.Should().NotBeNull();
        durable.session.RevokedReason.Should().Be(SessionRevocationReasons.RefreshTokenReuse);
        durable.activeTokens.Should().Be(0);
        durable.version.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task A_session_ended_on_one_instance_is_rejected_by_the_other()
    {
        await using var harness = await CreateHarnessAsync();
        await SeedUserAsync(harness);

        var issued = await SignInAsync(harness, instanceA: true);

        var ended = await OnInstanceAsync(harness, false, services =>
            services.GetRequiredService<TokenService>().EndSessionAsync(
                issued.SessionId, UserId, SessionRevocationReasons.EndedByUser, isAdministrator: false));

        ended.Should().BeTrue();

        // The token version did not move: ending one session must not sign the user out of
        // their other devices. The session marker is what does the work.
        var state = await OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<ITokenRevocationStore>()
                .GetAccessTokenStateAsync(UserId, issued.SessionId));

        state.SessionActive.Should().BeFalse();
        state.MinimumTokenVersion.Should().Be(1);

        var refresh = await OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<TokenService>().RefreshAsync(issued.RefreshToken, Laptop));

        refresh.Status.Should().Be(RefreshStatus.SessionEnded);
    }

    [Fact]
    public async Task Two_instances_rotating_at_once_never_fork_the_family()
    {
        await using var harness = await CreateHarnessAsync();
        await SeedUserAsync(harness);

        var issued = await SignInAsync(harness, instanceA: true);

        var onA = OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<TokenService>().RefreshAsync(issued.RefreshToken, Laptop));
        var onB = OnInstanceAsync(harness, false, services =>
            services.GetRequiredService<TokenService>().RefreshAsync(issued.RefreshToken, Laptop));

        var results = await Task.WhenAll(onA, onB);

        results.Count(result => result.Status == RefreshStatus.Rotated).Should().Be(1,
            "the conditional update on the token's version admits one rotation");

        var liveTokens = await OnInstanceAsync(harness, true, services =>
            services.GetRequiredService<AuditChainProbeContext>()
                .RefreshTokens.AsNoTracking()
                .CountAsync(t => t.SessionId == issued.SessionId && t.RevokedAt == null));

        liveTokens.Should().BeLessThanOrEqualTo(1);
    }
}
