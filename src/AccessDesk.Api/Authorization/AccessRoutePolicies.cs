using Microsoft.AspNetCore.Authorization;
using AccessDesk.Application.Authorization;

namespace AccessDesk.Api.Authorization;

/// <summary>
/// The named ASP.NET Core policies the controllers gate their routes with.
///
/// Each one is generated from the matching policy in <see cref="AccessPolicyCatalog"/>: the route
/// admits exactly the roles that could possibly satisfy the resource rule behind it, and a rule
/// that needs no particular role leaves the route open to any authenticated caller. That means a
/// controller cannot widen a route by editing an attribute, and a rule cannot narrow a resource
/// check without narrowing its route at the same time.
///
/// The route gate is the coarse half of the check. It decides whether a caller may reach the
/// endpoint at all; the resource rule still runs per request, against the actual row.
/// </summary>
public static class AccessRoutePolicies
{
    public const string ApproveRequest = "Access:" + nameof(AccessAction.ApproveRequest);
    public const string RejectRequest = "Access:" + nameof(AccessAction.RejectRequest);
    public const string CancelRequest = "Access:" + nameof(AccessAction.CancelRequest);
    public const string ViewRequest = "Access:" + nameof(AccessAction.ViewRequest);
    public const string DecideReviewItem = "Access:" + nameof(AccessAction.DecideReviewItem);
    public const string ResolveSodConflict = "Access:" + nameof(AccessAction.ResolveSodConflict);
    public const string ManageApplication = "Access:" + nameof(AccessAction.ManageApplication);
    public const string ReadAuditLog = "Access:" + nameof(AccessAction.ReadAuditLog);
    public const string ViewReviewQueue = "Access:" + nameof(AccessAction.ViewReviewQueue);
    public const string ViewReviewCampaigns = "Access:" + nameof(AccessAction.ViewReviewCampaigns);
    public const string StartReviewCampaign = "Access:" + nameof(AccessAction.StartReviewCampaign);
    public const string ManageSodRules = "Access:" + nameof(AccessAction.ManageSodRules);
    public const string RunJmlOperation = "Access:" + nameof(AccessAction.RunJmlOperation);
    public const string AdministerSessions = "Access:" + nameof(AccessAction.AdministerSessions);
    public const string CloseReviewCampaign = "Access:" + nameof(AccessAction.CloseReviewCampaign);
    public const string ReopenReviewCampaign = "Access:" + nameof(AccessAction.ReopenReviewCampaign);
    public const string ViewSecurityQueue = "Access:" + nameof(AccessAction.ViewSecurityQueue);
    public const string ManageProvisioningTargets = "Access:" + nameof(AccessAction.ManageProvisioningTargets);

    public const string ViewOutboxDeadLetters = "Access:" + nameof(AccessAction.ViewOutboxDeadLetters);
    public const string ReplayOutboxDeadLetter = "Access:" + nameof(AccessAction.ReplayOutboxDeadLetter);

    /// <summary>The name of the generated route policy for an action.</summary>
    public static string For(AccessAction action) => "Access:" + action;

    /// <summary>
    /// Registers one route policy per action, derived from the rule that action is subject to.
    /// </summary>
    public static IServiceCollection AddAccessRoutePolicies(this IServiceCollection services)
    {
        services.AddAuthorization(options =>
        {
            foreach (var policy in AccessPolicyCatalog.Default.Policies)
            {
                var eligibleRoles = policy.EligibleRoles.ToArray();

                options.AddPolicy(For(policy.Action), gate =>
                {
                    gate.RequireAuthenticatedUser();
                    if (eligibleRoles.Length > 0)
                        gate.RequireRole(eligibleRoles);
                });
            }
        });

        return services;
    }
}
