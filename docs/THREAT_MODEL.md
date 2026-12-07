# Threat model

This is specific to how AccessDesk is built: an ASP.NET Core API holding short-lived JWTs, a
React SPA storing them in `localStorage`, SQL Server as the only durable store, and Redis as the
coordination point for revocation, rate limiting and audit sequencing. It names the assets, the
boundaries, and the threats that the actual surfaces make possible, and says what mitigates each
and what is left over.

It is not a STRIDE worksheet. Categories are the surfaces an attacker can reach.

## Scope

In scope: the HTTP API, the SPA, the SQL Server schema and its access paths, the Redis keyspace,
the outbox and its handlers, the audit chain, and the operational interfaces (`/health/*`,
`/metrics`, the database itself).

Out of scope, and not mitigated by anything here: host and container hardening, network
segmentation, TLS termination and certificate management, secret-manager compromise, backup
confidentiality and restore drills, physical access, and denial of service below the application
layer. Supply chain is limited to `dotnet list package --vulnerable` in CI.

## Assets

| Asset | Why it matters | Where it lives |
| --- | --- | --- |
| Grants (who has what access, until when) | The product's actual output; wrong grants are the failure the platform exists to prevent | `AccessRequests`, `Applications`, `AccessReviewItems` |
| Approval decisions and their evidence | An approval that cannot be evidenced is not a control | `AuditLogs` (hash-chained) |
| Refresh tokens | Long-lived bearer credentials; a stolen one is an account | `RefreshTokens` as SHA-256 digests |
| Access tokens | 15-minute bearer credentials | client `localStorage`, in flight |
| Password hashes and authenticator keys | Offline-crackable material; TOTP seeds are second factors | `AspNetUsers` (Identity) |
| Signing key | Forges any token for any user and any role | `Jwt:Secret` in configuration |
| Session and revocation state | Decides whether a token still works | `UserSessions`, Redis `auth:*` |
| Audit chain integrity | The reason anyone believes the audit log | `AuditLogs.SequenceNumber` + hashes |
| The outbox | A queued side effect: sending mail, writing notifications | `OutboxMessages`, `OutboxDeliveryReceipts` |

## Trust boundaries

| # | Boundary | What crosses it | Trust assumption |
| --- | --- | --- | --- |
| B1 | Browser to API | Credentials, JWTs, request bodies, `X-Correlation-Id` | Nothing in the request is trustworthy except the signature on the token |
| B2 | API to SQL Server | Queries, transactions, audit rows | The connection is trusted; a DBA is outside the application's threat boundary but inside the data's |
| B3 | API to Redis | Versions, session markers, counters, the chain lock | **The store is an authorization input.** Whoever can write it can change an authorization decision |
| B4 | API to SMTP relay | Message bodies, recipient addresses | The relay is untrusted and may be absent; a failure must not corrupt governance state |
| B5 | API to OIDC provider | Metadata, JWKS, id tokens | The provider is trusted to sign; its claims are not trusted to authorize |
| B6 | Operator to `/health`, `/metrics`, database | Operational state | Anonymous by design; the database is privileged |
| B7 | SPA (nginx) to API (proxy) | All browser traffic in the Compose deployment | The proxy terminates the client's identity; `RemoteIpAddress` is the proxy's |

## Threats

### Sign-in

**T1. Password guessing against `POST /api/auth/login`.**
Mitigated by PBKDF2 hashing (Identity), a 5-failure lockout for 5 minutes, and a 5/min per-partition
`login` rate limit that fails closed when the store is unreachable. Residual: the partition key is
`RemoteIpAddress`, which behind the Compose nginx proxy is the proxy's address for every user
(B7), so the budget is shared and one client can exhaust it for everyone. There is no
`ForwardedHeaders` middleware, so a real deployment behind a load balancer has the same problem
unless it is added. No CAPTCHA, no IP reputation, no distributed credential-stuffing defence.

