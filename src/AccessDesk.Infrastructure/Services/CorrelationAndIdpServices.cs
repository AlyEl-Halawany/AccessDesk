using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Services;

public sealed class CorrelationContextAccessor : ICorrelationContext
{
    private static readonly AsyncLocal<string?> Current = new();

    public string CorrelationId => Current.Value ?? "system";

    public static IDisposable BeginScope(string correlationId)
    {
        var previous = Current.Value;
        Current.Value = correlationId;
        return new ScopeReset(previous);
    }

    private sealed class ScopeReset(string? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>
/// Default external IdP adapter placeholder. When OIDC is enabled via configuration,
/// an OIDC/JWKS validation provider can replace this registration cleanly.
/// </summary>
public sealed class ConfiguredExternalIdentityProvider : IExternalIdentityProvider
{
    private readonly OidcSettings _settings;
    private readonly ILogger<ConfiguredExternalIdentityProvider> _logger;

    public ConfiguredExternalIdentityProvider(
        IOptions<OidcSettings> settings,
        ILogger<ConfiguredExternalIdentityProvider> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public string ProviderName => _settings.ProviderName;
    public bool IsEnabled => _settings.Enabled && !string.IsNullOrWhiteSpace(_settings.Authority);

    public Task<ExternalIdentityResult?> ValidateExternalTokenAsync(string idToken, CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            _logger.LogDebug("External IdP ({Provider}) is disabled.", ProviderName);
            return Task.FromResult<ExternalIdentityResult?>(null);
        }

        _logger.LogWarning("External IdP ({Provider}) configured for {Authority}, but JWKS validation requires IdP metadata configuration.",
            ProviderName, _settings.Authority);
        return Task.FromResult<ExternalIdentityResult?>(null);
    }
}
