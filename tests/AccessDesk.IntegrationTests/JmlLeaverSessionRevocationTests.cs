using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Offboarding a user has to leave the same trail as every other account-wide revocation: the
/// session rows are revoked inside the transaction, and the shared-state markers that stop the
/// other instances honouring the access tokens are published once it commits. Before this was
/// shared with the forced sign-out path, the leaver published only a token version and no
/// session markers at all.
/// </summary>
public class JmlLeaverSessionRevocationTests
{
    private static async Task<JsonElement> LoginAsync(HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<ApplicationUser> UserAsync(AccessDeskWebApplicationFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Email == email);
    }

    private static async Task<int> LiveSessionCountAsync(AccessDeskWebApplicationFactory factory, int userId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        return await db.Set<UserSession>()
            .AsNoTracking()
            .CountAsync(s => s.UserId == userId && s.RevokedAt == null);
    }

    private static async Task<HttpResponseMessage> OffboardAsync(
        AccessDeskWebApplicationFactory factory, int userId)
    {
        var admin = factory.CreateClient();
        var adminLogin = await LoginAsync(admin, "admin@accessdesk.dev", "Admin@123!");
        admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", adminLogin.GetProperty("accessToken").GetString());

        return await admin.PostAsJsonAsync("/api/jml/leaver", new { userId });
    }

    [Fact]
    public async Task Offboarding_publishes_the_session_markers_and_the_raised_token_version()
    {
        using var factory = new AccessDeskWebApplicationFactory();
        var userClient = factory.CreateClient();

        var login = await LoginAsync(userClient, "charlie@accessdesk.dev", "Employee@123!");
        var sessionId = login.GetProperty("sessionId").GetGuid();
        var leaver = await UserAsync(factory, "charlie@accessdesk.dev");

        (await OffboardAsync(factory, leaver.Id)).StatusCode.Should().Be(HttpStatusCode.OK);

        var store = factory.Services.GetRequiredService<IDistributedStateStore>();

        // The marker the access-token validator consults for this session, not just the row.
        (await store.GetStringAsync($"auth:session:{sessionId:N}")).Should().Be("revoked");

        var after = await UserAsync(factory, "charlie@accessdesk.dev");
        after.TokenVersion.Should().Be(leaver.TokenVersion + 1,
            "deactivation raises the version exactly once");

        var versionMarker = await store.GetStringAsync($"auth:token-version:{leaver.Id}");
        versionMarker.Should().NotBeNull();
        versionMarker.Should().Be(after.TokenVersion.ToString(),
            "the published version is the one the commit left behind, not int.MaxValue");

        (await LiveSessionCountAsync(factory, leaver.Id)).Should().Be(0);
    }

    [Fact]
    public async Task A_store_outage_during_the_publish_does_not_undo_the_offboarding()
    {
        using var factory = new SessionMarkerOutageFactory();
        var userClient = factory.CreateClient();

        var login = await LoginAsync(userClient, "charlie@accessdesk.dev", "Employee@123!");
        login.GetProperty("sessionId").GetGuid();
        var leaver = await UserAsync(factory, "charlie@accessdesk.dev");

        var response = await OffboardAsync(factory, leaver.Id);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the offboarding is committed, so a store that refuses the publish must not fail the request");

        factory.Store.RefusedSessionMarkerWrites.Should()
            .BeGreaterThan(0, "the publish is the part that failed");

        (await LiveSessionCountAsync(factory, leaver.Id)).Should().Be(0);

        var after = await UserAsync(factory, "charlie@accessdesk.dev");
        after.DeactivatedAt.Should().NotBeNull();
    }
}
