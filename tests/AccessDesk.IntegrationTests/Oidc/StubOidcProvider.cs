using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AccessDesk.IntegrationTests.Oidc;

/// <summary>
/// A real OpenID Connect provider for the parts that matter to validation: an HTTP discovery
/// document, an HTTP JWKS endpoint, and id tokens signed with RS256 by a key it publishes.
/// <para>
/// It is a stub in one sense only - nobody authenticates a human against it. The protocol
/// surface AccessDesk consumes is real HTTP and real cryptography, which is what makes the test
/// meaningful: the production provider code fetches the document, caches it, reads the key set
/// and validates a signature it did not create.
/// </para>
/// </summary>
public sealed class StubOidcProvider : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly string _keyId = Guid.NewGuid().ToString("N");

    public const string DefaultClientId = "accessdesk-integration-tests";

    private StubOidcProvider() => _app = Build();

    public string Authority { get; private set; } = string.Empty;

    public string ClientId { get; } = DefaultClientId;

    public static async Task<StubOidcProvider> StartAsync()
    {
        var provider = new StubOidcProvider();
        await provider._app.StartAsync();
        provider.Authority = provider._app.Urls.First();
        return provider;
    }

    /// <summary>Creates a signed id token. Every parameter that validation checks can be broken on purpose.</summary>
    public string CreateIdToken(
        string subject = "stub-subject-1",
        string email = "grace.hopper@accessdesk.dev",
        string[]? roles = null,
        string? audience = null,
        string? issuer = null,
        DateTime? expires = null,
        bool tamperSignature = false)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Authority,
            Audience = audience ?? ClientId,
            IssuedAt = DateTime.UtcNow,
            Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = subject,
                ["email"] = email,
                ["given_name"] = "Grace",
                ["family_name"] = "Hopper",
                ["roles"] = roles ?? ["Employee"]
            },
            SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(_rsa) { KeyId = _keyId }, SecurityAlgorithms.RsaSha256)
        };

        var token = new JsonWebTokenHandler().CreateToken(descriptor);
        if (!tamperSignature)
            return token;

        // Flip the last character of the signature: same structure, different bytes.
        var parts = token.Split('.');
        var signature = parts[2];
        var replacement = signature[^1] == 'A' ? 'B' : 'A';
        parts[2] = signature[..^1] + replacement;
        return string.Join('.', parts);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _rsa.Dispose();
    }

    private WebApplication Build()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();

        app.MapGet("/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object?>
        {
            ["issuer"] = Authority,
            ["jwks_uri"] = $"{Authority}/jwks",
            ["authorization_endpoint"] = $"{Authority}/authorize",
            ["token_endpoint"] = $"{Authority}/token",
            ["response_types_supported"] = new[] { "code" },
            ["subject_types_supported"] = new[] { "public" },
            ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
            ["scopes_supported"] = new[] { "openid", "profile", "email" }
        }));

        app.MapGet("/jwks", () =>
        {
            var parameters = _rsa.ExportParameters(includePrivateParameters: false);
            return Results.Json(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA",
                        use = "sig",
                        alg = "RS256",
                        kid = _keyId,
                        n = Base64UrlEncoder.Encode(parameters.Modulus),
                        e = Base64UrlEncoder.Encode(parameters.Exponent)
                    }
                }
            });
        });

        return app;
    }
}
