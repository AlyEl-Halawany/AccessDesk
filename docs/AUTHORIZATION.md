# Resource-Level Authorization

AccessDesk used to answer one question - does this caller hold the Manager role - and then act on
whatever resource id arrived in the route. Role membership is a property of the caller, not of the
caller's relationship to the row, so a manager could approve a stranger's request and an owner
could act on an application they had nothing to do with.

Authorization is now a question about a specific principal and a specific resource, answered in one
place.

## The model

| Piece | What it is |
| --- | --- |
| `AccessPrincipal` | The caller: a user id and the roles held when the request was authenticated. Built once per request in `AccessPrincipalFactory`; built directly in tests. |
| `AccessRequestResource`, `ApplicationResource`, `ReviewItemResource`, `AuditRecordResource`, `GlobalResource` | Immutable snapshots of the facts a rule reads. Never EF entities, so a decision cannot start depending on how a query happened to load a graph. |
| `IAccessRequirement` | One narrow condition: the principal is the requester's direct manager, the application's owner, the assigned reviewer, not the requester, a security administrator, and so on. Pure functions: no clock, no I/O, no ambient state. A requirement handed a resource it does not recognise denies. |
| `AccessPolicy` | A named rule made of named paths. Each path is an ordered list of requirements that must all hold; a policy is satisfied when any one path is. |
| `AccessAuthorization` | Evaluates a policy. Fails closed on an anonymous caller, a resource that was not loaded, or an action with no rule. When several paths are available it reports the denial from the path that got furthest, so the caller hears the most specific reason. |
| `AccessDecision` | The verdict: allowed, which path matched, the denial reason, the denial kind, and whether an administrative override was used. |
| `AccessPolicyCatalog` | The single file where the product's rules are written. |

A decision is a pure function of the principal and the resource facts. That is why the whole rule
set can be asserted in a table with no web host and no database.

The path from submission to grant, including the two separation-of-duties outcomes:

![Approval and separation of duties](diagrams/approval.png)

## The rules

Every `AccessAction` has exactly one policy; a test fails if one is missing.

| Action | Who may do it |
| --- | --- |
| `ApproveRequest`, `RejectRequest` | The requester's **direct manager**, at the manager step; the **owner of the requested application**, at the owner step. Never the requester. |
| `CancelRequest` | The employee who submitted the request, and nobody else. |
| `ViewRequest` | The requester, their direct manager, the application's owner, a security administrator. |
| `DecideReviewItem` | The manager the item was **assigned to**; or a security administrator, through the override path, for an item assigned to somebody else. Never for your own access. Not once it is decided. |
| `ResolveSodConflict` | A security administrator, through the override path, for a **flagged** request that is not their own. |
| `ManageApplication` | A security administrator. |
| `ReadAuditLog` | A security administrator. |
| `ViewReviewQueue` | Managers and security administrators. |
| `ViewReviewCampaigns`, `StartReviewCampaign`, `ManageSodRules`, `RunJmlOperation`, `AdministerSessions` | Security administrators. |

Two properties are worth stating separately, because they are what the change is for:

- **The step belongs to the request, not to the caller's roles.** A principal who is both the
  requester's manager and the application's owner approves the manager step, and then approves the
  owner step once the request has moved there. The handler takes the step from the policy path that
  matched.
- **The override is a path, not a role.** A security administrator reaches the review-item decision
  and the separation-of-duties resolution through a named path that marks the decision as an
  override, and the audit entry records it as an administrative override. The override does **not**
  reach approval or rejection: an administrator cannot approve a request, and a test fails if a
  later change adds an override to approval, rejection or application management.

## Where it is enforced

- **Command handlers** authorize the row they just loaded, before they transition it. Approve,
  reject and cancel are reached only through their handlers, so no route can skip the check by
  passing an id that was never authorized.
- **Read paths** authorize the row before returning it. A caller who may not see a request is
  answered exactly like a caller asking about a request that does not exist, so the endpoint cannot
  be used to confirm that an id is real.
- **Route gates** are generated from `AccessPolicy.EligibleRoles`, so the coarse "may this caller
  reach the route" filter admits exactly the roles that could satisfy the rule behind it. A
  controller cannot widen a route by editing an attribute, and a rule cannot narrow without its
  route narrowing too.

Nothing in `src/` compares a role claim or a role name any more: `grep -rn IsInRole src/` returns
nothing.

## The two kinds of refusal

`AccessDenialKind.NotPermitted` - the caller has no standing on this resource. The API answers
**403**.

`AccessDenialKind.RuleViolation` - the caller is asking for something the workflow forbids whoever
asks: approving your own request, withdrawing somebody else's, acting on a request that is no
longer waiting on anyone, re-deciding a decided review item. The API answers **400** with the rule's
own sentence, because the useful thing to tell the caller is what the rule is.

This split keeps the existing contract: those rule violations answered 400 before this change and
still do, and the SPA shows its own generic message on a refused approval either way.

## Rules that were guessed at

The product intent was not recorded for these. Each is a choice, and each is a small change.

1. **Application owners hold no write capability on the application record.** The brief says an
   owner may only act on applications they own. Today owners cannot create, change or retire an
   application at all - that is security-administrator work - so the ownership rule is enforced
   where owners do act: approving and rejecting requests for their application, and seeing those
   requests. Granting owners a write path would be a new privilege, and an authorization change is
   the wrong place to hand one out quietly.
2. **Direct reports only, one level.** A skip-level manager cannot approve. `ApplicationUser` has a
   single `ManagerId` and the brief says "direct reports", so the reporting chain is not walked.
3. **A security administrator's override does not reach approval or rejection.** Approval is a
   two-party business decision; an administrator who could approve would make the self-approval and
   separation-of-duties guarantees meaningless. The administrator keeps an override exactly where
   the product already gave one - the review decision and the SoD resolution - which were implicit
   before this change and are named, narrow and audited now.
4. **A reviewer who loses the Manager role can no longer decide their review items.** The role
   requirement was on the route before this change; it is now in the rule. Keeping it means an
   access-review campaign cannot be finished by someone whose role was removed mid-campaign.
5. **Request visibility is requester, direct manager, application owner, security administrator.**
   That is what the previous query handler meant; it is now stated once instead of being split
   between a controller flag and a handler comparison.

## What this does not prove

- The rules are proved against EF Core InMemory and against a table of resource snapshots. Nothing
  here is proved against SQL Server, and no authorization test exercises a role change concurrent
  with a decision.
- A principal is built from the access token, so a role removed from a user takes effect when their
  token expires (15 minutes) unless `TokenVersion` is bumped. That is the existing identity model,
  not something this layer fixes; see `docs/IDENTITY_AND_SESSIONS.md`.
- The SPA does not surface the more specific refusal messages yet: it shows one generic sentence
  when an approval is refused. That was already true before this change.
- `ReadAuditLog` is decided per record, but the rule is still "security administrator only". The
  resource exists so a narrower rule ("a person may read the records about their own access") has
  somewhere to live; no such rule exists today.
- Nothing here changes what a role means for authentication, sessions or the frontend route guards.
