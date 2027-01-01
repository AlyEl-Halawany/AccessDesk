# Test cases

Every case below was executed. "Automated" names the test that runs it, so a failure is
repeatable; the manual cases were driven by hand through the SPA and are marked as such.

Seeded accounts used throughout: `charlie@accessdesk.dev` / `Employee@123!`,
`alice@accessdesk.dev` / `Manager@123!`, `bob@accessdesk.dev` / `Owner@123!`,
`admin@accessdesk.dev` / `Admin@123!`.

## Sign-in, tokens, second factor

| ID | Case | Preconditions | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- | --- |
| TC-AUTH-01 | A seeded employee signs in | API running, seeded | POST `/api/auth/login` with the employee's credentials | 200 with an access and a refresh token | 200 with both tokens | Pass |
| TC-AUTH-02 | A wrong password is refused | as above | POST with the right address, wrong password | 401 | 401 | Pass |
| TC-AUTH-03 | An unknown address answers the same way as a wrong password | as above | POST with `nobody@accessdesk.dev` | 401, identical shape to TC-AUTH-02 | 401, same body | Pass |
| TC-AUTH-04 | A login with no password is a bad request | as above | POST `{"email": ...}` only | 400 | 400 | Pass |
| TC-AUTH-05 | A login body that is not JSON is not a server error | as above | POST a truncated body | 400 | 400 | Pass |
| TC-AUTH-06 | A login sent as plain text is refused by content type | as above | POST valid JSON with `Content-Type: text/plain` | 415 | 415 | Pass |
| TC-AUTH-07 | A quote in the address never becomes SQL | as above | POST `{"email":"' OR 1=1 --"}` | 401 or 400, never 500 | 401 | Pass |
| TC-AUTH-08 | A refresh token that is not a token is refused | as above | POST `/api/auth/refresh` with `"not-a-token"` | 401 | 401 | Pass |
| TC-AUTH-09 | A tampered access token is refused | a valid token | Flip a payload character, keep the signature, call `/api/auth/me` | 401 | 401 | Pass |
| TC-AUTH-10 | The current-user endpoint needs a token | none | GET `/api/auth/me` with no header | 401 | 401 | Pass |
| TC-AUTH-11 | A wrong second-factor code is refused | signed in | POST `/api/auth/mfa/verify` with `000000` | 400 or 401 | 400 | Pass |

## Authorization and identity boundaries

| ID | Case | Preconditions | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- | --- |
| TC-AUTHZ-01 | No token on a protected read | none | GET `/api/dashboard` | 401 | 401 | Pass |
| TC-AUTHZ-02 | A garbage bearer token | none | GET `/api/dashboard` with `Bearer garbage` | 401 | 401 | Pass |
| TC-AUTHZ-03 | An employee cannot read the audit log | employee signed in | GET `/api/audit-logs` | 403 | 403 | Pass |
| TC-AUTHZ-04 | A security admin can read the audit log | admin signed in | GET `/api/audit-logs` | 200 | 200 | Pass |
| TC-AUTHZ-05 | An employee cannot read the security queue | employee signed in | GET `/api/security/queue` | 403 | 403 | Pass |
| TC-AUTHZ-06 | An employee cannot open review campaigns | employee signed in | GET `/api/reviews` | 403 | 403 | Pass |
| TC-AUTHZ-07 | Only a security admin lists another person's sessions | employee and admin signed in | GET `/api/auth/users/2/sessions` as each | 403 for the employee, 200 for the admin | as expected | Pass |
| TC-AUTHZ-08 | A session id that is not yours is not found | employee signed in | DELETE `/api/auth/sessions/{random guid}` | 404, never 403 | 404 | Pass |
| TC-AUTHZ-09 | Only a security admin resolves a separation-of-duties flag | employee signed in | POST `/api/requests/1/sod-resolve` | 403 | 403 | Pass |
| TC-AUTHZ-10 | Nobody approves their own request | employee signed in | Create a request, then approve it as the requester | 403 or 400 | 403 | Pass |
| TC-AUTHZ-11 | A notification that is not yours is not found | employee signed in | POST `/api/notifications/999999/read` | 404 | 404 | Pass |
| TC-AUTHZ-12 | A cross-origin call from an unlisted host gets no permission header | admin signed in | GET `/api/dashboard` with `Origin: https://evil.example` | no `Access-Control-Allow-Origin` | header absent | Pass |

## Access requests

