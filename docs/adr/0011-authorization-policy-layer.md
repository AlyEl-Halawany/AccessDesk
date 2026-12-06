# ADR 0011: A Policy Layer for Authorization, Above Inline Role Checks

- **Status:** Proposed. **Not implemented.** This record exists so the decision is not silently
  assumed to have been taken. Authorization today is role attributes plus checks inside handlers,
  as described under Context.
- **Date:** 2026-12-07

## Context

Authorization in the current code is three separate things that happen to agree:

1. **Coarse role gates** on controllers: `[Authorize(Roles = "Manager,AppOwner")]` on approve and
   reject, `SecurityAdmin` on audit, JML, SoD rules and review campaigns, plain `[Authorize]`
   everywhere else.
2. **Resource checks inside handlers**: the approver must be the requester's manager for the
   manager step and the application's owner for the owner step; a canceller must be the
   requester; a review decision must be about the decider's own report.
3. **Domain guards**: `ApproveByManager`, `ApproveByOwner`, `Reject` and `ResolveSodConflict`
   throw `DomainAuthorizationException` on self-approval.

The rules are not wrong. The problem is where they live.

- **A role attribute cannot express ownership.** `[Authorize(Roles = "AppOwner")]` says the
  caller owns *some* application. The decision that matters is in the handler, one screen away
  from the attribute that appears to be the check. An endpoint added without the handler check is
  authorized by role alone and reads as if it were protected.
- **The stage is a property of the request, not of the caller.** Which approval step applies is
  derived from `request.Status`; deriving it from `User.IsInRole` produced a real defect where an
  approver who was both manager and owner dead-ended requests in `PendingOwner`. That knowledge
  is now a comment in `ApproveRequestHandler`, not a rule anyone can read in one place.
- **The same rule is written several times.** Approve, reject and cancel each re-derive "is this
  the right stage, is this the right person" with slightly different code.
- **Nothing enumerates the answers.** "Who can approve this request" has no single call site, so
  it has no single test.

## Decision (proposed, not implemented)

Introduce an explicit policy object that answers the ownership question for a resource, and keep
the domain guard as the backstop rather than the primary check.

```csharp
public interface IAccessPolicy
{
    AccessDecision CanDecide(AccessRequest request, int userId);
    AccessDecision CanCancel(AccessRequest request, int userId);
    AccessDecision CanResolveSodConflict(AccessRequest request, int userId);
}

public sealed record AccessDecision(bool Allowed, string? Reason);
```

- Handlers call the policy instead of re-deriving the rule. The controller keeps the coarse role
  gate as a cheap first filter.
- The decision carries the reason, so the refusal message is produced in one place instead of
  being written per handler.
- The policy is a pure function over the request and the user id, so it is testable without an
  HTTP pipeline, a database or a token.
- Domain guards stay. A policy that says yes and a domain guard that throws is a bug in the
  policy, and it fails closed.

## Alternatives considered

1. **Keep inline checks.** Cheapest now, and it is what the code does. Rejected as the end state:
   correctness depends on every future endpoint author remembering a check that no compiler,
   test or reviewer is looking for.
2. **ASP.NET Core resource-based authorization** (`IAuthorizationHandler` +
   `AuthorizationService.AuthorizeAsync`). Idiomatic, and it moves the decision to the framework's
   pipeline. Rejected as the primary shape because it needs the resource loaded before the
   handler runs, which means the query moves into the authorization path, and because it is
   harder to call from a background worker or an outbox handler, which also need the same rule.
3. **A declarative attribute carrying the rule** (`[RequireOwnership("Application.OwnerId")]`).
   Rejected: string-based rules are unverifiable at compile time and the interesting cases are
   not attribute-shaped (the step depends on status).
4. **An external policy engine (OPA, Cedar, AuthZed).** The right answer for a platform with
   dozens of resources and a compliance team that wants to read the policies. Rejected here: a
   new deployable and a new failure mode for four roles and one resource type.
5. **Ownership filters in the query layer only** (return only what the caller may see, and treat
   "found" as "authorized"). Good for list endpoints, insufficient for decisions: the approval
   rule is not a visibility rule.
6. **Role matrix in configuration.** Rejected: it cannot express "this manager, of this
   employee".

## Consequences of the current state (what this ADR costs today)

- Authorization correctness is per-endpoint. `SecurityBoundaryIntegrationTests` covers the
  endpoints that exist (horizontal escalation, vertical escalation, self-approval); a new
  endpoint is uncovered until someone writes its test.
- The refusal messages differ between approve, reject and cancel for the same underlying rule.
- The role attribute on a controller reads as the authorization decision, which invites a
  reviewer to stop reading there.

## Consequences if adopted

- **Positive.** One place to read and one place to test the rule that actually matters.
- **Positive.** Background and outbox paths can use the same policy as the API.
- **Negative.** An extra indirection between the controller and the entity, and a policy that
  must be kept in step with the domain guard it duplicates on purpose.
- **Negative.** Migration touches every handler that decides something, which is why it has not
  been done as part of a documentation pass.
