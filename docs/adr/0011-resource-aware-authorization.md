# ADR 0011: Resource-Aware Authorization

- **Status:** Accepted
- **Date:** 2026-12-07

## Context
The API answered "does this caller hold the Manager role" and then acted on whatever
resource id arrived in the route. Role membership is a property of the caller, not of the
relationship between the caller and the row, so any manager could approve any request and
any app owner could act on any application. Part of the real rule lived in handlers, part
in controllers, part only in the domain, and part only in the absence of a route.

## Decision
Introduce one authorization layer in `AccessDesk.Application.Authorization`:

- `AccessPrincipal` is the caller: a user id and the roles held when the request was
  authenticated. `AccessResource` implementations are small immutable snapshots of the row
  being acted on (request, application, review item, audit record).
- `IAccessRequirement` answers one narrow question about a principal and a resource.
  Requirements are pure functions: no clock, no I/O, no ambient state.
- `AccessPolicy` is a named rule made of named paths; each path is an ordered list of
  requirements that must all hold. A policy is satisfied when any path is.
- `AccessAuthorization` evaluates a policy and returns an `AccessDecision` carrying the
  matching path, the denial reason, a denial kind, and whether an administrative override
  was used.
- `AccessPolicyCatalog` is the single file where the product's rules are written.

Enforcement points:
- Command handlers authorize the row they just loaded, so no route reaches a transition
  without the check.
- Read endpoints authorize the row before returning it.
- ASP.NET Core route gates are generated from `AccessPolicy.EligibleRoles`, so the coarse
  "may this caller reach the route" filter is derived from the same rule.

## Consequences
- **Positive:** A rule has one home. Adding a route cannot widen access by accident,
  because the gate is derived rather than hand-written. The rules are testable as a table
  with no web host and no database, and a failing row names the rule that broke.
- **Positive:** The self-approval and self-review guards are requirements in the same layer
  as the relationship rules, so they cannot be kept in one path and forgotten in another.
- **Negative:** The principal has to reach the handler, so commands carry an
  `AccessPrincipal` instead of a bare user id. Call sites and their tests changed with it.
- **Negative:** Every decision needs the resource facts loaded first. A handler that loads
  a partial graph fails closed rather than allowing, which is the intended trade, but it
  means the load has to include the requester and the application.

## Alternatives Considered
1. **ASP.NET Core resource-based authorization only (`IAuthorizationService` with the
   entity as the resource):** keeps the check at the controller, so a second route calling
   the same handler is still unprotected, and the rule would depend on what the controller
   happened to load.
2. **One `IAuthorizationHandler` per action in the API project:** puts the rules in the
   presentation layer, where the Application handlers cannot use them and the tests need
   the ASP.NET pipeline to run.
3. **Attribute-only roles plus more handler `if` statements:** the state this ADR replaces.
   It is how the two rules drifted apart in the first place.
