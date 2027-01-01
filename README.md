# AccessDesk

Access governance for a company that has to prove who approved what. People request access to an
application at a level, for a number of days. A manager approves, then the application's owner
approves. Grants expire. Every decision lands in a hash-chained audit log. There is a second factor,
a session list you can kill from either side, separation-of-duties rules, access review campaigns,
and a background worker that pushes changes into downstream systems over SCIM.

.NET 10 API, SQL Server, React SPA, Redis for the state that has to agree across instances.

![The signed-in product: an employee's home screen](docs/screenshots/dashboard.png)

*An employee's home screen. Four grants end inside the next week, each carrying the date it ends;
the panel on the right is one of them, read from the record.*

Every screenshot in this README is the SPA at this commit, captured by
`npm run capture:screenshots` against `frontend/e2e/mock-api.mjs`, the in-memory stand-in the
browser tests use. The people, applications and dates in the pictures are that fixture's: close to
the seeded database described below, not the same rows.

![Request state machine](docs/diagrams/request-state.png)

A request moves through manager approval, then owner approval, and can be flagged for a security
review instead when a separation-of-duties rule matches. `docs/diagrams/src` holds the Graphviz
source for every diagram, so they can be regenerated rather than redrawn.

![Approval and separation of duties](docs/diagrams/approval.png)

*A blocking rule refuses the request before a row exists. An advisory one saves it as
`FlaggedForReview` for a security administrator to clear or reject. Each approval step has its own
policy path, and the picture shows what that path refuses as well as what it allows.*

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

![Deployment topology](docs/diagrams/topology.png)

*What each container talks to. The note is the scale-out rule: a second API container needs Redis
for revocation, rate-limit counters and the audit-chain lease.*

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

![The sign-in screen](docs/screenshots/login.png)

*The development accounts at the bottom fill the form with a seeded account. They are compiled out
of a production build, and the screen says so underneath them.*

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

![The catalogue and the separation-of-duties rules](docs/screenshots/applications.png)

*The catalogue as a security administrator sees it: what each application holds, who owns it, and
which combinations one person may not hold at once. The fixture behind these screenshots has five
applications and three rules, two of them blocking; the seeder above creates six applications and
one advisory rule.*

## What working looks like

```bash
curl -s localhost:5201/health/ready | jq '.status, (.checks[] | {name, status})'
```

Expect `Healthy` overall once SQL Server is up, with `database`, `outbox`, `audit_chain` and
`expiry_worker` healthy, `distributed_state` degraded (no Redis), and `smtp` degraded (no MailHog).
Both degradations are expected on a single instance and neither stops governance work.

![Submitting a request](docs/screenshots/new-request.png)

*Application, level, days, and the justification both approvers read. The column on the right says
who decides next, and the date the access ends if it is approved.*

Then, in the SPA:

1. Sign in as `alice@accessdesk.dev`. The approval inbox holds Charlie's GitHub request.
2. Approve it. The request moves to `PendingOwner` and Charlie gets a notification.
3. Sign in as `bob@accessdesk.dev`, approve the same request. It becomes `Approved`, and
   `AccessGrantedAt` is set.
4. Sign in as `admin@accessdesk.dev` and open the audit log. It shows three rows for this request:
   submitted, approved by manager, approved by owner. Press verify: `isValid: true`.
5. Sign in as `charlie@accessdesk.dev`. My access now lists Jira Read and GitHub Enterprise Write,
   each with an expiry date.

![The manager's approval inbox](docs/screenshots/approval-inbox.png)

*Step 2, on Alice's side: Charlie's GitHub request, five hours in the queue, with the status, the
justification and the date the grant would end. Approving sends it to the application owner.*

![The owner's approval inbox](docs/screenshots/approval-inbox-owner.png)

*Step 3, on the owner's side. A request arrives here only once a manager has approved it; this one,
Evan Support's Salesforce CRM Read, is waiting on the owner, who grants it until the date on the
request.*

![The audit log](docs/screenshots/audit-log.png)

*Step 4. The log with the chain verified across all 64 records the fixture holds. Records 60 to 62
are one request: submitted, approved by manager, approved by owner. The panel on the right is a
single record, with its hash and the hash of the record before it.*

![My access](docs/screenshots/my-access.png)

*Step 5. Every grant this account holds, the date each one ends, and the justification it was
approved on. Nothing here is permanent, and the record stays after the access ends.*

If step 2 refuses with "You do not have access to this request", you are signed in as somebody who
is not Charlie's manager. The policy layer answers that question about the row, not about your role.

![The authorization decision path](docs/diagrams/authz-decision.png)

*Why that refusal is about the row rather than about your role. A decision is a pure function of
the caller and a snapshot of the row's facts, and the two refusals are different answers: 403 when
the caller has no standing on the resource, 400 when the workflow forbids the act whoever asks.*

## Lifecycle, certification and provisioning

Three subsystems sit beside the request workflow and share its outbox and audit chain. The
lifecycle console runs the joiner, mover and leaver events, and each one changes access in a
different way: a mover takes nothing away, it puts every grant the person holds in front of their
new manager as a review.

![Joiner, mover and leaver](docs/diagrams/jml-lifecycle.png)

*What each of the three events changes. A joiner creates the account and writes the outbox messages
that provision it in every target, in the same transaction. A mover takes nothing away: every
approved grant the person holds becomes an item on a new review due in seven days, so the new
manager decides on each one instead of inheriting it. A leaver expires the grants, cancels what is
still waiting, revokes every session and refresh token, deactivates the account and raises the token
version, so the next request from that person is refused on any instance. The product never
hard-deletes, and the revocation markers are published after the rows commit.*

![The lifecycle console](docs/screenshots/lifecycle.png)

*The directory the events run from: each person's manager, roles and state, with the two actions a
security administrator takes on a row. The note under the table is what each event does.*

A certification asks a reviewer to confirm that a grant is still needed. Confirming keeps it to its
expiry date; revoking ends the access immediately and writes the revocation to the chain.

![Access reviews](docs/screenshots/access-reviews.png)

*A reviewer's queue: the grants assigned to them with the date the campaign closes, the record for
one of them, and the campaigns still running underneath.*

## Provisioning

Provisioning is the only part that leaves the building. A `ProvisioningTarget` binds one
application to one SCIM 2.0 endpoint and access group, and every lifecycle change becomes a plan
applied over the outbox, so a target that is down delays the work instead of losing it.

![The provisioning console](docs/screenshots/provisioning.png)

*The targets and what they actually hold. Each row is one application's SCIM endpoint with the drift
its last reconciliation found, and the panel is the selected target: its endpoint, its group, and
every person AccessDesk has linked there with what the target says about them. Evan Support sits in
that list with no external id and the 503 the target answered, so the message that would have
provisioned him is still waiting to be retried.*

![The provisioning path](docs/diagrams/scim-provisioning.png)

*One change from the event to the target. The planner writes an operation and an idempotency key into
the outbox; the processor claims the row; the handler looks the person up by user name so an account
that already exists is adopted rather than duplicated, makes one SCIM call, reads back what the
target now holds, and links the identity. A call that fails leaves the row to be retried with
backoff, and one that keeps failing is dead-lettered for a security administrator to replay, so an
outage delays the work instead of losing it.*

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

![The security queue](docs/screenshots/security-queue.png)

*The queue the third row of the table is about. Every approved grant and every flagged request,
scored from five weighted inputs and sorted by the score, and the panel shows the arithmetic behind
the item at the top: 30 points for administrative access, 25 for the blocking rule the request
crosses, 15 because a flagged request has no expiry yet, 10 for 47 days without a sign-in, and
nothing for staying inside one trust boundary. The five add up to the 80 the row shows.*

Three of the claims above have a picture.

![The transactional outbox](docs/diagrams/outbox.png)

*A notification is a row written in the same transaction as the state change, and the processor
polls for it. The diagram also carries the two ways it goes wrong: a handler that throws and is
retried with backoff, and a message that is dead-lettered and has to be replayed by a security
administrator.*

![The audit chain lease](docs/diagrams/audit-lease.png)

*Two writers and one lease. A writer that dies releases the key within 30 seconds; a writer that is
alive but stuck holds it, which is the last row of the load table: every governance write waits ten
seconds and then answers 503.*

![Revocation across instances](docs/diagrams/revocation.png)

*The rows commit first and the markers are published after, so the durable answer exists even if
the store never hears about the change. The next request from that user, on any instance, reads the
marker, or the row on a miss.*

`docs/KNOWN_LIMITATIONS.md` has the full list in severity order, each with what it would take to fix.

## Where the rest of it is written down

| Document | What it answers |
| --- | --- |
| [docs/DECISION_SUMMARY.md](docs/DECISION_SUMMARY.md) | the big decisions, the trade-offs accepted, the debt that is left. Ten minutes |
| [docs/FAILURE_MODES.md](docs/FAILURE_MODES.md) | what breaks, what the system does, what you see, what to do |
| [docs/RUNBOOK.md](docs/RUNBOOK.md) | the same thing arranged by symptom, for someone on call |
| [docs/KNOWN_LIMITATIONS.md](docs/KNOWN_LIMITATIONS.md) | what is mocked, what is unproven, what a security review finds first |
| [docs/adr/](docs/adr/) | one file per decision, with the options that were rejected and what each cost |
| [docs/diagrams/](docs/diagrams/) | the nine diagrams, as SVG and PNG, with the Graphviz sources next to them |
| [docs/THREAT_MODEL.md](docs/THREAT_MODEL.md) | assets, trust boundaries, and the threats this design makes possible |
| [docs/TESTING.md](docs/TESTING.md) | what each test tier proves, and which claims need a real SQL Server or Redis |
| [docs/qa/](docs/qa/) | the QA pass: test plan, the cases that were run, and the defect log |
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

### Quality assurance

The QA pass recorded what happened when the product was run rather than read: the suites, the
edges of the API, the SPA's workflow, and the gates that decide whether `main` is green. It found
three defects, each fixed and retested.

| Document | What it answers |
| --- | --- |
| [docs/qa/TEST_PLAN.md](docs/qa/TEST_PLAN.md) | scope, approach, environments, entry and exit criteria, risks, and what this pass did not cover |
| [docs/qa/TEST_CASES.md](docs/qa/TEST_CASES.md) | every case, with its preconditions, steps, expected result and what actually happened |
| [docs/qa/DEFECT_LOG.md](docs/qa/DEFECT_LOG.md) | the three defects with reproduction steps and retest evidence, and the areas that were probed and held |

Two of the three were not product bugs, which is the useful part of the log. The vulnerability
gate went red because three advisories were published after the packages were pinned, and
fourteen integration tests went red because a fixture froze time while the outbox stamped its
rows from the wall clock. A red build does not always mean someone broke something.
