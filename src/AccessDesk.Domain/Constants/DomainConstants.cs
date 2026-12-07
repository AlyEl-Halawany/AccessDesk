namespace AccessDesk.Domain.Constants;

public static class Roles
{
    public const string Employee = "Employee";
    public const string Manager = "Manager";
    public const string AppOwner = "AppOwner";
    public const string SecurityAdmin = "SecurityAdmin";

    public static readonly string[] All = [Employee, Manager, AppOwner, SecurityAdmin];
}

public static class AuditOutcomes
{
    public const string Success = "Success";
    public const string Failure = "Failure";
    public const string Blocked = "Blocked";
}

public static class EntityTypes
{
    public const string AccessRequest = "AccessRequest";
    public const string Application = "Application";
    public const string ApplicationUser = "ApplicationUser";
    public const string AccessReview = "AccessReview";
    public const string AccessReviewItem = "AccessReviewItem";
    public const string SodConflict = "SodConflict";
    public const string ProvisioningTarget = "ProvisioningTarget";
    public const string ProvisionedIdentity = "ProvisionedIdentity";

    public const string OutboxMessage = "OutboxMessage";
}

public static class AuditActions
{
    public const string RequestSubmitted = "AccessRequest.Submitted";
    public const string RequestBlockedBySoD = "AccessRequest.BlockedBySoD";
    public const string RequestApprovedByManager = "AccessRequest.ApprovedByManager";
    public const string RequestApprovedByOwner = "AccessRequest.ApprovedByOwner";
    public const string RequestRejected = "AccessRequest.Rejected";
    public const string RequestCancelled = "AccessRequest.Cancelled";
    public const string RequestExpired = "AccessRequest.Expired";
    public const string RequestSodCleared = "AccessRequest.SodCleared";
    public const string RequestSodRejected = "AccessRequest.SodRejected";

    public const string ApplicationCreated = "Application.Created";
    public const string ApplicationUpdated = "Application.Updated";
    public const string ApplicationDeleted = "Application.Deleted";

    public const string SodConflictCreated = "SodConflict.Created";
    public const string SodConflictDeleted = "SodConflict.Deleted";

    public const string AccessReviewStarted = "AccessReview.Started";
    public const string AccessReviewItemConfirmed = "AccessReviewItem.Confirmed";
    public const string AccessReviewItemRevoked = "AccessReviewItem.Revoked";
    public const string AccessReviewClosed = "AccessReview.Closed";
    public const string AccessReviewReopened = "AccessReview.Reopened";
    public const string AccessReviewNonResponseRevoked = "AccessReview.NonResponseRevoked";

    public const string ProvisioningTargetCreated = "ProvisioningTarget.Created";
    public const string ProvisioningTargetDisabled = "ProvisioningTarget.Disabled";
    public const string ProvisioningApplied = "Provisioning.Applied";
    public const string ProvisioningFailed = "Provisioning.Failed";
    public const string ProvisioningReconciled = "Provisioning.Reconciled";

    public const string JmlJoiner = "JML.Joiner";
    public const string JmlMover = "JML.Mover";
    public const string JmlLeaver = "JML.Leaver";
    public const string TokenReuseDetected = "Security.RefreshTokenReuseDetected";
    public const string AccessTokenRevoked = "Security.AccessTokenRevoked";
    public const string SessionRevoked = "Security.SessionRevoked";
    public const string SessionRevokedByAdministrator = "Security.SessionRevokedByAdministrator";
    public const string AllSessionsRevoked = "Security.AllSessionsRevoked";
    public const string ExternalIdentityLinked = "Security.ExternalIdentityLinked";
    public const string ExternalLoginRejected = "Security.ExternalLoginRejected";
    public const string MfaChallengeIssued = "Security.MfaChallengeIssued";
    public const string MfaSucceeded = "Security.MfaSucceeded";
    public const string MfaFailed = "Security.MfaFailed";

    /// <summary>A dead-lettered outbox message was put back in the delivery queue by an administrator.</summary>
    public const string OutboxDeadLetterReplayed = "Outbox.DeadLetterReplayed";
}
