namespace AccessDesk.Application.Authorization;

/// <summary>
/// The rule book the engine reads. Exposed as an interface so a test can hand the engine a
/// rule book that is missing an action and prove the engine denies rather than throws.
/// </summary>
public interface IAccessPolicyCatalog
{
    IReadOnlyCollection<AccessPolicy> Policies { get; }

    AccessPolicy? Find(AccessAction action);

    AccessPolicy Require(AccessAction action);
}
