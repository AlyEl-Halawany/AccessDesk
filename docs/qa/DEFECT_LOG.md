# Defect log

Everything here was found by running the product or its suites. Nothing was invented to make the
log look thorough; where an area was probed and held, it is listed at the bottom with what was
covered.

Severity: **High** means `main` was red or an identity could be created in a broken state;
**Medium** means a real behaviour was wrong but had a narrow trigger; **Low** is cosmetic.

| ID | Severity | Area | Status | Fixed in |
| --- | --- | --- | --- | --- |
| DEF-001 | Medium | JML / joiner | Fixed, retested | `6d1f263` |
| DEF-002 | High | Integration suite / outbox | Fixed, retested | `7b8508a` |
| DEF-003 | High | Dependencies / CI gate | Fixed, retested | `f80686a` |

---

## DEF-001: a joiner is created with an address that is not an address

**Severity:** Medium · **Found by:** TC-JML-03, `QaApiEdgeCases.A_joiner_with_an_address_that_is_not_an_address_is_refused` · **Status:** Fixed, retested

**Steps to reproduce**

1. Sign in as `admin@accessdesk.dev`.
2. `POST /api/jml/joiner` with:

   ```json
   { "firstName": "Bad", "lastName": "Address", "email": "not-an-email", "role": "Employee" }
   ```

**Expected:** 400. The address is the identity: it is the account's user name, the key SCIM
matches a person on, and the address every notification is sent to. An input that is not an
address cannot produce a usable account.

**Actual:** 200, `{"userId": 8, "email": "not-an-email", "message": "Joiner onboarded."}`. The
account was created, added to the Employee role, and an audit entry and a provisioning message
were written for it. ASP.NET Identity's default user validator checks the user name for allowed
characters, and `not-an-email` passes that check; nothing else looked at the shape of the value.

**Impact:** an admin typo ("charlie@", "charlie.accessdesk.dev") silently produces an identity
that cannot receive the welcome mail, cannot be matched by the SCIM target on email, and cannot
sign in with an address anyone knows. It is not a privilege escalation; it is a corrupt record
created without complaint.

**Fix:** `JmlController.Joiner` parses the address with `MailAddress.TryCreate` and requires the
parsed address to equal the trimmed input, so display-name forms are refused too. Commit
`6d1f263`.

**Retest:** the same case now answers 400 and no account is created; the full integration suite
passes, including the existing joiner cases that use valid addresses.

---

## DEF-002: fourteen integration tests failed because the outbox read the wall clock

**Severity:** High (CI red on `main`) · **Found by:** running the integration suite and reading CI run #42 · **Status:** Fixed, retested

**Steps to reproduce**

1. `dotnet test tests/AccessDesk.IntegrationTests -c Release`.
2. Before the fix, on any date after 2026-12-07: 14 failures, 126 passes, 7 skips.

Failing classes: `FailureModes/OutboxReplayTests` (4), `FailureModes/OutboxLeaseRecoveryTests`
(2), `ScimProvisioningTests` (8). Representative message:

```
Expected (StatusAsync(id)) to be OutboxMessageStatus.DeadLettered, but found OutboxMessageStatus.Pending.
Expected cycle.Processed to be greater than 0, but found 0.
```

**Expected:** the outbox and SCIM suites pass, as they did on 2026-12-07.

**Actual:** every test that freezes time at a fixed instant (`Start = 2026-12-07T10:00:00Z`) and
drives `OutboxProcessor` from that clock failed once the real clock moved past it. `EfOutbox.Enqueue`
stamped each row's `NextAttemptAt` from `DateTime.UtcNow`, so a row enqueued during the test was
stamped with the real date and sat in the future relative to the frozen processor. The processor
claimed nothing, correctly, and every assertion downstream of "something was claimed" failed.

**Impact:** `main` was red for reasons unrelated to any change under review, and the failure was
invisible for weeks because the runs in between were documentation-only and the CI path filter
skipped the backend job. It was found when the vulnerability gate (DEF-003) forced the backend job
to run again.

This is a defect in the suite, not in the product: the application's use of the system clock is
correct. The defect is that a test that controls time did not control the clock used to write the
row it then expected to be due.

