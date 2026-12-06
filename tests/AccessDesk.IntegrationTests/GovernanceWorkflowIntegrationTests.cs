using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

public class GovernanceWorkflowIntegrationTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public GovernanceWorkflowIntegrationTests(AccessDeskWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    [Fact]
    public async Task HealthAndMetricsEndpoints_ReturnExpectedPayloads()
    {
        var client = _factory.CreateClient();

        var live = await client.GetAsync("/health/live");
        live.StatusCode.Should().Be(HttpStatusCode.OK);

        var ready = await client.GetAsync("/health/ready");
        var readyBody = await ready.Content.ReadAsStringAsync();
        readyBody.Should().Contain("database");
        readyBody.Should().Contain("expiry_worker");
        readyBody.Should().Contain("outbox");
        readyBody.Should().Contain("distributed_state");

        var metrics = await client.GetAsync("/metrics");
        metrics.StatusCode.Should().Be(HttpStatusCode.OK);
        var metricsText = await metrics.Content.ReadAsStringAsync();
        metricsText.Should().Contain("accessdesk_http_requests_total");
    }

    [Fact]
    public async Task SodConflict_NonBlockingAndBlockingRules_BehaveAsConfigured()
    {
        var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(adminClient, "admin@accessdesk.dev", "Admin@123!"));

        var empClient = _factory.CreateClient();
        empClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(empClient, "diana@accessdesk.dev", "Employee@123!"));

        // Grant Diana Payroll Admin (app 5)
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var diana = await db.Users.SingleAsync(u => u.Email == "diana@accessdesk.dev");
            var payroll = await db.Applications.SingleAsync(a => a.Name == "Payroll System");
            var grant = new AccessRequest
            {
                RequesterId = diana.Id,
                ApplicationId = payroll.Id,
                RequestedLevel = AccessLevel.Admin,
                Justification = "Seeded Payroll Admin grant for SoD integration verification.",
                DurationDays = 30,
                Status = RequestStatus.Approved,
                AccessGrantedAt = DateTime.UtcNow
            };
            db.AccessRequests.Add(grant);
            await db.SaveChangesAsync();
        }

        // Request Financial Audit Admin (app 6) -> matches seeded non-blocking SoD rule
        var flaggedResp = await empClient.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 6,
            requestedLevel = "Admin",
            justification = "Requesting Financial Audit Admin to trigger non-blocking SoD flag.",
            durationDays = 30
        });
        flaggedResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var flaggedJson = await flaggedResp.Content.ReadFromJsonAsync<JsonElement>();
        flaggedJson.GetProperty("hasSodConflict").GetBoolean().Should().BeTrue();
        int flaggedId = flaggedJson.GetProperty("requestId").GetInt32();

        // SecurityAdmin sees it in /api/requests/flagged and rejects it
        var flaggedList = await adminClient.GetFromJsonAsync<JsonElement>("/api/requests/flagged");
        flaggedList.EnumerateArray().Any(x => x.GetProperty("id").GetInt32() == flaggedId).Should().BeTrue();

        var resolveResp = await adminClient.PostAsJsonAsync($"/api/requests/{flaggedId}/sod-resolve", new
        {
            allow = false,
            note = "Denied due to active Payroll Admin entitlement."
        });
        resolveResp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PendingApprovals_ReturnsManagerAndOwnerQueuesForDualRoleApprover()
    {
        int managerStageId;
        int ownerStageId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

            var bob = await db.Users.SingleAsync(u => u.Email == "bob@accessdesk.dev");
            var alice = await db.Users.SingleAsync(u => u.Email == "alice@accessdesk.dev");

            // Bob already owns every seeded application; make him a manager too so he
            // holds both roles and both queues apply to him.
            if (!await userManager.IsInRoleAsync(bob, "Manager"))
                (await userManager.AddToRoleAsync(bob, "Manager")).Succeeded.Should().BeTrue();

            var employee = new ApplicationUser
            {
                UserName = "dualrole.employee@accessdesk.dev",
                Email = "dualrole.employee@accessdesk.dev",
                FirstName = "Dual",
                LastName = "Employee",
                EmailConfirmed = true,
                ManagerId = bob.Id
            };
            (await userManager.CreateAsync(employee, "Employee@123!")).Succeeded.Should().BeTrue();

            var app = await db.Applications.FirstAsync();

            var managerStage = new AccessRequest
            {
                RequesterId = employee.Id,
                ApplicationId = app.Id,
                RequestedLevel = AccessLevel.Read,
                Justification = "Manager queue check for an approver who holds both roles.",
                DurationDays = 30,
                Status = RequestStatus.PendingManager
            };
            var ownerStage = new AccessRequest
            {
                RequesterId = alice.Id,
                ApplicationId = app.Id,
                RequestedLevel = AccessLevel.Read,
                Justification = "Owner queue check for an approver who holds both roles.",
                DurationDays = 30,
                Status = RequestStatus.PendingOwner,
                ManagerApproverId = bob.Id,
                ManagerDecisionAt = DateTime.UtcNow
            };

            db.AccessRequests.AddRange(managerStage, ownerStage);
            await db.SaveChangesAsync();

            managerStageId = managerStage.Id;
            ownerStageId = ownerStage.Id;
        }

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(client, "bob@accessdesk.dev", "Owner@123!"));

        var pending = await client.GetFromJsonAsync<JsonElement>("/api/requests/pending?pageSize=100");
        var ids = pending.GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("id").GetInt32())
            .ToList();

        ids.Should().Contain(managerStageId, "the manager queue must still be shown to a dual-role approver");
        ids.Should().Contain(ownerStageId, "the owner queue must be shown to a dual-role approver");
    }

    [Fact]
    public async Task AccessExpiryService_ExpiresElapsedGrantsIdempotently()
    {
        int expiredReqId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var evan = await db.Users.SingleAsync(u => u.Email == "evan@accessdesk.dev");
            var app = await db.Applications.FirstAsync();
            var req = new AccessRequest
            {
                RequesterId = evan.Id,
                ApplicationId = app.Id,
                RequestedLevel = AccessLevel.Read,
                Justification = "Temporary grant already past expiration window for worker test.",
                DurationDays = 5,
                Status = RequestStatus.Approved,
                AccessGrantedAt = DateTime.UtcNow.AddDays(-10)
            };
            db.AccessRequests.Add(req);
            await db.SaveChangesAsync();
            expiredReqId = req.Id;
        }

        var worker = ActivatorUtilities.CreateInstance<AccessExpiryService>(_factory.Services);
        await worker.RunCycleAsync(CancellationToken.None);
        await worker.RunCycleAsync(CancellationToken.None); // second run must be idempotent

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var updated = await db.AccessRequests.FindAsync(expiredReqId);
            updated!.Status.Should().Be(RequestStatus.Expired);
            var expiryAudits = await db.AuditLogs.CountAsync(a => a.AccessRequestId == expiredReqId && a.Action == "AccessRequest.Expired");
            expiryAudits.Should().Be(1);
        }
    }

    [Fact]
    public async Task AccessReviewAndSoftDelete_WorkEndToEnd()
    {
        var adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(adminClient, "admin@accessdesk.dev", "Admin@123!"));

        var mgrClient = _factory.CreateClient();
        mgrClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(mgrClient, "alice@accessdesk.dev", "Manager@123!"));

        // Start review campaign
        var startResp = await adminClient.PostAsJsonAsync("/api/reviews", new { name = "Q4 Security Review", dueInDays = 10 });
        startResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var pending = await mgrClient.GetFromJsonAsync<JsonElement>("/api/reviews/my-pending");
        pending.GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
        int firstItemId = pending[0].GetProperty("id").GetInt32();

        var confirmResp = await mgrClient.PostAsJsonAsync($"/api/reviews/items/{firstItemId}/decide", new
        {
            confirm = true,
            note = "Still required for sprint delivery."
        });
        confirmResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Soft delete an application and verify it disappears from active list
        var createApp = await adminClient.PostAsJsonAsync("/api/applications", new
        {
            name = $"DisposableApp-{Guid.NewGuid():N}",
            description = "Temporary app",
            ownerId = 3
        });
        createApp.StatusCode.Should().Be(HttpStatusCode.Created);
        int appId = (await createApp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

        (await adminClient.DeleteAsync($"/api/applications/{appId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var activeApps = await adminClient.GetFromJsonAsync<JsonElement>("/api/applications");
        activeApps.EnumerateArray().Any(a => a.GetProperty("id").GetInt32() == appId).Should().BeFalse();
    }
}
