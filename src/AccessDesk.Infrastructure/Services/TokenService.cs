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
/// Issues and rotates the credentials a session uses: a short-lived JWT access token that names
/// the session, and an opaque refresh token that belongs to exactly one token family.
/// <para>
/// Rotation is a conditional update on <see cref="RefreshToken.Version"/>, so two instances
/// cannot both rotate the same token. The instance that loses the race is the one that finds
/// out a token was replayed, which is what makes reuse detection hold across processes rather
/// than only inside one.
/// </para>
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
    private readonly RefreshTokenOptions _refreshOptions;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly DbContext _db;
    private readonly ITokenRevocationStore _revocationStore;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<TokenService> _logger;

    public TokenService(
        IOptions<JwtSettings> jwtSettings,
        IOptions<RefreshTokenOptions> refreshOptions,
        UserManager<ApplicationUser> userManager,
        DbContext db,
        ITokenRevocationStore revocationStore,
        ICorrelationContext correlation,
        ILogger<TokenService> logger)
    {
        _jwtSettings = jwtSettings.Value;
        _refreshOptions = refreshOptions.Value;
        _userManager = userManager;
        _db = db;
        _revocationStore = revocationStore;
        _correlation = correlation;
        _logger = logger;
    }

    /// <summary>Creates a short-lived JWT embedding roles, the token version and the session id.</summary>
    public async Task<string> CreateAccessTokenAsync(
        ApplicationUser user, Guid? sessionId = null, CancellationToken ct = default)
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

        if (sessionId is { } id)
            claims.Add(new Claim(SessionIdClaim, id.ToString()));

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

    /// <summary>
    /// Starts a session: one row in <c>UserSessions</c> and the first refresh token of its
    /// family, both in one save so a session never exists without the token that identifies it.
    /// </summary>
    public Task<IssuedTokens> StartSessionAsync(
        ApplicationUser user, SessionContext context, CancellationToken ct = default)
        => StartSessionAsync(user, context, auditEntry: null, ct);

    /// <summary>
    /// Starts a session and the audit row that explains it in the same save, so there is never a
    /// working session without the record of what authorised it. The row is built from the
    /// session id because that is what it refers to.
    /// </summary>
    public async Task<IssuedTokens> StartSessionAsync(
        ApplicationUser user,
        SessionContext context,
        Func<Guid, AuditLog>? auditEntry,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var session = CreateSession(user, context, now);
        var refreshTokenValue = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        _db.Set<UserSession>().Add(session);
        _db.Set<RefreshToken>().Add(new RefreshToken
        {
            UserId = user.Id,
            SessionId = session.Id,
            Generation = 0,
            TokenHash = HashToken(refreshTokenValue),
            ExpiresAt = session.ExpiresAt
        });

        if (auditEntry is not null)
            _db.Set<AuditLog>().Add(auditEntry(session.Id));

        await _db.SaveChangesAsync(ct);
        await MarkSessionActiveAsync(session, ct);

        var accessToken = await CreateAccessTokenAsync(user, session.Id, ct);

        _logger.LogInformation(
            "Started session {SessionId} for user {UserId} from {IpAddress}",
            session.Id, user.Id, session.IpAddress);

        return new IssuedTokens(
            accessToken,
            refreshTokenValue,
            session.Id,
            now.AddMinutes(_jwtSettings.AccessTokenExpiryMinutes),
            session.ExpiresAt);
    }

    /// <summary>
    /// Validates an incoming refresh token and rotates it inside its family.
    /// </summary>
    public async Task<RefreshResult> RefreshAsync(
        string incomingToken, SessionContext context, CancellationToken ct = default)
    {
        var tokenHash = HashToken(incomingToken);
        var stored = await _db.Set<RefreshToken>()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

        if (stored is null)
        {
            _logger.LogWarning("Invalid refresh token presented");
            return RefreshResult.Rejected;
        }

        if (stored.IsRevoked)
            return await HandleRevokedTokenAsync(stored, ct);

        if (stored.IsExpired)
        {
            _logger.LogInformation("Expired refresh token presented for user {UserId}", stored.UserId);
            return RefreshResult.Rejected;
        }

        var user = await _db.Set<ApplicationUser>().FirstOrDefaultAsync(u => u.Id == stored.UserId, ct);
        if (user is null || !user.IsActive)
        {
            _logger.LogWarning("Refresh token used for a missing or deactivated user {UserId}", stored.UserId);
            return RefreshResult.Rejected;
        }

        var session = await ResolveSessionAsync(user, stored, context, ct);
        if (session is null || !session.IsActive)
        {
            _logger.LogInformation(
                "Refresh token presented for a session that has ended (user {UserId})", stored.UserId);
            return RefreshResult.SessionEnded;
        }

        var now = DateTime.UtcNow;
        var newRefreshTokenValue = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

        var successor = new RefreshToken
        {
            UserId = user.Id,
            SessionId = session.Id,
            Generation = stored.Generation + 1,
            TokenHash = HashToken(newRefreshTokenValue),
            ExpiresAt = Earliest(now.AddDays(_jwtSettings.RefreshTokenExpiryDays), session.ExpiresAt)
        };

        stored.Revoke(now, RefreshTokenRevocationReasons.Rotated);
        stored.ReplacedByTokenHash = successor.TokenHash;
        session.Touch(now, context.IpAddress);
        _db.Set<RefreshToken>().Add(successor);

        try
        {
            // The UPDATE carries "WHERE Version = <the value we read>", so a second instance
            // rotating the same token changes no rows and EF raises a concurrency failure here.
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await HandleLostRotationAsync(stored, tokenHash, ct);
        }

        var accessToken = await CreateAccessTokenAsync(user, session.Id, ct);

        return RefreshResult.Rotated(new IssuedTokens(
            accessToken,
            newRefreshTokenValue,
            session.Id,
            now.AddMinutes(_jwtSettings.AccessTokenExpiryMinutes),
            session.ExpiresAt));
    }

    /// <summary>
    /// Ends the session the given refresh token belongs to. Used by sign-out: the token names the
    /// session, and the session is what gets revoked, so the whole family and every access token
    /// carrying its id stop working.
    /// </summary>
    public async Task<bool> EndSessionForRefreshTokenAsync(
        string refreshToken, string reason, CancellationToken ct = default)
    {
        var tokenHash = HashToken(refreshToken);
        var stored = await _db.Set<RefreshToken>()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

        if (stored is null)
            return false;

        if (stored.SessionId is not { } sessionId)
        {
            await RevokeRefreshTokenOnlyAsync(tokenHash, reason, ct);
            return true;
        }

        return await EndSessionAsync(
            sessionId, expectedUserId: null, reason, isAdministrator: false, ct: ct);
    }

    /// <summary>
    /// Ends one session: its refresh-token family, the session row and the shared-state marker
    /// every instance consults before accepting an access token that carries the session id.
    /// </summary>
    /// <returns>False when the session does not exist or already belongs to someone else.</returns>
    public async Task<bool> EndSessionAsync(
        Guid sessionId,
        int? expectedUserId,
        string reason,
        bool isAdministrator,
        int? auditActorId = null,
        string? auditAction = null,
        CancellationToken ct = default)
    {
        var session = await _db.Set<UserSession>().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null)
            return false;

        if (expectedUserId is { } userId && session.UserId != userId)
            return false;

        if (session.RevokedAt is not null)
            return true;

        var now = DateTime.UtcNow;

        // Shared state first. A revocation that cannot be published must not be reported as
        // done: other instances would keep accepting the session's access tokens.
        await _revocationStore.MarkSessionRevokedAsync(session.Id, ct);

        try
        {
            session.Revoke(now, reason, isAdministrator ? expectedUserId : null);

            var family = await _db.Set<RefreshToken>()
                .Where(t => t.SessionId == session.Id && t.RevokedAt == null)
                .ToListAsync(ct);

            foreach (var token in family)
                token.Revoke(now, RefreshTokenRevocationReasons.SessionEnded);

            // An administrator ending someone else's session is a governance action, so it is
            // written in the same transaction as the revocation it describes.
            if (auditAction is not null)
            {
                _db.Set<AuditLog>().Add(AuditLog.Create(
                    auditAction,
                    EntityTypes.ApplicationUser,
                    session.UserId,
                    actorId: auditActorId,
                    outcome: AuditOutcomes.Success,
                    correlationId: _correlation.CorrelationId,
                    details: $"Ended session {session.Id} ({session.DeviceLabel ?? "unrecognised client"}) for user {session.UserId}. Reason: {reason}."));
            }

            await _db.SaveChangesAsync(ct);
        }
        catch
        {
            // The row was not revoked, so put the marker back: an unpublished revocation is
            // better than a session the database still calls active.
            await RestoreActiveMarkerAsync(session, ct);
            throw;
        }

        _logger.LogInformation("Session {SessionId} ended for user {UserId} ({Reason})",
            session.Id, session.UserId, reason);

        return true;
    }

    /// <summary>
    /// Revokes every session and refresh token of a user and raises the token version.
    /// <para>
    /// The rows are only tracked here: the caller's save commits them, so a leaver event, a
    /// reuse incident and a forced sign-out all land in the same transaction as whatever else
    /// the caller is doing, including the audit row that explains them. Publish the verdict with
    /// <see cref="PublishRevocationAsync"/> once that transaction has committed.
    /// </para>
    /// </summary>
    /// <param name="raiseTokenVersion">
    /// False when the caller has already raised the version as part of the same change, which is
    /// what deactivating a user does.
    /// </param>
    public async Task<SessionRevocation> StageRevokeAllSessionsAsync(
        ApplicationUser user,
        string sessionReason,
        string refreshTokenReason,
        int? revokedByUserId,
        bool raiseTokenVersion = true,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        if (raiseTokenVersion)
            user.IncrementTokenVersion();

        var sessions = await _db.Set<UserSession>()
            .Where(s => s.UserId == user.Id && s.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var session in sessions)
            session.Revoke(now, sessionReason, revokedByUserId);

        var activeTokens = await _db.Set<RefreshToken>()
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var token in activeTokens)
            token.Revoke(now, refreshTokenReason);

        return new SessionRevocation(
            sessions.Count,
            activeTokens.Count,
            sessions.Select(s => s.Id).ToList());
    }

    /// <summary>
    /// Publishes the shared-state verdict a committed revocation needs: the raised minimum token
    /// version and a revoked marker for every ended session, so other instances refuse those
    /// access tokens on their next request instead of reading the session row.
    /// <para>
    /// Best effort on purpose. The rows are already committed and are the durable backstop - a
    /// missing marker costs one query per request until it is written - so a store outage must
    /// not turn a finished revocation into an error the caller has to retry.
    /// </para>
    /// </summary>
    public async Task PublishRevocationAsync(
        ApplicationUser user, SessionRevocation revocation, CancellationToken ct = default)
    {
        try
        {
            // The version comes from the committed row rather than from the staged result, so a
            // caller that raises it after staging - deactivating a user does - still publishes
            // the version the transaction left behind.
            await _revocationStore.SetMinimumValidTokenVersionAsync(user.Id, user.TokenVersion, ct);

            foreach (var sessionId in revocation.SessionIds)
                await _revocationStore.MarkSessionRevokedAsync(sessionId, ct);
        }
        catch (DistributedStateUnavailableException ex)
        {
            _logger.LogWarning(ex,
                "Revocation for user {UserId} is committed but could not be published to shared state; " +
                "other instances will fall back to the database", user.Id);
        }
    }

    /// <summary>
    /// Ends every session of a user and raises the token version, so access tokens that carry no
    /// session id (issued before sessions existed) are rejected too.
    /// </summary>
    public async Task<int> EndAllSessionsAsync(
        int userId,
        string reason,
        int? revokedByUserId,
        string auditAction,
        CancellationToken ct = default)
    {
        var user = await _db.Set<ApplicationUser>().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
            return 0;

        var revocation = await StageRevokeAllSessionsAsync(
            user, reason, RefreshTokenRevocationReasons.SessionEnded, revokedByUserId, ct: ct);

        _db.Set<AuditLog>().Add(AuditLog.Create(
            auditAction,
            EntityTypes.ApplicationUser,
            userId,
            actorId: revokedByUserId,
            outcome: AuditOutcomes.Success,
            correlationId: _correlation.CorrelationId,
            details: $"Ended {revocation.SessionCount} session(s) and revoked {revocation.RefreshTokenCount} refresh token(s). Reason: {reason}."));

        await _db.SaveChangesAsync(ct);

        await PublishRevocationAsync(user, revocation, ct);

        _logger.LogInformation(
            "Ended {SessionCount} session(s) for user {UserId} (reason {Reason}, actor {ActorId})",
            revocation.SessionCount, userId, reason, revokedByUserId);

        return revocation.SessionCount;
    }

    private async Task<RefreshResult> HandleRevokedTokenAsync(RefreshToken stored, CancellationToken ct)
    {
        // Revoked without being replaced: sign-out, an ended session, or a leaver. A client
        // holding it is stale, not compromised, so it is refused without further damage.
        if (!stored.WasRotated)
        {
            _logger.LogInformation(
                "Revoked refresh token presented for user {UserId} ({Reason})",
                stored.UserId, stored.RevokedReason);

            return stored.RevokedReason == RefreshTokenRevocationReasons.SessionEnded
                ? RefreshResult.SessionEnded
                : RefreshResult.Rejected;
        }

        var rotatedAt = stored.RevokedAt ?? DateTime.UtcNow;
        if (_refreshOptions.ReuseGraceSeconds > 0 &&
            DateTime.UtcNow - rotatedAt <= TimeSpan.FromSeconds(_refreshOptions.ReuseGraceSeconds))
        {
            // Inside the configured grace window a double submit looks exactly like a replay.
            // The family is left alone; the client is expected to retry with its newest token.
            _logger.LogInformation(
                "Refresh token replayed inside the {GraceSeconds}s grace window for user {UserId}; family left intact",
                _refreshOptions.ReuseGraceSeconds, stored.UserId);
            return RefreshResult.Rejected;
        }

        await RevokeForReuseAsync(stored, ct);
        return RefreshResult.ReuseDetected;
    }

    /// <summary>
    /// The instance that lost the rotation race re-reads the row. If the winner committed, this
    /// presentation is a replay and is handled exactly like one.
    /// </summary>
    private async Task<RefreshResult> HandleLostRotationAsync(
        RefreshToken attempted, string tokenHash, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();

        var current = await _db.Set<RefreshToken>()
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

        if (current is not null && current.IsRevoked)
            return await HandleRevokedTokenAsync(current, ct);

        _logger.LogWarning(
            "Refresh token rotation lost a race for user {UserId} but the token is not revoked",
            attempted.UserId);
        return RefreshResult.Rejected;
    }

    /// <summary>
    /// A rotated token came back. That means two parties hold it, so the family is finished:
    /// every session of the user ends and the token version is raised. The blast radius is
    /// deliberately the whole account rather than one family, because there is no way to tell
    /// which other token was taken with it.
    /// </summary>
    private async Task RevokeForReuseAsync(RefreshToken stored, CancellationToken ct)
    {
        var user = await _db.Set<ApplicationUser>().FirstOrDefaultAsync(u => u.Id == stored.UserId, ct);
        if (user is null)
            return;

        var revocation = await StageRevokeAllSessionsAsync(
            user,
            SessionRevocationReasons.RefreshTokenReuse,
            RefreshTokenRevocationReasons.ReuseDetected,
            revokedByUserId: user.Id,
            ct: ct);

        _db.Set<AuditLog>().Add(AuditLog.Create(
            AuditActions.TokenReuseDetected,
            EntityTypes.ApplicationUser,
            user.Id,
            actorId: user.Id,
            outcome: AuditOutcomes.Blocked,
            correlationId: _correlation.CorrelationId,
            details: $"Refresh token reuse detected. Revoked {revocation.SessionCount} session(s) and {revocation.RefreshTokenCount} refresh token(s), and rotated TokenVersion to {user.TokenVersion}."));

        // Commit the revocation before publishing it. The rows are what make the revocation
        // true and the shared entries only make it visible without a query, so a store outage
        // must not be able to stop the commit.
        await _db.SaveChangesAsync(ct);

        await PublishRevocationAsync(user, revocation, ct);

        _logger.LogWarning(
            "Refresh token reuse detected for user {UserId}; revoked {SessionCount} session(s) and rotated TokenVersion",
            user.Id, revocation.SessionCount);
    }

    private async Task RevokeRefreshTokenOnlyAsync(string tokenHash, string reason, CancellationToken ct)
    {
        var stored = await _db.Set<RefreshToken>().FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);
        if (stored is null || stored.RevokedAt is not null)
            return;

        stored.Revoke(DateTime.UtcNow, reason);
        await _db.SaveChangesAsync(ct);
    }

    private async Task<UserSession?> ResolveSessionAsync(
        ApplicationUser user, RefreshToken stored, SessionContext context, CancellationToken ct)
    {
        if (stored.SessionId is not { } sessionId)
        {
            // A token issued before sessions existed. Adopt it into a session on its next
            // rotation so the account converges on session-scoped credentials.
            var adopted = CreateSession(user, context, DateTime.UtcNow);
            _db.Set<UserSession>().Add(adopted);
            stored.SessionId = adopted.Id;
            stored.Version++;
            return adopted;
        }

        return await _db.Set<UserSession>().FirstOrDefaultAsync(s => s.Id == sessionId, ct);
    }

    private UserSession CreateSession(ApplicationUser user, SessionContext context, DateTime now)
        => new()
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            UserAgent = Truncate(context.UserAgent, 512),
            DeviceLabel = DeviceLabel.From(context.UserAgent),
            IpAddress = context.IpAddress,
            LastIpAddress = context.IpAddress,
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = now.AddDays(_jwtSettings.RefreshTokenExpiryDays)
        };

    private async Task MarkSessionActiveAsync(UserSession session, CancellationToken ct)
    {
        try
        {
            await _revocationStore.MarkSessionActiveAsync(
                session.Id, session.ExpiresAt - DateTime.UtcNow, ct);
        }
        catch (DistributedStateUnavailableException ex)
        {
            // The row is committed, so a miss costs one query per request until the store is
            // back; it does not cost a decision.
            _logger.LogWarning(ex,
                "Could not publish session {SessionId} to shared state; validation will fall back to SQL",
                session.Id);
        }
    }

    private async Task RestoreActiveMarkerAsync(UserSession session, CancellationToken ct)
    {
        try
        {
            await _revocationStore.MarkSessionActiveAsync(
                session.Id, session.ExpiresAt - DateTime.UtcNow, ct);
        }
        catch (DistributedStateUnavailableException ex)
        {
            _logger.LogWarning(ex,
                "Could not restore the shared-state marker for session {SessionId}", session.Id);
        }
    }

    private static DateTime Earliest(DateTime first, DateTime second) => first < second ? first : second;

    private static string? Truncate(string? value, int maxLength)
        => value is null || value.Length <= maxLength ? value : value[..maxLength];

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>The client facts a session records, taken from the request that created it.</summary>
public sealed record SessionContext(string? IpAddress, string? UserAgent);

