using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The API runs behind the frontend proxy, so the client address only exists in
/// X-Forwarded-For - but it is only believed when the request came from a trusted forwarder.
/// The address a session records is the observable end of both halves of that rule: it is what
/// the session list shows and what the rate limiter partitions on.
/// </summary>
public class ForwardedHeadersIntegrationTests
{
    /// <summary>A Compose bridge address: inside the trusted default, so its headers are read.</summary>
    private const string ComposeProxyAddress = "172.18.0.5";

    /// <summary>A routable address that is not a configured proxy.</summary>
    private const string UntrustedAddress = "198.51.100.7";

    private const string ClientAddress = "203.0.113.9";

    /// <summary>
    /// TestServer leaves the connection address unset, which no middleware can forward from.
    /// A startup filter runs before everything the application registers, so it can stand in
    /// for the socket and hand the request the address the test wants to simulate.
    /// </summary>
    private sealed class RemoteAddressStartupFilter : IStartupFilter
    {
        public const string HeaderName = "X-Test-Remote-Ip";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(HeaderName, out var value) &&
                    IPAddress.TryParse(value.ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                await nextMiddleware();
            });

            next(app);
        };
    }

    private sealed class ProxiedFactory : AccessDeskWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter, RemoteAddressStartupFilter>());
        }
    }

    private static async Task<Guid> LoginAsync(
        HttpClient client, string remoteAddress, string? forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { email = "charlie@accessdesk.dev", password = "Employee@123!" })
        };
        request.Headers.Add(RemoteAddressStartupFilter.HeaderName, remoteAddress);
        if (forwardedFor is not null)
            request.Headers.Add("X-Forwarded-For", forwardedFor);

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("sessionId").GetGuid();
    }

    private static async Task<string?> RecordedAddressAsync(ProxiedFactory factory, Guid sessionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var session = await db.Set<UserSession>().AsNoTracking().SingleAsync(s => s.Id == sessionId);
        return session.IpAddress;
    }

    [Fact]
    public async Task A_forwarded_client_address_from_a_trusted_proxy_is_what_the_session_records()
    {
        using var factory = new ProxiedFactory();
        var client = factory.CreateClient();

        var sessionId = await LoginAsync(client, ComposeProxyAddress, ClientAddress);

        (await RecordedAddressAsync(factory, sessionId)).Should().Be(ClientAddress);
    }

    [Fact]
    public async Task A_forwarded_client_address_from_an_untrusted_address_is_ignored()
    {
        using var factory = new ProxiedFactory();
        var client = factory.CreateClient();

        var sessionId = await LoginAsync(client, UntrustedAddress, ClientAddress);

        // The header is not believed, so the request stays attributed to the address that
        // actually connected: a caller cannot choose its own rate-limit partition or the
        // address recorded against the session.
        (await RecordedAddressAsync(factory, sessionId)).Should().Be(UntrustedAddress);
    }
}
