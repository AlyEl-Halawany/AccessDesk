using MediatR;
using AccessDesk.Application.Authorization;

namespace AccessDesk.Application.AccessRequests.Commands;

/// <summary>
/// The approver is a principal, not an id: the handler has to know the caller's roles and their
/// identity before it can answer whether they may act on this particular request.
/// </summary>
public record ApproveRequestCommand(
    int RequestId,
    AccessPrincipal Approver,
    string? Note = null
) : IRequest<ApproveRequestResult>;

/// <summary>
/// <paramref name="DenialKind"/> is set when the failure is an authorization denial, so the API
/// can answer 403 for a caller with no standing on the request and 400 for a caller asking for
/// something the workflow forbids.
/// </summary>
public record ApproveRequestResult(bool Success, string? ErrorMessage, AccessDenialKind? DenialKind = null);

public record RejectRequestCommand(
    int RequestId,
    AccessPrincipal Approver,
    string Reason
) : IRequest<RejectRequestResult>;

public record RejectRequestResult(bool Success, string? ErrorMessage, AccessDenialKind? DenialKind = null);

public record CancelRequestCommand(
    int RequestId,
    AccessPrincipal Requester  // The employee withdrawing their own request
) : IRequest<CancelRequestResult>;

public record CancelRequestResult(bool Success, string? ErrorMessage, AccessDenialKind? DenialKind = null);
