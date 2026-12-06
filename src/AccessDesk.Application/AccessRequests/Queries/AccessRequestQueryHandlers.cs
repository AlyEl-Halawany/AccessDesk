using MediatR;
using AccessDesk.Application.Authorization;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.AccessRequests.Queries;

public class AccessRequestQueryHandlers :
    IRequestHandler<GetMyRequestsQuery, PagedResult<AccessRequestDto>>,
    IRequestHandler<GetPendingApprovalsQuery, PagedResult<AccessRequestDto>>,
    IRequestHandler<GetRequestByIdQuery, AccessRequestDto?>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAccessAuthorization _authorization;

    public AccessRequestQueryHandlers(IAccessRequestRepository requests, IAccessAuthorization authorization)
    {
        _requests = requests;
        _authorization = authorization;
    }

    public async Task<PagedResult<AccessRequestDto>> Handle(GetMyRequestsQuery q, CancellationToken ct)
    {
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 100);
        var requests = await _requests.GetByRequesterIdAsync(q.UserId, page, pageSize, q.Status, q.Search, ct);
        var total = await _requests.CountByRequesterIdAsync(q.UserId, q.Status, q.Search, ct);
        return new PagedResult<AccessRequestDto>(requests.Select(ToDto), total, page, pageSize);
    }

    public async Task<PagedResult<AccessRequestDto>> Handle(GetPendingApprovalsQuery q, CancellationToken ct)
    {
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 100);
        var requests = await _requests.GetPendingForApproverAsync(
            q.ApproverId, q.IncludeManagerQueue, q.IncludeOwnerQueue, page, pageSize, ct);
        var total = await _requests.CountPendingForApproverAsync(
            q.ApproverId, q.IncludeManagerQueue, q.IncludeOwnerQueue, ct);

        return new PagedResult<AccessRequestDto>(requests.Select(ToDto), total, page, pageSize);
    }

    public async Task<AccessRequestDto?> Handle(GetRequestByIdQuery q, CancellationToken ct)
    {
        var request = await _requests.GetByIdWithDetailsAsync(q.RequestId, ct);
        if (request is null) return null;

        // A caller who may not see this request is answered exactly like a caller asking about a
        // request that does not exist, so the endpoint cannot be used to confirm that an id is
        // real.
        var decision = _authorization.Authorize(
            q.Viewer, AccessAction.ViewRequest, AccessRequestResource.From(request));

        return decision.IsAllowed ? ToDto(request) : null;
    }

    private static AccessRequestDto ToDto(Domain.Entities.AccessRequest r) => new(
        r.Id,
        r.RequesterId,
        r.Requester?.FullName ?? "Unknown",
        r.ApplicationId,
        r.Application?.Name ?? "Unknown",
        r.RequestedLevel.ToString(),
        r.Justification,
        r.DurationDays,
        r.Status.ToString(),
        r.CreatedAt,
        r.AccessGrantedAt,
        r.ExpiresAt,
        r.RejectionReason,
        r.ManagerApprover?.FullName,
        r.ManagerDecisionAt,
        r.OwnerApprover?.FullName,
        r.OwnerDecisionAt,
        r.HasSodConflict
    );
}
