using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Application.Authorization;

/// <summary>
/// The requirement vocabulary the product's rules are written in.
///
/// Each requirement answers one narrow question about a principal and a resource. None of them
/// reads a clock, a database or the ambient request, so each can be asserted directly, and a
/// requirement handed a resource it does not understand denies instead of guessing.
/// </summary>
public sealed class AnyRoleRequirement : IRoleBearingRequirement
{
    private readonly string[] _roles;
    private readonly string _denialReason;

    public AnyRoleRequirement(string denialReason, params string[] roles)
    {
        if (roles.Length == 0)
            throw new ArgumentException("A role requirement needs at least one role.", nameof(roles));

        _roles = roles;
        _denialReason = denialReason;
    }

    public string Name => $"AnyRole({string.Join('|', _roles)})";

    public string Description => $"The principal holds one of the roles {string.Join(", ", _roles)}.";

    public IReadOnlyCollection<string> Roles => _roles;

    public RequirementOutcome Evaluate(AccessEvaluationContext context) =>
        context.Principal.HasAnyRole(_roles)
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.NotPermitted);
}

/// <summary>The principal is the employee who submitted the request.</summary>
public sealed class RequesterRequirement : IAccessRequirement
{
    private readonly string _denialReason;
    private readonly AccessDenialKind _denialKind;

    public RequesterRequirement(string denialReason, AccessDenialKind denialKind = AccessDenialKind.NotPermitted)
    {
        _denialReason = denialReason;
        _denialKind = denialKind;
    }

    public string Name => "Requester";

    public string Description => "The principal is the employee whose access request this is.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not AccessRequestResource request)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return request.RequesterId == context.Principal.UserId
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, _denialKind);
    }
}

/// <summary>
/// The principal is not the employee whose access is at stake. This is the self-approval and
/// self-review guard, expressed as a policy requirement instead of living beside the policy.
/// </summary>
public sealed class NotRequesterRequirement : IAccessRequirement
{
    private readonly string _denialReason;
    private readonly AccessDenialKind _denialKind;

    public NotRequesterRequirement(string denialReason, AccessDenialKind denialKind = AccessDenialKind.RuleViolation)
    {
        _denialReason = denialReason;
        _denialKind = denialKind;
    }

    public string Name => "NotRequester";

    public string Description => "The principal is not the employee whose access is at stake.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not AccessRequestResource request)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return request.RequesterId != context.Principal.UserId
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, _denialKind);
    }
}

/// <summary>The principal is the direct manager of the employee who submitted the request.</summary>
public sealed class DirectManagerOfRequesterRequirement : IAccessRequirement
{
    private readonly string _denialReason;

    public DirectManagerOfRequesterRequirement(string denialReason = "You are not the manager of this employee.")
    {
        _denialReason = denialReason;
    }

    public string Name => "DirectManagerOfRequester";

    public string Description => "The principal is the direct manager of the employee who submitted the request.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not AccessRequestResource request)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return request.RequesterManagerId is { } managerId && managerId == context.Principal.UserId
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.NotPermitted);
    }
}

/// <summary>The principal owns the application the request is for.</summary>
public sealed class ApplicationOwnerRequirement : IAccessRequirement
{
    private readonly string _denialReason;

    public ApplicationOwnerRequirement(string denialReason = "You are not the owner of this application.")
    {
        _denialReason = denialReason;
    }

    public string Name => "ApplicationOwner";

    public string Description => "The principal owns the application the request is for.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not AccessRequestResource request)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return request.ApplicationOwnerId > 0 && request.ApplicationOwnerId == context.Principal.UserId
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.NotPermitted);
    }
}

/// <summary>
/// The request is waiting on the stage this path acts on. A request that has already moved on,
/// been rejected, been withdrawn or been flagged for review is not awaiting a decision.
/// </summary>
public sealed class RequestStageRequirement : IAccessRequirement
{
    private readonly RequestStatus[] _stages;
    private readonly string _activity;

    public RequestStageRequirement(string activity, params RequestStatus[] stages)
    {
        if (stages.Length == 0)
            throw new ArgumentException("A stage requirement needs at least one stage.", nameof(stages));

        _stages = stages;
        _activity = activity;
    }

    public string Name => $"RequestStage({string.Join('|', _stages)})";

    public string Description => $"The request is waiting on {string.Join(" or ", _stages)}.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not AccessRequestResource request)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return _stages.Contains(request.Status)
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(
                $"This request is not awaiting {_activity} (current status: {request.Status}).",
                AccessDenialKind.RuleViolation);
    }
}

