using System.Security.Claims;
using System.Threading.RateLimiting;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Api.RateLimiting;

// Builds the per-partition limiters for the API's policies. The partition key keeps the old
// shape (client IP for anonymous traffic, user id for authenticated traffic) and the policy
// name is part of the store key, so the login budget and the global budget are separate
// counters.
public sealed class DistributedRateLimitPolicy
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly IDistributedStateStore _store;

    public DistributedRateLimitPolicy(IDistributedStateStore store) => _store = store;

    public RateLimiter Create(string policy, string partitionKey, int permitLimit, bool failClosed)
        => new DistributedFixedWindowRateLimiter(
            _store, $"ratelimit:{policy}:{partitionKey}", permitLimit, Window, failClosed);

    /// <summary>Client IP for anonymous traffic, user id once the caller is authenticated.</summary>
    public static string CallerPartitionKey(HttpContext context)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrEmpty(userId)
            ? $"user:{userId}"
            : $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
    }
}
