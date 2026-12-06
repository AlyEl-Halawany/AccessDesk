namespace AccessDesk.Application.Authorization;

/// <summary>
/// Evaluates a policy from <see cref="AccessPolicyCatalog"/> against one principal and one
/// resource.
///
/// The engine fails closed: an unauthenticated principal, a missing resource or an action with
/// no registered policy all deny. When more than one path is available it reports the denial
/// from the path that got furthest, so the caller hears the most specific reason ("you are not
/// the owner of this application" rather than "you are not the manager of this employee").
/// </summary>
public sealed class AccessAuthorization : IAccessAuthorization
{
    private readonly IAccessPolicyCatalog _catalog;

    public AccessAuthorization(IAccessPolicyCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public AccessDecision Authorize(AccessPrincipal principal, AccessAction action, IAccessResource resource)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (!principal.IsAuthenticated)
            return AccessDecision.Deny(action, "An authenticated principal is required.", AccessDenialKind.NotPermitted);

        if (resource is null)
            return AccessDecision.Deny(action, "The resource was not loaded, so this decision cannot be made.", AccessDenialKind.NotPermitted);

        var policy = _catalog.Find(action);
        if (policy is null)
            return AccessDecision.Deny(action, $"No authorization policy is registered for {action}.", AccessDenialKind.NotPermitted);

        var context = new AccessEvaluationContext(principal, action, resource);

        string? closestReason = null;
        var closestKind = AccessDenialKind.NotPermitted;
        var closestSatisfied = -1;

        foreach (var path in policy.Paths)
        {
            var satisfied = 0;
            RequirementOutcome? failure = null;
            AccessOverride? overrideUsed = null;

            foreach (var requirement in path.Requirements)
            {
                var outcome = requirement.Evaluate(context);
                if (!outcome.IsSatisfied)
                {
                    failure = outcome;
                    break;
                }

                satisfied++;
                overrideUsed ??= outcome.Override;
            }

            if (failure is null)
                return AccessDecision.Allow(action, policy.Description, path.Name, overrideUsed);

            if (satisfied > closestSatisfied)
            {
                closestSatisfied = satisfied;
                closestReason = failure.Value.DenialReason;
                closestKind = failure.Value.DenialKind;
            }
        }

        return AccessDecision.Deny(
            action,
            closestReason ?? "Access denied.",
            closestKind,
            policy.Description);
    }
}
