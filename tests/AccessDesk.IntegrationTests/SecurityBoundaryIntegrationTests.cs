using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace AccessDesk.IntegrationTests;

public class SecurityBoundaryIntegrationTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public SecurityBoundaryIntegrationTests(AccessDeskWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private async Task<(string AccessToken, string RefreshToken)> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return (json.GetProperty("accessToken").GetString()!, json.GetProperty("refreshToken").GetString()!);
    }

    [Fact]
    public async Task HorizontalPrivilegeEscalation_OtherEmployeeCannotReadOrCancelRequest()
    {
        var charlieClient = _factory.CreateClient();
        var (charlieJwt, _) = await LoginAsync(charlieClient, "charlie@accessdesk.dev", "Employee@123!");
        charlieClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", charlieJwt);

        var createResp = await charlieClient.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 3,
            requestedLevel = "Read",
            justification = "Horizontal IDOR check request with sufficient length.",
            durationDays = 10
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        int requestId = (await createResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        var dianaClient = _factory.CreateClient();
        var (dianaJwt, _) = await LoginAsync(dianaClient, "diana@accessdesk.dev", "Employee@123!");
        dianaClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", dianaJwt);

        var getOther = await dianaClient.GetAsync($"/api/requests/{requestId}");
        getOther.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var cancelOther = await dianaClient.PostAsync($"/api/requests/{requestId}/cancel", null);
        cancelOther.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task VerticalPrivilegeEscalation_EmployeeBlockedFromAdminAndApprovalEndpoints()
    {
        var client = _factory.CreateClient();
        var (empJwt, _) = await LoginAsync(client, "charlie@accessdesk.dev", "Employee@123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", empJwt);

        (await client.GetAsync("/api/audit-logs")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/audit-logs/verify")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/applications", new { name = "Blocked", description = "x", ownerId = 3 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/reviews", new { name = "Unauthorized", dueInDays = 7 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/jml/leaver", new { userId = 5 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/api/requests/1/approve", new { note = "self" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SelfApproval_ManagerCannotApproveOwnRequest()
    {
        var aliceClient = _factory.CreateClient();
        var (aliceJwt, _) = await LoginAsync(aliceClient, "alice@accessdesk.dev", "Manager@123!");
        aliceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", aliceJwt);

        var submitResp = await aliceClient.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 2,
            requestedLevel = "Write",
            justification = "Manager submitting own request to verify self-approval block.",
            durationDays = 14
        });
        submitResp.StatusCode.Should().Be(HttpStatusCode.Created);
        int requestId = (await submitResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        var selfApprove = await aliceClient.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Self approve" });
        selfApprove.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LeaverProcessing_ImmediatelyRevokesActiveAccessJwt()
    {
        var adminClient = _factory.CreateClient();
        var (adminJwt, _) = await LoginAsync(adminClient, "admin@accessdesk.dev", "Admin@123!");
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminJwt);

        var uniqueEmail = $"temp.leaver.{Guid.NewGuid():N}@accessdesk.dev";
        var joinResp = await adminClient.PostAsJsonAsync("/api/jml/joiner", new
        {
            firstName = "Temp",
            lastName = "Leaver",
            email = uniqueEmail,
            managerId = 2,
            role = "Employee",
            initialPassword = "Password@123!"
        });
        joinResp.StatusCode.Should().Be(HttpStatusCode.OK);
        int newUserId = (await joinResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetInt32();

        // New user logs in and obtains valid JWT
        var userClient = _factory.CreateClient();
        var (userJwt, _) = await LoginAsync(userClient, uniqueEmail, "Password@123!");
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userJwt);

        (await userClient.GetAsync("/api/requests/my")).StatusCode.Should().Be(HttpStatusCode.OK);

        // SecurityAdmin triggers Leaver
        var leaverResp = await adminClient.PostAsJsonAsync("/api/jml/leaver", new { userId = newUserId });
        leaverResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Previously valid stateless JWT is rejected immediately without waiting for expiry
        (await userClient.GetAsync("/api/requests/my")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RevokeSessions_ImmediatelyInvalidatesExistingAccessJwt()
    {
        var client = _factory.CreateClient();
        var (jwt, _) = await LoginAsync(client, "evan@accessdesk.dev", "Employee@123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        (await client.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        var revokeResp = await client.PostAsync("/api/auth/revoke-sessions", null);
        revokeResp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
