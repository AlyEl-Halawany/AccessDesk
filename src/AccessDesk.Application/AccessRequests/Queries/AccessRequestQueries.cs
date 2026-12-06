using MediatR;
using AccessDesk.Application.Authorization;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Application.AccessRequests.Queries;

public record GetMyRequestsQuery(int UserId, int Page = 1, int PageSize = 20, RequestStatus? Status = null, string? Search = null) : IRequest<PagedResult<AccessRequestDto>>;
/// <summary>
/// Approver inbox. An approver can hold both the Manager and AppOwner roles, in which
/// case both queues apply and the page is the union of the two.
/// </summary>
public record GetPendingApprovalsQuery(
    int ApproverId,
    bool IncludeManagerQueue,
    bool IncludeOwnerQueue,
    int Page = 1,
    int PageSize = 20) : IRequest<PagedResult<AccessRequestDto>>;
/// <summary>
/// Reads one request for one caller. Whether that caller may see it is answered by the
/// <see cref="AccessAction.ViewRequest"/> policy against the request itself, not by a role flag
/// the controller passes in.
/// </summary>
public record GetRequestByIdQuery(int RequestId, AccessPrincipal Viewer) : IRequest<AccessRequestDto?>;
public record PagedResult<T>(IEnumerable<T> Items, int TotalCount, int Page, int PageSize);

/// <summary>Data transfer object for access request data sent to the client.</summary>
public record AccessRequestDto(
    int Id,
    int RequesterId,
    string RequesterName,
    int ApplicationId,
    string ApplicationName,
    string RequestedLevel,
    string Justification,
    int DurationDays,
    string Status,
    DateTime CreatedAt,
    DateTime? AccessGrantedAt,
    DateTime? ExpiresAt,
    string? RejectionReason,
    string? ManagerApproverName,
    DateTime? ManagerDecisionAt,
    string? OwnerApproverName,
    DateTime? OwnerDecisionAt,
    bool HasSodConflict
);
