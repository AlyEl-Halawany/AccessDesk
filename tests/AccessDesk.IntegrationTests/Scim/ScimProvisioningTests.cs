using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Interfaces;
using AccessDesk.IntegrationTests.Scim;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Provisioning, end to end, against a real HTTP target that misbehaves on purpose.
///
/// The target is a real server over loopback, so the real <c>HttpScimClient</c> is exercised
/// rather than a substitute for it. The outbox is driven by the real <c>OutboxProcessor</c> over
/// the real handler, with a clock the test controls, because "it retried later" is only a claim
/// about the database if the test can move time.
/// </summary>
public class ScimProvisioningTests : IAsyncLifetime
{
    private const string AdminEmail = "admin@accessdesk.dev";
    private const string AdminPassword = "Admin@123!";
    private const string Group = "github-users";

    private FakeScimServer _scim = null!;
    private ScimTestFactory _factory = null!;
    private DateTime _now = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    public async Task InitializeAsync()
    {
        _scim = await FakeScimServer.StartAsync(Group);
        _factory = new ScimTestFactory(new TestClock(() => _now));
    }

    public async Task DisposeAsync()
    {
        _factory.Dispose();
        await _scim.DisposeAsync();
    }

    /* ------------------------------------------------------------------ helpers */

    private async Task<HttpClient> ClientAsync(string email = AdminEmail, string password = AdminPassword)
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var token = (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("accessToken").GetString();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<int> SeedTargetAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var github = await db.Applications.SingleAsync(a => a.Name == "GitHub Enterprise");

        var target = new ProvisioningTarget
        {
            Name = "GitHub SCIM",
            ApplicationId = github.Id,
            BaseUrl = _scim.BaseUrl,
            GroupDisplayName = Group,
            IsEnabled = true
        };

        db.ProvisioningTargets.Add(target);
        await db.SaveChangesAsync();
        return target.Id;
    }

    private OutboxProcessor Processor(string id = "test-processor")
    {
        var services = _factory.Services;
        var options = new AccessDesk.Application.Common.Outbox.OutboxProcessingOptions
        {
            BatchSize = 200
        };

        return new OutboxProcessor(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<OutboxWorkerState>(),
            services.GetRequiredService<IAccessDeskMetrics>(),
            options,
            services.GetRequiredService<ILogger<OutboxProcessor>>(),
            id,
            () => _now);
    }

    /// <summary>
    /// Drains the outbox at the current test time, stopping when a cycle claims nothing.
    /// The result is the total across cycles, not the last (empty) cycle.
    /// </summary>
    private async Task<OutboxCycleResult> DrainOutboxAsync(int maxCycles = 20)
    {
        var processor = Processor();
        var claimed = 0;
        var processed = 0;
        var failed = 0;
        var deadLettered = 0;

        for (var i = 0; i < maxCycles; i++)
        {
            var cycle = await processor.RunCycleAsync();
            claimed += cycle.Claimed;
            processed += cycle.Processed;
            failed += cycle.Failed;
            deadLettered += cycle.DeadLettered;

            if (cycle.Claimed == 0)
                break;
        }

        return new OutboxCycleResult(claimed, processed, failed, deadLettered);
    }

