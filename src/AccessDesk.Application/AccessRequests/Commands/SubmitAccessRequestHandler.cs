using MediatR;
using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.AccessRequests.Commands;

/// <summary>
/// Handles SubmitAccessRequestCommand inside an explicit Unit of Work transaction.
/// </summary>
public class SubmitAccessRequestHandler : IRequestHandler<SubmitAccessRequestCommand, SubmitAccessRequestResult>
{
    private readonly IAccessRequestRepository _requests;
    private readonly IApplicationRepository _applications;
    private readonly ISodConflictRepository _sodConflicts;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUserDirectory _userDirectory;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly IOutbox _outbox;
    private readonly ILogger<SubmitAccessRequestHandler> _logger;

    public SubmitAccessRequestHandler(
        IAccessRequestRepository requests,
        IApplicationRepository applications,
        ISodConflictRepository sodConflicts,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUserDirectory userDirectory,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        IOutbox outbox,
        ILogger<SubmitAccessRequestHandler> logger)
    {
        _requests = requests;
        _applications = applications;
        _sodConflicts = sodConflicts;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _userDirectory = userDirectory;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _outbox = outbox;
        _logger = logger;
    }

    public async Task<SubmitAccessRequestResult> Handle(
        SubmitAccessRequestCommand cmd, CancellationToken ct)
    {
        var app = await _applications.GetByIdAsync(cmd.ApplicationId, ct);
        if (app is null || !app.IsActive)
            return new SubmitAccessRequestResult(false, null, "Application not found or inactive.");

        var conflicts = (await _sodConflicts.FindConflictsForRequestAsync(
            cmd.RequesterId, cmd.ApplicationId, cmd.RequestedLevel, ct)).ToList();

        if (conflicts.Any(c => c.IsBlocking))
        {
            var conflictNames = string.Join(", ", conflicts.Select(c => c.Description));
            _logger.LogWarning("SoD blocking conflict for user {UserId}: {Conflicts}", cmd.RequesterId, conflictNames);

            await _unitOfWork.ExecuteInTransactionAsync(async token =>
            {
                await _auditLogs.AddAsync(AuditLog.Create(
                    AuditActions.RequestBlockedBySoD,
                    EntityTypes.AccessRequest,
                    0,
                    cmd.RequesterId,
                    details: $"Blocked by SoD: {conflictNames}",
                    outcome: AuditOutcomes.Blocked,
                    correlationId: _correlation.CorrelationId), token);
                // The event is recorded in the same transaction as the audit row, so a crash
                // before anyone acts on it no longer loses it.
                _outbox.Enqueue(new SodConflictDetectedEvent(
                    0, cmd.RequesterId, cmd.ApplicationId, cmd.RequestedLevel, true, conflictNames, DateTime.UtcNow));

                await _unitOfWork.SaveChangesAsync(token);
            }, ct);

            return new SubmitAccessRequestResult(false, null,
                $"This request violates separation of duties rules: {conflictNames}", HasSodConflict: true);
        }

        var request = AccessRequest.Create(
            cmd.RequesterId,
            cmd.ApplicationId,
            cmd.RequestedLevel,
            cmd.Justification,
            cmd.DurationDays);

        if (conflicts.Any())
        {
            request.FlagForSodReview(string.Join("; ", conflicts.Select(c => c.Description)));
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _requests.AddAsync(request, token);
            await _unitOfWork.SaveChangesAsync(token);

            request.RecordSubmissionEvent();

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.RequestSubmitted,
                EntityTypes.AccessRequest,
                request.Id,
                actorId: cmd.RequesterId,
                newValues: request.Status.ToString(),
                details: $"Requested {cmd.RequestedLevel} access to '{app.Name}' for {cmd.DurationDays} days.",
                accessRequestId: request.Id,
                correlationId: _correlation.CorrelationId), token);

            await NotifyApproversAsync(request, app, token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        _logger.LogInformation("Access request {RequestId} submitted by user {UserId}", request.Id, cmd.RequesterId);

        return new SubmitAccessRequestResult(true, request.Id, null, HasSodConflict: conflicts.Any());
    }

    /// <summary>
    /// Tells whoever has to act next that the request is waiting. Without this, approvers
    /// only found work by polling the pending endpoint, and a request could sit untouched
    /// indefinitely. A request held for SoD review goes to the SecurityAdmins who can
    /// release or reject it.
    /// </summary>
    private async Task NotifyApproversAsync(AccessRequest request, Domain.Entities.Application app, CancellationToken ct)
    {
        var saved = await _requests.GetByIdWithDetailsAsync(request.Id, ct);
        if (saved is null)
            return;

        var requesterName = saved.Requester?.FullName ?? "An employee";
        var link = $"/requests/{saved.Id}";

        if (saved.Status == RequestStatus.FlaggedForReview)
        {
            var securityAdmins = await _userDirectory.GetUserIdsInRoleAsync(Roles.SecurityAdmin, ct);
            foreach (var adminId in securityAdmins.Where(id => id != saved.RequesterId))
            {
                await _notifications.AddAsync(new Notification
                {
                    RecipientId = adminId,
                    Type = NotificationType.RequestSubmitted,
                    Message = $"{requesterName} submitted a request for {app.Name} that is held for separation-of-duties review.",
                    Link = link,
                    AccessRequestId = saved.Id
                }, ct);
            }

            return;
        }

        var managerId = saved.Requester?.ManagerId;
        if (managerId is > 0 && managerId != saved.RequesterId)
        {
            await _notifications.AddAsync(new Notification
            {
                RecipientId = managerId.Value,
                Type = NotificationType.RequestSubmitted,
                Message = $"{requesterName} is waiting for your approval on a request for {app.Name} ({saved.RequestedLevel} access).",
                Link = link,
                AccessRequestId = saved.Id
            }, ct);
        }
    }
}
