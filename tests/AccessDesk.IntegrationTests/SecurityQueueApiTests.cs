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

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The security administrator's queue over HTTP: ordered by risk, and every number in it
/// traceable to the inputs that produced it.
/// </summary>
public class SecurityQueueApiTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public SecurityQueueApiTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    private async Task<HttpClient> LoginAsync(string email, string password)
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>
    /// Two grants that differ on every input the scorer reads: one administrative, long-lived,
    /// dormant and crossing the trust boundary; one read-only, short-lived, active and internal.
    /// </summary>
    private async Task<(int RiskyRequestId, int CalmRequestId)> SeedTwoGrantsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();

        var risky = await db.Users.SingleAsync(u => u.Email == "diana@accessdesk.dev");
        var calm = await db.Users.SingleAsync(u => u.Email == "charlie@accessdesk.dev");
        var payroll = await db.Applications.SingleAsync(a => a.Name == "Payroll System");
        var wiki = await db.Applications.SingleAsync(a => a.Name == "Jira");

        risky.TrustBoundary = TrustBoundary.Partner;
        risky.CreatedAt = DateTime.UtcNow.AddDays(-400);

        var riskyGrant = new AccessRequest
        {
            RequesterId = risky.Id,
            ApplicationId = payroll.Id,
            RequestedLevel = AccessLevel.Admin,
            Justification = "Seeded administrative grant for the security queue ordering test.",
            DurationDays = 365,
            Status = RequestStatus.Approved,
            AccessGrantedAt = DateTime.UtcNow
        };

        var calmGrant = new AccessRequest
        {
            RequesterId = calm.Id,
            ApplicationId = wiki.Id,
            RequestedLevel = AccessLevel.Read,
            Justification = "Seeded read-only grant for the security queue ordering test.",
            DurationDays = 1,
            Status = RequestStatus.Approved,
            AccessGrantedAt = DateTime.UtcNow
        };

        db.AccessRequests.AddRange(riskyGrant, calmGrant);
        await db.SaveChangesAsync();

        return (riskyGrant.Id, calmGrant.Id);
    }

    [Fact]
    public async Task The_queue_puts_the_riskier_grant_first_and_shows_the_arithmetic_behind_every_score()
    {
        var (riskyId, calmId) = await SeedTwoGrantsAsync();
        var admin = await LoginAsync("admin@accessdesk.dev", "Admin@123!");

        var response = await admin.GetAsync("/api/security/queue?limit=200");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("considered").GetInt32().Should().BeGreaterThan(0);
        body.GetProperty("thresholds").GetProperty("totalWeight").GetInt32().Should().Be(100);

        var items = body.GetProperty("items").EnumerateArray().ToList();
        var scores = items.Select(i => i.GetProperty("score").GetInt32()).ToList();
        scores.Should().BeInDescendingOrder("the queue is ordered by risk, not by age or id");

        var risky = items.Single(i => i.GetProperty("requestId").GetInt32() == riskyId);
        var calm = items.Single(i => i.GetProperty("requestId").GetInt32() == calmId);

        risky.GetProperty("score").GetInt32().Should().BeGreaterThan(calm.GetProperty("score").GetInt32());
        items.IndexOf(risky).Should().BeLessThan(items.IndexOf(calm));

        // Every number on the row adds up: the factors are the score, and each factor names the
        // input it read, the weight it carries and the points it contributed.
        foreach (var item in items)
        {
            var factors = item.GetProperty("factors").EnumerateArray().ToList();
            factors.Should().HaveCount(5, "all five inputs are always shown, including the ones that added nothing");
            factors.Sum(f => f.GetProperty("points").GetInt32()).Should().Be(item.GetProperty("score").GetInt32());
            factors.Sum(f => f.GetProperty("weight").GetInt32()).Should().Be(100);

            foreach (var factor in factors)
            {
                factor.GetProperty("input").GetString().Should().NotBeNullOrWhiteSpace();
                factor.GetProperty("explanation").GetString().Should().NotBeNullOrWhiteSpace();
                factor.GetProperty("normalized").GetDecimal().Should().BeInRange(0m, 1m);
            }
        }

        risky.GetProperty("factors").EnumerateArray()
            .Single(f => f.GetProperty("key").GetString() == "privilege")
            .GetProperty("points").GetInt32().Should().Be(30, "administrative access carries the full privilege weight");
    }

    [Fact]
    public async Task The_queue_can_be_narrowed_to_a_band_and_a_kind_without_reordering()
    {
        await SeedTwoGrantsAsync();
        var admin = await LoginAsync("admin@accessdesk.dev", "Admin@123!");

        var everything = await admin.GetFromJsonAsync<JsonElement>("/api/security/queue?limit=500");
        var allScores = everything.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("score").GetInt32()).ToList();

        var high = await admin.GetFromJsonAsync<JsonElement>("/api/security/queue?limit=500&band=High,Critical");
        var highItems = high.GetProperty("items").EnumerateArray().ToList();

        highItems.Should().OnlyContain(i =>
            i.GetProperty("band").GetString() == "High" || i.GetProperty("band").GetString() == "Critical");

        if (highItems.Count > 0)
        {
            highItems.Select(i => i.GetProperty("score").GetInt32()).Should().BeInDescendingOrder();
            highItems.Select(i => i.GetProperty("score").GetInt32())
                .Should().BeSubsetOf(allScores, "filtering does not change a score, only what is shown");
        }

        var grantsOnly = await admin.GetFromJsonAsync<JsonElement>("/api/security/queue?limit=500&kind=StandingGrant");
        grantsOnly.GetProperty("items").EnumerateArray()
            .Should().OnlyContain(i => i.GetProperty("kind").GetString() == "StandingGrant");
    }

    [Fact]
    public async Task The_queue_is_not_readable_without_the_security_queue_permission()
    {
        var employee = await LoginAsync("charlie@accessdesk.dev", "Employee@123!");

        var response = await employee.GetAsync("/api/security/queue");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
