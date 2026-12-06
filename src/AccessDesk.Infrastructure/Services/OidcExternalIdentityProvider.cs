using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Validates an id token from a real OpenID Connect provider (Entra ID, Okta, or anything else
/// that publishes discovery metadata).
/// <para>
/// Nothing here is provider-specific: the metadata document is read from
/// <c>{Authority}/.well-known/openid-configuration</c>, the signing keys from the
/// <c>jwks_uri</c> it advertises, and the token is validated against them with the standard
/// handler. The configuration is cached and refreshed by <see cref="ConfigurationManager{T}"/>,
/// so key rotation at the provider is picked up without a restart.
/// </para>
/// <para>
/// What this class does not do, and cannot do without a client secret: the authorization-code
/// exchange. It validates a token the client already obtained. See
/// <c>docs/IDENTITY_AND_SESSIONS.md</c> for what that leaves to the client and to a real tenant.
/// </para>
/// </summary>
public sealed class OidcExternalIdentityProvider : IExternalIdentityProvider
{
    /// <summary>Named client used for metadata and key retrieval.</summary>
    public const string HttpClientName = "oidc-metadata";

    private readonly OidcSettings _settings;
    private readonly ILogger<OidcExternalIdentityProvider> _logger;
    private readonly ConfigurationManager<OpenIdConnectConfiguration>? _configuration;

    public OidcExternalIdentityProvider(
        IOptions<OidcSettings> settings,
        IHttpClientFactory httpClientFactory,
        ILogger<OidcExternalIdentityProvider> logger)
    {
        _settings = settings.Value;
        _logger = logger;

        if (!IsEnabled)
            return;

        var metadataAddress =
            $"{_settings.Authority.TrimEnd('/')}/.well-known/openid-configuration";

        var documentRetriever = new HttpDocumentRetriever(httpClientFactory.CreateClient(HttpClientName))
        {
            RequireHttps = _settings.RequireHttpsMetadata
        };

        _configuration = new ConfigurationManager<OpenIdConnectConfiguration>(
            metadataAddress,
            new OpenIdConnectConfigurationRetriever(),
            documentRetriever);
    }

    public string ProviderName => _settings.ProviderName;

    public bool IsEnabled =>
        _settings.Enabled &&
        !string.IsNullOrWhiteSpace(_settings.Authority) &&
        !string.IsNullOrWhiteSpace(_settings.ClientId);

    public async Task<ExternalIdentityResult?> ValidateExternalTokenAsync(
        string idToken, CancellationToken ct = default)
    {
        if (!IsEnabled || _configuration is null)
        {
            _logger.LogDebug("External identity provider {Provider} is disabled", ProviderName);
            return null;
        }

        if (string.IsNullOrWhiteSpace(idToken))
            return null;

        OpenIdConnectConfiguration configuration;
        try
        {
            configuration = await _configuration.GetConfigurationAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without metadata there is nothing to validate against, so the sign-in fails
            // closed. A provider outage must not become an open door.
            _logger.LogError(ex,
                "Could not read OpenID Connect metadata from {Authority}", _settings.Authority);
            return null;
        }

        var validation = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = configuration.Issuer,
            ValidateAudience = true,
            ValidAudience = _settings.ClientId,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = configuration.SigningKeys,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            NameClaimType = "name",
            RoleClaimType = _settings.RoleClaimType
        };

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, validation);
        if (!result.IsValid)
        {
            _logger.LogInformation(
                "Rejected an id token from {Provider}: {Reason}",
                ProviderName, result.Exception?.Message ?? "validation failed");
            return null;
        }

        var subject = result.ClaimsIdentity.FindFirst("sub")?.Value
            ?? result.ClaimsIdentity.FindFirst("sub")?.Value;

        var email = result.ClaimsIdentity.FindFirst("email")?.Value
            ?? result.ClaimsIdentity.FindFirst("preferred_username")?.Value
            ?? result.ClaimsIdentity.FindFirst("upn")?.Value;

        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
        {
            _logger.LogWarning(
                "An id token from {Provider} carried no subject or no email address", ProviderName);
            return null;
        }

        var roles = ReadRoles(result.ClaimsIdentity);

        return new ExternalIdentityResult(
            subject,
            email,
            result.ClaimsIdentity.FindFirst("given_name")?.Value ?? string.Empty,
            result.ClaimsIdentity.FindFirst("family_name")?.Value ?? string.Empty,
            roles);
    }

    private IReadOnlyCollection<string> ReadRoles(ClaimsIdentity identity)
    {
        var values = identity.FindAll(_settings.RoleClaimType)
            .Select(claim => claim.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return values;
    }
}
