using AccessDesk.Domain.Common;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Exceptions;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// An employee's request to gain access to a specific application at a specific level.
///
/// The approval workflow is:
///   1. Employee submits → status = PendingManager (or FlaggedForReview on non-blocking SoD)
///   2. Manager approves → status = PendingOwner
///   3. App owner approves → status = Approved, access is granted
///   4. Either rejects → status = Rejected
///   5. Employee cancels → status = Cancelled
///   6. Background service detects expiry → status = Expired
/// </summary>
public class AccessRequest : BaseEntity
{
    /// <summary>SQL Server-generated optimistic concurrency token.</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public int RequesterId { get; set; }
    public ApplicationUser Requester { get; set; } = null!;

    public int ApplicationId { get; set; }
    public Application Application { get; set; } = null!;

    public AccessLevel RequestedLevel { get; set; }

    /// <summary>Why the employee needs this access. Required and must be meaningful.</summary>
    public string Justification { get; set; } = string.Empty;

    /// <summary>How many days the access should remain active after being approved.</summary>
    public int DurationDays { get; set; }

    public RequestStatus Status { get; set; } = RequestStatus.PendingManager;

    /// <summary>Set when the owner approves. Access expires after DurationDays from this date.</summary>
    public DateTime? AccessGrantedAt { get; set; }

    /// <summary>Computed expiry date. Only meaningful when status is Approved.</summary>
    public DateTime? ExpiresAt => AccessGrantedAt?.AddDays(DurationDays);

    // Approval tracking
    public int? ManagerApproverId { get; set; }
    public ApplicationUser? ManagerApprover { get; set; }
    public DateTime? ManagerDecisionAt { get; set; }

    public int? OwnerApproverId { get; set; }
    public ApplicationUser? OwnerApprover { get; set; }
    public DateTime? OwnerDecisionAt { get; set; }

    /// <summary>The reason given when rejecting a request. Required on rejection.</summary>
    public string? RejectionReason { get; set; }

    public bool HasSodConflict { get; set; } = false;

    /// <summary>
    /// Identifies the expiry worker holding this grant for expiration; null when unclaimed.
    /// <para>
    /// Expiry runs in every instance, so the worker claims a grant with a conditional update
    /// before it does any work. The claim is what stops two instances expiring the same grant
    /// twice, and it is a lease so a worker that dies mid-item does not strand the grant.
    /// </para>
    /// </summary>
    public string? ExpiryClaimedBy { get; private set; }

    /// <summary>When the expiry claim lapses and another worker may take the grant.</summary>
    public DateTime? ExpiryClaimedUntil { get; private set; }

    // Navigation
    public ICollection<AuditLog> AuditLogs { get; set; } = new List<AuditLog>();

    // --- Domain factory and transition methods ---

    public static AccessRequest Create(
        int requesterId,
        int applicationId,
        AccessLevel requestedLevel,
        string justification,
        int durationDays)
    {
        if (requesterId <= 0)
            throw new DomainException("RequesterId must be positive.");
        if (applicationId <= 0)
            throw new DomainException("ApplicationId must be positive.");
        if (string.IsNullOrWhiteSpace(justification) || justification.Trim().Length < 20)
            throw new DomainException("Justification must be at least 20 characters.");
        if (durationDays is < 1 or > 365)
            throw new DomainException("DurationDays must be between 1 and 365.");

        return new AccessRequest
        {
            RequesterId = requesterId,
            ApplicationId = applicationId,
            RequestedLevel = requestedLevel,
            Justification = justification.Trim(),
            DurationDays = durationDays,
            Status = RequestStatus.PendingManager
        };
    }

    public void RecordSubmissionEvent()
    {
        AddDomainEvent(new RequestSubmittedEvent(
            Id,
            RequesterId,
            ApplicationId,
            RequestedLevel,
            HasSodConflict,
            DateTime.UtcNow));
    }

    /// <summary>
    /// Manager approves the request. Moves it to PendingOwner state.
    /// Rejects self-approval and invalid states.
    /// </summary>
    public void ApproveByManager(int managerId)
    {
        if (managerId == RequesterId)
            throw new DomainAuthorizationException("Self-approval is prohibited.");

        if (Status != RequestStatus.PendingManager)
            throw new InvalidStateTransitionException($"Cannot approve a request with status '{Status}'.");

        ManagerApproverId = managerId;
        ManagerDecisionAt = DateTime.UtcNow;
        Status = RequestStatus.PendingOwner;
        Touch();

        AddDomainEvent(new RequestApprovedEvent(
            Id, RequesterId, ApplicationId, managerId, IsFinalOwnerApproval: false, Status, DateTime.UtcNow));
    }

