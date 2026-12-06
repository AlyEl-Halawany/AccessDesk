using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Keeps the minimum accepted token version for each user in shared state, so a token revoked
/// on one instance is rejected by every other instance on its next request.
/// <para>
/// SQL Server is the durable backstop: a miss (expired entry, flushed store) falls back to the
/// user row, which is where <c>TokenVersion</c> and <c>DeactivatedAt</c> are committed. That
/// makes an entry loss cost one query instead of a missed revocation.
/// </para>
/// <para>
/// Failure behaviour is fail closed. If shared state is unreachable the read falls back to SQL,
/// and if SQL is unreachable too the caller refuses the token rather than accepting one it
/// cannot check. A revocation write that cannot reach shared state throws, so the API never
/// answers "all sessions invalidated" when they were not.
/// </para>
/// </summary>
public class TokenRevocationStore : ITokenRevocationStore
{
    private const string KeyPrefix = "auth:token-version:";
    private const string SessionKeyPrefix = "auth:session:";
    private const string SessionActiveMarker = "active";
    private const string SessionRevokedMarker = "revoked";

    private readonly IDistributedStateStore _store;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeSpan _entryTtl;
    private readonly ILogger<TokenRevocationStore> _logger;

    public TokenRevocationStore(
        IDistributedStateStore store,
        IServiceScopeFactory scopeFactory,
        IOptions<DistributedStateOptions> options,
        ILogger<TokenRevocationStore> logger)
    {
        _store = store;
        _scopeFactory = scopeFactory;
        _entryTtl = TimeSpan.FromMinutes(Math.Max(options.Value.TokenRevocationEntryTtlMinutes, 1));
        _logger = logger;
    }

    public async Task<int> GetMinimumValidTokenVersionAsync(int userId, CancellationToken ct = default)
    {
        var key = KeyPrefix + userId.ToString(CultureInfo.InvariantCulture);

        try
        {
            var cached = await _store.GetStringAsync(key, ct);
            if (int.TryParse(cached, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cachedVersion))
                return cachedVersion;
        }
        catch (DistributedStateUnavailableException ex)
        {
            _logger.LogWarning(ex,
                "Shared state is unavailable while checking token revocation for user {UserId}; falling back to SQL",
                userId);
        }

        // SQL is authoritative for TokenVersion and DeactivatedAt. If this throws, the caller
        // fails the token: an unverifiable token is not accepted.
        var (minimumVersion, isActive) = await ReadFromSqlAsync(userId, ct);
        var resolved = isActive ? minimumVersion : int.MaxValue;

        try
        {
            await _store.SetStringAsync(
                key, resolved.ToString(CultureInfo.InvariantCulture), _entryTtl, ct);
        }
        catch (DistributedStateUnavailableException)
        {
            // Serving the SQL answer is correct; only the cache write is lost.
        }

        return resolved;
    }

    public async Task SetMinimumValidTokenVersionAsync(int userId, int tokenVersion, CancellationToken ct = default)
    {
        var key = KeyPrefix + userId.ToString(CultureInfo.InvariantCulture);
        await _store.SetStringAsync(
            key, tokenVersion.ToString(CultureInfo.InvariantCulture), _entryTtl, ct);
    }

    public async Task<AccessTokenState> GetAccessTokenStateAsync(
        int userId, Guid? sessionId, CancellationToken ct = default)
    {
        var versionKey = KeyPrefix + userId.ToString(CultureInfo.InvariantCulture);
        var sessionKey = sessionId is { } id ? SessionKeyPrefix + id.ToString("N") : null;

        var keys = sessionKey is null ? [versionKey] : new[] { versionKey, sessionKey };

        IReadOnlyDictionary<string, string?>? shared = null;
        try
        {
            // One round trip for both answers: the hot path of every authenticated request.
            shared = await _store.GetStringsAsync(keys, ct);
        }
        catch (DistributedStateUnavailableException ex)
        {
            _logger.LogWarning(ex,
                "Shared state is unavailable while validating a token for user {UserId}; falling back to SQL",
                userId);
        }

        var minimumVersion = await ResolveMinimumVersionAsync(userId, shared, versionKey, ct);

        // A token issued before sessions existed carries no session id; the version alone
        // decides, which is what kept it valid before this change.
        if (sessionId is null || sessionKey is null)
            return new AccessTokenState(minimumVersion, true, null);

        var marker = shared is null ? null : shared[sessionKey];
        if (string.Equals(marker, SessionRevokedMarker, StringComparison.Ordinal))
            return new AccessTokenState(minimumVersion, false, "revoked");
        if (string.Equals(marker, SessionActiveMarker, StringComparison.Ordinal))
            return new AccessTokenState(minimumVersion, true, null);

        var (isActive, reason) = await ReadSessionFromSqlAsync(sessionId.Value, ct);
        await TryCacheAsync(sessionKey, isActive ? SessionActiveMarker : SessionRevokedMarker, ct);

        return new AccessTokenState(minimumVersion, isActive, reason);
    }

    public Task MarkSessionActiveAsync(Guid sessionId, TimeSpan timeToLive, CancellationToken ct = default)
        => _store.SetStringAsync(SessionKey(sessionId), SessionActiveMarker, timeToLive, ct);

    public Task MarkSessionRevokedAsync(Guid sessionId, CancellationToken ct = default)
        => _store.SetStringAsync(SessionKey(sessionId), SessionRevokedMarker, _entryTtl, ct);

    private async Task<int> ResolveMinimumVersionAsync(
        int userId,
        IReadOnlyDictionary<string, string?>? shared,
        string versionKey,
        CancellationToken ct)
    {
        var cached = shared is null ? null : shared[versionKey];
        if (int.TryParse(cached, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cachedVersion))
            return cachedVersion;

        var (minimumVersion, isActive) = await ReadFromSqlAsync(userId, ct);
        var resolved = isActive ? minimumVersion : int.MaxValue;
        await TryCacheAsync(versionKey, resolved.ToString(CultureInfo.InvariantCulture), ct);
        return resolved;
    }

    private async Task TryCacheAsync(string key, string value, CancellationToken ct)
    {
        try
        {
            await _store.SetStringAsync(key, value, _entryTtl, ct);
        }
        catch (DistributedStateUnavailableException)
        {
            // Serving the SQL answer is correct; only the cache write is lost.
        }
    }

    private async Task<(bool IsActive, string? Reason)> ReadSessionFromSqlAsync(Guid sessionId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var session = await db.UserSessions
            .AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.RevokedAt, s.ExpiresAt, s.RevokedReason })
            .FirstOrDefaultAsync(ct);

        // A session id that has no row is not a session this deployment ever issued, so the
        // token that carries it is not usable.
        if (session is null)
            return (false, "unknown-session");

        if (session.RevokedAt is not null)
            return (false, session.RevokedReason);

        return (session.ExpiresAt > DateTime.UtcNow, null);
    }

    private static string SessionKey(Guid sessionId) => SessionKeyPrefix + sessionId.ToString("N");

    private async Task<(int MinimumVersion, bool IsActive)> ReadFromSqlAsync(int userId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.TokenVersion, u.DeactivatedAt })
            .FirstOrDefaultAsync(ct);

        if (user is null || user.DeactivatedAt is not null)
            return (int.MaxValue, false);

        return (user.TokenVersion, true);
    }
}
