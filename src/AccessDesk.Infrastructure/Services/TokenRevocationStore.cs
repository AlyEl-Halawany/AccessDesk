using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// In-memory cache backed by SQL Server lookup on cache miss so JWT validation
/// checks user revocation state in O(1) without querying the database per request.
/// Note: For multi-node deployments, replace the local dictionary with IDistributedCache (Redis).
/// </summary>
public class TokenRevocationStore : ITokenRevocationStore
{
    private sealed record CachedEntry(int MinValidVersion, bool IsActive, DateTime CachedAt);

    private readonly ConcurrentDictionary<int, CachedEntry> _cache = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    public TokenRevocationStore(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<int> GetMinimumValidTokenVersionAsync(int userId, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(userId, out var entry) && DateTime.UtcNow - entry.CachedAt < CacheTtl)
        {
            return entry.IsActive ? entry.MinValidVersion : int.MaxValue;
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.TokenVersion, u.DeactivatedAt })
            .FirstOrDefaultAsync(ct);

        if (user is null || user.DeactivatedAt is not null)
        {
            _cache[userId] = new CachedEntry(int.MaxValue, false, DateTime.UtcNow);
            return int.MaxValue;
        }

        _cache[userId] = new CachedEntry(user.TokenVersion, true, DateTime.UtcNow);
        return user.TokenVersion;
    }

    public void SetMinimumValidTokenVersion(int userId, int tokenVersion)
    {
        _cache[userId] = new CachedEntry(tokenVersion, true, DateTime.UtcNow);
    }

    public void InvalidateUserCache(int userId)
    {
        _cache.TryRemove(userId, out _);
    }
}
