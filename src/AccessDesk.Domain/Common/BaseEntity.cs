using AccessDesk.Domain.Events;

namespace AccessDesk.Domain.Common;

/// <summary>
/// Base class for domain entities with primary key, timestamps, and domain events.
/// </summary>
public abstract class BaseEntity : IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    public int Id { get; protected set; }
    public DateTime CreatedAt { get; protected set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; protected set; }

    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    protected void AddDomainEvent(IDomainEvent domainEvent) => _domainEvents.Add(domainEvent);

    public void ClearDomainEvents() => _domainEvents.Clear();

    /// <summary>Call this whenever you change something on the entity so the timestamp stays accurate.</summary>
    protected void Touch() => UpdatedAt = DateTime.UtcNow;
}
