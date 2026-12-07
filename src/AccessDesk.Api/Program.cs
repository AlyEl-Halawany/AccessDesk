using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi.Models;
using Serilog;
using AccessDesk.Api.Authorization;
using AccessDesk.Api.Middleware;
using AccessDesk.Api.Observability;
using AccessDesk.Api.RateLimiting;
using AccessDesk.Application;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Observability;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Services;

// HttpOverrides still exports its own obsolete IPNetwork; the forwarded-header options take the
// one from System.Net.
using IPNetwork = System.Net.IPNetwork;

var builder = WebApplication.CreateBuilder(args);

// Structured logging with a redaction layer in front of the sinks and a correlation id on
// every record. The id is pushed by the request middleware and read from the ambient scope by
// the enricher, so a record written by a background worker carries the id of the work it is
// doing rather than "system".
builder.Host.UseSerilog((context, services, config) =>
{
    // The sinks are built here instead of through WriteTo in configuration because they are
    // wrapped: every record passes SensitiveDataRedactor before it reaches console or file, and
    // that is the one place a call site cannot bypass.
    var sinks = new LoggerConfiguration()
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{CorrelationId}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.File("logs/accessdesk-.log", rollingInterval: RollingInterval.Day)
        .CreateLogger();

    config.ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext()
        .Enrich.With(new CorrelationIdEnricher(services.GetRequiredService<ICorrelationContext>()))
        .WriteTo.Sink(new RedactingSink(sinks));
});

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

// Tracing is off unless an OTLP endpoint is configured, so a fresh clone does not spend its
// first requests trying to reach a collector that is not there.
builder.Services.AddAccessDeskTracing(builder.Configuration);

// Route gates are generated from the same rule book the handlers use, so an endpoint cannot be
// opened to a role the rule behind it would refuse.
builder.Services.AddAccessRoutePolicies();
builder.Services.AddSingleton<DistributedRateLimitPolicy>();

if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<AccessExpiryService>();
    builder.Services.AddHostedService<OutboxProcessor>();

    // The session count is a database question with its own cadence, so a scrape reads a
    // published value instead of running a COUNT against the request path's connection pool.
    builder.Services.AddHostedService<SessionMetricsService>();
}

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

var isTesting = builder.Environment.IsEnvironment("Testing");

// The API sits behind the frontend proxy in a deployment, so the client address arrives in
// X-Forwarded-For. Without this the rate-limit partitions and the session IPs are all the
// proxy's address: every user would share one login budget, and every session would record
// the same address. Only configured proxies are believed; see ApplyTrustedProxies.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = builder.Configuration.GetValue("ReverseProxy:ForwardLimit", 1);
    ApplyTrustedProxies(options, builder.Configuration);
});

// Rate limits are enforced against shared state, so the configured budget is the budget for
// the whole deployment rather than for each instance. Login and refresh fail closed when the
// store is unreachable; the global and write limits fail open, because they shed load rather
// than protect a credential.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("login", context => RateLimitPartition.Get(
        DistributedRateLimitPolicy.CallerPartitionKey(context),
        key => context.RequestServices.GetRequiredService<DistributedRateLimitPolicy>()
            .Create("login", key, isTesting ? 1000 : 5, failClosed: true)));

    options.AddPolicy("auth-refresh", context => RateLimitPartition.Get(
        DistributedRateLimitPolicy.CallerPartitionKey(context),
        key => context.RequestServices.GetRequiredService<DistributedRateLimitPolicy>()
            .Create("auth-refresh", key, isTesting ? 1000 : 15, failClosed: true)));

    options.AddPolicy("api-write", context => RateLimitPartition.Get(
        DistributedRateLimitPolicy.CallerPartitionKey(context),
        key => context.RequestServices.GetRequiredService<DistributedRateLimitPolicy>()
            .Create("api-write", key, isTesting ? 2000 : 60, failClosed: false)));

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.Get(
            DistributedRateLimitPolicy.CallerPartitionKey(context),
            key => context.RequestServices.GetRequiredService<DistributedRateLimitPolicy>()
                .Create("global", key, isTesting ? 5000 : 180, failClosed: false)));
});

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendPolicy", policy =>
        policy.WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "AccessDesk API",
        Version = "v1",
        Description = "Enterprise access request, approval workflow, and lifecycle governance API."
    });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: 'Bearer {token}'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// Start the meter listener before anything is measured. The collector is the listener, and a
