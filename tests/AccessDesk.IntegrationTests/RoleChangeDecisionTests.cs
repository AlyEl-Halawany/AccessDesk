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
/// A decision and a change to the approver's standing, landing at the same time.
///
/// The manager step is authorized from the manager relationship on the request, and the mover
/// changes exactly that relationship. The two writes are in separate transactions, so what has
/// to hold is coherence rather than a particular winner: the request is never approved by a
/// manager who no longer manages the requester, never carries two manager approvals, and no
/// audit row is ever written without an actor.
///
/// The concurrent case runs two real requests against one host. The in-memory provider used by
/// this factory does not raise row-version conflicts, so these tests prove the outcome rules and
/// the audit attribution, not the database's locking. <c>OutboxTransactionTests</c> and
/// <c>ExpiryClaimTransactionTests</c> cover the relational concurrency the providers enforce.
/// </summary>
public class RoleChangeDecisionTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public RoleChangeDecisionTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    private async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private async Task<int> SeedPendingManagerRequestAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var evan = await db.Users.SingleAsync(u => u.Email == "evan@accessdesk.dev");
        var app = await db.Applications.FirstAsync();

        var request = new AccessRequest
        {
            RequesterId = evan.Id,
            ApplicationId = app.Id,
            RequestedLevel = AccessLevel.Read,
            Justification = "Pending manager step, raced against a change to the approver's standing.",
            DurationDays = 5,
            Status = RequestStatus.PendingManager
        };

        db.AccessRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private async Task<int> UserIdAsync(string email)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        return (await db.Users.SingleAsync(u => u.Email == email)).Id;
    }

    private async Task<HttpClient> ClientForAsync(string email, string password)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));
        return client;
    }

    private async Task<HttpResponseMessage> MoveEvanToBobAsync(HttpClient adminClient, int evanId, int bobId) =>
        await adminClient.PostAsJsonAsync("/api/jml/mover", new { userId = evanId, newManagerId = bobId });

    [Fact]
    public async Task A_decision_that_lands_first_is_recorded_against_the_manager_who_made_it()
    {
        var requestId = await SeedPendingManagerRequestAsync();
        var aliceId = await UserIdAsync("alice@accessdesk.dev");
        var evanId = await UserIdAsync("evan@accessdesk.dev");
        var bobId = await UserIdAsync("bob@accessdesk.dev");

        var alice = await ClientForAsync("alice@accessdesk.dev", "Manager@123!");
        var admin = await ClientForAsync("admin@accessdesk.dev", "Admin@123!");

        var approval = await alice.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Approved before the move." });
        approval.StatusCode.Should().Be(HttpStatusCode.OK);

        var move = await MoveEvanToBobAsync(admin, evanId, bobId);
        move.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();

        var request = await db.AccessRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        request.Status.Should().Be(RequestStatus.PendingOwner);

        var approvals = await db.AuditLogs.AsNoTracking()
            .Where(a => a.AccessRequestId == requestId && a.Action == "AccessRequest.ApprovedByManager")
            .ToListAsync();
        approvals.Should().ContainSingle();
        approvals[0].ActorId.Should().Be(aliceId, "the step names the principal who took it");
    }

    [Fact]
    public async Task A_decision_after_the_move_is_refused_and_writes_no_approval()
    {
        var requestId = await SeedPendingManagerRequestAsync();
        var evanId = await UserIdAsync("evan@accessdesk.dev");
        var bobId = await UserIdAsync("bob@accessdesk.dev");

        var alice = await ClientForAsync("alice@accessdesk.dev", "Manager@123!");
        var admin = await ClientForAsync("admin@accessdesk.dev", "Admin@123!");

        (await MoveEvanToBobAsync(admin, evanId, bobId)).StatusCode.Should().Be(HttpStatusCode.OK);

        var approval = await alice.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Too late." });
        approval.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "the old manager no longer manages the requester");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();

        var request = await db.AccessRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        request.Status.Should().Be(RequestStatus.PendingManager);
        (await db.AuditLogs.AsNoTracking().CountAsync(a => a.AccessRequestId == requestId && a.Action == "AccessRequest.ApprovedByManager"))
            .Should().Be(0);
    }

    [Fact]
    public async Task A_decision_and_a_move_at_the_same_instant_leave_one_coherent_outcome()
    {
        var requestId = await SeedPendingManagerRequestAsync();
        var evanId = await UserIdAsync("evan@accessdesk.dev");
        var bobId = await UserIdAsync("bob@accessdesk.dev");

        var alice = await ClientForAsync("alice@accessdesk.dev", "Manager@123!");
        var admin = await ClientForAsync("admin@accessdesk.dev", "Admin@123!");

        var approvalTask = alice.PostAsJsonAsync($"/api/requests/{requestId}/approve", new { note = "Racing the move." });
        var moveTask = MoveEvanToBobAsync(admin, evanId, bobId);
        await Task.WhenAll(approvalTask, moveTask);

        var approval = await approvalTask;
        var move = await moveTask;
        move.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();

        var request = await db.AccessRequests.AsNoTracking().SingleAsync(r => r.Id == requestId);
        var approvals = await db.AuditLogs.AsNoTracking()
            .Where(a => a.AccessRequestId == requestId && a.Action == "AccessRequest.ApprovedByManager")
            .ToListAsync();
        var decisionRows = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Action == "AccessRequest.ApprovedByManager" || a.Action == "JmlMover")
            .ToListAsync();

        if (approval.StatusCode == HttpStatusCode.OK)
        {
            request.Status.Should().Be(RequestStatus.PendingOwner, "a committed approval moves the request on");
            approvals.Should().ContainSingle("the manager step is taken once");
        }
        else
        {
            approval.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            request.Status.Should().Be(RequestStatus.PendingManager, "a refused decision changes nothing");
            approvals.Should().BeEmpty("a refused decision writes no approval row");
        }

        decisionRows.Should().NotBeEmpty();
        decisionRows.Should().OnlyContain(a => a.ActorId != null,
            "every write on the chain names the principal behind it");
    }
}
