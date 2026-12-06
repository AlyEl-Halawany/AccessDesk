using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Domain.Constants;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Session listing and session revocation over the real HTTP surface: the access token that
/// names a session stops working when that session ends, the user can see enough about each
/// session to recognise it, and an administrator ending someone else's session leaves an audit
/// trail.
/// </summary>
public class SessionSecurityIntegrationTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private const string ChromeOnWindows =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly AccessDeskWebApplicationFactory _factory;

    public SessionSecurityIntegrationTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    private static async Task<(string AccessToken, string RefreshToken, Guid SessionId)> LoginAsync(
        HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (
            json.GetProperty("accessToken").GetString()!,
            json.GetProperty("refreshToken").GetString()!,
            json.GetProperty("sessionId").GetGuid());
    }

    private static HttpClient Authorized(AccessDeskWebApplicationFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task The_session_list_identifies_the_device_and_marks_the_current_session()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ChromeOnWindows);

        var (token, _, sessionId) = await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/auth/sessions");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var sessions = await response.Content.ReadFromJsonAsync<JsonElement>();
        var current = sessions.EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == sessionId);

        current.GetProperty("device").GetString().Should().Be("Chrome on Windows");
        current.GetProperty("isCurrent").GetBoolean().Should().BeTrue();
        current.GetProperty("status").GetString().Should().Be("Active");
        current.GetProperty("createdAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(5));
        current.GetProperty("expiresAt").GetDateTime().Should().BeAfter(DateTime.UtcNow.AddDays(6));
        current.GetProperty("userAgent").GetString().Should().Contain("Chrome");
    }

    [Fact]
    public async Task Ending_a_session_kills_its_access_token_and_its_refresh_token()
    {
        var laptop = _factory.CreateClient();
        var (laptopToken, laptopRefresh, laptopSession) =
            await LoginAsync(laptop, "charlie@accessdesk.dev", "Employee@123!");

        var phone = _factory.CreateClient();
        var (phoneToken, phoneRefresh, phoneSession) =
            await LoginAsync(phone, "charlie@accessdesk.dev", "Employee@123!");
        phoneSession.Should().NotBe(laptopSession);

        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", phoneToken);
        (await phone.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        var end = await phone.DeleteAsync($"/api/auth/sessions/{laptopSession}");
        end.StatusCode.Should().Be(HttpStatusCode.OK);

        // The ended session's access token is refused...
        laptop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", laptopToken);
        (await laptop.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // ...and so is its refresh token.
        var refresh = await laptop.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = laptopRefresh });
        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The other device is untouched.
        (await phone.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await phone.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = phoneRefresh }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_administrator_can_end_another_users_session_and_the_action_is_audited()
    {
        var victim = _factory.CreateClient();
        var (victimToken, _, victimSession) =
            await LoginAsync(victim, "evan@accessdesk.dev", "Employee@123!");

        var admin = _factory.CreateClient();
        var (adminToken, _, _) = await LoginAsync(admin, "admin@accessdesk.dev", "Admin@123!");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        int victimId;
        int adminId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            victimId = (await db.Users.SingleAsync(u => u.Email == "evan@accessdesk.dev")).Id;
            adminId = (await db.Users.SingleAsync(u => u.Email == "admin@accessdesk.dev")).Id;
        }

        var list = await admin.GetAsync($"/api/auth/users/{victimId}/sessions");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var listed = await list.Content.ReadFromJsonAsync<JsonElement>();
        listed.EnumerateArray().Select(s => s.GetProperty("id").GetGuid())
            .Should().Contain(victimSession);

        var end = await admin.DeleteAsync($"/api/auth/users/{victimId}/sessions/{victimSession}");
        end.StatusCode.Should().Be(HttpStatusCode.OK);

        victim.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", victimToken);
        (await victim.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var verificationScope = _factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var audit = await verificationDb.AuditLogs
            .SingleAsync(l => l.Action == AuditActions.SessionRevokedByAdministrator && l.EntityId == victimId);

        audit.ActorId.Should().Be(adminId);
        audit.Details.Should().Contain(victimSession.ToString());
    }

    [Fact]
    public async Task A_non_administrator_cannot_read_or_end_another_users_sessions()
    {
        var employee = _factory.CreateClient();
        var (employeeToken, _, _) = await LoginAsync(employee, "diana@accessdesk.dev", "Employee@123!");
        employee.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", employeeToken);

        int otherUserId;
        Guid otherSessionId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            otherUserId = (await db.Users.SingleAsync(u => u.Email == "bob@accessdesk.dev")).Id;
            otherSessionId = (await db.UserSessions.FirstAsync(s => s.UserId == otherUserId)).Id;
        }

        (await employee.GetAsync($"/api/auth/users/{otherUserId}/sessions"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await employee.DeleteAsync($"/api/auth/users/{otherUserId}/sessions/{otherSessionId}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Ending_someone_elses_session_through_the_users_own_route_is_refused()
    {
        var bob = _factory.CreateClient();
        var (_, _, bobSession) = await LoginAsync(bob, "bob@accessdesk.dev", "Owner@123!");

        var diana = _factory.CreateClient();
        var (dianaToken, _, _) = await LoginAsync(diana, "diana@accessdesk.dev", "Employee@123!");
        diana.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", dianaToken);

        (await diana.DeleteAsync($"/api/auth/sessions/{bobSession}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
