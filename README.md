# AccessDesk

Access governance for a company that has to prove who approved what. People request access to an
application at a level, for a number of days. A manager approves, then the application's owner
approves. Grants expire. Every decision lands in a hash-chained audit log. There is a second factor,
a session list you can kill from either side, separation-of-duties rules, access review campaigns,
and a background worker that pushes changes into downstream systems over SCIM.

.NET 10 API, SQL Server, React SPA, Redis for the state that has to agree across instances.

![Request state machine](docs/diagrams/request-state.png)

A request moves through manager approval, then owner approval, and can be flagged for a security
review instead when a separation-of-duties rule matches. `docs/diagrams/src` holds the Graphviz
source for every diagram, so they can be regenerated rather than redrawn.

![Deployment topology](docs/diagrams/topology.png)

## What you need

| Thing | Version | Why |
| --- | --- | --- |
| .NET SDK | 10.0 | the API and the tests |
| Node.js | 22 or newer | the SPA and its build |
| SQL Server | 2022 | the only durable store. Docker is the easy way on macOS and Linux |
| Redis | 7 | optional for one instance, required for two. Without it the API runs and readiness reports `distributed_state: Degraded` |
| Docker + Compose | any recent | optional, for the all-in-one path |

`dotnet build` and `dotnet test` also need the .NET 10 SDK only. Nothing else is required to read
the code.

## Run it, path A: everything in Compose

Four containers: SQL Server, Redis, MailHog, the API. A fifth serves the built SPA.

```bash
git clone https://github.com/AlyEl-Halawany/AccessDesk.git
cd AccessDesk
export MSSQL_SA_PASSWORD='LocalDev_SqlPassword123!'
export JWT_SECRET='Local-Dev-Signing-Key-At-Least-32-Bytes'
docker compose up --build
```

| URL | What |
| --- | --- |
| http://localhost:3000 | the SPA. Sign in as `charlie@accessdesk.dev` / `Employee@123!` |
| http://localhost:5000/health/ready | readiness, as JSON |
| http://localhost:5000/swagger | the API surface (Development environment only) |
| http://localhost:8025 | MailHog, where the notification emails land |

Add `--profile observability` to start Prometheus on port 9090 scraping `/metrics`.

The first `up` takes a few minutes: it restores NuGet packages, publishes the API, builds the SPA,
and SQL Server needs about 30 seconds before it accepts connections.

One thing that will look wrong: the `api` container reports `unhealthy` forever. Its healthcheck
runs `curl`, and the `aspnet:10.0` runtime image does not ship `curl`. The API is fine; the check
is broken. Nothing gates on it. Fixing it means installing `curl` in the image or switching the
probe to a .NET one-liner, and it has not been done.

## Run it, path B: API and SPA on the host

Use this one if you want a debugger attached.

```bash
# 1. SQL Server in Docker, published on 1433
docker run -d --name accessdesk-sql -p 1433:1433 \
  -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD='LocalDev_SqlPassword123!' \
  mcr.microsoft.com/mssql/server:2022-latest

# 2. configuration
cd AccessDesk
cp src/AccessDesk.Api/appsettings.Development.example.json src/AccessDesk.Api/appsettings.Development.json
dotnet user-secrets set "Jwt:Secret" "Local-Dev-Signing-Key-At-Least-32-Bytes" --project src/AccessDesk.Api
```

Edit `ConnectionStrings:DefaultConnection` in `src/AccessDesk.Api/appsettings.Development.json` to
point at the container. The example file ships a LocalDB connection string, which only works on
Windows:

```
Server=localhost,1433;Database=AccessDeskDb;User Id=sa;Password=LocalDev_SqlPassword123!;TrustServerCertificate=True;MultipleActiveResultSets=true
```

Then start both halves. There is no `launchSettings.json` in the repository, so the port has to be
given explicitly. The Vite dev server proxies `/api` to 5201 and to nothing else.

```bash
ASPNETCORE_ENVIRONMENT=Development \
ASPNETCORE_URLS=http://localhost:5201 \
dotnet run --project src/AccessDesk.Api

# second terminal
cd frontend
npm ci
npm run dev          # http://localhost:5173
```

On startup, outside the `Testing` environment, the API runs `Database.MigrateAsync()`, then seeds
demo data when the environment is `Development`. No separate migration step is needed for a fresh
database. Restarting the API re-runs the seeder, which is idempotent.

## The seeded accounts

Seeding happens only when `ASPNETCORE_ENVIRONMENT=Development`. The passwords are in
`DatabaseSeeder.cs` and are hashed with the standard Identity hasher on first run.

| Role | Email | Password | Also an Employee |
| --- | --- | --- | --- |
| SecurityAdmin | `admin@accessdesk.dev` | `Admin@123!` | yes |
| Manager | `alice@accessdesk.dev` | `Manager@123!` | yes |
| AppOwner | `bob@accessdesk.dev` | `Owner@123!` | yes |
| Employee | `charlie@accessdesk.dev` | `Employee@123!` | yes |
| Employee | `diana@accessdesk.dev` | `Employee@123!` | yes |
| Employee | `evan@accessdesk.dev` | `Employee@123!` | yes |

Charlie, Diana and Evan report to Alice. Alice and Bob report to the admin account. Bob owns all six
seeded applications.

Seeded besides the users:

- Six applications: GitHub Enterprise, Jira, AWS Console, Salesforce CRM, Payroll System, Financial
  Audit Tool.
- One separation-of-duties rule, advisory rather than blocking: Payroll Admin and Financial Audit
  Admin must not be held by the same person.
- Two requests. Charlie has a `PendingManager` request for GitHub Enterprise Write, waiting on
  Alice. Charlie also holds an approved Jira Read grant that expires 365 days after it was created.