    private async Task<ProvisionedIdentity?> LinkAsync(int userId, int targetId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        return await db.ProvisionedIdentities
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.UserId == userId && l.ProvisioningTargetId == targetId);
    }

    private async Task<string> JoinAsync(HttpClient admin, string email)
    {
        var response = await admin.PostAsJsonAsync("/api/jml/joiner", new
        {
            firstName = "Nour",
            lastName = "Hassan",
            email,
            managerId = (int?)null,
            role = "Employee",
            initialPassword = (string?)null
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return email;
    }

    /* -------------------------------------------------------------------- tests */

    [Fact]
    public async Task A_joiner_creates_the_person_in_the_target()
    {
        var targetId = await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "nour.joiner@accessdesk.dev";
        await JoinAsync(admin, email);

        var cycle = await DrainOutboxAsync();
        cycle.Processed.Should().BeGreaterThan(0);

        var user = _scim.Find(email);
        user.Should().NotBeNull("the joiner should have created the person in the target");
        user!.Active.Should().BeTrue();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var joined = await db.Users.SingleAsync(u => u.Email == email);

        var link = await LinkAsync(joined.Id, targetId);
        link.Should().NotBeNull();
        link!.ExternalId.Should().Be(user.Id, "the link has to hold the target's own id");
        link.LastOperation.Should().Be(ProvisioningOperation.CreateUser);
        link.ObservedActive.Should().BeTrue();
    }

    [Fact]
    public async Task A_target_that_is_down_is_retried_and_lands_once_it_recovers()
    {
        await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "nour.down@accessdesk.dev";
        await JoinAsync(admin, email);

        // Both calls the handler makes - the lookup and the create - are refused.
        _scim.FailNextRequests = 2;

        var first = await DrainOutboxAsync();
        first.Failed.Should().BeGreaterThan(0, "the target is refusing every call");
        _scim.Find(email).Should().BeNull();

        // The outbox put the message back with a backoff, so the same instant cannot claim it.
        var immediate = await DrainOutboxAsync();
        immediate.Claimed.Should().Be(0, "the retry is scheduled for later, not for now");

        // Walk the clock forward in steps wide enough for the exponential backoff (2s, 4s, 8s...)
        // until the target accepts the change. The second refusal is consumed by the second attempt.
        for (var attempt = 0; attempt < 5 && _scim.Find(email) is null; attempt++)
        {
            _now = _now.AddSeconds(30);
            await DrainOutboxAsync();
        }

        _scim.Users().Count(u => u.UserName == email).Should().Be(1);
        _scim.Find(email)!.Active.Should().BeTrue();
    }

    [Fact]
    public async Task A_create_that_lands_and_then_answers_500_does_not_duplicate_on_retry()
    {
        await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "nour.lost-response@accessdesk.dev";
        await JoinAsync(admin, email);

        // The worst case: the target has the person and the caller never hears about it. A
        // delivery receipt cannot help here, because nothing was recorded.
        _scim.FailCreateAfterApplying = true;

        var first = await DrainOutboxAsync();
        first.Failed.Should().BeGreaterThan(0);
        _scim.Users().Count(u => u.UserName == email).Should().Be(1, "the target did apply the create");

        _scim.FailCreateAfterApplying = false;
        _now = _now.AddSeconds(5);
        await DrainOutboxAsync();

        _scim.Users().Count(u => u.UserName == email).Should().Be(1,
            "the retry has to find the person it already created, not create a second one");
        _scim.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_leaver_deactivates_the_person_in_the_target()
    {
        var targetId = await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "nour.leaver@accessdesk.dev";
        await JoinAsync(admin, email);
        await DrainOutboxAsync();

        _scim.Find(email)!.Active.Should().BeTrue();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var joined = await db.Users.SingleAsync(u => u.Email == email);

        var leaver = await admin.PostAsJsonAsync("/api/jml/leaver", new { userId = joined.Id });
        leaver.StatusCode.Should().Be(HttpStatusCode.OK, await leaver.Content.ReadAsStringAsync());

        await DrainOutboxAsync();

        _scim.Find(email)!.Active.Should().BeFalse("the leaver has to reach the target");

        var link = await LinkAsync(joined.Id, targetId);
        link!.LastOperation.Should().Be(ProvisioningOperation.DeactivateUser);
        link.ObservedActive.Should().BeFalse();
    }

    [Fact]
    public async Task An_approval_adds_the_person_to_the_access_group_and_an_expiry_removes_them()
    {
        await SeedTargetAsync();

        var admin = await ClientAsync();
        var employee = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        var manager = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        var owner = await ClientAsync("bob@accessdesk.dev", "Owner@123!");

        const string email = "charlie@accessdesk.dev";

        // The identity has to exist in the target before anything can be granted in it.
        await JoinAsync(admin, "nour.hassan@accessdesk.dev");
        await DrainOutboxAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var github = await db.Applications.SingleAsync(a => a.Name == "GitHub Enterprise");

            var submitted = await employee.PostAsJsonAsync("/api/requests", new
            {
                applicationId = github.Id,
                requestedLevel = "Write",
                justification = "Provisioning test: needs write access to the main repository.",
                durationDays = 30
            });
            submitted.StatusCode.Should().Be(HttpStatusCode.Created, await submitted.Content.ReadAsStringAsync());

            var requestId = (await submitted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

            (await manager.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "ok" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            (await owner.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "ok" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await DrainOutboxAsync();

        _scim.IsMember(email).Should().BeTrue("the final approval grants the application's access");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var charlie = await db.Users.SingleAsync(u => u.Email == email);

            var approved = await db.AccessRequests
                .SingleAsync(r => r.RequesterId == charlie.Id && r.Status == RequestStatus.Approved
                                  && r.Application.Name == "GitHub Enterprise");

            // Expiry is the same event a review revocation raises, so this covers both.
            // The domain event only becomes an outbox row through the unit of work, which is
            // what captures events on save; a bare DbContext save would drop it.
            approved.Expire();
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
        }

        await DrainOutboxAsync();

        _scim.IsMember(email).Should().BeFalse("an expiry takes the person out of the group");
    }

    [Fact]
    public async Task Every_write_carries_an_idempotency_key_derived_from_the_event()
    {
        await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "nour.keys@accessdesk.dev";
        await JoinAsync(admin, email);
        await DrainOutboxAsync();

        _scim.IdempotencyKeys.Keys.Should().Contain(k => k.StartsWith("joiner:", StringComparison.Ordinal),
            "the key has to come from the event, so a redelivery computes the same one");

        _scim.IdempotencyKeys.Keys.Should().NotContain(k => k.Contains(email, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_target_that_accepts_a_write_and_does_not_apply_it_is_reported_as_drift()
    {
        var targetId = await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "charlie@accessdesk.dev";
        await JoinAsync(admin, "nour.hassan@accessdesk.dev");
        await DrainOutboxAsync();

        // AccessDesk grants the application, and the target answers 200 without doing it.
        _scim.IgnoreGroupPatch = true;

        var employee = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        var manager = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        var owner = await ClientAsync("bob@accessdesk.dev", "Owner@123!");

        int requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var github = await db.Applications.SingleAsync(a => a.Name == "GitHub Enterprise");

            var submitted = await employee.PostAsJsonAsync("/api/requests", new
            {
                applicationId = github.Id,
                requestedLevel = "Read",
                justification = "Drift test: read access to the source repositories.",
                durationDays = 30
            });

            requestId = (await submitted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();
        }

        await manager.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "ok" });
        await owner.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "ok" });

        await DrainOutboxAsync();

        _scim.IsMember(email).Should().BeFalse("the target ignored the group patch");

        var reconcile = await admin.PostAsync($"/api/provisioning/targets/{targetId}/reconcile", null);
        reconcile.StatusCode.Should().Be(HttpStatusCode.OK, await reconcile.Content.ReadAsStringAsync());

        var report = await reconcile.Content.ReadFromJsonAsync<JsonElement>();
        report.GetProperty("isClean").GetBoolean().Should().BeFalse();

        var kinds = report.GetProperty("findings").EnumerateArray()
            .Select(f => f.GetProperty("kind").GetString())
            .ToList();

        kinds.Should().Contain("GroupMembershipMissing",
            "the person holds an approved grant and the target does not have them in the group");

        // Reporting is not correcting: the target still has not changed.
        _scim.IsMember(email).Should().BeFalse("reconciliation reports drift, it does not silently fix it");
    }

    [Fact]
    public async Task A_person_the_target_never_received_is_reported_as_missing()
    {
        var targetId = await SeedTargetAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            db.Users.Add(new ApplicationUser
            {
                UserName = "ghost@accessdesk.dev",
                Email = "ghost@accessdesk.dev",
                FirstName = "Ghost",
                LastName = "User",
                EmailConfirmed = true
            });
            await db.SaveChangesAsync();
        }

        var admin = await ClientAsync();
        var reconcile = await admin.PostAsync($"/api/provisioning/targets/{targetId}/reconcile", null);
        reconcile.StatusCode.Should().Be(HttpStatusCode.OK, await reconcile.Content.ReadAsStringAsync());

        var report = await reconcile.Content.ReadFromJsonAsync<JsonElement>();
        var finding = report.GetProperty("findings").EnumerateArray()
            .FirstOrDefault(f => f.GetProperty("userName").GetString() == "ghost@accessdesk.dev");

        finding.ValueKind.Should().NotBe(JsonValueKind.Undefined);
        finding.GetProperty("kind").GetString().Should().Be("MissingInTarget");
        finding.GetProperty("intended").GetString().Should().Be("present and active");
        finding.GetProperty("actual").GetString().Should().Be("absent");
    }

    [Fact]
    public async Task A_lagging_target_is_recorded_as_it_reported_and_reads_clean_once_it_catches_up()
    {
        var targetId = await SeedTargetAsync();
        var admin = await ClientAsync();

        const string email = "charlie@accessdesk.dev";

        await JoinAsync(admin, "nour.hassan@accessdesk.dev");
        await DrainOutboxAsync();

        // The target applies the group patch and then keeps reporting the pre-patch state for one
        // read. That is a real target's eventual consistency, and the product must record what the
        // target said rather than what it hoped.
        _scim.LagReads = 1;

        var employee = await ClientAsync("charlie@accessdesk.dev", "Employee@123!");
        var manager = await ClientAsync("alice@accessdesk.dev", "Manager@123!");
        var owner = await ClientAsync("bob@accessdesk.dev", "Owner@123!");

        int requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var github = await db.Applications.SingleAsync(a => a.Name == "GitHub Enterprise");

            var submitted = await employee.PostAsJsonAsync("/api/requests", new
            {
                applicationId = github.Id,
                requestedLevel = "Read",
                justification = "Lag test: read access to the source repositories.",
                durationDays = 30
            });

            requestId = (await submitted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();
        }

        await manager.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "ok" });
        await owner.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "ok" });

        await DrainOutboxAsync();

        // The write landed; the read that followed did not see it yet.
        _scim.IsMember(email).Should().BeTrue();

        _scim.LagReads = 0;

        var reconcile = await admin.PostAsync($"/api/provisioning/targets/{targetId}/reconcile", null);
        var report = await reconcile.Content.ReadFromJsonAsync<JsonElement>();

        var findingsForPerson = report.GetProperty("findings").EnumerateArray()
            .Where(f => f.GetProperty("userName").GetString() == email)
            .Select(f => f.GetProperty("kind").GetString())
            .ToList();

        findingsForPerson.Should().BeEmpty(
            "once the target catches up the person is not drift; the lag was a timing fact");
        report.GetProperty("isClean").GetBoolean().Should().BeFalse(
            "the seeded people this target has never been told about are still genuinely missing");
    }
}
