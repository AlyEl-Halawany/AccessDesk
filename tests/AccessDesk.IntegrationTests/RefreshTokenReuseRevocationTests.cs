using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// What a refresh-token replay does to the account, and what it does when the shared store is
/// refusing the writes that publish the verdict. The revocation is committed to the database
/// before it is published, so the second case still ends every session instead of answering 500
/// and leaving them all alive.
/// </summary>
public class RefreshTokenReuseRevocationTests
{
    private sealed class StoreOutageFactory : AccessDeskWebApplicationFactory
    {
        public SessionMarkerFailingStore Store { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDistributedStateStore>();
                services.AddSingleton<IDistributedStateStore>(Store);
            });
        }
    }

    private static async Task<JsonElement> LoginAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "charlie@accessdesk.dev",
            password = "Employee@123!"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task A_replayed_refresh_token_still_revokes_the_account_when_the_store_refuses_the_publish()
    {
        using var factory = new StoreOutageFactory();
        var client = factory.CreateClient();

        var login = await LoginAsync(client);
        var refreshToken = login.GetProperty("refreshToken").GetString()!;

        // One rotation, so the token below is one that has already been used.
        var rotated = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });
        rotated.StatusCode.Should().Be(HttpStatusCode.OK);

        // A second party presenting the same token is a replay.
        var replay = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });

        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "a store outage must not turn a detected replay into a server error");
        (await replay.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("message").GetString().Should().Contain("revoked");

        factory.Store.RefusedSessionMarkerWrites.Should()
            .BeGreaterThan(0, "the publish is the part that failed");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == "charlie@accessdesk.dev");

        var liveSessions = await db.Set<UserSession>()
            .AsNoTracking()
            .CountAsync(s => s.UserId == user.Id && s.RevokedAt == null);
        liveSessions.Should().Be(0, "the account-wide revocation has to commit regardless of the store");

        var liveTokens = await db.Set<RefreshToken>()
            .AsNoTracking()
            .CountAsync(t => t.UserId == user.Id && t.RevokedAt == null);
        liveTokens.Should().Be(0);

        var audited = await db.Set<AuditLog>()
            .AsNoTracking()
            .AnyAsync(a => a.Action == AuditActions.TokenReuseDetected && a.EntityId == user.Id);
        audited.Should().BeTrue("the reuse incident is part of the revocation, not a separate write");
    }

    [Fact]
    public async Task A_replayed_refresh_token_ends_every_session_of_the_account()
    {
        using var factory = new AccessDeskWebApplicationFactory();
        var client = factory.CreateClient();

        var login = await LoginAsync(client);
        var refreshToken = login.GetProperty("refreshToken").GetString()!;

        // A second session for the same account, which the replay must also end.
        var other = factory.CreateClient();
        await LoginAsync(other);

        (await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == "charlie@accessdesk.dev");

        var liveSessions = await db.Set<UserSession>()
            .AsNoTracking()
            .CountAsync(s => s.UserId == user.Id && s.RevokedAt == null);
        liveSessions.Should().Be(0);
    }
}
