using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

public class AuditIntegrityIntegrationTests
{
    [Fact]
    public async Task AuditChainVerification_ReturnsValidAfterWrite_AndRejectsApplicationMutation()
    {
        using var factory = new AccessDeskWebApplicationFactory();
        using var client = factory.CreateClient();

        var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "admin@accessdesk.dev",
            password = "Admin@123!"
        });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var loginJson = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", loginJson.GetProperty("accessToken").GetString());

        var createApp = await client.PostAsJsonAsync("/api/applications", new
        {
            name = $"AuditTestApp-{Guid.NewGuid():N}",
            description = "Audit chain verification test application",
            ownerId = 3
        });
        createApp.StatusCode.Should().Be(HttpStatusCode.Created);

        var validReport = await client.GetFromJsonAsync<JsonElement>("/api/audit-logs/verify");
        validReport.GetProperty("isValid").GetBoolean().Should().BeTrue();
        validReport.GetProperty("totalRecords").GetInt32().Should().BeGreaterThan(0);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
            var first = await db.AuditLogs.OrderBy(a => a.SequenceNumber).FirstAsync();
            first.Details = "Attempted modification through the application data context";

            var act = () => db.SaveChangesAsync();
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*append-only*");
        }

        var unchangedReport = await client.GetFromJsonAsync<JsonElement>("/api/audit-logs/verify");
        unchangedReport.GetProperty("isValid").GetBoolean().Should().BeTrue();
    }
}
