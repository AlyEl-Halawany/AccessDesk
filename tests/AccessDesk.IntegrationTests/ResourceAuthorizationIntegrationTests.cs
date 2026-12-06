using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The rules proved at the HTTP boundary: that a caller who fails a rule is actually refused by
/// the running API, that the refusal is the right status, and that an administrative override
/// leaves a mark in the audit trail.
///
/// The rules themselves are specified in the unit-test table; these tests exist because a rule
/// that only holds in a unit test is not a rule the endpoint enforces.
/// </summary>
public class ResourceAuthorizationIntegrationTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public ResourceAuthorizationIntegrationTests(AccessDeskWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private async Task<HttpClient> ClientAsync(string email, string password)
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<int> SubmitAsync(HttpClient client, int applicationId)
    {
        var resp = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId,
            requestedLevel = "Read",
            justification = "Submitted to exercise a resource-level authorization rule.",
            durationDays = 14
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();
    }

    private async Task<int> JoinAsync(HttpClient adminClient, string email, string role)
    {
        int adminId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            adminId = (await db.Users.SingleAsync(u => u.Email == "admin@accessdesk.dev")).Id;
        }

        var resp = await adminClient.PostAsJsonAsync("/api/jml/joiner", new
        {
            firstName = "Rule",
            lastName = "Probe",
            email,
            managerId = adminId,
            role,
            initialPassword = "Password@123!"
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetInt32();
    }

    private static async Task<string> StartCampaignAsync(HttpClient adminClient)
    {
        var name = $"Rule probe {Guid.NewGuid():N}";
        var resp = await adminClient.PostAsJsonAsync("/api/reviews", new { name, dueInDays = 7 });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return name;
    }

    private static async Task<int[]> PendingItemsAsync(HttpClient client, string campaignName)
    {
        var pending = await client.GetFromJsonAsync<JsonElement>("/api/reviews/my-pending");
        return pending.EnumerateArray()
            .Where(x => x.GetProperty("campaignName").GetString() == campaignName)
            .Select(x => x.GetProperty("id").GetInt32())
            .ToArray();
    }

    [Fact]
    public async Task Manager_CannotApproveARequestFromAnotherManagersTeam()
    {
        var adminClient = await ClientAsync("admin@accessdesk.dev", "Admin@123!");
        var frankEmail = $"frank.{Guid.NewGuid():N}@accessdesk.dev";
        await JoinAsync(adminClient, frankEmail, "Manager");

        var charlie = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        int requestId = await SubmitAsync(charlie, applicationId: 3);

        // Frank holds the Manager role but is not Charlie's manager.
        var frank = await ClientAsync(frankEmail, "Password@123!");
        var frankApproval = await frank.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Not mine to approve" });
        frankApproval.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The refusal did not consume the request: Charlie's actual manager can still approve it.
        var alice = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        (await alice.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Approved" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ApplicationOwner_CannotApproveARequestForAnApplicationTheyDoNotOwn()
    {
        var adminClient = await ClientAsync("admin@accessdesk.dev", "Admin@123!");

        var ginaEmail = $"gina.{Guid.NewGuid():N}@accessdesk.dev";
        await JoinAsync(adminClient, ginaEmail, "AppOwner");

        int bobId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            bobId = (await db.Users.SingleAsync(u => u.Email == "bob@accessdesk.dev")).Id;
        }

        var createApp = await adminClient.PostAsJsonAsync("/api/applications", new
        {
            name = $"Probe app {Guid.NewGuid():N}",
            description = "Owned by Bob for an ownership-rule probe.",
            ownerId = bobId
        });
        createApp.StatusCode.Should().Be(HttpStatusCode.Created);
        int applicationId = (await createApp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        var charlie = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        int requestId = await SubmitAsync(charlie, applicationId);

        var alice = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        (await alice.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Manager step" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        // Gina holds the AppOwner role but does not own this application.
        var gina = await ClientAsync(ginaEmail, "Password@123!");
        (await gina.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Not my application" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The owner of the application can see the request and finish the step.
        var bob = await ClientAsync("bob@accessdesk.dev", "Owner@123!");
        (await bob.GetAsync($"/api/requests/{requestId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await bob.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Owner step" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SecurityAdmin_CannotApproveARequestThroughTheApprovalRule()
    {
        var charlie = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        int requestId = await SubmitAsync(charlie, applicationId: 3);

        var admin = await ClientAsync("admin@accessdesk.dev", "Admin@123!");
        var adminApproval = await admin.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Admin override" });

        adminApproval.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ReviewItem_DecidedBySecurityAdmin_IsRecordedAsAnOverride()
    {
        var admin = await ClientAsync("admin@accessdesk.dev", "Admin@123!");
        var alice = await ClientAsync("alice@accessdesk.dev", "Manager@123!");

        string campaign = await StartCampaignAsync(admin);
        int[] aliceItems = await PendingItemsAsync(alice, campaign);
        aliceItems.Should().NotBeEmpty("the campaign must have assigned review items to the seeded manager");

        int itemId = aliceItems[0];
        var decide = await admin.PostAsJsonAsync($"/api/reviews/items/{itemId}/decide", new { confirm = true, note = "Admin decided" });
        decide.StatusCode.Should().Be(HttpStatusCode.OK);

        var audit = await admin.GetFromJsonAsync<JsonElement>($"/api/audit-logs?entityType=AccessReviewItem&entityId={itemId}");
        var details = audit.GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("details").GetString() ?? string.Empty)
            .ToArray();

        details.Should().Contain(d => d.Contains("Administrative override"),
            "an override must be visible in the trail rather than looking like the ordinary decision");
    }

    [Fact]
    public async Task ReviewItem_CannotBeDecidedByAManagerItWasNotAssignedTo()
    {
        var admin = await ClientAsync("admin@accessdesk.dev", "Admin@123!");
        var alice = await ClientAsync("alice@accessdesk.dev", "Manager@123!");

        var frankEmail = $"frank.{Guid.NewGuid():N}@accessdesk.dev";
        await JoinAsync(admin, frankEmail, "Manager");

        string campaign = await StartCampaignAsync(admin);
        int[] aliceItems = await PendingItemsAsync(alice, campaign);
        aliceItems.Should().NotBeEmpty();

        var frank = await ClientAsync(frankEmail, "Password@123!");
        var decide = await frank.PostAsJsonAsync($"/api/reviews/items/{aliceItems[0]}/decide", new { confirm = true, note = "Not mine" });

        decide.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The assigned reviewer still owns the decision.
        (await alice.PostAsJsonAsync($"/api/reviews/items/{aliceItems[0]}/decide", new { confirm = true, note = "Mine" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SeparationOfDutiesResolution_IsRefusedToEveryoneButASecurityAdmin()
    {
        var charlie = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        int requestId = await SubmitAsync(charlie, applicationId: 3);

        var alice = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        var managerAttempt = await alice.PostAsJsonAsync($"/api/requests/{requestId}/sod-resolve", new { allow = true, note = "Manager attempt" });

        managerAttempt.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Request_IsNotVisibleToAManagerOutsideTheReportingLine()
    {
        var charlie = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        int requestId = await SubmitAsync(charlie, applicationId: 3);

        var adminClient = await ClientAsync("admin@accessdesk.dev", "Admin@123!");
        var frankEmail = $"frank.{Guid.NewGuid():N}@accessdesk.dev";
        await JoinAsync(adminClient, frankEmail, "Manager");

        var frank = await ClientAsync(frankEmail, "Password@123!");
        (await frank.GetAsync($"/api/requests/{requestId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var alice = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        (await alice.GetAsync($"/api/requests/{requestId}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