/// <summary>
/// What one account-wide revocation removed. The session ids are the markers that have to be
/// published once the rows are committed.
/// </summary>
public sealed record SessionRevocation(
    int SessionCount,
    int RefreshTokenCount,
    IReadOnlyList<Guid> SessionIds);

/// <summary>The credentials one session holds after a sign-in or a rotation.</summary>
public sealed record IssuedTokens(
    string AccessToken,
    string RefreshToken,
    Guid SessionId,
    DateTime AccessTokenExpiresAt,
    DateTime RefreshTokenExpiresAt);

public enum RefreshStatus
{
    /// <summary>The token was rotated and a new pair was issued.</summary>
    Rotated,

    /// <summary>The token was not usable. No state was changed.</summary>
    Rejected,

    /// <summary>The token was a replay; the account's sessions were revoked.</summary>
    ReuseDetected,

    /// <summary>The token was valid but its session has ended.</summary>
    SessionEnded
}

public sealed record RefreshResult(RefreshStatus Status, IssuedTokens? Tokens)
{
    public static RefreshResult Rejected { get; } = new(RefreshStatus.Rejected, null);
    public static RefreshResult ReuseDetected { get; } = new(RefreshStatus.ReuseDetected, null);
    public static RefreshResult SessionEnded { get; } = new(RefreshStatus.SessionEnded, null);
    public static RefreshResult Rotated(IssuedTokens tokens) => new(RefreshStatus.Rotated, tokens);
}

/// <summary>
/// Refresh-token behaviour that is a policy choice rather than a mechanism.
/// </summary>
public sealed class RefreshTokenOptions
{
    public const string SectionName = "RefreshToken";

    /// <summary>
    /// How long after a rotation a second presentation of the same token is treated as a client
    /// double submit rather than a replay. Zero (the default) treats every replay as a replay,
    /// which is what a governance product wants: a client that double submits signs the account
    /// out, and that is visible and recoverable, while a missed replay is silent.
    /// </summary>
    public int ReuseGraceSeconds { get; set; }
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
