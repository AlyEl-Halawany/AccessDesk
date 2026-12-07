namespace AccessDesk.Application.Authorization;

/// <summary>
/// Every question the authorization layer answers. Each value is backed by exactly one
/// policy in <see cref="AccessPolicyCatalog"/>, and no controller or handler is allowed to
/// answer these questions on its own.
///
/// Actions that target one row carry a resource (a request, an application, a review item, an
/// audit record). Actions that describe a whole operation carry <see cref="GlobalResource"/>.
/// </summary>
public enum AccessAction
{
    /// <summary>May this principal approve or reject this access request, at the stage it is in now?</summary>
    ApproveRequest,

    /// <summary>May this principal reject this access request, at the stage it is in now?</summary>
    RejectRequest,

    /// <summary>May this principal withdraw this request?</summary>
    CancelRequest,

    /// <summary>May this principal see this access request at all?</summary>
    ViewRequest,

    /// <summary>May this principal decide this access review item?</summary>
    DecideReviewItem,

    /// <summary>May this principal clear or confirm a request flagged for separation-of-duties review?</summary>
    ResolveSodConflict,

    /// <summary>May this principal create, change or retire this application?</summary>
    ManageApplication,

    /// <summary>May this principal read this audit record?</summary>
    ReadAuditLog,

    /// <summary>May this principal see the review items waiting on them?</summary>
    ViewReviewQueue,

    /// <summary>May this principal see the access review campaigns and their progress?</summary>
    ViewReviewCampaigns,

    /// <summary>May this principal open an access review campaign?</summary>
    StartReviewCampaign,

    /// <summary>May this principal change the separation-of-duties rule set?</summary>
    ManageSodRules,

    /// <summary>May this principal run a joiner, mover or leaver lifecycle event?</summary>
    RunJmlOperation,

    /// <summary>May this principal see and end other people's sessions?</summary>
    AdministerSessions,

    /// <summary>May this principal close a certification campaign with items still outstanding?</summary>
    CloseReviewCampaign,

    /// <summary>May this principal reopen a closed certification campaign?</summary>
    ReopenReviewCampaign,

    /// <summary>May this principal see the risk-ordered security queue?</summary>
    ViewSecurityQueue,

    /// <summary>May this principal connect or retire a downstream provisioning target?</summary>
    ManageProvisioningTargets,

    /// <summary>May this principal see the outbox messages that nothing will deliver again?</summary>
    ViewOutboxDeadLetters,

    /// <summary>May this principal put a dead-lettered outbox message back in the delivery queue?</summary>
    ReplayOutboxDeadLetter
}
