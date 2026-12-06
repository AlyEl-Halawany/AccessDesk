using FluentAssertions;
using AccessDesk.Application.Authorization;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Enums;

namespace AccessDesk.UnitTests.Authorization;

/// <summary>
/// The authorization rules as a specification table: one row per question the product asks,
/// phrased the way the product states it, with the answer it must give.
///
/// No web host, no database, no mocks. A principal and a resource snapshot go in, a decision
/// comes out. Adding a rule means adding a row, and a row that fails names the rule that broke.
/// </summary>
public class AccessPolicySpecificationTests
{
    private static readonly AccessPolicyCatalog Catalog = AccessPolicyCatalog.Default;
    private static readonly AccessAuthorization Authorization = new(Catalog);

    // --- Principals ---------------------------------------------------------------
    private static readonly Dictionary<string, AccessPrincipal> Principals = new()
    {
        ["employee-10"] = new AccessPrincipal(10, [Roles.Employee]),
        ["employee-12"] = new AccessPrincipal(12, [Roles.Employee]),
        ["manager-20"] = new AccessPrincipal(20, [Roles.Manager]),
        ["other-manager-21"] = new AccessPrincipal(21, [Roles.Manager]),
        ["owner-30"] = new AccessPrincipal(30, [Roles.AppOwner]),
        ["other-owner-31"] = new AccessPrincipal(31, [Roles.AppOwner]),
        ["admin-40"] = new AccessPrincipal(40, [Roles.SecurityAdmin]),
        ["requester-who-manages-10"] = new AccessPrincipal(10, [Roles.Manager]),
        ["manager-and-owner-50"] = new AccessPrincipal(50, [Roles.Manager, Roles.AppOwner])
    };

    // --- Resources ----------------------------------------------------------------
    // One request, seen at each stage it can be in. Requester 10 reports to manager 20 and the
    // request is for application 5, owned by 30.
    private static readonly AccessRequestResource PendingManagerRequest = new(1, 10, 20, 5, 30, RequestStatus.PendingManager);

    private static readonly Dictionary<string, IAccessResource> Resources = new()
    {
        ["request-at-manager"] = PendingManagerRequest,
        ["request-at-owner"] = PendingManagerRequest with { Status = RequestStatus.PendingOwner },
        ["request-flagged"] = PendingManagerRequest with { Status = RequestStatus.FlaggedForReview },
        ["request-approved"] = PendingManagerRequest with { Status = RequestStatus.Approved },

        // A request the employee's own manager submitted: the case the self-approval guard exists for.
        ["request-self-managed"] = PendingManagerRequest with { RequesterManagerId = 10 },

        // A request where one person is both the requester's manager and the application owner.
        ["request-at-owner-dual"] = new AccessRequestResource(2, 11, 50, 6, 50, RequestStatus.PendingOwner),

        // A request the security administrator submitted themselves.
        ["request-flagged-owned-by-40"] = PendingManagerRequest with { RequesterId = 40, Status = RequestStatus.FlaggedForReview },

        ["application-owned-by-30"] = new ApplicationResource(5, 30, IsActive: true),

        ["review-item-for-20"] = new ReviewItemResource(7, ReviewerId: 20, AccessRequestId: 1, RequesterId: 10, IsDecided: false),
        ["review-item-for-20-decided"] = new ReviewItemResource(7, ReviewerId: 20, AccessRequestId: 1, RequesterId: 10, IsDecided: true),
        ["review-item-covering-40"] = new ReviewItemResource(8, ReviewerId: 20, AccessRequestId: 2, RequesterId: 40, IsDecided: false),

        ["audit-record"] = new AuditRecordResource(1, ActorId: 20, AccessRequestId: 1),

        ["global"] = GlobalResource.Instance
    };