**T2. Second-factor bypass or replay.**
Mitigated by: the challenge being a 32-byte handle held in shared state with a 5-minute TTL and
redeemed with a compare-and-delete, so it works once on any instance; the accepted TOTP time step
being recorded with `SetStringIfAbsentAsync`, so the same six digits cannot be used twice
anywhere; the mock factor throwing at resolution time in Production, because a mock factor that
looks like one is worse than none. Residual: recovery codes are not exposed, so a lost
authenticator is a support ticket; there is no step-up for individual actions; and the OIDC path
does not interpret `amr` or conditional-access claims, so "the provider already applied MFA" is
an assumption nobody checks.

**T3. Token confusion or account takeover at the OIDC seam.**
The provider is trusted to authenticate and not to authorize: roles in the id token are read but
never mapped to local roles, so a tenant administrator cannot grant `SecurityAdmin` here.
Residual, both concrete:
- Audience is validated but token type is not. An access token minted by the same provider for
  the same `ClientId` would pass validation. Constrain `ValidTypes` when binding to a tenant.
- Account linking falls back to email when the subject is unknown, so an existing local account
  whose email matches an unverified claim is linked to that subject with no administrator in the
  loop. Acceptable only where the tenant guarantees `email` is verified.
- No `nonce`, no PKCE, no code exchange: a captured id token can be replayed against
  `POST /api/auth/external` until it expires.

**T4. Denial of service on sign-in.**
Sign-in depends on Redis (rate limiting and the MFA challenge store) and on SQL. Either being
down stops new sessions. This is a deliberate availability trade, not an oversight; it is
recorded in `docs/FAILURE_MODES.md`.

### Tokens and sessions

**T5. Access-token theft from the browser.**
Tokens, including the refresh token, are in `localStorage`, so any script running in the SPA's
origin can read them. Mitigated by a 15-minute access-token lifetime, a `sid` claim that a single
session revocation invalidates immediately, and the `tv` claim that an account-wide revocation
invalidates. Residual: the API sets `Content-Security-Policy`, `X-Frame-Options: DENY` and
`X-Content-Type-Options` on its own responses, but the SPA is served by `frontend/nginx.conf`,
which sets **no** security headers. In the Compose deployment the HTML that holds the tokens is
served without a CSP. `localStorage` over `sessionStorage`, and no `HttpOnly` cookie, is the
single largest XSS exposure in the system.

**T6. Refresh-token replay.**
Mitigated by rotation as a conditional update on `RefreshToken.Version`, reuse detection that
ends every session of the account and raises `TokenVersion`, and an audited
`Security.RefreshTokenReuseDetected` row committed with the revocations. A token revoked without
being replaced is classified as a stale client rather than an attack, so a sign-out does not
trigger a lockdown. Residual: the response needs Redis to complete (see `docs/FAILURE_MODES.md`
entry 8), and an attacker who holds a token can deliberately trigger the lockdown as a denial of
service against the user.

**T7. Session that outlives its authority.**
Each sign-in creates one `UserSession` with an absolute expiry that does not slide on refresh;
`sid` ties access tokens to it. Ending a session publishes a `revoked` marker before the rows
commit, so a failure cannot report "ended" when it is not. Residual: the leaver path
(`JmlController.Leaver`) revokes the session rows but does not publish the session markers, and
relies on a post-commit version bump to close the gap. If that call fails, existing access tokens
keep working for up to 15 minutes.

**T8. Signing-key compromise.**
HS256 with a single symmetric key means anyone holding it can mint a token for any user with any
role and any `tv`. Mitigated by refusing to start with a key under 32 bytes and by keeping it out
of the repository. Residual: there is no `kid`, no dual-key verification window and no documented
rotation drill that avoids logging everyone out; the runbook's rotation procedure invalidates all
outstanding tokens at once.

### Shared state (B3)

**T9. Redis is an authorization input with no authorization of its own.**
This is the sharpest boundary in the design and it deserves stating plainly. Writing to Redis
lets an attacker:

| Key written | Effect |
| --- | --- |
| `auth:token-version:{userId}` set low | re-enables access tokens that were revoked, until the key expires (24 h) or is deleted |
| `auth:session:{id}` set `active` | keeps a revoked session's access tokens valid for the token lifetime |
| `audit:chain-lock` held | blocks every governance write in the deployment (fail-closed), a denial of service on audit-bearing writes |
| `mfa:challenge:{id}` written | issues a challenge the attacker can redeem with a code they control, if they also know a password |
| `ratelimit:*` deleted | restores a fresh budget for credential guessing |

