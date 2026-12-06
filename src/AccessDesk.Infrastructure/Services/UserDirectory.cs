using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Infrastructure.Services;

/// <summary>Identity-backed implementation of <see cref="IUserDirectory"/>.</summary>
public class UserDirectory : IUserDirectory
{
    private readonly AccessDeskDbContext _db;

    public UserDirectory(AccessDeskDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<int>> GetUserIdsInRoleAsync(string role, CancellationToken ct = default)
    {
        var roleId = await _db.Roles
            .Where(r => r.Name == role)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);

        if (roleId == 0)
            return [];

        return await _db.UserRoles
            .Where(ur => ur.RoleId == roleId)
            .Select(ur => ur.UserId)
            .ToListAsync(ct);
    }
}
