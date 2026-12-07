using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using AccessDesk.Infrastructure.Observability;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.IntegrationTests.Observability;

/// <summary>
/// What an operator can actually see from outside the process: the scrape, and the readiness
/// payload that a load balancer reads.
/// </summary>
public class MetricsEndpointTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public MetricsEndpointTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task A_request_is_labelled_by_its_route_template_and_never_by_its_path()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!"));

        // A real id, so a path label would be visible as a numeric series.
        var detail = await client.GetAsync("/api/requests/1");
        detail.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);

        var scrape = await client.GetStringAsync("/metrics");

        scrape.Should().Contain("route=\"api/requests/{id:int}\"",
            "the route template keeps the series count bounded");
        scrape.Should().NotContain("route=\"/api/requests/1\"",
            "a label per request id is a scrape that grows without bound");
        scrape.Should().Contain("accessdesk_http_request_duration_seconds_bucket");
    }

    [Fact]
    public async Task The_active_session_gauge_counts_a_live_session()
    {
        var client = _factory.CreateClient();
        await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!");

        var metrics = new AccessDeskMetrics();
        var service = new SessionMetricsService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            metrics,
            Options.Create(new ObservabilityOptions()),
            NullLogger<SessionMetricsService>.Instance);

        var count = await service.RefreshAsync();
        count.Should().BeGreaterThan(0);

        var scrape = await client.GetStringAsync("/metrics");
        scrape.Should().Contain($"accessdesk_sessions_active {count}");
    }

    [Fact]
    public async Task Readiness_reports_the_audit_chain_and_the_outbox()
    {
        var client = _factory.CreateClient();

        var body = await client.GetStringAsync("/health/ready");

        body.Should().Contain("audit_chain");
        body.Should().Contain("outbox");
        body.Should().Contain("canAppend");
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }
}
