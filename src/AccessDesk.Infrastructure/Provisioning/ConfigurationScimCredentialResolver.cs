using Microsoft.Extensions.Configuration;
using AccessDesk.Application.Provisioning;

namespace AccessDesk.Infrastructure.Provisioning;

/// <summary>
/// Reads a target's bearer token from configuration by the name the target row holds. The token
/// therefore lives in an environment variable or a secret store and never in the database, and
/// rotating it is a configuration change rather than a migration.
/// </summary>
public sealed class ConfigurationScimCredentialResolver : IScimCredentialResolver
{
    private readonly IConfiguration _configuration;

    public ConfigurationScimCredentialResolver(IConfiguration configuration) => _configuration = configuration;

    public string? Resolve(string? credentialReference)
    {
        if (string.IsNullOrWhiteSpace(credentialReference))
            return null;

        var value = _configuration[credentialReference];

        // An unset reference is not an error the handler should guess at: a target that needs a
        // token and has none will answer 401, which is recorded against the link and retried.
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