| ID | Case | Preconditions | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- | --- |
| TC-REQ-01 | The catalogue is readable by an employee | employee signed in | GET `/api/applications` | 200 | 200 | Pass |
| TC-REQ-02 | A request for an application that does not exist | employee signed in | POST `/api/requests` with `applicationId: 99999` | 400 or 404 | 400 | Pass |
| TC-REQ-03 | A negative application id | employee signed in | POST with `applicationId: -1` | 400 or 404 | 400 | Pass |
| TC-REQ-04 | Zero, negative and absurd grant lengths | employee signed in | POST with `durationDays` 0, -5, 100000 | 400 each | 400 each | Pass |
| TC-REQ-05 | The ends of the documented window are accepted | employee signed in | POST with `durationDays` 1 and 365 | 201 each | 201 each | Pass |
| TC-REQ-06 | One day past the window | employee signed in | POST with `durationDays` 366 | 400 | 400 | Pass |
| TC-REQ-07 | An empty or whitespace-only justification | employee signed in | POST with `""` and `"      "` | 400 each | 400 each | Pass |
| TC-REQ-08 | A justification far over any sane length | employee signed in | POST with 20,000 characters | 400 or 413, not stored | 400 | Pass |
| TC-REQ-09 | A level the product does not define | employee signed in | POST with `requestedLevel: "Superuser"` | 400 | 400 | Pass |
| TC-REQ-10 | A grant length sent as text | employee signed in | POST with `durationDays: "ten"` | 400 | 400 | Pass |
| TC-REQ-11 | A body that is not an object | employee signed in | POST `""`, `null`, `[]` | 400 each, no 500 | 400 each | Pass |
| TC-REQ-12 | A request that does not exist | employee signed in | GET `/api/requests/999999` | 404 | 404 | Pass |
| TC-REQ-13 | A page number below one | employee signed in | GET `/api/requests/my?page=0` | 200 or 400, no 500 | 200 | Pass |
| TC-REQ-14 | A negative page size | employee signed in | GET `?pageSize=-1` | 200 or 400, no 500 | 200 | Pass |
| TC-REQ-15 | A page size of one hundred thousand | employee signed in | GET `?pageSize=100000` | bounded response | 200, bounded | Pass |
| TC-REQ-16 | The same request approved twice | employee and manager signed in | Approve, then approve again | second call 400 or 409 | 400 | Pass |
| TC-REQ-17 | The same request cancelled twice | employee signed in | Cancel, then cancel again | second call 400 or 409 | 400 | Pass |
| TC-REQ-18 | A justification in another script | employee signed in | POST Arabic text, then GET the request | text round-trips unchanged | unchanged | Pass |
| TC-REQ-19 | A justification carrying markup | employee signed in | POST `<script>alert('qa')</script> …` | stored and returned as text; no HTML sink in the SPA | returned verbatim; no `dangerouslySetInnerHTML` in `frontend/src` | Pass |

## Applications, campaigns, provisioning, JML

| ID | Case | Preconditions | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- | --- |
| TC-APP-01 | An application without a name | admin signed in | POST `/api/applications` with `name: ""` | 400 | 400 | Pass |
| TC-APP-02 | An application owned by nobody | admin signed in | POST with `ownerId: 99999` | 400 or 404 | 400 | Pass |
| TC-APP-03 | Renaming an application to nothing | admin signed in | PUT `/api/applications/1` with `name: ""` | 400 | 400 | Pass |
| TC-APP-04 | Deleting an application that does not exist | admin signed in | DELETE `/api/applications/999999` | 404 | 404 | Pass |
| TC-REV-01 | A campaign that does not exist | admin signed in | GET `/api/reviews/999999` | 404 | 404 | Pass |
| TC-REV-02 | A bulk decision with no items | admin signed in | POST `/api/reviews/1/items/bulk-decide` with an empty list | 400 or 404 | 400 | Pass |
| TC-REV-03 | A bulk decision on a campaign that does not exist | admin signed in | POST `/api/reviews/999999/items/bulk-decide` | 404 | 404 | Pass |
| TC-REV-04 | A decision on an item that does not exist | admin signed in | POST `/api/reviews/items/999999/decide` | 404 or 400 | 400 | Pass |
| TC-PROV-01 | A provisioning target for an application that does not exist | admin signed in | POST `/api/provisioning/targets` with `applicationId: 99999` | 400 or 404 | 400 | Pass |
| TC-PROV-02 | A provisioning target whose base URL is not a URL | admin signed in | POST with `baseUrl: "not a url at all"` | 400 | 400 | Pass |
| TC-PROV-03 | Disabling a target that does not exist | admin signed in | POST `/api/provisioning/targets/999999/disable` | 404 | 404 | Pass |
| TC-JML-01 | A leaver for a user that does not exist | admin signed in | POST `/api/jml/leaver` with `userId: 999999` | 404 or 400 | 400 | Pass |
| TC-JML-02 | A joiner whose address is already taken | admin signed in | POST `/api/jml/joiner` with an existing address | 400 or 409 | 400 | Pass |
| TC-JML-03 | A joiner whose address is not an address | admin signed in | POST with `email: "not-an-email"` | 400 | **200, account created** | **Fail → DEF-001, fixed, retested Pass** |

