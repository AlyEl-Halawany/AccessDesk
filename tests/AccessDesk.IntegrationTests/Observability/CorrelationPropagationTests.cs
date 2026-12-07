using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests.Observability;

/// <summary>
/// One id has to reconstruct a whole decision: the request that asked for it, the audit row
/// that records it, and the outbox message that delivers its side effect later, on another
/// thread, after the response has gone.
/// </summary>
public class CorrelationPropagationTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private const string CorrelationHeader = "X-Correlation-Id";
    private readonly AccessDeskWebApplicationFactory _factory;

    public CorrelationPropagationTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task The_id_a_caller_sends_covers_the_audit_row_and_the_queued_outbox_message()
    {
        const string correlationId = "6f1c2a9b4d5e4c0f8a7b3d2e1f0a9b8c";
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!"));

        var response = await SubmitAsync(client, correlationId, applicationId: 1);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.GetValues(CorrelationHeader).Should().Contain(correlationId);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var audit = await db.Set<AuditLog>()
            .Where(a => a.CorrelationId == correlationId)
            .ToListAsync();
        audit.Should().NotBeEmpty("the audit row is the evidence for the decision the request made");

        var queued = await db.Set<OutboxMessage>()
            .Where(m => m.CorrelationId == correlationId)
            .ToListAsync();
        queued.Should().NotBeEmpty("the side effect is delivered after the request has gone");
        queued.Should().OnlyContain(m => m.EventType.Length > 0);
    }

    [Fact]
    public async Task A_caller_that_sends_no_id_gets_one_that_can_also_be_the_trace_id()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!"));

        var response = await SubmitAsync(client, correlationId: null, applicationId: 2);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        // 32 hex characters is what a W3C trace id is, so the id a caller is handed can be
        // used as one. Tracing off still yields this shape from the fallback.
        response.Headers.GetValues(CorrelationHeader).Single().Should().MatchRegex("^[0-9a-f]{32}$");
    }

    [Fact]
    public async Task An_over_long_caller_id_is_not_echoed_back()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!"));

        var response = await SubmitAsync(client, new string('a', 65), applicationId: 3);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var id = response.Headers.GetValues(CorrelationHeader).Single();
        id.Should().NotBe(new string('a', 65));
    }

    private static Task<HttpResponseMessage> SubmitAsync(
        HttpClient client, string? correlationId, int applicationId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/requests")
        {
            Content = JsonContent.Create(new
            {
                applicationId,
                requestedLevel = "Read",
                justification = "Correlation propagation check.",
                durationDays = 14
            })
        };

        if (correlationId is not null)
            request.Headers.TryAddWithoutValidation(CorrelationHeader, correlationId);

        return client.SendAsync(request);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }
}
