using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The second-factor sign-in writes two rows: the session, and the audit record that says a
/// second factor was verified. The record used to be written in a second transaction after the
/// session was already visible, so a failure there left a working session with no evidence of
/// the factor. The test watches the saves the real request makes and requires the two rows to be
/// in the same one.
/// </summary>
public class MfaSessionAuditTransactionTests
{
    private readonly record struct Save(bool AddsSession, bool AddsMfaAudit);

    /// <summary>Records what each save was about to write.</summary>
    private sealed class SaveCapture : SaveChangesInterceptor
    {
        private readonly List<Save> _saves = [];

        public IReadOnlyList<Save> Saves
        {
            get { lock (_saves) return _saves.ToList(); }
        }

        public void Reset()
        {
            lock (_saves) _saves.Clear();
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries()
                .Where(e => e.State == EntityState.Added)
                .Select(e => e.Entity)
                .ToList();

            var save = new Save(
                added.OfType<UserSession>().Any(),
                added.OfType<AuditLog>().Any(a => a.Action == AuditActions.MfaSucceeded));

            lock (_saves) _saves.Add(save);

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class MockFactorFactory : AccessDeskWebApplicationFactory
    {
        public MockFactorFactory(SaveCapture capture) : base([capture]) { }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Authentication:Mfa:Provider", "Mock");
            builder.UseSetting("Authentication:Mfa:MockCode", "246810");
        }
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string url, object? body)
    {
        var response = body is null
            ? await client.PostAsync(url, null)
            : await client.PostAsJsonAsync(url, body);

        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{url} should succeed");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task The_second_factor_audit_row_is_written_in_the_same_save_as_the_session()
    {
        var capture = new SaveCapture();
        using var factory = new MockFactorFactory(capture);
        var client = factory.CreateClient();

        // Enrol the mock factor on a user who signs in with a password today.
        var first = await PostAsync(client, "/api/auth/login",
            new { email = "diana@accessdesk.dev", password = "Employee@123!" });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", first.GetProperty("accessToken").GetString());

        await PostAsync(client, "/api/auth/mfa/enroll", null);
        await PostAsync(client, "/api/auth/mfa/confirm", new { code = "246810" });

        var challenged = await PostAsync(client, "/api/auth/login",
            new { email = "diana@accessdesk.dev", password = "Employee@123!" });
        challenged.GetProperty("mfaRequired").GetBoolean().Should().BeTrue();
        var challengeId = challenged.GetProperty("challengeId").GetString();

        // Only the sign-in itself is interesting from here.
        capture.Reset();

        var session = await PostAsync(client, "/api/auth/mfa/verify", new { challengeId, code = "246810" });
        session.GetProperty("accessToken").GetString().Should().NotBeNullOrEmpty();

        var saves = capture.Saves;
        saves.Should().ContainSingle(s => s.AddsSession,
            "the second factor started exactly one session");
        saves.Single(s => s.AddsSession).AddsMfaAudit.Should().BeTrue(
            "a session must never commit without the record that a second factor was verified");
    }
}