Mitigation: the Redis instance is not exposed to the internet and, in the Compose file, is on the
internal network with a published port and **no `requirepass`**. A production deployment must
bind it to a private network, authenticate it, and treat write access as equivalent to a
privileged database account. Nothing in the application can distinguish a value it wrote from a
value an operator wrote.

**T10. Revocation state silently lost.**
Covered by design: a missing entry falls back to SQL, so eviction costs a query, not a missed
revocation. The failure mode that remains is a *wrong* entry, not a missing one (T9).

### Decisions and approval

**T11. Self-approval and role confusion.**
Mitigated in three places: the handler rejects `RequesterId == ApproverId` and checks that the
approver is the requester's manager for the manager step and the application's owner for the
owner step; the domain methods (`ApproveByManager`, `ApproveByOwner`, `Reject`,
`ResolveSodConflict`) throw `DomainAuthorizationException` on self-approval; and the approval
stage is derived from `request.Status`, not from the caller's roles, so an approver who is both
manager and owner can complete both steps instead of dead-ending the request. Evidence:
`SecurityBoundaryIntegrationTests`, `ApprovalHandlerTests` (including the dual-role case).

**T12. Two decisions racing on one request.**
Mitigated by `rowversion` optimistic concurrency: the second writer gets `DbUpdateConcurrencyException`
and the client a 409, and its audit row rolls back with its transaction, so there is exactly one
decision record. Residual: proven only against SQL Server; a provider that ignores the
concurrency token would let the second write overwrite the first.

**T13. SoD rules bypassed.**
Rules are evaluated at submission against the requester's existing access, and a blocking rule
rejects the request with an audited `AccessRequest.BlockedBySoD` row and a security-admin
notification; a non-blocking rule flags the request for SecurityAdmin resolution. Residual: the
check is a point-in-time evaluation at submit. A rule added after a grant exists does not
retroactively revoke it, and two grants that individually pass can combine into a conflict if the
rule table does not describe the pair. Access reviews are the compensating control, which means
detection depends on someone running a campaign.

### Audit

**T14. Rewriting the audit chain.**
Mitigated by SHA-256 chaining (`SequenceNumber`, `PreviousHash`, `RecordHash`), a unique index on
`SequenceNumber`, an append-only guard in `AccessDeskDbContext` that throws on any `Modified` or
`Deleted` audit entry, and `GET /api/audit-logs/verify` which reports the first broken link.
Residual, and it is the honest limit of the design: a DBA who can write to `AuditLogs` can rewrite
the whole chain from `GENESIS` and recompute every hash, and nothing off-box contradicts it. There
is no WORM sink and no SIEM shipping. `AuditLogChainInitializer` is the only code path that
issues an `UPDATE` against `AuditLogs` (a one-time backfill for pre-chain rows) and it runs at
startup, before the instance serves traffic; it is also the one path that bypasses the append-only
guard, so it must never be run concurrently on two instances.

**T15. Suppressing an audit row by making the write fail.**
Because the audit row commits in the same transaction as the state change, there is no state in
which a governance change is durable and its audit record is not. The inverse is possible: block
the audit path (T9, or Redis being down) and the governance write fails too. A successful MFA
sign-in behaves the same way: `MfaService.CompleteAsync` hands the `Security.MfaSucceeded` row to
the session's own save, so a session cannot exist without it. The remaining gap is narrower: a
failed second-factor attempt writes its own row in its own save, so a failure there loses the
record of the failed attempt, not of a session.

**T16. Unaudited mutation through recovery paths.**
Replaying a dead letter through `POST /api/outbox/dead-letters/{id}/replay` is audited: the reset
and the `OutboxDeadLetterReplayed` row commit together and name the principal. The manual `UPDATE`
kept in `docs/RUNBOOK.md` for when the API is down is not audited, and neither is any other manual
SQL repair. Nothing in the system prevents it; the compensating control is that these are operator
actions under change control, not application behaviour.

### Outbox and delivery