    public static IEnumerable<object[]> Cases()
    {
        // --- Who may approve, and at which stage ---------------------------------
        yield return Row("a direct manager approves a request waiting on the manager step", AccessAction.ApproveRequest, "manager-20", "request-at-manager", true);
        yield return Row("another manager cannot approve a request from someone else's team", AccessAction.ApproveRequest, "other-manager-21", "request-at-manager", false, "not the manager of this employee");
        yield return Row("a manager cannot approve at the owner step", AccessAction.ApproveRequest, "manager-20", "request-at-owner", false, "not awaiting approval");
        yield return Row("the owner of the application approves at the owner step", AccessAction.ApproveRequest, "owner-30", "request-at-owner", true);
        yield return Row("another owner cannot approve a request for someone else's application", AccessAction.ApproveRequest, "other-owner-31", "request-at-owner", false, "not the owner of this application");
        yield return Row("the owner cannot approve at the manager step", AccessAction.ApproveRequest, "owner-30", "request-at-manager", false, "not awaiting approval");
        yield return Row("an employee cannot approve", AccessAction.ApproveRequest, "employee-10", "request-at-manager", false, "do not hold a role");
        yield return Row("a security administrator does not bypass the approval rule", AccessAction.ApproveRequest, "admin-40", "request-at-manager", false, "do not hold a role");
        yield return Row("a requester cannot approve their own request even as a manager", AccessAction.ApproveRequest, "requester-who-manages-10", "request-self-managed", false, "Self-approval");
        yield return Row("an employee cannot approve their own request even when their manager is somebody else", AccessAction.ApproveRequest, "requester-who-manages-10", "request-at-manager", false, "Self-approval");
        yield return Row("nobody approves a request flagged for separation-of-duties review", AccessAction.ApproveRequest, "manager-20", "request-flagged", false, "not awaiting approval");
        yield return Row("nobody approves a request that is already approved", AccessAction.ApproveRequest, "manager-20", "request-approved", false, "not awaiting approval");
        yield return Row("a manager who also owns the application finishes the owner step", AccessAction.ApproveRequest, "manager-and-owner-50", "request-at-owner-dual", true);

        // --- Who may reject ------------------------------------------------------
        yield return Row("a direct manager rejects at the manager step", AccessAction.RejectRequest, "manager-20", "request-at-manager", true);
        yield return Row("another manager cannot reject a request from someone else's team", AccessAction.RejectRequest, "other-manager-21", "request-at-manager", false, "not the manager of this employee");
        yield return Row("the owner rejects at the owner step", AccessAction.RejectRequest, "owner-30", "request-at-owner", true);
        yield return Row("a requester cannot reject their own request", AccessAction.RejectRequest, "requester-who-manages-10", "request-self-managed", false, "cancel instead");

        // --- Who may withdraw ----------------------------------------------------
        yield return Row("a requester withdraws their own request", AccessAction.CancelRequest, "employee-10", "request-at-manager", true);
        yield return Row("nobody withdraws someone else's request", AccessAction.CancelRequest, "manager-20", "request-at-manager", false, "only cancel your own");

        // --- Who may see a request ----------------------------------------------
        yield return Row("the requester sees their own request", AccessAction.ViewRequest, "employee-10", "request-at-manager", true);
        yield return Row("the requester's direct manager sees the request", AccessAction.ViewRequest, "manager-20", "request-at-manager", true);
        yield return Row("the application owner sees the request", AccessAction.ViewRequest, "owner-30", "request-at-manager", true);
        yield return Row("a security administrator sees any request", AccessAction.ViewRequest, "admin-40", "request-at-manager", true);
        yield return Row("another manager does not see the request", AccessAction.ViewRequest, "other-manager-21", "request-at-manager", false, "do not have access");
        yield return Row("an unrelated employee does not see the request", AccessAction.ViewRequest, "employee-12", "request-at-manager", false, "do not have access");

        // --- Who may decide a review item ---------------------------------------
        yield return Row("the assigned reviewer decides their item", AccessAction.DecideReviewItem, "manager-20", "review-item-for-20", true);
        yield return Row("another manager does not decide someone else's item", AccessAction.DecideReviewItem, "other-manager-21", "review-item-for-20", false, "not the assigned reviewer");
        yield return Row("a security administrator decides another reviewer's item", AccessAction.DecideReviewItem, "admin-40", "review-item-for-20", true);
        yield return Row("nobody decides an item that covers their own access", AccessAction.DecideReviewItem, "admin-40", "review-item-covering-40", false, "your own access");
        yield return Row("a decided item cannot be decided again", AccessAction.DecideReviewItem, "manager-20", "review-item-for-20-decided", false, "already been decided");
        yield return Row("an employee has no review queue", AccessAction.ViewReviewQueue, "employee-10", "global", false, "managers and security administrators");

        // --- Who may resolve a separation-of-duties conflict --------------------
        yield return Row("a security administrator resolves a flagged request", AccessAction.ResolveSodConflict, "admin-40", "request-flagged", true);
        yield return Row("a security administrator cannot resolve a request that is not flagged", AccessAction.ResolveSodConflict, "admin-40", "request-at-manager", false, "flagged");
        yield return Row("a manager cannot resolve a separation-of-duties conflict", AccessAction.ResolveSodConflict, "manager-20", "request-flagged", false, "Only a security administrator");
        yield return Row("a security administrator cannot resolve their own flagged request", AccessAction.ResolveSodConflict, "admin-40", "request-flagged-owned-by-40", false, "their own request");

        // --- Who may change an application --------------------------------------
        yield return Row("a security administrator manages applications", AccessAction.ManageApplication, "admin-40", "application-owned-by-30", true);
        yield return Row("an application owner does not manage the application record", AccessAction.ManageApplication, "owner-30", "application-owned-by-30", false, "Only a security administrator");
        yield return Row("an employee does not manage applications", AccessAction.ManageApplication, "employee-10", "application-owned-by-30", false, "Only a security administrator");

        // --- Who may read the audit trail ---------------------------------------
        yield return Row("a security administrator reads an audit record", AccessAction.ReadAuditLog, "admin-40", "audit-record", true);
        yield return Row("an employee does not read audit records", AccessAction.ReadAuditLog, "employee-10", "audit-record", false, "Only a security administrator");
        yield return Row("being the actor of a record does not make it readable", AccessAction.ReadAuditLog, "manager-20", "audit-record", false, "Only a security administrator");

        // --- Administrative operations -------------------------------------------
        yield return Row("a security administrator runs lifecycle events", AccessAction.RunJmlOperation, "admin-40", "global", true);
        yield return Row("a manager does not run lifecycle events", AccessAction.RunJmlOperation, "manager-20", "global", false, "Only a security administrator");
        yield return Row("a security administrator administers sessions", AccessAction.AdministerSessions, "admin-40", "global", true);
        yield return Row("an application owner does not administer sessions", AccessAction.AdministerSessions, "owner-30", "global", false, "Only a security administrator");
        yield return Row("a security administrator sees every review campaign", AccessAction.ViewReviewCampaigns, "admin-40", "global", true);
        yield return Row("a manager does not see every review campaign", AccessAction.ViewReviewCampaigns, "manager-20", "global", false, "Only a security administrator");
        yield return Row("a security administrator starts a review campaign", AccessAction.StartReviewCampaign, "admin-40", "global", true);
        yield return Row("a manager does not start a review campaign", AccessAction.StartReviewCampaign, "manager-20", "global", false, "Only a security administrator");
        yield return Row("a security administrator changes the separation-of-duties rules", AccessAction.ManageSodRules, "admin-40", "global", true);
        yield return Row("a manager does not change the separation-of-duties rules", AccessAction.ManageSodRules, "manager-20", "global", false, "Only a security administrator");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Policy_GivesTheDocumentedAnswer(
        string scenario,
        AccessAction action,
        string principalKey,
        string resourceKey,
        bool expectedAllowed,
        string expectedMessageFragment)
    {
        var principal = Principals[principalKey];
        var resource = Resources[resourceKey];

        var decision = Authorization.Authorize(principal, action, resource);

        if (expectedAllowed)
        {
            decision.IsAllowed.Should().BeTrue($"{scenario} ({decision.DenialReason})");
            decision.MatchedPath.Should().NotBeNullOrEmpty();
        }
        else
        {
            decision.IsAllowed.Should().BeFalse($"{scenario} must be refused");
            decision.DenialReason.Should().NotBeNullOrWhiteSpace();
            decision.DenialReason.Should().Contain(expectedMessageFragment, $"the refusal for '{scenario}' must say why");
        }
    }

    [Fact]
    public void EveryAction_HasExactlyOnePolicy()
    {
        var missing = Enum.GetValues<AccessAction>().Where(a => Catalog.Find(a) is null).ToArray();

        missing.Should().BeEmpty("an action without a rule would silently deny or, worse, be answered ad hoc");
        Catalog.Policies.Should().HaveCount(Enum.GetValues<AccessAction>().Length);
    }

    [Fact]
    public void EveryPolicy_IsDocumentedAndHasRequirements()
    {
        foreach (var policy in Catalog.Policies)
        {
            policy.Description.Should().NotBeNullOrWhiteSpace($"{policy.Action} must state the rule it encodes");
            policy.Paths.Should().NotBeEmpty($"{policy.Action} needs at least one way to be allowed");

            foreach (var path in policy.Paths)
            {
                path.Name.Should().NotBeNullOrWhiteSpace();
                path.Description.Should().NotBeNullOrWhiteSpace();
                path.Requirements.Should().NotBeEmpty($"{policy.Action}/{path.Name} needs requirements");
            }
        }
    }

    [Fact]
    public void NoPolicy_AllowsAnAnonymousPrincipal()
    {
        foreach (var policy in Catalog.Policies)
        {
            var decision = Authorization.Authorize(AccessPrincipal.Anonymous, policy.Action, Resources["request-at-manager"]);
            decision.IsAllowed.Should().BeFalse($"{policy.Action} must not be reachable without an identity");
        }
    }

    [Fact]
    public void AdministrativeOverride_IsConfinedToTheTwoReviewDecisions()
    {
        // The override is meant to be narrow. If a later change adds one to approval, rejection or
        // application management, this test is the one that says no.
        var withOverride = Catalog.Policies
            .Where(p => p.Paths.Any(path => path.IsOverride))
            .Select(p => p.Action)
            .OrderBy(a => a)
            .ToArray();

        withOverride.Should().Equal(AccessAction.DecideReviewItem, AccessAction.ResolveSodConflict);
    }

    [Fact]
    public void RouteGateRoles_AreDerivedFromTheRulesTheyGate()
    {
        Catalog.Require(AccessAction.ApproveRequest).EligibleRoles
            .Should().BeEquivalentTo(Roles.Manager, Roles.AppOwner);

        Catalog.Require(AccessAction.DecideReviewItem).EligibleRoles
            .Should().BeEquivalentTo(Roles.Manager, Roles.SecurityAdmin);

        Catalog.Require(AccessAction.ManageApplication).EligibleRoles
            .Should().BeEquivalentTo(Roles.SecurityAdmin);

        // A request is visible to its requester, their manager and the application owner, none of
        // whom needs a particular role, so the route is open to any authenticated caller and the
        // resource check does the work.
        Catalog.Require(AccessAction.ViewRequest).EligibleRoles.Should().BeEmpty();
        Catalog.Require(AccessAction.CancelRequest).EligibleRoles.Should().BeEmpty();
    }

    private static object[] Row(
        string scenario,
        AccessAction action,
        string principalKey,
        string resourceKey,
        bool expectedAllowed,
        string expectedMessageFragment = "")
        => [scenario, action, principalKey, resourceKey, expectedAllowed, expectedMessageFragment];
}
