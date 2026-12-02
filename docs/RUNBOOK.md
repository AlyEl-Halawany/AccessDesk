# Operations Runbook

## 1. Local Startup

### Database & Secrets
1. Copy `src/AccessDesk.Api/appsettings.Development.example.json` to `src/AccessDesk.Api/appsettings.Development.json` (git-ignored) and set `ConnectionStrings:DefaultConnection`.
2. Configure a local JWT signing key (>= 32 characters):
   ```powershell
   dotnet user-secrets init --project src/AccessDesk.Api
   dotnet user-secrets set "Jwt:Secret" "Replace-With-Local-32-Plus-Char-Key!" --project src/AccessDesk.Api
   ```
3. Apply migrations and start the API (`http://localhost:5201`):
   ```powershell
   dotnet ef database update --project src/AccessDesk.Infrastructure --startup-project src/AccessDesk.Api
   dotnet run --project src/AccessDesk.Api --launch-profile http
   ```
4. Start the frontend (`http://localhost:5173`):
   ```powershell
   cd frontend
   npm ci
   npm run dev
   ```

## 2. Health Checks & Metrics Endpoints
- **Liveness:** `GET /health/live` — verifies process responsiveness (`self`).
- **Readiness:** `GET /health/ready` — checks SQL Server (`CanConnectAsync`), `AccessExpiryService` last cycle status, and SMTP relay connectivity (`Degraded` if MailHog/SMTP is down; does not block governance workflows).
- **Prometheus Metrics:** `GET /metrics` — exposes `accessdesk_http_requests_total`, `accessdesk_http_requests_errors_total`, `accessdesk_http_request_duration_ms_sum`, and `accessdesk_requests_*` / `accessdesk_sod_*` / `accessdesk_expiry_*` counters.

## 3. Common Governance Operations
- **Adding a new application:** Sign in as `SecurityAdmin` → open **Applications & SoD** (`/applications`) → submit name, description, and an active owner (`AppOwner`). All changes emit `Application.Created` / `Application.Updated` audit records.
- **Adding a Separation of Duties (SoD) rule:** Sign in as `SecurityAdmin` → `/applications` (or `POST /api/sod-conflicts`) → pair two distinct `(ApplicationId, AccessLevel)` tuples, describe the risk, and choose `Blocking` (auto-rejects) vs `Flag for Review` (routes to SecurityAdmin resolution queue).
- **Verifying audit log integrity:** Sign in as `SecurityAdmin` → **Audit Log** (`/audit-logs`) → click **Verify Hash Chain** (or `GET /api/audit-logs/verify`). Any modified, deleted, or reordered row reports the exact `brokenAtSequenceNumber` and mismatch reason.

## 4. Secret Rotation Procedure
1. Generate a new cryptographically random signing key (>= 256 bits) in your secret manager (Azure Key Vault / AWS Secrets Manager / HashiCorp Vault) or `dotnet user-secrets` locally.
2. Update `Jwt:Secret` in deployment configuration and restart the API instances.
3. Because signing keys changed, all outstanding access JWTs immediately fail signature validation; active users refresh transparently via valid refresh tokens (or re-authenticate if forcing a security incident rotation via `POST /api/auth/revoke-sessions`).

## 5. Common Failure Modes
| Symptom | Cause | Resolution |
|---|---|---|
| `GET /health/ready` shows `smtp: Degraded` (`SocketException 10061`) | MailHog or SMTP relay is not running at configured `Smtp:Host:Port`. | Start MailHog (`docker compose up mailhog`) or point `Smtp:Host` to your relay. Requests and approvals continue working normally. |
| `HTTP 409 Conflict` (`application/problem+json`) on approval | Concurrent decision modified the `AccessRequest` (`rowversion` mismatch). | Refresh the approval inbox and inspect the updated request state before retrying. |
| `HTTP 401 Unauthorized` immediately after login | Clock skew or `Jwt:Secret` missing/under 32 bytes. | Verify `Jwt:Secret` is set via user-secrets or `Jwt__Secret` environment variable. |
| `GET /api/audit-logs/verify` reports `isValid: false` | Direct out-of-band SQL modification/deletion in `AuditLogs`. | Escalate as a security integrity incident; compare `brokenAtSequenceNumber` against external SIEM/backup logs. |
