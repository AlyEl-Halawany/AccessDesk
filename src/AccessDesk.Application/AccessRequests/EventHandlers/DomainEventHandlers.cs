using MediatR;
using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Events;

namespace AccessDesk.Application.AccessRequests.EventHandlers;

public class DomainEventHandlers :
    INotificationHandler<RequestSubmittedEvent>,
    INotificationHandler<RequestApprovedEvent>,
    INotificationHandler<RequestRejectedEvent>,
    INotificationHandler<AccessExpiredEvent>,
    INotificationHandler<SodConflictDetectedEvent>,
    INotificationHandler<LeaverProcessedEvent>
{
    private readonly IAccessDeskMetrics _metrics;
    private readonly ILogger<DomainEventHandlers> _logger;

    public DomainEventHandlers(IAccessDeskMetrics metrics, ILogger<DomainEventHandlers> logger)
    {
        _metrics = metrics;
        _logger = logger;
    }

    public Task Handle(RequestSubmittedEvent e, CancellationToken ct)
    {
        _metrics.RecordRequestSubmitted(e.RequestedLevel.ToString(), e.HasSodConflict);
        _logger.LogInformation("DomainEvent RequestSubmitted: RequestId={RequestId}, RequesterId={RequesterId}, ApplicationId={ApplicationId}, Level={Level}, HasSoD={HasSoD}",
            e.RequestId, e.RequesterId, e.ApplicationId, e.RequestedLevel, e.HasSodConflict);
        return Task.CompletedTask;
    }

    public Task Handle(RequestApprovedEvent e, CancellationToken ct)
    {
        _metrics.RecordRequestApproved(e.IsFinalOwnerApproval);
        _logger.LogInformation("DomainEvent RequestApproved: RequestId={RequestId}, ApproverId={ApproverId}, IsFinalOwnerApproval={IsFinalOwnerApproval}, NewStatus={NewStatus}",
            e.RequestId, e.ApproverId, e.IsFinalOwnerApproval, e.NewStatus);
        return Task.CompletedTask;
    }

    public Task Handle(RequestRejectedEvent e, CancellationToken ct)
    {
        _metrics.RecordRequestRejected(e.IsManagerStage);
        _logger.LogInformation("DomainEvent RequestRejected: RequestId={RequestId}, ApproverId={ApproverId}, IsManagerStage={IsManagerStage}",
            e.RequestId, e.ApproverId, e.IsManagerStage);
        return Task.CompletedTask;
    }

    public Task Handle(AccessExpiredEvent e, CancellationToken ct)
    {
        _metrics.RecordAccessExpired();
        _logger.LogInformation("DomainEvent AccessExpired: RequestId={RequestId}, RequesterId={RequesterId}, ApplicationId={ApplicationId}",
            e.RequestId, e.RequesterId, e.ApplicationId);
        return Task.CompletedTask;
    }

    public Task Handle(SodConflictDetectedEvent e, CancellationToken ct)
    {
        _metrics.RecordSodConflict(e.IsBlocking);
        _logger.LogWarning("DomainEvent SodConflictDetected: RequestId={RequestId}, RequesterId={RequesterId}, IsBlocking={IsBlocking}, Description={Description}",
            e.RequestId, e.RequesterId, e.IsBlocking, e.Description);
        return Task.CompletedTask;
    }

    public Task Handle(LeaverProcessedEvent e, CancellationToken ct)
    {
        _logger.LogWarning("DomainEvent LeaverProcessed: UserId={UserId}, ProcessedBy={ProcessedBy}, RevokedAccess={RevokedAccess}, RevokedTokens={RevokedTokens}",
            e.UserId, e.ProcessedByUserId, e.RevokedAccessCount, e.RevokedTokenCount);
        return Task.CompletedTask;
    }
}
