using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests.Oidc;

/// <summary>
/// The external identity path, exercised against a stub provider that speaks real discovery and
/// real RS256 signing. See <see cref="StubOidcProvider"/> for what is real and what is stubbed.
/// </summary>
public class OidcSignInIntegrationTests
{
    /// <summary>The API with the external provider switched on and pointed at the stub.</summary>
    private sealed class OidcEnabledFactory : AccessDeskWebApplicationFactory
    {
        private readonly string _authority;

        public OidcEnabledFactory(string authority) => _authority = authority;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.UseSetting("Authentication:Oidc:Enabled", "true");
            builder.UseSetting("Authentication:Oidc:ProviderName", "StubEntra");
            builder.UseSetting("Authentication:Oidc:Authority", _authority);
            builder.UseSetting("Authentication:Oidc:ClientId", StubOidcProvider.DefaultClientId);
            builder.UseSetting("Authentication:Oidc:RequireHttpsMetadata", "false");
            builder.UseSetting("Authentication:Oidc:JitProvisionUsers", "true");
        }
    }

    [Fact]
    public async Task A_valid_id_token_signs_in_and_provisions_a_linked_account()
    {
        await using var provider = await StubOidcProvider.StartAsync();
        using var factory = new OidcEnabledFactory(provider.Authority);
        var client = factory.CreateClient();

        var token = provider.CreateIdToken(subject: "entra-subject-42", email: "ada.external@accessdesk.dev");
        var response = await client.PostAsJsonAsync("/api/auth/external", new { idToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("accessToken").GetString().Should().NotBeNullOrEmpty();
        body.GetProperty("sessionId").GetGuid().Should().NotBeEmpty();
        body.GetProperty("user").GetProperty("email").GetString().Should().Be("ada.external@accessdesk.dev");

        // The access token is a normal AccessDesk token and the account is linked to the subject.
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("accessToken").GetString());
        (await client.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == "ada.external@accessdesk.dev");
        user.ExternalProvider.Should().Be("StubEntra");
        user.ExternalSubject.Should().Be("entra-subject-42");
        user.PasswordHash.Should().BeNull("an externally provisioned account has no local password");

        // A second sign-in with the same subject reuses the account rather than creating another.
        var again = await client.PostAsJsonAsync("/api/auth/external", new { idToken = provider.CreateIdToken(
            subject: "entra-subject-42", email: "ada.external@accessdesk.dev") });
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await db.Users.CountAsync(u => u.ExternalSubject == "entra-subject-42")).Should().Be(1);
    }

    [Fact]
    public async Task A_token_with_a_broken_signature_is_refused()
    {
        await using var provider = await StubOidcProvider.StartAsync();
        using var factory = new OidcEnabledFactory(provider.Authority);
        var client = factory.CreateClient();

        var tampered = provider.CreateIdToken(tamperSignature: true);
        var response = await client.PostAsJsonAsync("/api/auth/external", new { idToken = tampered });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_token_issued_for_another_audience_is_refused()
    {
        await using var provider = await StubOidcProvider.StartAsync();
        using var factory = new OidcEnabledFactory(provider.Authority);
        var client = factory.CreateClient();

        var token = provider.CreateIdToken(audience: "some-other-application");
        var response = await client.PostAsJsonAsync("/api/auth/external", new { idToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_expired_token_is_refused()
    {
        await using var provider = await StubOidcProvider.StartAsync();
        using var factory = new OidcEnabledFactory(provider.Authority);
        var client = factory.CreateClient();

        var token = provider.CreateIdToken(expires: DateTime.UtcNow.AddMinutes(-10));
        var response = await client.PostAsJsonAsync("/api/auth/external", new { idToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_local_password_path_still_works_while_the_provider_is_on()
    {
        await using var provider = await StubOidcProvider.StartAsync();
        using var factory = new OidcEnabledFactory(provider.Authority);
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "charlie@accessdesk.dev",
            password = "Employee@123!"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_external_endpoint_is_closed_when_the_provider_is_off()
    {
        using var factory = new AccessDeskWebApplicationFactory();
        var client = factory.CreateClient();

        var providers = await client.GetFromJsonAsync<JsonElement>("/api/auth/providers");
        providers.GetProperty("externalProvider").ValueKind.Should().Be(JsonValueKind.Null);
        providers.GetProperty("localEnabled").GetBoolean().Should().BeTrue();

        var response = await client.PostAsJsonAsync("/api/auth/external", new { idToken = "irrelevant" });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