## Outbox, leases, replay, audit

| ID | Case | Preconditions | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- | --- |
| TC-OBX-01 | A poison message dead-letters and the replay delivers it | SQLite harness | `OutboxReplayTests` | dead-lettered, then replayed once | failed before DEF-002, passes after | Pass |
| TC-OBX-02 | A second replay of the same message is refused | as above | `OutboxReplayTests` | the status guard refuses it | as expected after DEF-002 | Pass |
| TC-OBX-03 | The documented manual replay statement works | as above | `OutboxReplayTests` | the row is replayed by the statement as written | as expected after DEF-002 | Pass |
| TC-OBX-04 | A message claimed by a processor that died is reclaimed once the lease lapses | as above | `OutboxLeaseRecoveryTests` | reclaimed exactly once, attempt count untouched | as expected after DEF-002 | Pass |
| TC-OBX-05 | Replaying a dead letter that does not exist | admin signed in | POST `/api/outbox/dead-letters/999999/replay` | 404 or 400 | 404 | Pass |
| TC-AUD-01 | The audit chain verifies | admin signed in | GET `/api/audit-logs/verify` | 200, chain valid | 200 | Pass |

## Protocol, headers, health, SPA

| ID | Case | Preconditions | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- | --- |
| TC-HTTP-01 | An unknown route | admin signed in | GET `/api/does-not-exist` | 404 | 404 | Pass |
| TC-HTTP-02 | The wrong method on a known route | none | DELETE `/api/auth/login` | 405 | 405 | Pass |
| TC-HTTP-03 | API responses are not sniffable | admin signed in | GET `/api/dashboard`, read the headers | `X-Content-Type-Options: nosniff`, no `Server` banner | as expected | Pass |
| TC-HTTP-04 | Readiness answers with a status | none | GET `/health/ready` | 200 with a status body | 200 | Pass |
| TC-SPA-01 | The governance workflow end to end | SPA and its fixture API running | `frontend/e2e/governance-workflow.test.mjs` | guard holds, request raised, two approvals, chain visible, admin views render | as expected | Pass |
| TC-SPA-02 | The SPA response carries the security headers | built bundle | `security-headers.test.mjs` | CSP and the rest present | as expected | Pass |
| TC-SPA-03 | The bundle has no inline script the policy would block | built bundle | as above | no inline script | as expected | Pass |
| TC-SPA-04 | The app serves its own type and calls no font host | built bundle | as above | self-hosted | as expected | Pass |
| TC-SPA-05 | The policy allows the built app and nothing more | built bundle | as above | policy matches the bundle | as expected | Pass |

## Suites as a whole

| ID | Case | Steps | Expected | Actual | Result |
| --- | --- | --- | --- | --- | --- |
| TC-SUITE-01 | Unit suite | `dotnet test tests/AccessDesk.UnitTests -c Release` | all pass | 230 passed | Pass |
| TC-SUITE-02 | Integration suite | `dotnet test tests/AccessDesk.IntegrationTests -c Release` | all pass except the engine-specific skips | 191 passed, 7 skipped, 0 failed | Pass |
| TC-SUITE-03 | SPA typecheck and production build | `npm run typecheck && npm run build` | both clean | both clean | Pass |
| TC-SUITE-04 | SPA end-to-end suite | `npm run test:e2e` with the fixture API and the dev server | 5 of 5 pass | 5 of 5 pass | Pass |
| TC-SUITE-05 | Dependency vulnerability gate | `dotnet list AccessDesk.slnx package --vulnerable --include-transitive` | no vulnerable packages | clean after DEF-003 | Pass |
