using Microsoft.EntityFrameworkCore;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Relational implementation of the expiry claim.
/// <para>
/// The claim is a conditional UPDATE per candidate row: it only succeeds while the grant is
/// still approved and no live claim holds it. Two instances that read the same candidate list
/// therefore cannot both claim a grant; the loser's UPDATE matches no rows and it moves on.
/// The lease bounds the damage if a worker dies mid-item.
/// </para>
/// Written against <see cref="DbContext"/> so the same code runs against a real relational
/// engine in tests.
/// </summary>
public sealed class EfAccessRequestExpiryStore : IAccessRequestExpiryStore
{
    private readonly DbContext _db;

    public EfAccessRequestExpiryStore(DbContext db) => _db = db;

    private DbSet<AccessRequest> Requests => _db.Set<AccessRequest>();

    public async Task<bool> TryClaimAsync(
        int requestId, string workerId, DateTime now, TimeSpan lease, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workerId))
            throw new ArgumentException("A worker id is required to claim a grant.", nameof(workerId));
        if (lease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lease), lease, "The claim must be positive.");

        var claimedUntil = now.Add(lease);

        var rows = await Requests
            .Where(r => r.Id == requestId
                        && r.Status == RequestStatus.Approved
                        && (r.ExpiryClaimedUntil == null || r.ExpiryClaimedUntil <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.ExpiryClaimedBy, workerId)
                .SetProperty(r => r.ExpiryClaimedUntil, claimedUntil), ct);

        // Zero rows means the grant was expired, cancelled or claimed between the read and
        // this update.
        return rows == 1;
    }

    public async Task ReleaseAsync(int requestId, string workerId, CancellationToken ct = default)
    {
        await Requests
            .Where(r => r.Id == requestId && r.ExpiryClaimedBy == workerId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.ExpiryClaimedBy, (string?)null)
                .SetProperty(r => r.ExpiryClaimedUntil, (DateTime?)null), ct);
    }
}
