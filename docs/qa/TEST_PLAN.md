# Test plan

What the QA pass covered, how it was run, what it proves and what it does not. `docs/TESTING.md`
describes the tiers the suite already has; this plan is about the pass that exercised them and
the API surface around them.

## Purpose

Answer one question honestly: does the product behave when it is run, not when it is read? That
means starting it, driving the API and the SPA, pushing on the edges, and recording what broke.

## Scope

In scope:

- the API surface: every controller, its authentication, its authorization, and its validation;
- the SPA: the governance workflow, the security headers on the built bundle, the sign-in path;
- the existing automated suites, run as they are;
- the CI gates that decide whether `main` is green.

Out of scope for this pass, and why:

| Not covered | Why |
| --- | --- |
| Load, soak and capacity testing | needs a SQL Server and a network shape this pass did not have; the volume tier covers one bulk path, not throughput |
| A penetration test | this is a functional QA pass; `docs/THREAT_MODEL.md` and the authorization specification table carry the security argument |
| Real Entra/Okta, real S3 Object Lock, real SMTP | external services; mocked by design, documented as such in `KNOWN_LIMITATIONS.md` |
| SQL Server-specific behaviour locally | no SQL Server in the QA sandbox; those cases run in CI and are listed as skipped locally (see Environments) |
| Accessibility audit | not attempted; the SPA's screens are keyboard-driven but that was not measured |

## Approach

1. Run what exists: unit, integration and end-to-end suites, unchanged, and record the result.
2. Probe the edges with new automated tests in `QaApiEdgeCases`, so a finding is repeatable
   rather than a screenshot: malformed payloads, out-of-window values, wrong identity, repeated
   actions, non-ASCII and markup text, list bounds, headers, cross-origin.
3. Drive the SPA with Playwright against its fixture API: the governance workflow, the role
   guard, the security headers on the built bundle.
4. Read the CI runs on `main` and treat a red gate as a finding: a gate that fails is a defect in
   the delivery of the product even when no product code is wrong.
5. Fix what is genuinely broken, then re-run the same case and record the retest.

A case that cannot fail is not a case. Every row in `TEST_CASES.md` has an expected result that
the product could plausibly miss, and every row marked automated names the test that checks it.

## Environments

| Environment | What it has | What ran there |
| --- | --- | --- |
| QA sandbox (Linux, 1 vCPU) | .NET SDK 10.0.100, Node 22.24, Chromium via Playwright 1.65; no SQL Server, no Redis | unit suite, integration suite (EF InMemory and SQLite tiers), the new API edge-case suite, the SPA end-to-end suite against its fixture API |
| CI, `ubuntu-latest` | .NET 10.0.x SDK, SQL Server 2022, Redis 7, Node 22 | everything above plus the SQL Server and Redis tiers that skip locally, and the SPA against the real API |

The difference matters and is not glossed over: locally, seven integration cases skip because
they need a real SQL Server or a real Redis. CI runs them, and CI is the environment of record
for those tiers.

## Entry criteria

- `main` builds and its test suites can be run locally.
- The seeded demo accounts sign in.
- A change is only tested once it is on a branch with a clean build.

## Exit criteria

- Unit, integration and end-to-end suites pass in CI on `main`.
- Every case in `TEST_CASES.md` is recorded as pass, or as a defect with a retest.
- No open defect of high or medium severity.
- The QA documents are linked from the README.

## Risks

| Risk | Effect | Handling |
| --- | --- | --- |
| EF InMemory hides engine behaviour (rowversion, real transactions, conditional updates) | a defect that only appears on SQL Server could pass locally | the SQLite and SQL Server tiers exist for this; CI runs the SQL Server tier on every backend change |
| The end-to-end suite drives the SPA against `frontend/e2e/mock-api.mjs` | proves the UI contract, not the wiring to the real API | CI's end-to-end job runs the SPA against the real API and SQL Server; that is the pair of record |
| Fixtures that freeze a clock can expire | the suite goes red for a calendar reason, not a code reason | fixed in DEF-002 by giving the outbox a clock; the rule is now "a frozen clock has to be handed to everything that writes a timestamp" |
| Dependency advisories are published after a pin | the vulnerability gate goes red with no code change | the gate is doing its job; the fix is a version bump, tracked as DEF-003 |
| Rate limits are relaxed in the Testing environment | rate limiting is not exercised by the integration suite | the limiter has its own unit tests; a probe would need the production policy, which the Testing environment deliberately does not use |

## Coverage at a glance

| Area | Cases | Automated in |
| --- | --- | --- |
| Sign-in, tokens, second factor | 11 | `QaApiEdgeCases`, `SecurityBoundaryIntegrationTests`, `MfaIntegrationTests` |
| Authorization and identity boundaries | 12 | `QaApiEdgeCases`, `ResourceAuthorizationIntegrationTests`, `SecurityBoundaryIntegrationTests` |
| Access requests: creation, approval, cancellation | 19 | `QaApiEdgeCases`, `GovernanceWorkflowIntegrationTests` |
| Applications, campaigns, provisioning, JML | 14 | `QaApiEdgeCases`, `ScimProvisioningTests`, `RoleChangeDecisionTests` |
| Outbox, leases, replay, audit chain | 6 | `QaApiEdgeCases`, `OutboxReplayTests`, `OutboxLeaseRecoveryTests`, `AuditIntegrityIntegrationTests` |
| HTTP protocol, headers, CORS, health, SPA | 9 | `QaApiEdgeCases`, `frontend/e2e` |
| The suites as a whole | 5 | `dotnet test`, `npm run build`, `dotnet list package --vulnerable` |

The 58 automated edge cases are one class, `QaApiEdgeCases` in the integration project, so a
failure names the case rather than a script someone has to find.

`TEST_CASES.md` is the itemised list; `DEFECT_LOG.md` is what running them found.
