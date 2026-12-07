using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Application.Authorization;

/// <summary>
/// The product's authorization rules, written once.
///
/// Every <see cref="AccessAction"/> is answered here by a policy made of named paths, and each
/// path is a list of requirements that must all hold. Nothing outside this file decides who may
/// do what: controllers ask the layer, handlers ask the layer, and the API derives its route
/// gates from <see cref="AccessPolicy.EligibleRoles"/> so a coarse gate cannot drift away from
/// the rule behind it.
///
/// The rules the product means, as of this change:
///   - A manager approves only requests from their own direct reports, and only while the
///     request waits on the manager step.
///   - An application owner approves only requests for applications they own, and only while
///     the request waits on the owner step.
///   - Nobody approves, rejects or reviews their own access.
///   - A security administrator's override is a separate, named path that marks the decision as
///     an override so the audit entry can record it. It is deliberately narrow: it reaches the
///     review-item decision and the separation-of-duties resolution, and it does not reach
///     approval or rejection at all.
/// </summary>
public sealed class AccessPolicyCatalog : IAccessPolicyCatalog
{
    /// <summary>The approval step that belongs to the requester's manager.</summary>
    public const string ManagerStep = "ManagerStep";

    /// <summary>The approval step that belongs to the owner of the requested application.</summary>
    public const string OwnerStep = "OwnerStep";

    /// <summary>The ordinary path: the manager the review item was assigned to.</summary>
    public const string AssignedReviewer = "AssignedReviewer";

    /// <summary>The administrator path for a review item assigned to somebody else.</summary>
    public const string ReviewItemOverride = "SecurityAdminOverride";

    /// <summary>The administrator path for clearing or confirming a flagged request.</summary>
    public const string SodResolutionOverride = "SecurityAdminSodOverride";

    /// <summary>The single path of an administrator-only action.</summary>
    public const string SecurityAdminOnly = "SecurityAdmin";

    private readonly IReadOnlyDictionary<AccessAction, AccessPolicy> _policies;

    public AccessPolicyCatalog()
    {
        var policies = Build().ToArray();

        var duplicate = policies.GroupBy(p => p.Action).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"More than one policy is registered for {duplicate.Key}.");

