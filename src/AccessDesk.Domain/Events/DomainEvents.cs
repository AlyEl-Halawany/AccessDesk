using MediatR;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Domain.Events;

public interface IDomainEvent : INotification
{
    DateTime OccurredAt { get; }
}

public interface IHasDomainEvents
{
    IReadOnlyCollection<IDomainEvent> DomainEvents { get; }
    void ClearDomainEvents();
}

public sealed record RequestSubmittedEvent(
    int RequestId,
    int RequesterId,
    int ApplicationId,
    AccessLevel RequestedLevel,
    bool HasSodConflict,
    DateTime OccurredAt) : IDomainEvent;

public sealed record RequestApprovedEvent(
    int RequestId,
    int RequesterId,
    int ApproverId,
    bool IsFinalOwnerApproval,
    RequestStatus NewStatus,
    DateTime OccurredAt) : IDomainEvent;

public sealed record RequestRejectedEvent(
    int RequestId,
    int RequesterId,
    int ApproverId,
    string Reason,
    bool IsManagerStage,
    DateTime OccurredAt) : IDomainEvent;

public sealed record AccessExpiredEvent(
    int RequestId,
    int RequesterId,
    int ApplicationId,
    DateTime OccurredAt) : IDomainEvent;

public sealed record SodConflictDetectedEvent(
    int RequestId,
    int RequesterId,
    int ApplicationId,
    AccessLevel RequestedLevel,
    bool IsBlocking,
    string Description,
    DateTime OccurredAt) : IDomainEvent;

public sealed record LeaverProcessedEvent(
    int UserId,
    int ProcessedByUserId,
    int RevokedAccessCount,
    int RevokedTokenCount,
    DateTime OccurredAt) : IDomainEvent;
