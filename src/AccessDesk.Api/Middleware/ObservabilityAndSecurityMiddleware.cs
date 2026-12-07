using System.Diagnostics;
using Serilog.Context;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Observability;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.Api.Middleware;

public class CorrelationAndMetricsMiddleware
{
    /// <summary>The header a caller may send to join its own logs to ours.</summary>
    public const string CorrelationHeader = "X-Correlation-Id";

    /// <summary>Long enough for a W3C trace id, short enough that a header cannot flood a log line.</summary>
    private const int MaxCorrelationIdLength = 64;

    /// <summary>Tag that carries the id on every span the request produces.</summary>
    public const string CorrelationTagName = AccessDeskActivitySources.CorrelationTagName;

    private readonly RequestDelegate _next;
    private readonly IAccessDeskMetrics _metrics;

    public CorrelationAndMetricsMiddleware(RequestDelegate next, IAccessDeskMetrics metrics)
    {
        _next = next;
        _metrics = metrics;
    }

    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlation)
    {
        var correlationId = ResolveCorrelationId(context);

        context.Response.OnStarting(() =>
        {
            context.Response.Headers[CorrelationHeader] = correlationId;
            return Task.CompletedTask;
        });

        var sw = Stopwatch.StartNew();
        using (correlation.BeginScope(correlationId))
        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            // Attached to the trace as well as to the records, so a span search and a log
            // search answer the same question.
            Activity.Current?.SetTag(CorrelationTagName, correlationId);

            try
            {
                await _next(context);
            }
            finally
            {
                sw.Stop();

                // The scrape itself is not traffic: counting it would make every dashboard
                // that scrapes show a request rate for a user nobody made.
                if (!context.Request.Path.StartsWithSegments("/metrics"))
                    _metrics.RecordHttpRequest(
                        context.Request.Method,
                        RouteTemplate(context),
                        context.Response.StatusCode,
                        sw.Elapsed.TotalSeconds);
            }
        }
    }

    /// <summary>
    /// The caller's id when it sent a usable one, otherwise the trace id, otherwise a fresh
    /// one. A 32 hex character id is what a W3C trace id looks like, so the id handed back can
    /// be used as one, and an operator holding a log line holds the trace.
    /// </summary>
    /// <summary>
    /// The route pattern the request matched (<c>api/requests/{id:int}</c>), not the path. A
    /// label per request id would be one series per request, which is a scrape that grows
    /// without bound and an alert that never fires on the sum.
    /// </summary>
    private static string RouteTemplate(HttpContext context)
    {
        if (context.GetEndpoint() is RouteEndpoint endpoint
            && endpoint.RoutePattern.RawText is { Length: > 0 } pattern)
        {
            return pattern;
        }

        return context.GetEndpoint() is null ? "unmatched" : "unnamed";
    }

    private static string ResolveCorrelationId(HttpContext context)
    {
        var supplied = context.Request.Headers[CorrelationHeader].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(supplied) && supplied.Length <= MaxCorrelationIdLength)
            return supplied;

        var traceId = Activity.Current?.TraceId;
        if (traceId is { } id && id != default)
            return id.ToHexString();

        return Guid.NewGuid().ToString("N");
    }
}

public class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IHostEnvironment _env;

    public SecurityHeadersMiddleware(RequestDelegate next, IHostEnvironment env)
    {
        _next = next;
        _env = env;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("X-Frame-Options", "DENY");
            headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");

            if (!context.Request.Path.StartsWithSegments("/swagger"))
            {
                headers.TryAdd("Content-Security-Policy",
                    "default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'self'");
            }

            if (context.Request.Path.StartsWithSegments("/api/auth"))
            {
                headers["Cache-Control"] = "no-store";
                headers["Pragma"] = "no-cache";
            }

            if (!_env.IsDevelopment() && !_env.IsEnvironment("Testing") && context.Request.IsHttps)
            {
                headers.TryAdd("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
            }

            return Task.CompletedTask;
        });

        await _next(context);
    }
}
