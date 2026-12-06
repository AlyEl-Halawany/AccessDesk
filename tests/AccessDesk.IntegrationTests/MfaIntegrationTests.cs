using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The second-factor flow end to end: enrol, confirm, get challenged at sign-in, complete with a
/// code, and the codes and challenges that must not work twice.
/// </summary>
public class MfaIntegrationTests : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public MfaIntegrationTests(AccessDeskWebApplicationFactory factory) => _factory = factory;

    /// <summary>The API with the mock factor selected, to show the seam is a configuration switch.</summary>
    private sealed class MockFactorFactory : AccessDeskWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Authentication:Mfa:Provider", "Mock");
            builder.UseSetting("Authentication:Mfa:MockCode", "246810");
        }
    }

    private static async Task<(string AccessToken, JsonElement Body)> LoginAsync(
        HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.TryGetProperty("accessToken", out var token) ? token.GetString()! : string.Empty, body);
    }

    [Fact]
    public async Task Enrolling_a_totp_factor_makes_every_later_sign_in_require_a_code()
    {
        var client = _factory.CreateClient();
        var (token, _) = await LoginAsync(client, "evan@accessdesk.dev", "Employee@123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var enroll = await client.PostAsync("/api/auth/mfa/enroll", null);
        enroll.StatusCode.Should().Be(HttpStatusCode.OK);
        var enrollment = await enroll.Content.ReadFromJsonAsync<JsonElement>();
        var sharedKey = enrollment.GetProperty("sharedKey").GetString()!;
        enrollment.GetProperty("factor").GetString().Should().Be("Totp");
        enrollment.GetProperty("otpAuthUri").GetString().Should().StartWith("otpauth://totp/");

        var confirm = await client.PostAsJsonAsync("/api/auth/mfa/confirm", new
        {
            code = Totp.Compute(sharedKey, DateTime.UtcNow)
        });
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);

        // The password alone no longer produces a session.
        var challenged = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "evan@accessdesk.dev",
            password = "Employee@123!"
        });
        challenged.StatusCode.Should().Be(HttpStatusCode.OK);
        var challenge = await challenged.Content.ReadFromJsonAsync<JsonElement>();
        challenge.GetProperty("mfaRequired").GetBoolean().Should().BeTrue();
        challenge.TryGetProperty("accessToken", out _).Should().BeFalse();
        var challengeId = challenge.GetProperty("challengeId").GetString()!;

        // A wrong code is refused...
        var wrong = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId, code = "000001" });
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // ...and so is the challenge itself a second time, even with a valid code.
        var reused = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId,
            code = Totp.Compute(sharedKey, DateTime.UtcNow, stepOffset: 1)
        });
        reused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // A fresh challenge completed with a fresh code produces a working session.
        var second = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "evan@accessdesk.dev",
            password = "Employee@123!"
        });
        var secondChallenge = await second.Content.ReadFromJsonAsync<JsonElement>();
        var secondChallengeId = secondChallenge.GetProperty("challengeId").GetString()!;
        var code = Totp.Compute(sharedKey, DateTime.UtcNow, stepOffset: 1);

        var verified = await client.PostAsJsonAsync("/api/auth/mfa/verify", new { challengeId = secondChallengeId, code });
        verified.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await verified.Content.ReadFromJsonAsync<JsonElement>();
        var sessionToken = session.GetProperty("accessToken").GetString()!;

        var authenticated = _factory.CreateClient();
        authenticated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
        (await authenticated.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == "evan@accessdesk.dev");
        user.TwoFactorEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task The_factor_can_be_swapped_for_the_mock_by_configuration()
    {
        using var factory = new MockFactorFactory();
        var client = factory.CreateClient();

        var (token, _) = await LoginAsync(client, "diana@accessdesk.dev", "Employee@123!");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var enroll = await client.PostAsync("/api/auth/mfa/enroll", null);
        var enrollment = await enroll.Content.ReadFromJsonAsync<JsonElement>();
        enrollment.GetProperty("factor").GetString().Should().Be("Mock");

        var confirm = await client.PostAsJsonAsync("/api/auth/mfa/confirm", new { code = "246810" });
        confirm.StatusCode.Should().Be(HttpStatusCode.OK);

        var challenged = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "diana@accessdesk.dev",
            password = "Employee@123!"
        });
        var challenge = await challenged.Content.ReadFromJsonAsync<JsonElement>();
        challenge.GetProperty("mfaRequired").GetBoolean().Should().BeTrue();

        var verified = await client.PostAsJsonAsync("/api/auth/mfa/verify", new
        {
            challengeId = challenge.GetProperty("challengeId").GetString(),
            code = "246810"
        });
        verified.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_user_without_a_second_factor_signs_in_with_one_request()
    {
        using var factory = new MockFactorFactory();
        var client = factory.CreateClient();

        var (token, body) = await LoginAsync(client, "alice@accessdesk.dev", "Manager@123!");

        token.Should().NotBeNullOrEmpty();
        body.TryGetProperty("mfaRequired", out _).Should().BeFalse();
    }
}
