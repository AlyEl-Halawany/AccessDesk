namespace AccessDesk.Application.Authorization;

/// <summary>
/// The single entry point for "may this principal do this to this resource".
///
/// Handlers and endpoints ask this question; they do not compare role names, owner ids or
/// manager ids themselves. That is what keeps a rule in one place when a new route is added.
/// </summary>
public interface IAccessAuthorization
{
    AccessDecision Authorize(AccessPrincipal principal, AccessAction action, IAccessResource resource);
}
