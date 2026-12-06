using MediatR;
using Microsoft.Extensions.Logging;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Exceptions;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.AccessRequests.Commands;

/// <summary>
/// Approves one stage of one request.
///
/// Whether the caller may act is not decided here: the policy layer answers it for this exact
/// request, and this handler only carries out the transition the policy allowed. The step is
/// taken from the policy path that matched, not from the caller's roles, so a principal who is
/// both the requester's manager and the application owner finishes the owner step once the
/// request has moved there.
/// </summary>
public class ApproveRequestHandler : IRequestHandler<ApproveRequestCommand, ApproveRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly IAccessAuthorization _authorization;
    private readonly ILogger<ApproveRequestHandler> _logger;

    public ApproveRequestHandler(
        IAccessRequestRepository requests,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        IAccessAuthorization authorization,
        ILogger<ApproveRequestHandler> logger)
    {
        _requests = requests;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _authorization = authorization;
        _logger = logger;
    }

    public async Task<ApproveRequestResult> Handle(ApproveRequestCommand cmd, CancellationToken ct)
    {
        var request = await _requests.GetByIdWithDetailsAsync(cmd.RequestId, ct);
        if (request is null)
            return new ApproveRequestResult(false, "Request not found.");

        var decision = _authorization.Authorize(
            cmd.Approver, AccessAction.ApproveRequest, AccessRequestResource.From(request));

        if (!decision.IsAllowed)
            return new ApproveRequestResult(false, decision.DenialReason, decision.DenialKind);

        bool isManagerStep = decision.MatchedPath == AccessPolicyCatalog.ManagerStep;
        int approverId = cmd.Approver.UserId;
        string oldStatus = request.Status.ToString();

        try
        {
            if (isManagerStep)
                request.ApproveByManager(approverId);
            else
                request.ApproveByOwner(approverId);
        }
        catch (DomainException ex)
        {
            return new ApproveRequestResult(false, ex.Message, AccessDenialKind.RuleViolation);
        }

        string action = isManagerStep ? AuditActions.RequestApprovedByManager : AuditActions.RequestApprovedByOwner;
        string notifMsg = isManagerStep
            ? $"Your access request for {request.Application.Name} has been approved by your manager and is now pending owner review."
            : $"Your access request for {request.Application.Name} has been fully approved. Access is now active.";

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                action,
                EntityTypes.AccessRequest,
                request.Id,
                approverId,
                details: string.IsNullOrWhiteSpace(cmd.Note) ? null : $"Note: {cmd.Note.Trim()}",
                oldValues: oldStatus,
                newValues: request.Status.ToString(),
                accessRequestId: request.Id,
                correlationId: _correlation.CorrelationId), token);

            await _notifications.AddAsync(new Notification
            {
                RecipientId = request.RequesterId,
                Type = isManagerStep ? NotificationType.RequestApprovedByManager : NotificationType.RequestApprovedByOwner,
                Message = notifMsg,
                Link = $"/requests/{request.Id}",
                AccessRequestId = request.Id
            }, token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        _logger.LogInformation("Request {RequestId} approved by {ApproverId} (IsManager={IsManager})",
            cmd.RequestId, approverId, isManagerStep);

        return new ApproveRequestResult(true, null);
    }
}

/// <summary>
/// Rejects a request at the stage it is waiting on. Standing is answered by the policy layer,
/// exactly as for approval: whoever may approve at a stage may reject at it.
/// </summary>
public class RejectRequestHandler : IRequestHandler<RejectRequestCommand, RejectRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly IAccessAuthorization _authorization;
    private readonly ILogger<RejectRequestHandler> _logger;

    public RejectRequestHandler(
        IAccessRequestRepository requests,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        IAccessAuthorization authorization,
        ILogger<RejectRequestHandler> logger)
    {
        _requests = requests;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _authorization = authorization;
        _logger = logger;
    }

    public async Task<RejectRequestResult> Handle(RejectRequestCommand cmd, CancellationToken ct)
    {
        var request = await _requests.GetByIdWithDetailsAsync(cmd.RequestId, ct);
        if (request is null)
            return new RejectRequestResult(false, "Request not found.");

        var decision = _authorization.Authorize(
            cmd.Approver, AccessAction.RejectRequest, AccessRequestResource.From(request));

        if (!decision.IsAllowed)
            return new RejectRequestResult(false, decision.DenialReason, decision.DenialKind);

        bool isManagerStep = decision.MatchedPath == AccessPolicyCatalog.ManagerStep;
        int approverId = cmd.Approver.UserId;
        string oldStatus = request.Status.ToString();

        try
        {
            request.Reject(approverId, cmd.Reason, isManagerStep);
        }
        catch (Exception ex) when (ex is DomainException or ArgumentException)
        {
            return new RejectRequestResult(false, ex.Message, AccessDenialKind.RuleViolation);
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.RequestRejected,
                EntityTypes.AccessRequest,
                request.Id,
                approverId,
                details: $"Reason: {cmd.Reason}",
                oldValues: oldStatus,
                newValues: nameof(RequestStatus.Rejected),
                accessRequestId: request.Id,
                correlationId: _correlation.CorrelationId), token);

            await _notifications.AddAsync(new Notification
            {
                RecipientId = request.RequesterId,
                Type = NotificationType.RequestRejected,
                Message = $"Your access request for {request.Application.Name} was rejected. Reason: {cmd.Reason}",
                Link = $"/requests/{request.Id}",
                AccessRequestId = request.Id
            }, token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        _logger.LogInformation("Request {RequestId} rejected by {ApproverId}", cmd.RequestId, approverId);
        return new RejectRequestResult(true, null);
    }
}

/// <summary>
/// Withdraws a request. The policy layer decides whether this principal is the employee the
/// request belongs to.
/// </summary>
public class CancelRequestHandler : IRequestHandler<CancelRequestCommand, CancelRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAuditLogRepository _auditLogs;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly IAccessAuthorization _authorization;
    private readonly ILogger<CancelRequestHandler> _logger;

    public CancelRequestHandler(
        IAccessRequestRepository requests,
        IAuditLogRepository auditLogs,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        IAccessAuthorization authorization,
        ILogger<CancelRequestHandler> logger)
    {
        _requests = requests;
        _auditLogs = auditLogs;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _authorization = authorization;
        _logger = logger;
    }

    public async Task<CancelRequestResult> Handle(CancelRequestCommand cmd, CancellationToken ct)
    {
        var request = await _requests.GetByIdAsync(cmd.RequestId, ct);
        if (request is null)
            return new CancelRequestResult(false, "Request not found.");

        var decision = _authorization.Authorize(
            cmd.Requester, AccessAction.CancelRequest, AccessRequestResource.From(request));

        if (!decision.IsAllowed)
            return new CancelRequestResult(false, decision.DenialReason, decision.DenialKind);

        string oldStatus = request.Status.ToString();
        try { request.Cancel(); }
        catch (DomainException ex) { return new CancelRequestResult(false, ex.Message, AccessDenialKind.RuleViolation); }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.RequestCancelled,
                EntityTypes.AccessRequest,
                request.Id,
                cmd.Requester.UserId,
                oldValues: oldStatus,
                newValues: nameof(RequestStatus.Cancelled),
                accessRequestId: request.Id,
                correlationId: _correlation.CorrelationId), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        _logger.LogInformation("Request {RequestId} cancelled by user {UserId}", request.Id, cmd.Requester.UserId);
        return new CancelRequestResult(true, null);
    }
}
