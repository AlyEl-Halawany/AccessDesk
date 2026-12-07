using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Certification at the size a real quarter produces.
///
/// The point is not that three thousand rows work; it is that the campaign survives them: a scope
/// that selects a population, a bulk decision that commits in one transaction, a close that turns
/// silence into revocation, and a reopen that keeps every decision already made. The timings are
/// written to the test output rather than asserted tightly, because a wall-clock bound on a shared
/// CI box is a flaky test; the loose ceilings here only catch an order-of-magnitude regression.
/// </summary>
public class CertificationVolumeTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private const int ItemCount = 3000;
    private const int Employees = 40;

    private readonly AccessDeskWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;

    public CertificationVolumeTests(AccessDeskWebApplicationFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    private async Task<HttpClient> AdminAsync()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "admin@accessdesk.dev",
            password = "Admin@123!"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>
    /// A population the size of a real quarter: <see cref="ItemCount"/> approved grants held by
    /// <see cref="Employees"/> people, all in one application, every person reporting to a manager
    /// so every grant can become a review item.
    /// </summary>
    private async Task<(int ApplicationId, int ManagerId)> SeedPopulationAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();

        var manager = await db.Users.SingleAsync(u => u.Email == "alice@accessdesk.dev");

        var application = new AccessDesk.Domain.Entities.Application
        {
            Name = "Volume Ledger",
            Description = "The application the volume certification test scopes a campaign to.",
            OwnerId = (await db.Users.SingleAsync(u => u.Email == "bob@accessdesk.dev")).Id,
            IsActive = true
        };

        db.Applications.Add(application);
        await db.SaveChangesAsync();

        var people = new List<ApplicationUser>(Employees);
        for (var i = 0; i < Employees; i++)
        {
            people.Add(new ApplicationUser
            {
                UserName = $"volume.employee{i:D3}@accessdesk.dev",
                Email = $"volume.employee{i:D3}@accessdesk.dev",
                FirstName = "Volume",
                LastName = $"Employee {i:D3}",
                EmailConfirmed = true,
                ManagerId = manager.Id
            });
        }

        db.Users.AddRange(people);
        await db.SaveChangesAsync();

        var grants = new List<AccessRequest>(ItemCount);
        for (var i = 0; i < ItemCount; i++)
        {
            var person = people[i % Employees];
            grants.Add(new AccessRequest
            {
                RequesterId = person.Id,
                ApplicationId = application.Id,
                RequestedLevel = i % 3 == 0 ? AccessLevel.Admin : i % 3 == 1 ? AccessLevel.Write : AccessLevel.Read,
                Justification = "Seeded grant for the volume certification test, long enough to pass validation.",
                DurationDays = 30 + (i % 60),
                Status = RequestStatus.Approved,
                AccessGrantedAt = DateTime.UtcNow.AddDays(-(i % 20))
            });

            // Saved in batches: one SaveChanges of three thousand tracked rows is a slow test, not
            // a fast product, and the test is about the campaign, not about EF's insert batching.
            if (grants.Count == 500)
            {
                db.AccessRequests.AddRange(grants);
                await db.SaveChangesAsync();
                grants.Clear();
            }
        }

        if (grants.Count > 0)
        {
            db.AccessRequests.AddRange(grants);
            await db.SaveChangesAsync();
        }

        return (application.Id, manager.Id);
    }

    private static async Task<int> StartCampaignAsync(HttpClient admin, int applicationId, string name)
    {
        var started = Stopwatch.StartNew();
        var response = await admin.PostAsJsonAsync("/api/reviews", new
        {
            name,
            dueInDays = 14,
            scope = "Application",
            applicationId,
            managerId = (int?)null,
            revokeOnNonResponse = true
        });
        started.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("itemsCreated").GetInt32().Should().Be(ItemCount,
            "an application-scoped campaign selects every approved grant in that application");

        return body.GetProperty("id").GetInt32();
    }

    [Fact]
    public async Task A_campaign_of_three_thousand_items_is_decided_in_bulk_closed_on_non_response_and_reopened_intact()
    {
        var (applicationId, _) = await SeedPopulationAsync();
        var admin = await AdminAsync();

        var createWatch = Stopwatch.StartNew();
        var campaignId = await StartCampaignAsync(admin, applicationId, "Q4 2026 Volume Certification");
        createWatch.Stop();

        // Reading a page of a three-thousand-item campaign: the counts come from the aggregate, so
        // the page does not move every item across the wire to produce four numbers.
        var pageWatch = Stopwatch.StartNew();
        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/reviews/{campaignId}?page=1&pageSize=200");
        pageWatch.Stop();

        detail.GetProperty("totalItems").GetInt32().Should().Be(ItemCount);
        detail.GetProperty("pendingItems").GetInt32().Should().Be(ItemCount);
        detail.GetProperty("items").GetArrayLength().Should().Be(200);

        var allItems = new List<int>(ItemCount);
        for (var page = 1; page <= ItemCount / 200; page++)
        {
            var pageBody = await admin.GetFromJsonAsync<JsonElement>($"/api/reviews/{campaignId}?page={page}&pageSize=200");
            foreach (var item in pageBody.GetProperty("items").EnumerateArray())
                allItems.Add(item.GetProperty("id").GetInt32());
        }

        allItems.Should().HaveCount(ItemCount).And.OnlyHaveUniqueItems();

        // Two thirds confirmed in one call, which is the size a manager actually sends.
        var firstBulk = allItems.Take(2000).ToList();
        var bulkWatch = Stopwatch.StartNew();
        var confirmed = await admin.PostAsJsonAsync($"/api/reviews/{campaignId}/items/bulk-decide", new
        {
            itemIds = firstBulk,
            confirm = true,
            note = "Certified in bulk for the quarter."
        });
        bulkWatch.Stop();

        confirmed.StatusCode.Should().Be(HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync());
        var confirmedBody = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
        confirmedBody.GetProperty("decided").GetInt32().Should().Be(2000);
        confirmedBody.GetProperty("skipped").GetArrayLength().Should().Be(0);

        // Closing with a third outstanding: silence is not consent, so the remaining grants end.
        var closeWatch = Stopwatch.StartNew();
        var closed = await admin.PostAsJsonAsync($"/api/reviews/{campaignId}/close", new { reason = "DueDateReached" });
        closeWatch.Stop();

        closed.StatusCode.Should().Be(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync());
        var closedBody = await closed.Content.ReadFromJsonAsync<JsonElement>();
        closedBody.GetProperty("undecidedAtClose").GetInt32().Should().Be(1000);
        closedBody.GetProperty("revokedOnNonResponse").GetInt32().Should().Be(1000);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var expired = await db.AccessRequests.CountAsync(r =>
                r.ApplicationId == applicationId && r.Status == RequestStatus.Expired);
            expired.Should().Be(1000, "a revoked grant is not left standing after the campaign closes");
        }

        // Reopening keeps every decision and puts the campaign back in service.
        var reopened = await admin.PostAsJsonAsync($"/api/reviews/{campaignId}/reopen", new { reselect = false });
        reopened.StatusCode.Should().Be(HttpStatusCode.OK, await reopened.Content.ReadAsStringAsync());
        (await reopened.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reopenCount").GetInt32().Should().Be(1);

        var afterReopen = await admin.GetFromJsonAsync<JsonElement>($"/api/reviews/{campaignId}?page=1&pageSize=1");
        afterReopen.GetProperty("isCompleted").GetBoolean().Should().BeFalse();
        afterReopen.GetProperty("confirmedItems").GetInt32().Should().Be(2000, "prior decisions survive a reopen");
        afterReopen.GetProperty("revokedItems").GetInt32().Should().Be(1000);
        afterReopen.GetProperty("pendingItems").GetInt32().Should().Be(0);

        // A closed campaign refuses decisions; a reopened one accepts them again.
        var lateDecision = await admin.PostAsJsonAsync($"/api/reviews/{campaignId}/items/bulk-decide", new
        {
            itemIds = allItems.Take(1).ToList(),
            confirm = false,
            note = "Late revocation."
        });
        lateDecision.StatusCode.Should().Be(HttpStatusCode.OK, "the campaign is open again");

        _output.WriteLine(
            "certification volume: {0} items | start campaign {1} ms | page of 200 {2} ms | bulk decide 2000 {3} ms | close with 1000 outstanding {4} ms",
            ItemCount, createWatch.ElapsedMilliseconds, pageWatch.ElapsedMilliseconds,
            bulkWatch.ElapsedMilliseconds, closeWatch.ElapsedMilliseconds);

        // Loose ceilings: these catch a query-per-item regression, not a slow machine.
        createWatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
        pageWatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        bulkWatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_campaign_closes_itself_when_the_last_item_is_decided()
    {
        var (applicationId, _) = await SeedPopulationAsync();
        var admin = await AdminAsync();

        var campaignId = await StartCampaignAsync(admin, applicationId, "Q4 2026 Full Certification");

        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/reviews/{campaignId}?page=1&pageSize=200");
        var ids = new List<int>(ItemCount);
        for (var page = 1; page <= ItemCount / 200; page++)
        {
            var pageBody = await admin.GetFromJsonAsync<JsonElement>($"/api/reviews/{campaignId}?page={page}&pageSize=200");
            foreach (var item in pageBody.GetProperty("items").EnumerateArray())
                ids.Add(item.GetProperty("id").GetInt32());
        }

        var decided = await admin.PostAsJsonAsync($"/api/reviews/{campaignId}/items/bulk-decide", new
        {
            itemIds = ids,
            confirm = true,
            note = "All confirmed."
        });

        decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());
        (await decided.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("decided").GetInt32().Should().Be(ItemCount);

        var after = await admin.GetFromJsonAsync<JsonElement>($"/api/reviews/{campaignId}?page=1&pageSize=1");
        after.GetProperty("isCompleted").GetBoolean().Should().BeTrue("nothing is outstanding, so the campaign finished on its own");
        after.GetProperty("closureReason").GetString().Should().Be("AllItemsDecided");
        after.GetProperty("pendingItems").GetInt32().Should().Be(0);

        // And a closed campaign cannot be decided again.
        var again = await admin.PostAsJsonAsync($"/api/reviews/{campaignId}/items/bulk-decide", new
        {
            itemIds = ids.Take(1).ToList(),
            confirm = false,
            note = "Too late."
        });
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}
