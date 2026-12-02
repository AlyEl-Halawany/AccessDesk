using MediatR;
using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Exceptions;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.AccessRequests.Commands;

public class ApproveRequestHandler : IRequestHandler<ApproveRequestCommand, ApproveRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<ApproveRequestHandler> _logger;

    public ApproveRequestHandler(
        IAccessRequestRepository requests,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        ILogger<ApproveRequestHandler> logger)
    {
        _requests = requests;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _logger = logger;
    }

    public async Task<ApproveRequestResult> Handle(ApproveRequestCommand cmd, CancellationToken ct)
    {
        var request = await _requests.GetByIdWithDetailsAsync(cmd.RequestId, ct);
        if (request is null)
            return new ApproveRequestResult(false, "Request not found.");

        if (request.RequesterId == cmd.ApproverId)
            return new ApproveRequestResult(false, "Self-approval is prohibited.");

        if (cmd.IsManager && request.Requester.ManagerId != cmd.ApproverId)
            return new ApproveRequestResult(false, "You are not the manager of this employee.");

        if (!cmd.IsManager && request.Application.OwnerId != cmd.ApproverId)
            return new ApproveRequestResult(false, "You are not the owner of this application.");

        string oldStatus = request.Status.ToString();

        try
        {
            if (cmd.IsManager)
                request.ApproveByManager(cmd.ApproverId);
            else
                request.ApproveByOwner(cmd.ApproverId);
        }
        catch (DomainException ex)
        {
            return new ApproveRequestResult(false, ex.Message);
        }

        string action = cmd.IsManager ? AuditActions.RequestApprovedByManager : AuditActions.RequestApprovedByOwner;
        string notifMsg = cmd.IsManager
            ? $"Your access request for {request.Application.Name} has been approved by your manager and is now pending owner review."
            : $"Your access request for {request.Application.Name} has been fully approved. Access is now active.";

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                action,
                EntityTypes.AccessRequest,
                request.Id,
                cmd.ApproverId,
                oldValues: oldStatus,
                newValues: request.Status.ToString(),
                accessRequestId: request.Id,
                correlationId: _correlation.CorrelationId), token);

            await _notifications.AddAsync(new Notification
            {
                RecipientId = request.RequesterId,
                Type = cmd.IsManager ? NotificationType.RequestApprovedByManager : NotificationType.RequestApprovedByOwner,
                Message = notifMsg,
                Link = $"/requests/{request.Id}",
                AccessRequestId = request.Id
            }, token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        _logger.LogInformation("Request {RequestId} approved by {ApproverId} (IsManager={IsManager})",
            cmd.RequestId, cmd.ApproverId, cmd.IsManager);

        return new ApproveRequestResult(true, null);
    }
}

public class RejectRequestHandler : IRequestHandler<RejectRequestCommand, RejectRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<RejectRequestHandler> _logger;

    public RejectRequestHandler(
        IAccessRequestRepository requests,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        ILogger<RejectRequestHandler> logger)
    {
        _requests = requests;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _logger = logger;
    }

    public async Task<RejectRequestResult> Handle(RejectRequestCommand cmd, CancellationToken ct)
    {
        var request = await _requests.GetByIdWithDetailsAsync(cmd.RequestId, ct);
        if (request is null)
            return new RejectRequestResult(false, "Request not found.");

        if (request.RequesterId == cmd.ApproverId)
            return new RejectRequestResult(false, "Requesters cannot reject their own requests; cancel instead.");

        if (cmd.IsManager && request.Requester.ManagerId != cmd.ApproverId)
            return new RejectRequestResult(false, "You are not the manager of this employee.");

        if (!cmd.IsManager && request.Application.OwnerId != cmd.ApproverId)
            return new RejectRequestResult(false, "You are not the owner of this application.");

        string oldStatus = request.Status.ToString();

        try
        {
            request.Reject(cmd.ApproverId, cmd.Reason, cmd.IsManager);
        }
        catch (Exception ex) when (ex is DomainException or ArgumentException)
        {
            return new RejectRequestResult(false, ex.Message);
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.RequestRejected,
                EntityTypes.AccessRequest,
                request.Id,
                cmd.ApproverId,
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

        _logger.LogInformation("Request {RequestId} rejected by {ApproverId}", cmd.RequestId, cmd.ApproverId);
        return new RejectRequestResult(true, null);
    }
}

public class CancelRequestHandler : IRequestHandler<CancelRequestCommand, CancelRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IAuditLogRepository _auditLogs;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<CancelRequestHandler> _logger;

    public CancelRequestHandler(
        IAccessRequestRepository requests,
        IAuditLogRepository auditLogs,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        ILogger<CancelRequestHandler> logger)
    {
        _requests = requests;
        _auditLogs = auditLogs;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _logger = logger;
    }

    public async Task<CancelRequestResult> Handle(CancelRequestCommand cmd, CancellationToken ct)
    {
        var request = await _requests.GetByIdAsync(cmd.RequestId, ct);
        if (request is null)
            return new CancelRequestResult(false, "Request not found.");

        if (request.RequesterId != cmd.RequesterId)
            return new CancelRequestResult(false, "You can only cancel your own requests.");

        string oldStatus = request.Status.ToString();
        try { request.Cancel(); }
        catch (DomainException ex) { return new CancelRequestResult(false, ex.Message); }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.RequestCancelled,
                EntityTypes.AccessRequest,
                request.Id,
                cmd.RequesterId,
                oldValues: oldStatus,
                newValues: nameof(RequestStatus.Cancelled),
                accessRequestId: request.Id,
                correlationId: _correlation.CorrelationId), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        _logger.LogInformation("Request {RequestId} cancelled by user {UserId}", request.Id, cmd.RequesterId);
        return new CancelRequestResult(true, null);
    }
}