// lazily constructed one would silently drop every measurement taken before the first scrape,
// which is exactly the window an incident starts in.
app.Services.GetRequiredService<PrometheusMetricsCollector>();

// First, so every later component (rate limiting, session creation, request logging) sees the
// client address instead of the proxy's.
app.UseForwardedHeaders();

app.UseMiddleware<CorrelationAndMetricsMiddleware>();
app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();

if (app.Environment.IsDevelopment() || app.Environment.IsStaging())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseSerilogRequestLogging();
app.UseRouting();
app.UseCors("FrontendPolicy");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();

app.MapHealthChecks("/health", new HealthCheckOptions { ResponseWriter = WriteHealthJson });
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live"),
    ResponseWriter = WriteHealthJson
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = WriteHealthJson
});

app.MapGet("/metrics", (PrometheusMetricsCollector collector) =>
    Results.Text(collector.RenderPrometheusText(), "text/plain; version=0.0.4; charset=utf-8"))
    .AllowAnonymous();

if (!app.Environment.IsEnvironment("Testing"))
{
    // Readiness can only report a stopped processor in a host that was supposed to run one.
    app.Services.GetRequiredService<OutboxWorkerState>().ExpectProcessor();

    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseSeeder");
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
    await db.Database.MigrateAsync();

    if (app.Environment.IsDevelopment())
        await DatabaseSeeder.SeedAsync(app.Services, logger);

    await AuditLogChainInitializer.BackfillLegacyRowsAsync(db, logger);
}

app.Run();

/// <summary>
/// Fills in which forwarders are believed. A deployment configures the proxies it actually
/// runs behind; with nothing configured the trusted set is the address ranges a container
/// platform puts between the proxy and this process, which covers the Compose topology and
/// nothing routable from outside.
/// </summary>
static void ApplyTrustedProxies(ForwardedHeadersOptions options, IConfiguration configuration)
{
    var proxies = configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
    var networks = configuration.GetSection("ReverseProxy:KnownNetworks").Get<string[]>() ?? [];

    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();

    if (proxies.Length == 0 && networks.Length == 0)
    {
        // Loopback for a proxy on the same host, then the private ranges Docker's bridge and
        // Compose's per-project networks live in.
        networks =
        [
            "127.0.0.1/32", "::1/128",
            "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"
        ];
    }

    foreach (var proxy in proxies)
    {
        if (!IPAddress.TryParse(proxy, out var address))
            throw new InvalidOperationException(
                $"ReverseProxy:KnownProxies contains '{proxy}', which is not an IP address.");

        options.KnownProxies.Add(address);
    }

    foreach (var network in networks)
    {
        if (!IPNetwork.TryParse(network, out var parsed))
            throw new InvalidOperationException(
                $"ReverseProxy:KnownNetworks contains '{network}', which is not a CIDR range.");

        options.KnownIPNetworks.Add(parsed);
    }
}

static Task WriteHealthJson(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    var payload = JsonSerializer.Serialize(new
    {
        status = report.Status.ToString(),
        totalDurationMs = report.TotalDuration.TotalMilliseconds,
        checks = report.Entries.Select(e => new
        {
            name = e.Key,
            status = e.Value.Status.ToString(),
            description = e.Value.Description,
            durationMs = e.Value.Duration.TotalMilliseconds,
            data = e.Value.Data
        })
    });
    return context.Response.WriteAsync(payload);
}

public partial class Program { }
