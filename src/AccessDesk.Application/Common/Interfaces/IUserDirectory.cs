namespace AccessDesk.Application.Common.Interfaces;

/// <summary>
/// Read-only lookup of role membership, so the Application layer can address
/// notifications to whoever holds a role without depending on Identity or EF Core.
/// </summary>
public interface IUserDirectory
{
    /// <summary>Ids of the users in the given role. Empty when the role does not exist.</summary>
    Task<IReadOnlyList<int>> GetUserIdsInRoleAsync(string role, CancellationToken ct = default);
}
