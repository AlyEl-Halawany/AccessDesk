using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Provisioning;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.HealthChecks;
using AccessDesk.Infrastructure.Observability;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Persistence.Repositories;
using AccessDesk.Infrastructure.Provisioning;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.Infrastructure;

public static class InfrastructureServiceExtensions
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // --- Shared state (revocation, rate limiting, audit sequencing) ---
        // Redis when it is configured; the in-process store otherwise, which is correct for a
        // single instance only and is reported as such by the readiness probe.
        services.AddDistributedState(configuration);

        // --- Database & Unit of Work ---
        services.AddDbContext<AccessDeskDbContext>(options =>
            options.UseSqlServer(
                configuration.GetConnectionString("DefaultConnection"),
                sql => sql.MigrationsAssembly(typeof(AccessDeskDbContext).Assembly.FullName)));

        // The unit of work, the outbox and token issuance are written against DbContext rather
        // than the concrete context, so the same code can run against a real relational engine
        // in tests. That means wiring them by hand: DbContext itself is not in the container.
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<AccessDeskDbContext>());
        // One clock for the application. The outbox stamps its rows from it, and a test that
        // moves time replaces this registration instead of patching every call site.
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IOutbox>(sp => new EfOutbox(
            sp.GetRequiredService<AccessDeskDbContext>(),
            sp.GetRequiredService<IOutboxSerializer>(),
            sp.GetRequiredService<ICorrelationContext>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IDeliveryReceiptStore>(sp => new EfDeliveryReceiptStore(
            sp.GetRequiredService<AccessDeskDbContext>()));
        services.AddScoped<IUnitOfWork>(sp => new EfUnitOfWork(
            sp.GetRequiredService<AccessDeskDbContext>(),
            sp.GetRequiredService<IOutbox>()));
        services.AddScoped<IOutboxStore>(sp => new EfOutboxStore(sp.GetRequiredService<AccessDeskDbContext>()));
        services.AddScoped<IAccessRequestExpiryStore>(sp => new EfAccessRequestExpiryStore(
            sp.GetRequiredService<AccessDeskDbContext>()));

        // --- ASP.NET Core Identity ---
        services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
        {
            options.Password.RequiredLength = 8;
            options.Password.RequireDigit = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireNonAlphanumeric = true;

            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            options.Lockout.MaxFailedAccessAttempts = 5;
        })
        .AddEntityFrameworkStores<AccessDeskDbContext>()
        .AddDefaultTokenProviders();

        // --- Token Revocation & External IdP ---
        services.AddSingleton<ITokenRevocationStore, TokenRevocationStore>();
        services.AddSingleton<ICorrelationContext, CorrelationContextAccessor>();
        services.Configure<OidcSettings>(configuration.GetSection(OidcSettings.SectionName));
        services.Configure<RefreshTokenOptions>(configuration.GetSection(RefreshTokenOptions.SectionName));
        services.AddHttpClient(OidcExternalIdentityProvider.HttpClientName);
        services.AddSingleton<IExternalIdentityProvider, OidcExternalIdentityProvider>();
        services.AddScoped<ExternalIdentityService>();

        // --- Second factor ---
        services.Configure<MfaOptions>(configuration.GetSection(MfaOptions.SectionName));
        services.AddScoped<IMfaChallengeStore, MfaChallengeStore>();
        services.AddScoped<ISecondFactorVerifier>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<MfaOptions>>().Value;

            if (string.Equals(options.Provider, "Mock", StringComparison.OrdinalIgnoreCase))
            {
                var environment = sp.GetRequiredService<IHostEnvironment>();
                if (environment.IsProduction())
                {
                    throw new InvalidOperationException(
                        "Authentication:Mfa:Provider=Mock must not be used in Production. Configure a real factor.");
                }

                return new MockSecondFactorVerifier(Options.Create(options));
            }

            return new TotpSecondFactorVerifier(
                sp.GetRequiredService<UserManager<ApplicationUser>>(),
                sp.GetRequiredService<IDistributedStateStore>(),
                sp.GetRequiredService<ILogger<TotpSecondFactorVerifier>>());
        });
        services.AddScoped<MfaService>();

        // --- Observability & Worker State ---
        services.AddSingleton<IAccessDeskMetrics, AccessDeskMetrics>();
        services.AddSingleton<PrometheusMetricsCollector>();
        services.AddSingleton<ExpiryWorkerState>();
        services.AddSingleton<OutboxWorkerState>();
        services.AddSingleton<AuditChainState>();
        services.Configure<OutboxProcessingOptions>(configuration.GetSection(OutboxProcessingOptions.SectionName));
        services.Configure<ObservabilityOptions>(configuration.GetSection(ObservabilityOptions.SectionName));

        services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
            .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
            .AddCheck<DistributedStateHealthCheck>("distributed_state", tags: ["ready"])
            .AddCheck<ExpiryWorkerHealthCheck>("expiry_worker", tags: ["ready"])
            .AddCheck<OutboxHealthCheck>("outbox", tags: ["ready"])
            .AddCheck<AuditChainHealthCheck>("audit_chain", tags: ["ready"])
            .AddCheck<SmtpHealthCheck>("smtp", failureStatus: HealthStatus.Degraded, tags: ["ready"]);

        // --- JWT Authentication ---
        var jwtSection = configuration.GetSection(JwtSettings.SectionName);
        services.Configure<JwtSettings>(jwtSection);
        var jwtSettings = jwtSection.Get<JwtSettings>()
            ?? throw new InvalidOperationException("The Jwt configuration section is missing.");
        ValidateJwtSecret(jwtSettings.Secret);

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.Secret)),
                ValidateIssuer = true,
                ValidIssuer = jwtSettings.Issuer,
                ValidateAudience = true,
                ValidAudience = jwtSettings.Audience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero
            };

            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    var subClaim = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                    var tvClaim = context.Principal?.FindFirstValue(TokenService.TokenVersionClaim);
                    var sidClaim = context.Principal?.FindFirstValue(TokenService.SessionIdClaim);

                    var metrics = context.HttpContext.RequestServices.GetRequiredService<IAccessDeskMetrics>();

                    if (!int.TryParse(subClaim, out var userId) || !int.TryParse(tvClaim, out var tokenVersion))
                    {
                        metrics.RecordAuthFailure("malformed_claims");
                        context.Fail("Malformed token claims.");
                        return;
                    }

                    // A token issued before sessions existed has no sid and is checked against
                    // the token version alone, which is what it was issued under.
                    Guid? sessionId = Guid.TryParse(sidClaim, out var parsedSessionId) ? parsedSessionId : null;

                    var store = context.HttpContext.RequestServices.GetRequiredService<ITokenRevocationStore>();
                    AccessTokenState state;
                    try
                    {
                        state = await store.GetAccessTokenStateAsync(
                            userId, sessionId, context.HttpContext.RequestAborted);
                    }
                    catch (Exception)
                    {
                        // Fail closed: a token whose revocation state cannot be checked is not
                        // accepted, and the outage shows up as 401s rather than as revoked
                        // tokens being honoured.
                        metrics.RecordAuthFailure("revocation_unavailable");
                        context.Fail("Revocation state is unavailable; the token cannot be validated.");
                        return;
                    }

                    if (tokenVersion < state.MinimumTokenVersion)
                    {
                        metrics.RecordAuthFailure("token_revoked");
                        context.Fail("Access token has been revoked.");
                        return;
                    }

                    if (sessionId is not null && !state.SessionActive)
                    {
                        metrics.RecordAuthFailure("session_ended");
                        context.Fail("The session this token belongs to has ended.");
                    }
                }
            };
        });

        // --- Repositories ---
        services.AddScoped<IAccessRequestRepository, AccessRequestRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        services.AddScoped<IApplicationRepository, ApplicationRepository>();
        services.AddScoped<ISodConflictRepository, SodConflictRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IUserDirectory, UserDirectory>();
        services.AddScoped<IAccessReviewRepository, AccessReviewRepository>();

        // --- Downstream provisioning (SCIM 2.0) ---
        // The target's token is resolved by name from configuration, so no credential is stored
        // with the target row. The HTTP client is typed, so its timeout and handler pool are
        // managed by the factory rather than by each message.
        services.Configure<ScimSettings>(configuration.GetSection(ScimSettings.SectionName));
        services.AddSingleton<IScimCredentialResolver, ConfigurationScimCredentialResolver>();
        services.AddHttpClient<IScimClient, HttpScimClient>();
        services.AddScoped<IProvisioningStore, EfProvisioningStore>();

        // --- Application Services ---
        services.AddScoped<TokenService>();
        services.AddScoped<SessionQueryService>();

        // --- Email ---
        services.Configure<SmtpSettings>(configuration.GetSection(SmtpSettings.SectionName));
        services.AddScoped<IEmailService, SmtpEmailService>();

        return services;
    }

    /// <summary>
    /// Refuses to start without a usable HS256 signing key. The default appsettings.json
    /// ships an empty secret, and an empty or short key only surfaced later as tokens that
    /// could not be issued or validated, long after the process reported itself healthy.
    /// </summary>
    private static void ValidateJwtSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException(
                "Jwt:Secret is not configured. Set it with user-secrets in development or the Jwt__Secret environment variable in deployment.");
        }

        var keyLength = Encoding.UTF8.GetByteCount(secret);
        if (keyLength < 32)
        {
            throw new InvalidOperationException(
                $"Jwt:Secret must be at least 32 bytes for HS256 signing, but the configured value is {keyLength} bytes.");
        }
    }
}
