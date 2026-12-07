using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Dead-letter recovery through the API: an administrator lists what will never be delivered
/// again and puts one message back in the queue, and that replay is a real action on the audit
/// chain. Before the endpoint existed the same recovery was an unaudited UPDATE against the
/// table, which is the one recovery path a governance product should not leave invisible.
/// </summary>
public class OutboxDeadLetterReplayTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public OutboxDeadLetterReplayTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    private async Task<HttpClient> SignedInAsync(string email, string password)
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private Task<HttpClient> AdministratorAsync() => SignedInAsync("admin@accessdesk.dev", "Admin@123!");

    /// <summary>
    /// Writes a message and spends its whole attempt budget, which is what the processor does to
    /// a poison message: five failures and then DeadLettered.
    /// </summary>
    private async Task<long> SeedDeadLetterAsync(string eventType = nameof(SodConflictDetectedEvent))
    {
        var serializer = _factory.Services.GetRequiredService<IOutboxSerializer>();
        var payload = serializer.Serialize(new SodConflictDetectedEvent(
            0, 4, 5, AccessLevel.Admin, IsBlocking: true,
            "Replayed poison message", DateTime.UtcNow)).Payload;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var message = OutboxMessage.Create(eventType, payload, DateTime.UtcNow, DateTime.UtcNow);

        for (var attempt = 0; attempt < OutboxRetryPolicy.Default.MaxAttempts; attempt++)
            message.MarkAttemptFailed("No outbox handler is registered for this event type.", DateTime.UtcNow, OutboxRetryPolicy.Default);

        message.IsDeadLettered.Should().BeTrue("the seeded message has spent its attempt budget");
        db.OutboxMessages.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    }

    private async Task<OutboxMessage> ReadAsync(long id)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        return await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    [Fact]
    public async Task An_administrator_sees_the_dead_letters()
    {
        var id = await SeedDeadLetterAsync();
        var admin = await AdministratorAsync();

        var response = await admin.GetAsync("/api/outbox/dead-letters");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var items = body.GetProperty("items").EnumerateArray().ToList();

        items.Should().Contain(item =>
            item.GetProperty("id").GetInt64() == id &&
            item.GetProperty("eventType").GetString() == nameof(SodConflictDetectedEvent) &&
            item.GetProperty("lastError").GetString()!.Contains("No outbox handler"));
    }

    [Fact]
    public async Task A_manager_cannot_see_or_replay_dead_letters()
    {
        var id = await SeedDeadLetterAsync();
        var manager = await SignedInAsync("alice@accessdesk.dev", "Manager@123!");

        (await manager.GetAsync("/api/outbox/dead-letters")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);

        (await manager.PostAsync($"/api/outbox/dead-letters/{id}/replay", null)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);

        (await ReadAsync(id)).IsDeadLettered.Should().BeTrue("a refused caller changed nothing");
    }

    [Fact]
    public async Task Replaying_a_dead_letter_resets_every_field_the_claim_query_reads_and_audits_it()
    {
        var id = await SeedDeadLetterAsync();
        var admin = await AdministratorAsync();

        var response = await admin.PostAsync($"/api/outbox/dead-letters/{id}/replay", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var replayed = await ReadAsync(id);
        replayed.Status.Should().Be(OutboxMessageStatus.Pending);
        replayed.AttemptCount.Should().Be(0, "the budget is reset or the next failure dead-letters it again");
        replayed.LockedBy.Should().BeNull("a live lease left behind would hide the row from the processor");
        replayed.LockedUntil.Should().BeNull();
        replayed.DeadLetteredAt.Should().BeNull();
        replayed.LastError.Should().BeNull();
        replayed.CanBeClaimed(DateTime.UtcNow).Should().BeTrue("the processor has to be able to claim it now");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var audit = await db.AuditLogs.SingleAsync(
            log => log.Action == Domain.Constants.AuditActions.OutboxDeadLetterReplayed && log.EntityId == (int)id);

        audit.EntityType.Should().Be(Domain.Constants.EntityTypes.OutboxMessage);
        audit.ActorId.Should().NotBeNull("the replay names the administrator who did it");
        audit.NewValues.Should().Be(nameof(OutboxMessageStatus.Pending));
        audit.OldValues.Should().Be(nameof(OutboxMessageStatus.DeadLettered));
        audit.Details.Should().Contain(nameof(SodConflictDetectedEvent));
    }

    [Fact]
    public async Task A_second_replay_of_the_same_message_is_refused()
    {
        var id = await SeedDeadLetterAsync();
        var admin = await AdministratorAsync();

        (await admin.PostAsync($"/api/outbox/dead-letters/{id}/replay", null)).StatusCode
            .Should().Be(HttpStatusCode.OK);

        var second = await admin.PostAsync($"/api/outbox/dead-letters/{id}/replay", null);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // The refusal is a ProblemDetails body that names the message the caller lost.
        var problem = await second.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("status").GetInt32().Should().Be(409);
        problem.GetProperty("messageId").GetInt64().Should().Be(id);
        problem.GetProperty("detail").GetString().Should().Contain(id.ToString());
        problem.GetProperty("outboxStatus").GetString().Should().Be("Pending");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var auditRows = await db.AuditLogs.CountAsync(
            log => log.Action == Domain.Constants.AuditActions.OutboxDeadLetterReplayed && log.EntityId == (int)id);

        auditRows.Should().Be(1, "a refused replay writes no audit row of its own");
    }

    [Fact]
    public async Task Replaying_a_message_that_is_not_dead_lettered_is_refused()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var pending = OutboxMessage.Create(
            nameof(SodConflictDetectedEvent), "{}", DateTime.UtcNow, DateTime.UtcNow);
        db.OutboxMessages.Add(pending);
        await db.SaveChangesAsync();

        var admin = await AdministratorAsync();
        var response = await admin.PostAsync($"/api/outbox/dead-letters/{pending.Id}/replay", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(pending.Id)).Status.Should().Be(OutboxMessageStatus.Pending);

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("messageId").GetInt64().Should().Be(pending.Id);
    }

    [Fact]
    public async Task Replaying_an_unknown_message_is_not_found()
    {
        var admin = await AdministratorAsync();
        var response = await admin.PostAsync("/api/outbox/dead-letters/99999999/replay", null);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}

