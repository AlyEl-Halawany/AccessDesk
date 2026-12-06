namespace AccessDesk.Application.Authorization;

/// <summary>
/// The authorization layer's verdict on one principal, one action and one resource.
///
/// Callers act on <see cref="IsAllowed"/> and show <see cref="DenialReason"/>; they do not
/// re-derive the rule. <see cref="MatchedPath"/> tells a handler which branch of the rule
/// applied, and <see cref="Override"/> tells it that an administrator bypassed the ordinary
/// branch, so the audit entry can say so.
/// </summary>
public sealed record AccessDecision
{
    private AccessDecision(
        bool isAllowed,
        AccessAction action,
        string? policyDescription,
        string? matchedPath,
        string? denialReason,
        AccessDenialKind denialKind,
        AccessOverride? @override)
    {
        IsAllowed = isAllowed;
        Action = action;
        PolicyDescription = policyDescription;
        MatchedPath = matchedPath;
        DenialReason = denialReason;
        DenialKind = denialKind;
        Override = @override;
    }

    public bool IsAllowed { get; }

    public AccessAction Action { get; }

    public string? PolicyDescription { get; }

    /// <summary>The name of the path that allowed the action, or null when it was denied.</summary>
    public string? MatchedPath { get; }

    public string? DenialReason { get; }

    public AccessDenialKind DenialKind { get; }

    public AccessOverride? Override { get; }

    public bool UsedOverride => Override is not null;

    /// <summary>
    /// Marks an audit entry when this decision was allowed by an administrative override, so the
    /// bypass is visible in the audit trail rather than being indistinguishable from the ordinary
    /// path.
    /// </summary>
    public string? AnnotateAuditDetails(string? details) =>
        !UsedOverride
            ? details
            : string.IsNullOrWhiteSpace(details)
                ? $"Administrative override ({Override!.Name})."
                : $"Administrative override ({Override!.Name}). {details}";

    public static AccessDecision Allow(AccessAction action, string policyDescription, string matchedPath, AccessOverride? @override = null) =>
        new(true, action, policyDescription, matchedPath, null, AccessDenialKind.NotPermitted, @override);

    public static AccessDecision Deny(
        AccessAction action,
        string reason,
        AccessDenialKind kind = AccessDenialKind.NotPermitted,
        string? policyDescription = null) =>
        new(false, action, policyDescription, null, reason, kind, null);

    public override string ToString() =>
        IsAllowed
            ? $"Allow {Action} via {MatchedPath}{(UsedOverride ? $" (override: {Override!.Name})" : string.Empty)}"
            : $"Deny {Action}: {DenialReason}";
}
