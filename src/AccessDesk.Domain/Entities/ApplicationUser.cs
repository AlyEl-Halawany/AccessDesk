using Microsoft.AspNetCore.Identity;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Exceptions;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// Extends ASP.NET Core Identity's IdentityUser with organization hierarchy,
/// lifecycle state, and token revocation version.
/// </summary>
public class ApplicationUser : IdentityUser<int>, IHasDomainEvents
{
    private readonly List<IDomainEvent> _domainEvents = [];

    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;

    /// <summary>The employee's direct manager. Null for top-level managers.</summary>
    public int? ManagerId { get; set; }
    public ApplicationUser? Manager { get; set; }

    /// <summary>When the user was deactivated (leaver event). Null = active.</summary>
    public DateTime? DeactivatedAt { get; set; }
    public bool IsActive => DeactivatedAt is null;

    /// <summary>
    /// Monotonically incremented whenever existing stateless access JWTs must be
    /// invalidated immediately (leaver event, privilege change, token reuse incident).
    /// </summary>
    public int TokenVersion { get; set; } = 1;

    /// <summary>
    /// The external identity provider this account is linked to, e.g. "EntraId". Null for an
    /// account that only signs in locally.
    /// </summary>
    public string? ExternalProvider { get; set; }

    /// <summary>The provider's stable subject identifier ("sub") for this account.</summary>
    public string? ExternalSubject { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The trust boundary this person belongs to. An employee is internal; a contractor with a
    /// partner account is not. A grant that crosses from this boundary to the application's is
    /// scored as riskier, because it moves access between trust levels.
    /// </summary>
    public TrustBoundary TrustBoundary { get; set; } = TrustBoundary.Internal;

    // Navigation
    public ICollection<ApplicationUser> DirectReports { get; set; } = new List<ApplicationUser>();
    public ICollection<AccessRequest> SubmittedRequests { get; set; } = new List<AccessRequest>();
    public ICollection<Notification> Notifications { get; set; } = new List<Notification>();

    public string FullName => $"{FirstName} {LastName}";

    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    public void ClearDomainEvents() => _domainEvents.Clear();

    public void IncrementTokenVersion() => TokenVersion++;

    public void AssignManager(int? newManagerId)
    {
        if (newManagerId == Id && Id > 0)
            throw new DomainException("A user cannot be assigned as their own manager.");

        ManagerId = newManagerId;
    }

    public void Deactivate(int processedByUserId, int revokedAccessCount, int revokedTokenCount)
    {
        if (!IsActive)
            throw new InvalidStateTransitionException("User is already deactivated.");

        DeactivatedAt = DateTime.UtcNow;
        IncrementTokenVersion();
        _domainEvents.Add(new LeaverProcessedEvent(
            Id,
            processedByUserId,
            revokedAccessCount,
            revokedTokenCount,
            DateTime.UtcNow));
    }
}
