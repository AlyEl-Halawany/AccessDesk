# Security Threat Model (STRIDE)

This threat model focuses on AccessDesk's authentication, access request, two-stage approval, Separation of Duties (SoD), JML lifecycle, and audit-logging flows.

## Trust Boundaries

1. **Browser SPA → API (`HTTPS` / JWT Bearer):** Untrusted client input; all authentication, validation, and resource authorization must execute on the server.
2. **API → SQL Server (`EF Core`):** Trusted application connection; privileged database administrators sit outside the application threat boundary.
3. **API → SMTP Relay (`MailKit`):** Untrusted/degradable external transport; email dispatch failures must not corrupt governance state.

## STRIDE Analysis

| Threat Category | Threat Scenario | Existing Mitigation in AccessDesk | Residual Risk / Production Gap |
|---|---|---|---|
| **Spoofing** | Attacker replays an active employee's JWT after termination (`Leaver`) or stolen refresh token. | Short-lived JWTs (15m), SHA-256 hashed refresh rotation with reuse detection, `TokenVersion` (`tv` claim) validated against `ITokenRevocationStore` (immediate revocation on Leaver/reuse/logout). | `TokenRevocationStore` is process-local memory; multi-instance horizontal scaling requires Redis/distributed cache. |
| **Spoofing** | Brute-force password guessing on `/api/auth/login`. | ASP.NET Core Identity PBKDF2 hashing + 5-failure lockout + IP-based rate limit (`5/min` on login, `15/min` on refresh). | Distributed credential-stuffing across many IPs needs WAF/CAPTCHA or OIDC MFA via `IExternalIdentityProvider`. |
| **Tampering** | Altering, deleting, or reordering historical `AuditLogs` rows. | `GET`-only API, `IAuditLogRepository` add/search-only contract, `AccessDeskDbContext` rejects `Modified`/`Deleted`, SHA-256 hash chaining (`SequenceNumber`, `PreviousHash`, `RecordHash`), and `GET /api/audit-logs/verify`. | A malicious DBA with direct SQL write access can rewrite the entire chain from `GENESIS`; production requires external WORM/SIEM shipping. |
| **Tampering** | Concurrent manager/owner approvals overwriting each other. | SQL Server `rowversion` optimistic concurrency on `AccessRequest` returning HTTP `409 Conflict`, plus `IUnitOfWork` transactions around transitions and audit writes. | Callers must reload and retry on `409 Conflict`. |
| **Repudiation** | Approver denies approving or rejecting a high-privilege request. | Every state transition atomically writes an `AuditLog` entry capturing actor ID, old/new state, outcome, UTC timestamp, details, and `X-Correlation-Id`. | Actor attribution relies on Identity authentication; production should require corporate SSO + MFA. |
| **Information Disclosure** | IDOR: Employee reads or cancels another employee's access request. | `GetRequestByIdQuery` restricts access to requester, assigned manager, app owner, or `SecurityAdmin`; `CancelRequestHandler` enforces `RequesterId == CurrentUserId`. | Verified by horizontal privilege-escalation integration tests. |
| **Information Disclosure** | Stack traces, JWT secrets, or tokens leaked in logs/responses. | `GlobalExceptionMiddleware` emits sanitized RFC 7807 `ProblemDetails`; `Cache-Control: no-store` on `/api/auth/*`; `RefreshToken` stores SHA-256 digests only. | Dev demo accounts exist in `DatabaseSeeder` (gated strictly to `Development` environment). |
| **Denial of Service** | Flood of request submissions or auth calls; poison grant crashing `AccessExpiryService`. | Per-IP and per-user rate limiters (`login`, `auth-refresh`, `api-write`, global); `AccessExpiryService` isolates per-item failures with bounded retries (3 attempts). | In-memory rate limiting is per-instance; clustered deployments should front with API gateway / Redis rate limits. |
| **Elevation of Privilege** | Employee calls admin endpoints, or manager/owner self-approves own request. | `[Authorize(Roles = ...)]` policies on controllers; resource-aware checks in handlers (`Requester.ManagerId == ApproverId`, `Application.OwnerId == ApproverId`); domain guards prohibit `approverId == RequesterId` and self-SoD-clearance. | Covered by unit and integration negative authorization tests. |