    /// <summary>
    /// App owner approves the request. Moves it to Approved and sets the access start time.
    /// </summary>
    public void ApproveByOwner(int ownerId)
    {
        if (ownerId == RequesterId)
            throw new DomainAuthorizationException("Self-approval is prohibited.");

        if (Status != RequestStatus.PendingOwner)
            throw new InvalidStateTransitionException($"Cannot approve a request with status '{Status}'.");

        OwnerApproverId = ownerId;
        OwnerDecisionAt = DateTime.UtcNow;
        AccessGrantedAt = DateTime.UtcNow;
        Status = RequestStatus.Approved;
        Touch();

        AddDomainEvent(new RequestApprovedEvent(
            Id, RequesterId, ApplicationId, ownerId, IsFinalOwnerApproval: true, Status, DateTime.UtcNow));
    }

    /// <summary>Reject at any active approval step. A reason is mandatory.</summary>
    public void Reject(int approverId, string reason, bool isManager)
    {
        if (approverId == RequesterId)
            throw new DomainAuthorizationException("Requesters cannot reject their own requests; cancel instead.");

        if (Status != RequestStatus.PendingManager && Status != RequestStatus.PendingOwner)
            throw new InvalidStateTransitionException($"Cannot reject a request with status '{Status}'.");

        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A rejection reason is required.", nameof(reason));

        RejectionReason = reason.Trim();
        Status = RequestStatus.Rejected;

        if (isManager)
        {
            ManagerApproverId = approverId;
            ManagerDecisionAt = DateTime.UtcNow;
        }
        else
        {
            OwnerApproverId = approverId;
            OwnerDecisionAt = DateTime.UtcNow;
        }

        Touch();

        AddDomainEvent(new RequestRejectedEvent(
            Id, RequesterId, approverId, RejectionReason, isManager, DateTime.UtcNow));
    }

    /// <summary>
    /// Employee cancels their own request. Approved access can be cancelled too: the
    /// employee gives the access back, and the request leaves the approved set so the
    /// expiry worker and the "my access" view both stop counting it.
    /// </summary>
    public void Cancel()
    {
        if (Status == RequestStatus.Rejected || Status == RequestStatus.Cancelled
            || Status == RequestStatus.Expired)
            throw new InvalidStateTransitionException($"Cannot cancel a request with status '{Status}'.");

        Status = RequestStatus.Cancelled;
        Touch();
    }

    /// <summary>Background service or revocation path transitions approved access to Expired.</summary>
    public void Expire()
    {
        if (Status != RequestStatus.Approved)
            throw new InvalidStateTransitionException("Only approved requests can expire.");

        Status = RequestStatus.Expired;
        ExpiryClaimedBy = null;
        ExpiryClaimedUntil = null;
        Touch();

        AddDomainEvent(new AccessExpiredEvent(Id, RequesterId, ApplicationId, DateTime.UtcNow));
    }

    /// <summary>
    /// Take this grant for one expiry worker. Returns false when the grant has already left the
    /// approved state, or when another worker holds a live claim on it. The caller must save the
    /// change; the row version makes the save fail for a worker that lost the race.
    /// </summary>
    public bool TryClaimForExpiry(string workerId, DateTime now, DateTime claimedUntil)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        if (Status != RequestStatus.Approved)
            return false;

        if (ExpiryClaimedUntil is { } heldUntil && heldUntil > now)
            return false;

        ExpiryClaimedBy = workerId;
        ExpiryClaimedUntil = claimedUntil;
        return true;
    }

    /// <summary>Give a claim back so the next cycle retries the grant instead of waiting for the lease.</summary>
    public void ReleaseExpiryClaim(string workerId)
    {
        if (ExpiryClaimedBy != workerId)
            return;

        ExpiryClaimedBy = null;
        ExpiryClaimedUntil = null;
    }

    /// <summary>Flag the request because a separation-of-duties conflict was detected.</summary>
    public void FlagForSodReview(string? description = null)
    {
        if (Status != RequestStatus.PendingManager && Status != RequestStatus.PendingOwner)
            throw new InvalidStateTransitionException($"Cannot flag a request with status '{Status}' for SoD review.");

        HasSodConflict = true;
        Status = RequestStatus.FlaggedForReview;
        Touch();

        AddDomainEvent(new SodConflictDetectedEvent(
            Id,
            RequesterId,
            ApplicationId,
            RequestedLevel,
            IsBlocking: false,
            description ?? "Separation of Duties conflict detected.",
            DateTime.UtcNow));
    }

    /// <summary>SecurityAdmin clears or rejects a request flagged for SoD review.</summary>
    public void ResolveSodConflict(bool allow, string? note, int? resolverId = null)
    {
        if (resolverId.HasValue && resolverId.Value == RequesterId)
            throw new DomainAuthorizationException("Security administrators cannot clear SoD conflicts on their own requests.");

        if (Status != RequestStatus.FlaggedForReview)
            throw new InvalidStateTransitionException("Only requests flagged for SoD review can be resolved.");

        if (allow)
        {
            Status = RequestStatus.PendingManager;
        }
        else
        {
            Status = RequestStatus.Rejected;
            RejectionReason = string.IsNullOrWhiteSpace(note)
                ? "Rejected by SecurityAdmin due to Separation of Duties conflict."
                : note.Trim();
        }

        Touch();
    }
}
