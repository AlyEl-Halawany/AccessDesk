using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// Revocation across two instances. The old store kept the version in a
/// <c>ConcurrentDictionary</c> per process, so a token revoked on instance A stayed valid on
/// instance B until its two-minute cache entry expired, or forever if B never re-read it.
/// </summary>
public class TokenRevocationMultiInstanceTests
{
    [Fact]
    public async Task A_token_revoked_on_one_instance_is_rejected_by_the_other()
    {
        var databaseName = $"Revocation_{Guid.NewGuid():N}";

        await using var harness = await TwoInstanceHarness.CreateAsync(configureServices: services =>
        {
            services.AddDbContext<AccessDeskDbContext>(options => options.UseInMemoryDatabase(databaseName));
            services.AddScoped<DbContext>(provider => provider.GetRequiredService<AccessDeskDbContext>());
            services.AddScoped<ITokenRevocationStore, TokenRevocationStore>();
        });

        const int userId = 7;

        await using (var scope = harness.CreateScope(instanceA: true))
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            db.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = "Revoked",
                LastName = "User",
                Email = "revoked.user@accessdesk.dev",
                UserName = "revoked.user@accessdesk.dev",
                TokenVersion = 3
            });
            await db.SaveChangesAsync();
        }

        await using var instanceA = harness.CreateScope(instanceA: true);
        await using var instanceB = harness.CreateScope(instanceA: false);
        var storeA = instanceA.ServiceProvider.GetRequiredService<ITokenRevocationStore>();
        var storeB = instanceB.ServiceProvider.GetRequiredService<ITokenRevocationStore>();

        // Both instances have served this user, so both hold whatever each of them caches.
        (await storeA.GetMinimumValidTokenVersionAsync(userId)).Should().Be(3);
        (await storeB.GetMinimumValidTokenVersionAsync(userId)).Should().Be(3);

        // Instance A revokes: the user row moves on and the shared store is told.
        await using (var scope = harness.CreateScope(instanceA: true))
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var user = await db.Users.SingleAsync(u => u.Id == userId);
            user.IncrementTokenVersion();
            await db.SaveChangesAsync();
        }

        await storeA.SetMinimumValidTokenVersionAsync(userId, 4);

        // Instance B has to reject the token that carries version 3, without waiting for a
        // local cache to expire.
        (await storeB.GetMinimumValidTokenVersionAsync(userId)).Should().Be(4);
    }

    [Fact]
    public async Task A_deactivated_user_is_denied_by_every_instance()
    {
        var databaseName = $"Revocation_{Guid.NewGuid():N}";

        await using var harness = await TwoInstanceHarness.CreateAsync(configureServices: services =>
        {
            services.AddDbContext<AccessDeskDbContext>(options => options.UseInMemoryDatabase(databaseName));
            services.AddScoped<DbContext>(provider => provider.GetRequiredService<AccessDeskDbContext>());
            services.AddScoped<ITokenRevocationStore, TokenRevocationStore>();
        });

        const int userId = 11;

        await using (var scope = harness.CreateScope(instanceA: true))
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var user = new ApplicationUser
            {
                Id = userId,
                FirstName = "Leaver",
                LastName = "User",
                Email = "leaver.user@accessdesk.dev",
                UserName = "leaver.user@accessdesk.dev",
                TokenVersion = 2
            };
            user.Deactivate(processedByUserId: 1, revokedAccessCount: 0, revokedTokenCount: 0);
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        await using var instanceA = harness.CreateScope(instanceA: true);
        await using var instanceB = harness.CreateScope(instanceA: false);

        var versionA = await instanceA.ServiceProvider
            .GetRequiredService<ITokenRevocationStore>()
            .GetMinimumValidTokenVersionAsync(userId);
        var versionB = await instanceB.ServiceProvider
            .GetRequiredService<ITokenRevocationStore>()
            .GetMinimumValidTokenVersionAsync(userId);

        versionA.Should().Be(int.MaxValue);
        versionB.Should().Be(int.MaxValue);
    }

    [Fact]
    public async Task An_unreachable_shared_store_falls_back_to_the_durable_backstop()
    {
        var databaseName = $"Revocation_{Guid.NewGuid():N}";

        await using var harness = await TwoInstanceHarness.CreateAsync(
            storeFactory: () => new UnavailableDistributedStateStore(),
            configureServices: services =>
            {
                services.AddDbContext<AccessDeskDbContext>(options => options.UseInMemoryDatabase(databaseName));
                // The revocation store resolves DbContext, so point it at the database this test seeds.
                services.AddScoped<DbContext>(provider => provider.GetRequiredService<AccessDeskDbContext>());
                services.AddScoped<ITokenRevocationStore, TokenRevocationStore>();
            });

        const int userId = 13;

        await using (var scope = harness.CreateScope(instanceA: true))
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            db.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = "Backstop",
                LastName = "User",
                Email = "backstop.user@accessdesk.dev",
                UserName = "backstop.user@accessdesk.dev",
                TokenVersion = 5
            });
            await db.SaveChangesAsync();
        }

        await using var scope2 = harness.CreateScope(instanceA: true);
        var version = await scope2.ServiceProvider
            .GetRequiredService<ITokenRevocationStore>()
            .GetMinimumValidTokenVersionAsync(userId);

        version.Should().Be(5, "SQL Server still holds the token version when Redis is down");
    }
}
