using FluentAssertions;
using AccessDesk.Application.Authorization;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Enums;

namespace AccessDesk.UnitTests.Authorization;

/// <summary>
/// The engine's own behaviour: how it treats an unknown caller, a missing resource, an action
/// with no rule, several candidate paths, and a path that only an administrator override can
/// satisfy. The product's actual rules are asserted separately, in
/// <see cref="AccessPolicySpecificationTests"/>.
/// </summary>
public class AccessPolicyEngineTests
{
    private static readonly AccessRequestResource PendingManagerRequest = new(
        RequestId: 1,
        RequesterId: 10,
        RequesterManagerId: 20,
        ApplicationId: 5,
        ApplicationOwnerId: 30,
        Status: RequestStatus.PendingManager);

    private static AccessPrincipal Principal(int id, params string[] roles) => new(id, roles);

    private static IAccessAuthorization Engine(params AccessPolicy[] policies) =>
        new AccessAuthorization(new StubCatalog(policies));

    [Fact]
    public void Authorize_WhenPrincipalIsAnonymous_Denies()
    {
        var decision = Engine(Catalog().Require(AccessAction.ViewRequest))
            .Authorize(AccessPrincipal.Anonymous, AccessAction.ViewRequest, PendingManagerRequest);

        decision.IsAllowed.Should().BeFalse();
        decision.DenialReason.Should().Contain("authenticated");
    }

    [Fact]
    public void Authorize_WhenPrincipalIsNull_Throws()
    {
        var act = () => Engine(Catalog().Require(AccessAction.ViewRequest))
            .Authorize(null!, AccessAction.ViewRequest, PendingManagerRequest);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Authorize_WhenResourceWasNotLoaded_Denies()
    {
        var decision = Engine(Catalog().Require(AccessAction.ViewRequest))
            .Authorize(Principal(10, Roles.Employee), AccessAction.ViewRequest, null!);

        decision.IsAllowed.Should().BeFalse();
        decision.DenialReason.Should().Contain("resource");
    }

    [Fact]
    public void Authorize_WhenNoPolicyIsRegisteredForTheAction_Denies()
    {
        // An action added to the enum without a rule must fail closed rather than throw or pass.
        var decision = new AccessAuthorization(new StubCatalog())
            .Authorize(Principal(40, Roles.SecurityAdmin), AccessAction.ReadAuditLog, GlobalResource.Instance);

        decision.IsAllowed.Should().BeFalse();
        decision.DenialReason.Should().Contain("No authorization policy");
    }

    [Fact]
    public void Authorize_WhenTheFirstPathMatches_ReportsThatPath()
    {
        var decision = Engine(Catalog().Require(AccessAction.ApproveRequest))
            .Authorize(Principal(20, Roles.Manager), AccessAction.ApproveRequest, PendingManagerRequest);

        decision.IsAllowed.Should().BeTrue();
        decision.MatchedPath.Should().Be(AccessPolicyCatalog.ManagerStep);
        decision.UsedOverride.Should().BeFalse();
    }

    [Fact]
    public void Authorize_WhenAPathIsSatisfiedByOverride_ReportsTheOverride()
    {
        var item = new ReviewItemResource(ReviewItemId: 7, ReviewerId: 20, AccessRequestId: 1, RequesterId: 10, IsDecided: false);

        var decision = Engine(Catalog().Require(AccessAction.DecideReviewItem))
            .Authorize(Principal(40, Roles.SecurityAdmin), AccessAction.DecideReviewItem, item);

        decision.IsAllowed.Should().BeTrue();
        decision.MatchedPath.Should().Be(AccessPolicyCatalog.ReviewItemOverride);
        decision.UsedOverride.Should().BeTrue();
        decision.Override!.Name.Should().Be("ReviewItemDecision");
    }

    [Fact]
    public void Authorize_WhenNoPathMatches_ReportsTheDenialFromThePathThatGotFurthest()
    {
        // The caller holds the AppOwner role and the request is at the owner step, but the
        // application belongs to somebody else. The owner path gets past the role and the stage,
        // so the answer names the ownership rule rather than the role or the stage.
        var decision = Engine(Catalog().Require(AccessAction.ApproveRequest))
            .Authorize(Principal(31, Roles.AppOwner), AccessAction.ApproveRequest,
                PendingManagerRequest with { Status = RequestStatus.PendingOwner });

        decision.IsAllowed.Should().BeFalse();
        decision.DenialReason.Should().Contain("not the owner of this application");
    }

    [Fact]
    public void Authorize_WhenTheDenialIsAWorkflowRule_ReportsRuleViolation()
    {
        var decision = Engine(Catalog().Require(AccessAction.ApproveRequest))
            .Authorize(Principal(10, Roles.Manager), AccessAction.ApproveRequest, PendingManagerRequest with { RequesterManagerId = 10 });

        decision.IsAllowed.Should().BeFalse();
        decision.DenialKind.Should().Be(AccessDenialKind.RuleViolation);
        decision.DenialReason.Should().Contain("Self-approval");
    }

    [Fact]
    public void Authorize_WhenTheDenialIsAboutStanding_ReportsNotPermitted()
    {
        var decision = Engine(Catalog().Require(AccessAction.ApproveRequest))
            .Authorize(Principal(21, Roles.Manager), AccessAction.ApproveRequest, PendingManagerRequest);

        decision.IsAllowed.Should().BeFalse();
        decision.DenialKind.Should().Be(AccessDenialKind.NotPermitted);
    }

    private static AccessPolicyCatalog Catalog() => AccessPolicyCatalog.Default;

    private sealed class StubCatalog : IAccessPolicyCatalog
    {
        private readonly Dictionary<AccessAction, AccessPolicy> _policies;

        public StubCatalog(params AccessPolicy[] policies) =>
            _policies = policies.ToDictionary(p => p.Action);

        public IReadOnlyCollection<AccessPolicy> Policies => _policies.Values.ToArray();

        public AccessPolicy? Find(AccessAction action) => _policies.GetValueOrDefault(action);

        public AccessPolicy Require(AccessAction action) => Find(action)!;
    }
}
