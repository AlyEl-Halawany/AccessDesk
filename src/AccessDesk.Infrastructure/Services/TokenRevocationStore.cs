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
