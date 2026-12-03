using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Persistence.Repositories;

namespace AccessDesk.IntegrationTests;

public class AuditIntegrityIntegrationTests
{
    /// <summary>
    /// Simulates an out-of-band SQL/DBA actor altering or deleting rows in the same
    /// InMemory database store without going through AccessDeskDbContext guards.
    /// </summary>
    private sealed class OutOfBandDbContext(DbContextOptions<OutOfBandDbContext> options) : DbContext(options)
    {
        public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AuditLog>().ToTable("AuditLogs");
            modelBuilder.Entity<AuditLog>().Ignore(a => a.DomainEvents);
            modelBuilder.Entity<AuditLog>().Ignore(a => a.Actor);
            modelBuilder.Entity<AuditLog>().Ignore(a => a.AccessRequest);
        }
    }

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

    [Fact]
    public async Task VerifyIntegrity_DetectsOutOfBandModificationAndDeletion()
    {
        var dbName = $"AuditTamper_{Guid.NewGuid():N}";
        var appOpts = new DbContextOptionsBuilder<AccessDeskDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var outOfBandOpts = new DbContextOptionsBuilder<OutOfBandDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (var appDb = new AccessDeskDbContext(appOpts))
        {
            appDb.AuditLogs.Add(AuditLog.Create("Action.One", "Test", 1, details: "first"));
            await appDb.SaveChangesAsync();
            appDb.AuditLogs.Add(AuditLog.Create("Action.Two", "Test", 2, details: "second"));
            await appDb.SaveChangesAsync();
            appDb.AuditLogs.Add(AuditLog.Create("Action.Three", "Test", 3, details: "third"));
            await appDb.SaveChangesAsync();

            var repo = new AuditLogRepository(appDb);
            var clean = await repo.VerifyIntegrityAsync();
            clean.IsValid.Should().BeTrue();
            clean.TotalRecords.Should().Be(3);
        }

        // 1. Out-of-band payload modification on record #2
        await using (var oob = new OutOfBandDbContext(outOfBandOpts))
        {
            var second = await oob.AuditLogs.SingleAsync(l => l.SequenceNumber == 2);
            second.Details = "TAMPERED_OUT_OF_BAND";
            await oob.SaveChangesAsync();
        }

        await using (var verifyDb = new AccessDeskDbContext(appOpts))
        {
            var repo = new AuditLogRepository(verifyDb);
            var report = await repo.VerifyIntegrityAsync();
            report.IsValid.Should().BeFalse();
            report.BrokenAtSequenceNumber.Should().Be(2);
            report.Reason.Should().Contain("RecordHash mismatch");
        }

        // 2. Out-of-band deletion of record #1 causes sequence gap on remaining records
        await using (var oob = new OutOfBandDbContext(outOfBandOpts))
        {
            var first = await oob.AuditLogs.SingleAsync(l => l.SequenceNumber == 1);
            oob.AuditLogs.Remove(first);
            await oob.SaveChangesAsync();
        }

        await using (var verifyDb = new AccessDeskDbContext(appOpts))
        {
            var repo = new AuditLogRepository(verifyDb);
            var report = await repo.VerifyIntegrityAsync();
            report.IsValid.Should().BeFalse();
            report.Reason.Should().Contain("Sequence gap");
        }
    }
}
