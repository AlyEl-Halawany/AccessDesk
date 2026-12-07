using Microsoft.EntityFrameworkCore;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Infrastructure.Persistence;

/// <summary>
/// Relational implementation of the expiry claim.
/// <para>
/// The claim is a conditional UPDATE per candidate row: it only succeeds while the grant is
/// still approved and no live claim holds it, and the row version makes the save itself the
/// compare-and-set. Two instances that read the same candidate list therefore cannot both
/// claim a grant; the loser's UPDATE matches no rows, its save throws, and it moves on. The
/// lease bounds the damage if a worker dies mid-item.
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

        var request = await Requests.FirstOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null || !request.TryClaimForExpiry(workerId, now, now.Add(lease)))
            return false;

        try
        {
            // One conditional update at the database: WHERE Id = @id AND RowVersion = @version.
            // A worker that read the same row loses here and skips the grant.
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(request).State = EntityState.Detached;
            return false;
        }
    }

    public async Task ReleaseAsync(int requestId, string workerId, CancellationToken ct = default)
    {
        var request = await Requests.FirstOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is null || request.ExpiryClaimedBy != workerId)
            return;

        request.ReleaseExpiryClaim(workerId);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another worker moved the row. Its claim is not ours to release.
            _db.Entry(request).State = EntityState.Detached;
        }
    }
}
