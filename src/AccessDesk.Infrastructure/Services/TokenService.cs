using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Handles JWT access token creation, token-version claim embedding, and rotating
/// SHA-256 hashed refresh tokens with reuse incident revocation.
/// </summary>
public class TokenService
{
    public const string TokenVersionClaim = "tv";

    /// <summary>
    /// Session id claim. It ties an access token to one row in <c>UserSessions</c>, which is what
    /// makes "end this session" take effect on a stateless JWT before the token expires.
    /// </summary>
    public const string SessionIdClaim = "sid";

    private readonly JwtSettings _jwtSettings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AccessDeskDbContext _db;
    private readonly ITokenRevocationStore _revocationStore;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<TokenService> _logger;

    public TokenService(
        IOptions<JwtSettings> jwtSettings,
        UserManager<ApplicationUser> userManager,
        AccessDeskDbContext db,
        ITokenRevocationStore revocationStore,
        ICorrelationContext correlation,
        ILogger<TokenService> logger)
    {
        _jwtSettings = jwtSettings.Value;
        _userManager = userManager;
        _db = db;
        _revocationStore = revocationStore;
        _correlation = correlation;
        _logger = logger;
    }

    /// <summary>Creates a short-lived JWT embedding roles and current TokenVersion.</summary>
    public async Task<string> CreateAccessTokenAsync(ApplicationUser user)
    {
        var roles = await _userManager.GetRolesAsync(user);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email!),
            new(JwtRegisteredClaimNames.GivenName, user.FirstName),
            new(JwtRegisteredClaimNames.FamilyName, user.LastName),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(TokenVersionClaim, user.TokenVersion.ToString()),
        };

        foreach (var role in roles)
            claims.Add(new Claim(ClaimTypes.Role, role));

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtSettings.Secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _jwtSettings.Issuer,
            audience: _jwtSettings.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(_jwtSettings.AccessTokenExpiryMinutes),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task<string> CreateRefreshTokenAsync(ApplicationUser user, CancellationToken ct = default)
    {
        var tokenValue = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        var refreshToken = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = HashToken(tokenValue),
            ExpiresAt = DateTime.UtcNow.AddDays(_jwtSettings.RefreshTokenExpiryDays)
        };

        _db.RefreshTokens.Add(refreshToken);
        await _db.SaveChangesAsync(ct);
        return tokenValue;
    }

    /// <summary>
    /// Validates an incoming refresh token, rotates it atomically, and handles
    /// reuse detection by revoking all active refresh tokens and incrementing TokenVersion.
    /// </summary>
    public async Task<(string AccessToken, string NewRefreshToken)?> RefreshAsync(
        string incomingToken, CancellationToken ct = default)
    {
        var tokenHash = HashToken(incomingToken);
        var stored = await _db.RefreshTokens
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

        if (stored is null)
        {
            _logger.LogWarning("Invalid refresh token presented");
            return null;
        }

        if (stored.IsRevoked)
        {
            var activeTokens = await _db.RefreshTokens
                .Where(t => t.UserId == stored.UserId && t.RevokedAt == null && t.ExpiresAt > DateTime.UtcNow)
                .ToListAsync(ct);

            foreach (var token in activeTokens)
                token.RevokedAt = DateTime.UtcNow;

            stored.User.IncrementTokenVersion();
            await _revocationStore.SetMinimumValidTokenVersionAsync(stored.UserId, stored.User.TokenVersion, ct);

            _db.AuditLogs.Add(AuditLog.Create(
                AuditActions.TokenReuseDetected,
                EntityTypes.ApplicationUser,
                stored.UserId,
                actorId: stored.UserId,
                outcome: AuditOutcomes.Blocked,
                correlationId: _correlation.CorrelationId,
                details: $"Refresh token reuse detected. Revoked {activeTokens.Count} active token(s) and rotated TokenVersion to {stored.User.TokenVersion}."));

            await _db.SaveChangesAsync(ct);

            _logger.LogWarning("Refresh token reuse detected for user {UserId}; revoked {TokenCount} active tokens and rotated TokenVersion",
                stored.UserId, activeTokens.Count);
            return null;
        }

        if (stored.IsExpired || !stored.User.IsActive)
        {
            _logger.LogWarning("Expired or inactive user refresh token used for user {UserId}", stored.UserId);
            return null;
        }

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;

        stored.RevokedAt = DateTime.UtcNow;
        var newRefreshToken = await CreateRefreshTokenAsync(stored.User, ct);
        stored.ReplacedByTokenHash = HashToken(newRefreshToken);
        await _db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        var accessToken = await CreateAccessTokenAsync(stored.User);
        return (accessToken, newRefreshToken);
    }

    public async Task RevokeRefreshTokenAsync(string token, CancellationToken ct = default)
    {
        var tokenHash = HashToken(token);
        var stored = await _db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);
        if (stored is not null && stored.IsActive)
        {
            stored.RevokedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

public class JwtSettings
{
    public const string SectionName = "Jwt";
    public string Secret { get; set; } = string.Empty;
    public string Issuer { get; set; } = "AccessDesk";
    public string Audience { get; set; } = "AccessDesk";
    public int AccessTokenExpiryMinutes { get; set; } = 15;
    public int RefreshTokenExpiryDays { get; set; } = 7;
}
