using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Domain.Interfaces;

/// <summary>
/// Repository contract for AccessRequest entities.
/// These interfaces live in Domain so Application layer can depend on them
/// without knowing about EF Core or SQL Server.
/// </summary>
public interface IAccessRequestRepository
{
    Task<AccessRequest?> GetByIdAsync(int id, CancellationToken ct = default);
    Task<AccessRequest?> GetByIdWithDetailsAsync(int id, CancellationToken ct = default);
    Task<IEnumerable<AccessRequest>> GetByRequesterIdAsync(int requesterId, int page = 1, int pageSize = 20, RequestStatus? status = null, string? search = null, CancellationToken ct = default);
    Task<int> CountByRequesterIdAsync(int requesterId, RequestStatus? status = null, string? search = null, CancellationToken ct = default);
    /// <summary>
    /// Requests waiting on this approver. Both queues can be requested at once, for
    /// approvers who are a manager and an application owner.
    /// </summary>
    Task<IEnumerable<AccessRequest>> GetPendingForApproverAsync(int approverId, bool includeManagerQueue, bool includeOwnerQueue, int page = 1, int pageSize = 20, CancellationToken ct = default);
    Task<int> CountPendingForApproverAsync(int approverId, bool includeManagerQueue, bool includeOwnerQueue, CancellationToken ct = default);
    Task<IEnumerable<AccessRequest>> GetApprovedByUserAndAppAsync(int userId, int applicationId, CancellationToken ct = default);
    Task<IEnumerable<AccessRequest>> GetExpiredApprovedRequestsAsync(CancellationToken ct = default);
    Task<IEnumerable<AccessRequest>> GetExpiringSoonAsync(int withinDays, CancellationToken ct = default);
    Task AddAsync(AccessRequest request, CancellationToken ct = default);
    Task SaveChangesAsync(CancellationToken ct = default);
}
