namespace AccessDesk.Application.Authorization;

/// <summary>
/// Why a policy refused, and therefore what the caller is told.
///
/// <see cref="NotPermitted"/> means the principal has no standing on this resource: they are
/// not the employee's manager, not the application owner, not the assigned reviewer, not an
/// administrator. <see cref="RuleViolation"/> means the principal is asking for something the
/// workflow forbids no matter who asks: approving your own request, deciding a request that is
/// no longer waiting on anyone, withdrawing someone else's request. The API turns the first
/// into 403 and the second into 400.
/// </summary>
public enum AccessDenialKind
{
    NotPermitted,
    RuleViolation
}

/// <summary>
/// The result of evaluating one requirement against one principal and one resource.
/// </summary>
public readonly record struct RequirementOutcome
{
    private RequirementOutcome(bool isSatisfied, string? denialReason, AccessDenialKind denialKind, AccessOverride? @override)
    {
        IsSatisfied = isSatisfied;
        DenialReason = denialReason;
        DenialKind = denialKind;
        Override = @override;
    }

    public static RequirementOutcome Satisfied { get; } = new(true, null, AccessDenialKind.NotPermitted, null);

    public bool IsSatisfied { get; }

    /// <summary>The sentence shown to the caller when the requirement is not met.</summary>
    public string? DenialReason { get; }

    public AccessDenialKind DenialKind { get; }

    /// <summary>Set when the requirement was met by an administrative override rather than by the ordinary rule.</summary>
    public AccessOverride? Override { get; }

    public static RequirementOutcome Denied(string reason, AccessDenialKind kind = AccessDenialKind.NotPermitted) =>
        new(false, reason, kind, null);

    public static RequirementOutcome SatisfiedByOverride(AccessOverride @override) =>
        new(true, null, AccessDenialKind.NotPermitted, @override);
}

/// <summary>
/// One testable condition a policy places on a principal. A requirement is a pure function of
/// the principal and the resource facts: no I/O, no clock, no ambient state, which is why the
/// whole rule set can be exercised in a table without a database or a web host.
/// </summary>
public interface IAccessRequirement
{
    /// <summary>A stable name, used in decisions, logs and the policy documentation.</summary>
    string Name { get; }

    /// <summary>What the requirement means, in the product's words.</summary>
    string Description { get; }

    RequirementOutcome Evaluate(AccessEvaluationContext context);
}

/// <summary>A requirement that can only ever be met by a principal holding one of a set of roles.</summary>
public interface IRoleBearingRequirement : IAccessRequirement
{
    IReadOnlyCollection<string> Roles { get; }
}

/// <summary>Everything a requirement may look at.</summary>
public sealed record AccessEvaluationContext(AccessPrincipal Principal, AccessAction Action, IAccessResource Resource);

/// <summary>
/// An administrative override that was actually used to allow an action. Handlers record it on
/// the audit entry so an override is never silent.
/// </summary>
public sealed record AccessOverride(string Name, string Description);