/// <summary>The request is flagged for a separation-of-duties review, so there is something to clear.</summary>
public sealed class FlaggedForSodReviewRequirement : IAccessRequirement
{
    private readonly string _denialReason;

    public FlaggedForSodReviewRequirement(string denialReason = "Only requests flagged for separation-of-duties review can be resolved.")
    {
        _denialReason = denialReason;
    }

    public string Name => "FlaggedForSodReview";

    public string Description => "The request is flagged for a separation-of-duties review.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not AccessRequestResource request)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return request.Status == RequestStatus.FlaggedForReview
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.RuleViolation);
    }
}

/// <summary>The principal is the manager this review item was assigned to.</summary>
public sealed class AssignedReviewerRequirement : IAccessRequirement
{
    private readonly string _denialReason;

    public AssignedReviewerRequirement(string denialReason = "You are not the assigned reviewer for this item.")
    {
        _denialReason = denialReason;
    }

    public string Name => "AssignedReviewer";

    public string Description => "The principal is the manager this review item was assigned to.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not ReviewItemResource item)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return item.ReviewerId == context.Principal.UserId
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.NotPermitted);
    }
}

/// <summary>The principal is not the employee whose access the review item covers.</summary>
public sealed class ReviewItemNotRequesterRequirement : IAccessRequirement
{
    private readonly string _denialReason;

    public ReviewItemNotRequesterRequirement(string denialReason = "You cannot decide a review item for your own access.")
    {
        _denialReason = denialReason;
    }

    public string Name => "ReviewItemNotRequester";

    public string Description => "The principal is not the employee whose access the review item covers.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not ReviewItemResource item)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return item.RequesterId != context.Principal.UserId
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.RuleViolation);
    }
}

/// <summary>The review item has not been decided yet.</summary>
public sealed class ReviewItemUndecidedRequirement : IAccessRequirement
{
    private readonly string _denialReason;

    public ReviewItemUndecidedRequirement(string denialReason = "This review item has already been decided.")
    {
        _denialReason = denialReason;
    }

    public string Name => "ReviewItemUndecided";

    public string Description => "The review item has not been decided yet.";

    public RequirementOutcome Evaluate(AccessEvaluationContext context)
    {
        if (context.Resource is not ReviewItemResource item)
            return RequirementOutcome.Denied(AccessRequirementText.ResourceMismatch, AccessDenialKind.NotPermitted);

        return !item.IsDecided
            ? RequirementOutcome.Satisfied
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.RuleViolation);
    }
}

/// <summary>
/// A security administrator may act in place of the ordinary rule. This is never a silent
/// bypass: meeting it marks the decision as an override, which handlers must write to the audit
/// entry, and the path that carries it is listed separately from the ordinary paths so a
/// reviewer can see exactly what the administrator is allowed to reach.
/// </summary>
public sealed class SecurityAdminOverrideRequirement : IRoleBearingRequirement
{
    private static readonly string[] SecurityAdminRoles = [AccessDesk.Domain.Constants.Roles.SecurityAdmin];

    private readonly string _overrideName;
    private readonly string _overrideDescription;
    private readonly string _denialReason;

    public SecurityAdminOverrideRequirement(string overrideName, string overrideDescription,
        string denialReason = "Only a security administrator can override this decision.")
    {
        _overrideName = overrideName;
        _overrideDescription = overrideDescription;
        _denialReason = denialReason;
    }

    public string Name => $"SecurityAdminOverride({_overrideName})";

    public string Description => _overrideDescription;

    public IReadOnlyCollection<string> Roles => SecurityAdminRoles;

    public RequirementOutcome Evaluate(AccessEvaluationContext context) =>
        context.Principal.HasRole(AccessDesk.Domain.Constants.Roles.SecurityAdmin)
            ? RequirementOutcome.SatisfiedByOverride(new AccessOverride(_overrideName, _overrideDescription))
            : RequirementOutcome.Denied(_denialReason, AccessDenialKind.NotPermitted);
}

internal static class AccessRequirementText
{
    /// <summary>
    /// Shown when a requirement is asked about a resource it does not understand. Denying is the
    /// only safe answer: a new resource type must not inherit an old rule by accident.
    /// </summary>
    public const string ResourceMismatch = "This action is not defined for this kind of resource.";
}