**Fix:** `EfOutbox` takes a `TimeProvider` (defaulting to `TimeProvider.System`), the container
registers one, and the three suites pass the clock they already move. Commit `7b8508a`.

**Retest:** 191 passed, 7 skipped, 0 failed locally; CI run
[#43](https://github.com/AlyEl-Halawany/AccessDesk/actions/runs/53185210461) green on `main`.

---

## DEF-003: three dependencies with published advisories turned the vulnerability gate red

**Severity:** High (CI red on `main`) · **Found by:** CI run #41 and the gate's own output · **Status:** Fixed, retested

**Steps to reproduce**

1. `dotnet list AccessDesk.slnx package --vulnerable --include-transitive`.
2. Before the fix: three advisories.

```
Microsoft.Extensions.Identity.Core                 10.0.13  High      GHSA-fq9x-gv3c-8fxr  (CVE-2026-133289, ASP.NET Core DoS)
Microsoft.AspNetCore.Identity.EntityFrameworkCore  10.0.13  Moderate  GHSA-47j5-f64q-w7xc  (CVE-2026-136581, ASP.NET Core DoS)
Microsoft.Bcl.Cryptography                          10.0.2  High      GHSA-jhxf-6qff-p2jg  (CVE-2026-128145, .NET DoS)
```

**Expected:** the gate passes, as it did on 2026-12-07.

**Actual:** the advisories were published 2026-12-08 to 2026-12-10, after the last green run. No
code changed; the world did. The gate failed, correctly, and stopped the pipeline before the
build and test steps, which is why DEF-002 stayed hidden behind it.

**Impact:** none in production behaviour yet; the packages are affected by denial-of-service
issues that are fixed in 10.0.16.

**Fix:** every `Microsoft.*` reference moved from 10.0.13 to 10.0.16, and
`Microsoft.Bcl.Cryptography` is now referenced directly at 10.0.16 because
`Microsoft.IdentityModel.Tokens` asks for "10.0.2 or newer" and nothing else raised it. Commit
`f80686a`.

**Retest:** the gate is clean on all six projects; CI run #43 green.

---

## Areas probed with no defect found

Each of these was exercised and answered correctly; the case IDs are in `TEST_CASES.md`.

- **Sign-in and tokens.** Wrong password, unknown address, missing field, malformed JSON, wrong
  content type, a quote in the address, a non-token refresh token, a tampered access token, a
  wrong second-factor code. The unknown-address and wrong-password answers are identical, so the
  endpoint does not enumerate accounts.
- **Authorization.** Anonymous and garbage-token reads, employee-to-admin surfaces, another
  person's sessions, another person's notification, approving your own request, resolving a
  separation-of-duties flag, cross-origin from an unlisted host. Every one refused with the
  status the product documents.
- **Request validation.** Application ids that do not exist or are negative, grant lengths 0, -5,
  366 and 100000, the accepted boundaries 1 and 365, empty and whitespace justifications, a
  20,000-character justification, an undefined access level, a numeric field sent as text, and
  bodies that are empty, `null` or an array. Every one a 400, none a 500.
- **Repeated actions.** Approving twice and cancelling twice are both refused the second time
  rather than applied twice.
- **Text handling.** A justification in Arabic round-trips unchanged; markup is stored and
  returned as text and the SPA has no `dangerouslySetInnerHTML`, so there is no HTML sink for it.
- **List bounds.** Page 0, page size -1 and page size 100000 are bounded or refused, never
  unbounded and never a server error.
- **Applications, campaigns, provisioning.** Empty name, an owner that does not exist, renaming
  to blank, deleting a missing application, a missing campaign, a bulk decision with no items, a
  decision on a missing item, a target for a missing application, a base URL that is not a URL,
  disabling a missing target. All 400 or 404.
- **Outbox and audit.** Replay of a missing dead letter, dead-letter and replay, lease recovery,
  the documented manual replay statement, and the audit chain verification.
- **Protocol and headers.** Unknown route, wrong method, `nosniff` present, no `Server` banner,
  readiness body, CORS refusal for an unlisted origin.
- **SPA.** The governance workflow end to end (guard, request, two approvals, chain, admin
  views), the security headers on the built bundle, no inline script, self-hosted fonts, and a
  policy that matches the bundle.
