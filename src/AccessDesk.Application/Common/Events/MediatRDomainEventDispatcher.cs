using MediatR;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Events;

namespace AccessDesk.Application.Common.Events;

public sealed class MediatRDomainEventDispatcher : IDomainEventDispatcher
{
    private readonly IPublisher _publisher;

    public MediatRDomainEventDispatcher(IPublisher publisher) => _publisher = publisher;

    public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        return domainEvent switch
        {
            RequestSubmittedEvent e => _publisher.Publish(new DomainEventNotification<RequestSubmittedEvent>(e), cancellationToken),
            RequestApprovedEvent e => _publisher.Publish(new DomainEventNotification<RequestApprovedEvent>(e), cancellationToken),
            RequestRejectedEvent e => _publisher.Publish(new DomainEventNotification<RequestRejectedEvent>(e), cancellationToken),
            AccessExpiredEvent e => _publisher.Publish(new DomainEventNotification<AccessExpiredEvent>(e), cancellationToken),
            SodConflictDetectedEvent e => _publisher.Publish(new DomainEventNotification<SodConflictDetectedEvent>(e), cancellationToken),
            LeaverProcessedEvent e => _publisher.Publish(new DomainEventNotification<LeaverProcessedEvent>(e), cancellationToken),
            _ => throw new NotSupportedException($"No MediatR notification mapping exists for {domainEvent.GetType().Name}.")
        };
    }
}