**T17. The outbox table as a mail-sending primitive.**
Anyone who can insert a row can cause the platform to send mail: `EmailDispatchRequested` carries
recipient, subject and HTML body, and the handler deserializes it and sends it. The serializer
rejects unknown event types at enqueue time, and a payload that does not match its type is
rejected at deserialize time, but a well-formed forged row is indistinguishable from a real one.
This makes `OutboxMessages` a privileged table, on the same footing as the signing key: database
write access is the ability to send mail as AccessDesk. The same applies to deleting a delivery
receipt and flipping a processed row back to `Pending`, which repeats the side effect.

**T18. Poison message as a denial of service.**
A message that always throws burns its attempt budget and dead-letters, which degrades readiness
and stops nothing else. It cannot block the queue: each message is processed in its own scope and
the processor moves on. Residual: a burst of poison messages degrades readiness for the whole
instance until they are cleared, and clearing them is manual.

### Data access

**T19. Horizontal and vertical escalation.**
Mitigated by role gates on controllers, resource checks in handlers (a request is visible to its
requester, their manager, the application owner and SecurityAdmin; only the requester can cancel),
and negative tests (`SecurityBoundaryIntegrationTests`, `ApiIntegrationTests`). Every route gate
and resource check now comes from one policy catalogue, so a new endpoint cannot be added without
naming its policy, and the coarse gate cannot drift from the resource rule (ADR 0011). Residual:
the rules are proved against EF InMemory and resource snapshots, not SQL Server, and no test
exercises a role change concurrent with a decision.

**T20. Unbounded work on an authenticated endpoint.**
`GET /api/audit-logs/verify` loads every audit row into memory and walks it. It is
SecurityAdmin-only and rate limited by the global policy, so the blast radius is an
administrator, but on a large chain it is a memory spike and a slow request, and there is no
incremental or streaming verification.

**T21. Personal data in logs.**
Serilog writes structured logs to the console and to `logs/accessdesk-<date>.log`. Both sinks are
wrapped in `RedactingSink`, which rewrites the rendered message and the structured properties
before they leave the process: email addresses (in the message text as well as in properties
named for them), bearer tokens, JWTs, passwords and other credential pairs, authenticator secrets
and personal-name properties are replaced with a mask. What reaches a sink is user ids,
correlation ids, route templates and event types. The redactor is unit-tested
(`SensitiveDataRedactorTests`), including the case where a secret is embedded in a template
argument rather than a property.

That is a filter on known shapes, not a proof: a field logged in a novel format, or a name under
a property the redactor does not know, still gets through, so log contents are reviewed when a
handler is added. There is still no log retention policy and no access control on the log file
beyond the filesystem.

## What I would add before calling this production

1. A decision on where tokens live. The SPA now serves a CSP, `X-Frame-Options`, HSTS and the
   rest, but `style-src` still needs `unsafe-inline` for the app's style attributes, and tokens in
   `localStorage` remain readable by any script that gets a foothold.
2. A written rule that the trusted-proxy list is configuration. `ForwardedHeaders` is wired with
   an explicit `ReverseProxy` section, and its fallback trusts loopback plus the private ranges;
   a deployment that terminates TLS elsewhere has to set it.
3. Redis authentication, private networking and a written rule that write access to it is
   privileged access.
4. `ValidTypes` on the OIDC validation and a verified-email requirement before linking.
5. An external audit sink (WORM storage or SIEM) with its own integrity story, which is the only
   thing that answers T14.
6. SQL Server-backed tests for the authorization rules, so T19 stops resting on an in-memory
   provider and resource snapshots alone.ers on the SPA (CSP without `unsafe-inline`, `X-Frame-Options`, HSTS) and a
   decision on where tokens live. `localStorage` plus no CSP on the document is the weakest point
   in the browser story.
2. `ForwardedHeaders` plus a trusted-proxy list, so rate-limit partitions and session IPs are the
   client's, not the proxy's.
3. Redis authentication, private networking and a written rule that write access to it is
   privileged access.
4. `ValidTypes` on the OIDC validation and a verified-email requirement before linking.
5. An external audit sink (WORM storage or SIEM) with its own integrity story, which is the only
   thing that answers T14.
6. The authorization policy layer in ADR 0011, so T19 stops depending on memory.