        _policies = policies.ToDictionary(p => p.Action);
    }

    /// <summary>The rules the running system uses.</summary>
    public static AccessPolicyCatalog Default { get; } = new();

    public IReadOnlyCollection<AccessPolicy> Policies => _policies.Values.ToArray();

    public AccessPolicy? Find(AccessAction action) => _policies.GetValueOrDefault(action);

    public AccessPolicy Require(AccessAction action) =>
        Find(action) ?? throw new InvalidOperationException($"No authorization policy is registered for {action}.");

    private static IEnumerable<AccessPolicy> Build()
    {
        // --- Approval ---------------------------------------------------------------
        // The stage is a property of the request, never of the caller's roles: a principal who
        // is both the requester's manager and the application's owner finishes the owner step
        // once the request has moved there.
        yield return new AccessPolicy(
            AccessAction.ApproveRequest,
            "A manager approves requests from their own direct reports at the manager step; an " +
            "application owner approves requests for their own applications at the owner step. " +
            "Nobody approves their own request.",
            new AccessPath(
                ManagerStep,
                "The requester's direct manager approves while the request waits on the manager step.",
                new AnyRoleRequirement("You do not hold a role that can approve access requests.", Roles.Manager),
                new RequestStageRequirement("approval", RequestStatus.PendingManager),
                // The self-approval guard is tested before the reporting line, so an employee who
                // tries to approve their own request is told that, rather than told they are not
                // their own manager.
                new NotRequesterRequirement("Self-approval is prohibited."),
                new DirectManagerOfRequesterRequirement()),
            new AccessPath(
                OwnerStep,
                "The owner of the requested application approves while the request waits on the owner step.",
                new AnyRoleRequirement("You do not hold a role that can approve access requests.", Roles.AppOwner),
                new RequestStageRequirement("approval", RequestStatus.PendingOwner),
                new NotRequesterRequirement("Self-approval is prohibited."),
                new ApplicationOwnerRequirement()));

        yield return new AccessPolicy(
            AccessAction.RejectRequest,
            "The same standing that allows approval allows rejection, at the stage the request is " +
            "waiting on. A requester withdraws their own request instead of rejecting it.",
            new AccessPath(
                ManagerStep,
                "The requester's direct manager rejects while the request waits on the manager step.",
                new AnyRoleRequirement("You do not hold a role that can reject access requests.", Roles.Manager),
                new RequestStageRequirement("a decision", RequestStatus.PendingManager),
                new NotRequesterRequirement("Requesters cannot reject their own requests; cancel instead."),
                new DirectManagerOfRequesterRequirement()),
            new AccessPath(
                OwnerStep,
                "The owner of the requested application rejects while the request waits on the owner step.",
                new AnyRoleRequirement("You do not hold a role that can reject access requests.", Roles.AppOwner),
                new RequestStageRequirement("a decision", RequestStatus.PendingOwner),
                new NotRequesterRequirement("Requesters cannot reject their own requests; cancel instead."),
                new ApplicationOwnerRequirement()));

        // --- Withdrawal and visibility ----------------------------------------------
        yield return new AccessPolicy(
            AccessAction.CancelRequest,
            "Only the employee who submitted a request may withdraw it.",
            new AccessPath(
                "Requester",
                "The principal is the employee who submitted the request.",
                new RequesterRequirement("You can only cancel your own requests.", AccessDenialKind.RuleViolation)));

        yield return new AccessPolicy(
            AccessAction.ViewRequest,
            "A request is visible to the employee who submitted it, their direct manager, the " +
            "owner of the application, and security administrators.",
            new AccessPath(
                "Requester",
                "The principal is the employee who submitted the request.",
                new RequesterRequirement("You do not have access to this request.")),
            new AccessPath(
                "DirectManager",
                "The principal is the direct manager of the employee who submitted the request.",
                new DirectManagerOfRequesterRequirement("You do not have access to this request.")),
            new AccessPath(
                "ApplicationOwner",
                "The principal owns the application the request is for.",
                new ApplicationOwnerRequirement("You do not have access to this request.")),
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement("You do not have access to this request.", Roles.SecurityAdmin)));

        // --- Access reviews ---------------------------------------------------------
        // The assigned reviewer path comes first so that a manager who also holds the
        // administrator role is recorded as the reviewer, not as an override.
        yield return new AccessPolicy(
            AccessAction.DecideReviewItem,
            "The manager a review item is assigned to decides it. A security administrator may " +
            "decide an item assigned to somebody else, and that is recorded as an override. " +
            "Nobody decides an item that covers their own access.",
            new AccessPath(
                AssignedReviewer,
                "The principal is the reviewer the item was assigned to.",
                new AnyRoleRequirement("You do not hold a role that can decide review items.", Roles.Manager),
                new AssignedReviewerRequirement(),
                new ReviewItemNotRequesterRequirement(),
                new ReviewItemUndecidedRequirement()),
            new AccessPath(
                ReviewItemOverride,
                "A security administrator decides an item assigned to another reviewer. Recorded as an override.",
                new SecurityAdminOverrideRequirement(
                    "ReviewItemDecision",
                    "A security administrator decided a review item assigned to another reviewer."),
                new ReviewItemNotRequesterRequirement(),
                new ReviewItemUndecidedRequirement()));

        yield return new AccessPolicy(
            AccessAction.ViewReviewQueue,
            "Managers and security administrators have a review queue.",
            new AccessPath(
                "Reviewer",
                "The principal is a manager or a security administrator.",
                new AnyRoleRequirement(
                    "Only managers and security administrators have a review queue.",
                    Roles.Manager, Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.ViewReviewCampaigns,
            "Only a security administrator sees every access review campaign.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can see access review campaigns.",
                    Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.StartReviewCampaign,
            "Only a security administrator opens an access review campaign.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can start an access review campaign.",
                    Roles.SecurityAdmin)));

        // --- Separation of duties ---------------------------------------------------
        yield return new AccessPolicy(
            AccessAction.ResolveSodConflict,
            "A security administrator clears or confirms a request flagged for a separation-of-" +
            "duties conflict. The override reaches flagged requests only and never the " +
            "administrator's own request.",
            new AccessPath(
                SodResolutionOverride,
                "A security administrator resolves a flagged request that is not their own. Recorded as an override.",
                new SecurityAdminOverrideRequirement(
                    "SodConflictResolution",
                    "A security administrator cleared or confirmed a request flagged for a separation-of-duties conflict."),
                new FlaggedForSodReviewRequirement(),
                new NotRequesterRequirement(
                    "Security administrators cannot resolve a separation-of-duties conflict on their own request.",
                    AccessDenialKind.NotPermitted)));

        yield return new AccessPolicy(
            AccessAction.ManageSodRules,
            "Only a security administrator changes the separation-of-duties rule set.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can change separation-of-duties rules.",
                    Roles.SecurityAdmin)));

        // --- Applications -----------------------------------------------------------
        // Application owners hold no write capability on the application record today; the
        // ownership rule binds where an owner does act, which is approving requests for their
        // application and seeing those requests.
        yield return new AccessPolicy(
            AccessAction.ManageApplication,
            "Only a security administrator creates, changes or retires an application.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can create, change or retire an application.",
                    Roles.SecurityAdmin)));

        // --- Audit and lifecycle ----------------------------------------------------
        yield return new AccessPolicy(
            AccessAction.ReadAuditLog,
            "Only a security administrator reads the audit trail.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can read the audit trail.",
                    Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.RunJmlOperation,
            "Only a security administrator runs joiner, mover or leaver events.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can run joiner, mover or leaver events.",
                    Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.AdministerSessions,
            "Only a security administrator sees or ends another person's sessions.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can see or end another person's sessions.",
                    Roles.SecurityAdmin)));

        // --- Certification campaign lifecycle ---------------------------------------
        // Opening a campaign, closing one with items outstanding, and reopening one are the same
        // standing: whoever can start the round decides when it ends. Closing is named separately
        // from starting because it can revoke access on non-response, which is a different act
        // from asking the question.
        yield return new AccessPolicy(
            AccessAction.CloseReviewCampaign,
            "Only a security administrator closes a certification campaign, including one that " +
            "still has undecided items.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can close a certification campaign.",
                    Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.ReopenReviewCampaign,
            "Only a security administrator reopens a closed campaign. Reopening keeps every " +
            "decision already made.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can reopen a certification campaign.",
                    Roles.SecurityAdmin)));

        // --- Security queue and downstream provisioning ------------------------------
        yield return new AccessPolicy(
            AccessAction.ViewSecurityQueue,
            "Only a security administrator sees the risk-ordered queue across every grant.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can see the security queue.",
                    Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.ManageProvisioningTargets,
            "Only a security administrator connects, disables or reconciles a downstream target. " +
            "A target is a path out of the product into another system, so it takes the same " +
            "standing that manages applications.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can manage provisioning targets.",
                    Roles.SecurityAdmin)));

        // --- Outbox recovery --------------------------------------------------------
        // A dead letter is the one place where a side effect that governance already committed
        // is waiting for a human. Replaying it re-runs the delivery, so the same standing that
        // runs lifecycle events and reads the audit trail holds it.
        yield return new AccessPolicy(
            AccessAction.ViewOutboxDeadLetters,
            "Only a security administrator sees the outbox messages that will not be delivered again.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can see dead-lettered outbox messages.",
                    Roles.SecurityAdmin)));

        yield return new AccessPolicy(
            AccessAction.ReplayOutboxDeadLetter,
            "Only a security administrator puts a dead-lettered outbox message back in the delivery queue.",
            new AccessPath(
                SecurityAdminOnly,
                "The principal is a security administrator.",
                new AnyRoleRequirement(
                    "Only a security administrator can replay a dead-lettered outbox message.",
                    Roles.SecurityAdmin)));
    }
}
