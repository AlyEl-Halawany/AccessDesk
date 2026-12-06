using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.Common.Outbox.Handlers;

/// <summary>
/// Records the governance counters and structured log lines that used to be written by the
/// in-process domain event handlers. Running them from the outbox means a crash before the
/// counters are recorded no longer loses the event.
/// </summary>
public sealed class GovernanceMetricsOutboxHandler : IOutboxHandler
{
    private static readonly string[] HandledEvents =
    [
        nameof(RequestSubmittedEvent),
        nameof(RequestApprovedEvent),
        nameof(RequestRejectedEvent),
        nameof(AccessExpiredEvent),
        nameof(SodConflictDetectedEvent),
        nameof(LeaverProcessedEvent)
    ];

    private readonly IOutboxSerializer _serializer;
    private readonly IAccessDeskMetrics _metrics;
    private readonly IDeliveryReceiptStore _receipts;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<GovernanceMetricsOutboxHandler> _logger;

    public GovernanceMetricsOutboxHandler(
        IOutboxSerializer serializer,
        IAccessDeskMetrics metrics,
        IDeliveryReceiptStore receipts,
        IUnitOfWork unitOfWork,
        ILogger<GovernanceMetricsOutboxHandler> logger)
    {
        _serializer = serializer;
        _metrics = metrics;
        _receipts = receipts;
        _unitOfWork = unitOfWork;
        _logger = logger;
    }

    public string Name => "governance-metrics";

    public IReadOnlyCollection<string> EventTypes => HandledEvents;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct = default)
    {
        // Counters are not transactional, so a redelivery would count the same event twice.
        if (await _receipts.HasReceiptAsync(message.Id, Name, ct))
            return;

        switch (message.EventType)
        {
            case nameof(RequestSubmittedEvent):
            {
                var e = _serializer.Deserialize<RequestSubmittedEvent>(message.Payload);
                _metrics.RecordRequestSubmitted(e.RequestedLevel.ToString(), e.HasSodConflict);
                _logger.LogInformation(
                    "DomainEvent RequestSubmitted: RequestId={RequestId}, RequesterId={RequesterId}, ApplicationId={ApplicationId}, Level={Level}, HasSoD={HasSoD}",
                    e.RequestId, e.RequesterId, e.ApplicationId, e.RequestedLevel, e.HasSodConflict);
                break;
            }
            case nameof(RequestApprovedEvent):
            {
                var e = _serializer.Deserialize<RequestApprovedEvent>(message.Payload);
                _metrics.RecordRequestApproved(e.IsFinalOwnerApproval);
                _logger.LogInformation(
                    "DomainEvent RequestApproved: RequestId={RequestId}, ApproverId={ApproverId}, IsFinalOwnerApproval={IsFinalOwnerApproval}, NewStatus={NewStatus}",
                    e.RequestId, e.ApproverId, e.IsFinalOwnerApproval, e.NewStatus);
                break;
            }
            case nameof(RequestRejectedEvent):
            {
                var e = _serializer.Deserialize<RequestRejectedEvent>(message.Payload);
                _metrics.RecordRequestRejected(e.IsManagerStage);
                _logger.LogInformation(
                    "DomainEvent RequestRejected: RequestId={RequestId}, ApproverId={ApproverId}, IsManagerStage={IsManagerStage}",
                    e.RequestId, e.ApproverId, e.IsManagerStage);
                break;
            }
            case nameof(AccessExpiredEvent):
            {
                var e = _serializer.Deserialize<AccessExpiredEvent>(message.Payload);
                _metrics.RecordAccessExpired();
                _logger.LogInformation(
                    "DomainEvent AccessExpired: RequestId={RequestId}, RequesterId={RequesterId}, ApplicationId={ApplicationId}",
                    e.RequestId, e.RequesterId, e.ApplicationId);
                break;
            }
            case nameof(SodConflictDetectedEvent):
            {
                var e = _serializer.Deserialize<SodConflictDetectedEvent>(message.Payload);
                _metrics.RecordSodConflict(e.IsBlocking);
                _logger.LogWarning(
                    "DomainEvent SodConflictDetected: RequestId={RequestId}, RequesterId={RequesterId}, IsBlocking={IsBlocking}, Description={Description}",
                    e.RequestId, e.RequesterId, e.IsBlocking, e.Description);
                break;
            }
            case nameof(LeaverProcessedEvent):
            {
                var e = _serializer.Deserialize<LeaverProcessedEvent>(message.Payload);
                _logger.LogWarning(
                    "DomainEvent LeaverProcessed: UserId={UserId}, ProcessedBy={ProcessedBy}, RevokedAccess={RevokedAccess}, RevokedTokens={RevokedTokens}",
                    e.UserId, e.ProcessedByUserId, e.RevokedAccessCount, e.RevokedTokenCount);
                break;
            }
            default:
                throw new NotSupportedException(
                    $"The governance metrics handler received unsupported event type '{message.EventType}'.");
        }

        _receipts.Record(message.Id, Name);
        await _unitOfWork.SaveChangesAsync(ct);
    }
}