## What working looks like

```bash
curl -s localhost:5201/health/ready | jq '.status, (.checks[] | {name, status})'
```

Expect `Healthy` overall once SQL Server is up, with `database`, `outbox`, `audit_chain` and
`expiry_worker` healthy, `distributed_state` degraded (no Redis), and `smtp` degraded (no MailHog).
Both degradations are expected on a single instance and neither stops governance work.

Then, in the SPA:

1. Sign in as `alice@accessdesk.dev`. The approval inbox holds Charlie's GitHub request.
2. Approve it. The request moves to `PendingOwner` and Charlie gets a notification.
3. Sign in as `bob@accessdesk.dev`, approve the same request. It becomes `Approved`, and
   `AccessGrantedAt` is set.
4. Sign in as `admin@accessdesk.dev` and open the audit log. It shows three rows for this request:
   submitted, approved by manager, approved by owner. Press verify: `isValid: true`.
5. Sign in as `charlie@accessdesk.dev`. My access now lists Jira Read and GitHub Enterprise Write,
   each with an expiry date.

If step 2 refuses with "You do not have access to this request", you are signed in as somebody who
is not Charlie's manager. The policy layer answers that question about the row, not about your role.

## Production readiness

The governance path is built and covered by tests: the two-stage approval with a policy layer that
answers every authorization question about a specific row, a transactional outbox so a notification
cannot be lost between commit and delivery, an audit chain sealed under a lease held to commit, and
revocation that every instance sees on the next request. What is not built is the part that makes
those claims survive an operator: there is no external audit sink, so a DBA with write access can
rewrite the chain from `GENESIS` and nothing off-box contradicts it; Redis carries revocation,
rate-limit counters and the chain lock with no authentication in the Compose file; the SPA keeps
both tokens in `localStorage`; and the only way to recover a dead-lettered outbox message without
the API is an `UPDATE` that leaves no audit row. Under load the first thing to go is the audit
chain lease, because every governance write in the deployment queues behind one lock that is held
for the length of a transaction; the second is the outbox, which claims two round trips per message
and drains 20 messages every 5 seconds per instance; the third is the security queue, which loads
every approved and flagged request into memory on each call.

| Load | What breaks first | Why |
| --- | --- | --- |
| 10x writes | the audit chain lease | one lock, held to commit, 10 s acquire timeout, then 503 |
| 100x writes | outbox delivery | batch 20 every 5 s, two round trips per claim |
| 100x grants | the security queue | five queries and an in-memory score over every approved and flagged request |
| any load, one hung write | every governance write | the lease is renewed while the holder is stuck, so it never expires |

`docs/KNOWN_LIMITATIONS.md` has the full list in severity order, each with what it would take to fix.

## Where the rest of it is written down

| Document | What it answers |
| --- | --- |
| [docs/DECISION_SUMMARY.md](docs/DECISION_SUMMARY.md) | the big decisions, the trade-offs accepted, the debt that is left. Ten minutes |
| [docs/FAILURE_MODES.md](docs/FAILURE_MODES.md) | what breaks, what the system does, what you see, what to do |
| [docs/RUNBOOK.md](docs/RUNBOOK.md) | the same thing arranged by symptom, for someone on call |
| [docs/KNOWN_LIMITATIONS.md](docs/KNOWN_LIMITATIONS.md) | what is mocked, what is unproven, what a security review finds first |
| [docs/adr/](docs/adr/) | one file per decision, with the options that were rejected and what each cost |
| [docs/diagrams/](docs/diagrams/) | the six diagrams, as SVG and PNG, with the Graphviz sources next to them |
| [docs/THREAT_MODEL.md](docs/THREAT_MODEL.md) | assets, trust boundaries, and the threats this design makes possible |
| [docs/TESTING.md](docs/TESTING.md) | what each test tier proves, and which claims need a real SQL Server or Redis |
| [docs/MULTI_INSTANCE.md](docs/MULTI_INSTANCE.md) | the shared-state model, operation by operation |
| [docs/MIGRATION.md](docs/MIGRATION.md) | one instance to two, step by step, with a rollback |
| [docs/AUTHORIZATION.md](docs/AUTHORIZATION.md) | the policy layer and the rules it holds |
| [docs/IDENTITY_AND_SESSIONS.md](docs/IDENTITY_AND_SESSIONS.md), [docs/MFA.md](docs/MFA.md) | tokens, sessions, revocation, the second factor |
| [docs/OUTBOX.md](docs/OUTBOX.md) | the outbox in detail, including what is proven where |

## Tests

```bash
dotnet test AccessDesk.slnx                       # unit + integration, no servers needed
cd frontend && npm run typecheck && npm run build
```

Three test groups need a real server and skip without one:

```bash
export ACCESSDESK_SQLSERVER_CONNECTION='Server=localhost,1433;Database=AccessDeskDb;User Id=sa;Password=...;TrustServerCertificate=True'
export ACCESSDESK_REDIS_CONNECTION='localhost:6379'
dotnet test AccessDesk.slnx
```

CI runs both, plus the Playwright end-to-end workflow, in `.github/workflows/ci.yml`.

CI only runs what a change can affect. A `changes` job reads the diff before anything starts:
anything under `src`, `tests`, the solution file or an unrecognised path runs the .NET job;
anything under `frontend` runs the frontend job; the end-to-end job runs if either did. A change
under `.github`, `Dockerfile` or `docker-compose.yml` runs all three, because a workflow or
container change can affect every job. A documentation-only change runs none of them, which is
the point of it: a README fix should not pay for a SQL Server, a Redis and a Playwright browser
install.

The filter fails open. A new branch, a force push or a shallow clone leaves no usable base
commit, and an empty change set is ambiguous, so both of those run every job rather than guess.
