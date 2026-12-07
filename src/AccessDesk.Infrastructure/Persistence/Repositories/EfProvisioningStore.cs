using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Provisioning;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Infrastructure.Persistence.Repositories;

/// <summary>
/// Persistence for provisioning.
///
/// The intended-state reads are the important part: they answer "what should this target hold?"
/// from AccessDesk's own rows, in one query, so reconciliation compares two answers that were both
/// read at the same moment rather than drifting while it walks a graph.
/// </summary>
public sealed class EfProvisioningStore : IProvisioningStore
{
    private readonly AccessDeskDbContext _db;

    public EfProvisioningStore(AccessDeskDbContext db) => _db = db;

    public async Task<IReadOnlyList<ProvisioningTarget>> GetTargetsAsync(int? applicationId, CancellationToken ct = default)
    {
        var query = _db.ProvisioningTargets.AsNoTracking().Where(t => t.IsEnabled);

        if (applicationId is not null)
            query = query.Where(t => t.ApplicationId == applicationId.Value);

        return await query.OrderBy(t => t.Name).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ProvisioningTarget>> GetAllTargetsAsync(CancellationToken ct = default) =>
        await _db.ProvisioningTargets.AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct);

    public async Task<ProvisioningTarget?> FindTargetAsync(int targetId, CancellationToken ct = default) =>
        await _db.ProvisioningTargets.FirstOrDefaultAsync(t => t.Id == targetId, ct);

    public async Task<ProvisionedIdentity?> FindLinkAsync(int userId, int targetId, CancellationToken ct = default) =>
        await _db.ProvisionedIdentities
            .FirstOrDefaultAsync(l => l.UserId == userId && l.ProvisioningTargetId == targetId, ct);

    public async Task<ProvisionedIdentity> GetOrCreateLinkAsync(
        int userId, ProvisioningTarget target, CancellationToken ct = default)
    {
        var link = await FindLinkAsync(userId, target.Id, ct);
        if (link is not null)
            return link;

        var userName = await _db.Users
            .Where(u => u.Id == userId)
            .Select(u => u.Email ?? u.UserName ?? string.Empty)
            .FirstOrDefaultAsync(ct);

        link = new ProvisionedIdentity
        {
            UserId = userId,
            ProvisioningTargetId = target.Id,
            UserName = string.IsNullOrWhiteSpace(userName) ? $"user-{userId}" : userName!
        };

        _db.ProvisionedIdentities.Add(link);
        return link;
    }

    public async Task<IntendedIdentity?> ReadIntendedAsync(int userId, int targetId, CancellationToken ct = default)
    {
        var target = await _db.ProvisioningTargets
            .AsNoTracking()
            .Where(t => t.Id == targetId)
            .Select(t => new { t.ApplicationId })
            .FirstOrDefaultAsync(ct);

        if (target is null)
            return null;

        var user = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id,
                u.UserName,
                u.Email,
                u.FirstName,
                u.LastName,
                u.DeactivatedAt,
                InGroup = _db.AccessRequests.Any(r =>
                    r.RequesterId == u.Id
                    && r.ApplicationId == target.ApplicationId
                    && r.Status == RequestStatus.Approved)
            })
            .FirstOrDefaultAsync(ct);

        if (user is null)
            return null;

        return new IntendedIdentity(
            user.Id,
            string.IsNullOrWhiteSpace(user.Email) ? user.UserName ?? $"user-{user.Id}" : user.Email!,
            user.FirstName,
            user.LastName,
            user.Email,
            ShouldBeActive: user.DeactivatedAt is null,
            ShouldBeInGroup: user.InGroup);
    }

    /// <summary>
    /// Everyone the target should hold: every active person, plus every person who already has a
    /// link there. The second half matters because a leaver is still supposed to be *present and
    /// disabled*, and reconciliation would stop checking them the moment they were deactivated if
    /// the population were "active users only".
    /// </summary>
    public async Task<IReadOnlyList<IntendedIdentity>> ReadIntendedPopulationAsync(int targetId, CancellationToken ct = default)
    {
        var target = await _db.ProvisioningTargets
            .AsNoTracking()
            .Where(t => t.Id == targetId)
            .Select(t => new { t.ApplicationId })
            .FirstOrDefaultAsync(ct);

        if (target is null)
            return [];

        var rows = await _db.Users
            .AsNoTracking()
            .Where(u => u.DeactivatedAt == null
                        || _db.ProvisionedIdentities.Any(l => l.UserId == u.Id && l.ProvisioningTargetId == targetId))
            .Select(u => new
            {
                u.Id,
                u.UserName,
                u.Email,
                u.FirstName,
                u.LastName,
                u.DeactivatedAt,
                InGroup = _db.AccessRequests.Any(r =>
                    r.RequesterId == u.Id
                    && r.ApplicationId == target.ApplicationId
                    && r.Status == RequestStatus.Approved)
            })
            .OrderBy(u => u.Id)
            .ToListAsync(ct);

        return rows
            .Select(u => new IntendedIdentity(
                u.Id,
                string.IsNullOrWhiteSpace(u.Email) ? u.UserName ?? $"user-{u.Id}" : u.Email!,
                u.FirstName,
                u.LastName,
                u.Email,
                ShouldBeActive: u.DeactivatedAt is null,
                ShouldBeInGroup: u.InGroup))
            .ToList();
    }

    public Task SaveAsync(CancellationToken ct = default) => _db.SaveChangesAsync(ct);
}
