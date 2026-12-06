using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using AccessDesk.Api.Middleware;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// What the exception middleware turns a failure into. A shared-state outage is the caller's
/// cue to come back; anything unexpected is still a server fault and must not be dressed up as
/// one of those.
/// </summary>
public class GlobalExceptionMiddlewareTests
{
    private static async Task<HttpContext> InvokeAsync(Exception thrown)
    {
        var middleware = new GlobalExceptionMiddleware(
            _ => throw thrown,
            NullLogger<GlobalExceptionMiddleware>.Instance);

        var context = new DefaultHttpContext
        {
            Request = { Method = "POST", Path = "/api/auth/revoke-sessions" }
        };
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, new CorrelationContextAccessor());
        return context;
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task A_shared_state_outage_is_a_503_with_a_retry_hint()
    {
        var context = await InvokeAsync(
            new DistributedStateUnavailableException("Redis is unreachable."));

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("5");
        context.Response.ContentType.Should().Be("application/problem+json");

        var body = await ReadBodyAsync(context);
        body.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable);
        body.GetProperty("title").GetString().Should().Contain("Shared state");
        body.GetProperty("correlationId").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task An_unexpected_failure_is_still_a_500_without_a_retry_hint()
    {
        var context = await InvokeAsync(new InvalidOperationException("boom"));

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        context.Response.Headers.RetryAfter.ToString().Should().BeEmpty();

        var body = await ReadBodyAsync(context);
        // The exception message is not leaked to the caller.
        body.GetProperty("detail").GetString().Should().NotContain("boom");
    }
}
