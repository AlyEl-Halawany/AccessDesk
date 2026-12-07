using AccessDesk.Domain.Common;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Exceptions;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// Why a campaign stopped accepting decisions. Recorded so that a reopened campaign keeps the
/// history of the earlier closure instead of looking as though it never closed.
/// </summary>
public static class ReviewClosureReasons
{
    /// <summary>Every item had a decision, so the campaign finished on its own.</summary>
    public const string AllItemsDecided = "AllItemsDecided";

    /// <summary>A security administrator closed it early.</summary>
    public const string ClosedByAdministrator = "ClosedByAdministrator";

    /// <summary>The due date passed and the campaign was closed with items outstanding.</summary>
    public const string DueDateReached = "DueDateReached";
}

/// <summary>
/// A periodic review campaign where managers confirm whether their team members
/// still need their current access. If a manager does not respond by the deadline,
/// the access is flagged as overdue.
///
/// A campaign is scoped when it is created, so it selects a population rather than "everything
/// that happened to be approved that day". It can be closed while items are still outstanding,
/// and closed again on non-response, and it can be reopened: reopening clears the closure and
/// keeps every decision already made, which is what makes a second round a continuation rather
/// than a new campaign.
/// </summary>
public class AccessReview : BaseEntity
{
    public string Name { get; set; } = string.Empty;

    /// <summary>The SecurityAdmin who started this review campaign.</summary>
    public int InitiatedById { get; set; }
    public ApplicationUser InitiatedBy { get; set; } = null!;

    public DateTime StartDate { get; set; }
    public DateTime DueDate { get; set; }
    public DateTime? CompletedAt { get; set; }

    /// <summary>What the campaign selects. Defaults to every approved grant.</summary>
    public ReviewScope Scope { get; set; } = ReviewScope.AllActiveGrants;

    /// <summary>Set when <see cref="Scope"/> is <see cref="ReviewScope.Application"/>.</summary>
    public int? ScopeApplicationId { get; set; }

    /// <summary>Set when <see cref="Scope"/> is <see cref="ReviewScope.Manager"/>.</summary>
    public int? ScopeManagerId { get; set; }

    /// <summary>
    /// When the campaign closes with items outstanding, an undecided item means the reviewer did
    /// not respond. With this set, non-response revokes the access: silence is not consent.
    /// </summary>
    public bool RevokeOnNonResponse { get; set; } = true;

    /// <summary>Why the campaign stopped, from <see cref="ReviewClosureReasons"/>.</summary>
    public string? ClosureReason { get; set; }

    /// <summary>How many times the campaign has been reopened after a closure.</summary>
    public int ReopenCount { get; set; }

    public DateTime? LastReopenedAt { get; set; }

    public bool IsCompleted => CompletedAt is not null;
    public bool IsOverdue => !IsCompleted && DateTime.UtcNow > DueDate;

    /// <summary>A campaign accepts decisions only while it is open.</summary>
    public bool AcceptsDecisions => !IsCompleted;

    public ICollection<AccessReviewItem> Items { get; set; } = new List<AccessReviewItem>();

    /// <summary>Stops the campaign. Idempotent on an already-closed campaign so a retried close is harmless.</summary>
    public void Close(string reason, DateTime at)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new DomainException("A campaign closure needs a reason.");

        if (IsCompleted)
            return;

        CompletedAt = at;
        ClosureReason = reason;
        Touch();
    }

    /// <summary>
    /// Puts the campaign back into service without touching a single decision. The items that
    /// were decided stay decided; the ones that were outstanding stay outstanding and become
    /// decidable again, which is the whole point of reopening rather than launching a new round.
    /// </summary>
    public void Reopen(DateTime at)
    {
        if (!IsCompleted)
            throw new InvalidStateTransitionException("Only a closed campaign can be reopened.");

        CompletedAt = null;
        ClosureReason = null;
        ReopenCount++;
        LastReopenedAt = at;
        Touch();
    }
}

/// <summary>
/// One line item in an access review: a manager decides whether an employee
/// should keep a specific approved access request.
/// </summary>
public class AccessReviewItem : BaseEntity
{
    public int AccessReviewId { get; set; }
    public AccessReview AccessReview { get; set; } = null!;

    /// <summary>The approved access request under review.</summary>
    public int AccessRequestId { get; set; }
    public AccessRequest AccessRequest { get; set; } = null!;

    /// <summary>The manager who must respond to this item.</summary>
    public int ReviewerId { get; set; }
    public ApplicationUser Reviewer { get; set; } = null!;

    public ReviewDecision? Decision { get; set; }
    public string? ReviewNote { get; set; }
    public DateTime? DecidedAt { get; set; }

    public bool IsOverdue(DateTime dueDate) => Decision is null && DateTime.UtcNow > dueDate;

    public void Confirm(string? note = null, int? actingUserId = null)
    {
        EnsureReviewerIsNotRequester(actingUserId);
        Decision = ReviewDecision.Confirmed;
        ReviewNote = note;
        DecidedAt = DateTime.UtcNow;
        Touch();
    }

    public void Revoke(string? note = null, int? actingUserId = null)
    {
        EnsureReviewerIsNotRequester(actingUserId);
        Decision = ReviewDecision.Revoked;
        ReviewNote = note;
        DecidedAt = DateTime.UtcNow;
        Touch();
    }

    /// <summary>
    /// Same rule the approval flow enforces: nobody signs off on their own access.
    /// A SecurityAdmin can decide any review item, so without this guard an admin
    /// could confirm their own entitlement during a campaign.
    /// </summary>
    private void EnsureReviewerIsNotRequester(int? actingUserId)
    {
        if (actingUserId.HasValue && AccessRequest is not null
            && AccessRequest.RequesterId == actingUserId.Value)
        {
            throw new DomainAuthorizationException("Reviewers cannot decide a review item for their own access.");
        }
    }
}

public enum ReviewDecision
{
    Confirmed, // Manager says: yes, this person still needs this access
    Revoked    // Manager says: revoke this access
}
