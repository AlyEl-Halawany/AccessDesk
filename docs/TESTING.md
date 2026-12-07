# Testing

What each tier is for, what it actually proves, and where the honest gaps are. The rule the
suite follows: a test names the engine it ran on, because "passes" means different things on EF
InMemory, SQLite and SQL Server.

This document was written by reading the tests, not by re-running them, and it does not restate
numbers it did not observe. 281 test cases are declared across 65 files; CI runs them against SQL
Server 2022 and Redis 7 services.

## The tiers

| Tier | Project | Engine | Proves |
| --- | --- | --- | --- |
| Unit | `tests/AccessDesk.UnitTests` | none | rules, state machines, retry policy, handler decisions, serialization, and the SQL Server schema's delete topology (generated DDL, nothing executed) |
| Integration (pipeline) | `tests/AccessDesk.IntegrationTests` | EF InMemory, in-process HTTP | the real middleware, auth and authorization pipeline over the real handlers |
| Contract (seam) | `AccessDesk.IntegrationTests/Oidc`, `MultiInstance/InMemoryDistributedStateStoreTests` | loopback HTTP, an in-memory store | a protocol or an interface behaves as its callers assume |
| Contract (SCIM target) | `Scim/ScimProvisioningTests` | a real Kestrel server on loopback | the SCIM client and the provisioning handler against a target that refuses requests, lags its reads, ignores a write while answering 200, and applies a create then answers 500; the real outbox processor, its backoff and its dead-lettering, driven by a clock the test controls |
| Volume | `CertificationVolumeTests` | EF InMemory | a 3000-item campaign scoped, bulk-decided, closed on non-response and reopened with its decisions intact, with the timings printed |
| Real relational | `OutboxTransactionTests`, `MultiInstance/*` | SQLite in shared-cache mode | transactions, unique indexes, conditional updates |
| Real SQL Server | `SqlServerConcurrencyTests`, `SqlServerOutboxTests` | SQL Server | `rowversion`, and the production schema doing what SQLite did |
| Real Redis | `RedisMultiInstanceTests` | Redis | the Lua scripts, TTLs and wire behaviour |

### The authorization specification table

`tests/AccessDesk.UnitTests/Authorization` is one row per question the product asks, phrased the
way the product states it ("another manager cannot approve a request from someone else's team"),
with a principal and a resource snapshot going in and a decision coming out. No web host, no
database, no mocks. Adding a rule means adding a row. The same folder pins that every action has
exactly one policy, that no policy admits an anonymous caller, and that the administrative
override stays confined to the two decisions that need it. `ResourceAuthorizationIntegrationTests`
then proves the same rules at the HTTP boundary, which is where a route gate and a resource rule
would otherwise drift apart.
| End to end | `frontend/e2e/governance-workflow.test.mjs` | Chromium + Vite + API + SQL Server | a person can complete a governance workflow through the UI |

### Unit

Domain first, because the rules are the product: `AccessRequestStateMachineTests` covers every
transition and every invalid one, `DomainAuditAndUserTests` covers creation invariants, self
approval, the domain events each transition raises, hash computation including the SQL Server
`Unspecified` `DateTime` round trip, and field-boundary forgery.

Handlers with mocked repositories: `ApprovalHandlerTests` (wrong manager, self-approval, the
dual-role approver, notes on the audit record), `SubmitAccessRequestHandlerTests` (blocking SoD,
non-blocking SoD, notification routing), `OutboxSerializerTests` (round trip for every registered
event type, enums as names so queued rows stay readable, unknown type rejected at enqueue time).

The outbox processor is unit tested against a fake store that models atomic claiming with a lock:
`OutboxProcessorTests` covers backoff, dead-lettering, lease expiry, two processors running at
once, and a message with no handler failing rather than being dropped. `OutboxMessageTests` covers
the entity's own state machine. `OutboxHandlerIdempotencyTests` covers the receipt contract for
each handler.

`SecondFactorAndDeviceLabelTests` checks the TOTP implementation against the RFC 6238 vectors and
the device-labelling heuristic.

`Persistence/SqlServerMigrationCascadePathTests` is the schema check, and it is here because this
is the tier that always runs. It compiles the whole migration history to the DDL a deployment runs
through the EF design-time migrator (`IMigrator.GenerateScript`, no connection opened), replays
that script statement by statement, and fails on any statement that leaves a table reachable from
one parent by more than one cascade path, or a cascade that returns to where it started. That is
the condition SQL Server states as `Introducing FOREIGN KEY constraint ... may cause cycles or
multiple cascade paths`, and it is what made every fresh database unbuildable before the fix. Four
more cases keep the check honest: every declared foreign key in the script must be read, so a
change in the generator's DDL shape fails instead of passing vacuously; the expected cascade list
is pinned, so a new cascade is a deliberate edit; the session-owns-its-tokens decision is asserted
by constraint name; and the model's delete behaviours must match the DDL, so a fixed migration
cannot be undone by an unchanged configuration.

What it cannot catch: it reads the generated DDL, not SQL Server's verdict on it. It reasons about
cascade paths, which is the one class of failure that has bitten this schema, and it would not
notice a constraint the engine rejects for another reason (an index key over the limit, a column
type it will not accept, a migration that fails on existing rows). Only a real server proves those.

### Integration (the pipeline)

`WebApplicationFactory<Program>` over EF InMemory exercises the real middleware chain: security
headers, `ProblemDetails`, correlation ids, JWT validation including the revocation hook, role
gates, the rate limiter (with testing-environment budgets of 1000+ so the tests do not fight it),
and the full submit-approve-approve workflow. `SecurityBoundaryIntegrationTests` is the negative
half: horizontal escalation, vertical escalation, self-approval, leaver revocation,
`revoke-sessions`. `AuditIntegrityIntegrationTests` proves the verify endpoint detects an
out-of-band `UPDATE` and a `DELETE`.

**What InMemory cannot prove**, and is therefore not tested here: relational constraints,
transactions and rollback, `rowversion`, unique indexes, and the behaviour of `ExecuteUpdateAsync`
under concurrency. InMemory also ignores concurrency tokens entirely, which is why the
double-approval case lives in `SqlServerConcurrencyTests`.

### Contract

`OidcSignInIntegrationTests` runs against `StubOidcProvider`: a real discovery document, a real
JWKS and RS256-signed tokens over loopback HTTP. It proves the validation logic against the
protocol, not against a vendor. Broken signature, wrong audience, expired token, provider
disabled, local login still working: five cases.

`InMemoryDistributedStateStoreTests` pins the store contract that everything else assumes:
set-if-absent only succeeds once, compare-and-delete does not remove a value it did not issue,
compare-and-extend only extends its own value, expired keys disappear, and the fixed window
reports its reset.

### Real relational, without SQL Server

SQLite in shared-cache mode is a real relational engine with real transactions and real unique
indexes, which is enough to test the claims that EF InMemory cannot:

- `OutboxTransactionTests`: the outbox row rolls back with the domain write, a commit persists
  both rows, the receipt unique index rejects a second receipt for the same handler, a leased
  message is hidden from a second processor until the lease lapses, a dead-lettered message is
  never claimed again.
- `FailureModes/OutboxLeaseRecoveryTests`: a message claimed by a processor that died is
  reclaimed after the lease lapses, once, with its attempt count untouched; a processor that was
  only slow cannot deliver it again after someone else finished it.
- `FailureModes/OutboxReplayTests`: the documented dead-letter replay delivers the message, and a
  second replay of the same message matches no rows and repeats no side effect.
- `FailureModes/DistributedStateOutageTests`: a writer that died holding the audit lease leaves a
  key that lapses on its own and the chain stays linear; an audit append with the store gone throws
  `DistributedStateUnavailableException` and leaves no row; readiness is Unhealthy while the store
  is down and Healthy again once it answers.
- `MultiInstance/AuditChainMultiInstanceTests`: two containers appending concurrently never share
  a sequence number, the chain stays linear and verifiable, both instances read the same chain,
  and a writer holds the lease until its transaction commits.
- `MultiInstance/RefreshTokenFamilyMultiInstanceTests`: a replay on one instance revokes the
  family everywhere, a session ended on one instance is rejected by the other, two instances
  rotating at once never fork the family.
- `MultiInstance/TokenRevocationMultiInstanceTests`, `RateLimitMultiInstanceTests`,
  `DistributedStateHealthCheckTests`: the cross-instance claims and the fail-open/fail-closed
  decisions, including an unreachable-store double.

### Gated tests

Two attributes skip a test unless a server is configured:

| Attribute | Environment variable | Tests |
| --- | --- | --- |
| `SqlServerFact` | `ACCESSDESK_SQLSERVER_CONNECTION` | `SqlServerConcurrencyTests.ConcurrentManagerApprovals_SecondSaveFailsWithConcurrencyException`, both `SqlServerOutboxTests` |
| `RedisFact` | `ACCESSDESK_REDIS_CONNECTION` | the four `RedisMultiInstanceTests` |

The skip is a `Skip = "..."` on the fact, which is why they appear as skipped rather than absent.

- **SQL Server:** CI provisions a SQL Server 2022 service container and sets the variable for the
  integration step, so these run in CI and skip locally on a machine without a server.
- **Redis:** the `backend` job now starts a `redis:7-alpine` service with a health check and sets
  `ACCESSDESK_REDIS_CONNECTION` (and `DistributedState__RedisConnectionString`) for the
  integration step, so `RedisMultiInstanceTests` run in CI. They also run locally against any
  `redis-server`; running them there is what found that releasing a chain lease twice threw.

### End to end

`frontend/e2e/governance-workflow.test.mjs` drives Chromium against the Vite dev server and the
real API over SQL Server: sign in as the seeded employee, submit a request, approve as manager,
approve as owner, see the grant. The `e2e` CI job provisions SQL Server and starts both servers.
It covers the happy path and the route guards; it does not cover failures, and it depends on the
Development seed data existing.

## The two-instance harness, and its limits

`MultiInstance/TwoInstanceHarness.cs` builds two independent service providers over one backing
store. Neither can see the other's singletons; the only things they share are the store instance
handed to both and the database they both write to. That is the closest a single test process
gets to two API instances, and it is what proves the coordination logic.

What it is:

- `AuditChainProbeContext`, a context that maps only the audit, user, session and refresh-token
  tables, so the production save path (`AuditChainSession`, `AuditChainSealer`) runs against a
  real engine without SQL Server's column types.
- `InMemoryDistributedStateStore`: one lock around a dictionary, shared by both containers.
- SQLite in shared-cache mode, kept alive by one open connection.

What it does not prove:

- **Anything about Redis.** The Lua scripts, `SET NX PX` atomicity over a network, TTL expiry,
  eviction under memory pressure, failover, cluster reshard, and reconnection after a real outage
  are all outside it. Those live in `RedisMultiInstanceTests`, which skips.
- **Anything about SQL Server.** SQLite's transaction and locking behaviour is not SQL Server's.
  The conditional update is the same `UPDATE ... WHERE Version = @version` EF generates, and the
  concurrency token is mapped the same way, but the engines are not identical.
- **Anything about the network.** Two containers in one process do not partition, do not skew
  their clocks, and do not experience latency. The lease uses the store's clock rather than the
  caller's, which is why renewal is a compare-and-extend and not a local timer, but that design
  choice is not tested against a clock that actually drifts.
- **Anything about the HTTP surface.** The harness drives services directly, not endpoints, so
  the interaction between rate limiting, the revocation hook and the middleware is covered only
  by the in-process integration tests, which are single-instance.

## The mutation check for the audit lease

`A_writer_holds_the_chain_lease_until_its_transaction_commits` is the test that guards the defect
the shared-state work existed to fix. A test like that can pass for the wrong reason, so the way
to trust it is to break the production code deliberately and confirm it fails.

**The mutation.** In `src/AccessDesk.Infrastructure/Persistence/AuditChainSession.cs`, the
release is conditional on there being no ambient transaction:

```csharp
finally
{
    // Inside a unit-of-work transaction the row is not committed yet, so the lease is
    // kept: the unit of work releases it once it commits or rolls back.
    if (db.Database.CurrentTransaction is null)
        await ReleaseAuditChainLeaseAsync();
}
```

Delete the `if` and release unconditionally. That restores exactly the old behaviour: the lease
ends when `SaveChanges` returns, before the transaction commits.

**Expected result.** `A_writer_holds_the_chain_lease_until_its_transaction_commits` fails on
`instanceBCouldAppendBeforeCommit.Should().BeFalse(...)`, because instance B acquires the gate
while instance A's transaction is still open. The other three tests in that class still pass,
which is the point: without the mutation check, the concurrency tests look sufficient and are
not. The two-instance tests catch duplicate sequence numbers, but only this one catches the
release happening too early.

**Status.** The mutation is described here as a procedure, not automated. It has not been run
during this documentation pass, because the environment had no .NET SDK. Anyone changing the
lease code should run it: apply the mutation, run
`dotnet test tests/AccessDesk.IntegrationTests --filter FullyQualifiedName~AuditChainMultiInstance`,
confirm the failure, revert.

## What is hard to test here, and why

| Claim | Why it is hard | Current state |
| --- | --- | --- |
| Redis behaves as modelled | needs a server; CI has none | skipped everywhere |
| The API under a real load balancer | needs two processes and a proxy; the harness is one process | untested |
| `rowversion` semantics | needs SQL Server | covered in CI, skipped locally |
| A fresh database builds on SQL Server | needs a server, and the gated tests skip where there is none, which is how a cascade defect reached main | the generated DDL is checked for the refusal SQL Server would raise (`SqlServerMigrationCascadePathTests`); the engine's own verdict on the whole script still comes only from CI |
| A real identity provider | needs a tenant, a client registration and a secret | stub only |
| A real authenticator app | the tests compute the code with the same helper the verifier uses, so clock agreement is assumed | untested interoperability |
| A crash between send and receipt commit | needs a process kill at an exact point | reasoned about, not tested; the duplicate-email window is accepted |
| A lease that lapses under a live writer | needs a paused thread inside a transaction | modelled with a clock, not a paused thread (`FailureModes/OutboxLeaseRecoveryTests`) |
| A processor dying mid-batch | needs a kill between claim and mark | modelled by lease expiry (`FailureModes/OutboxLeaseRecoveryTests`) |
| Rate limiting behind a proxy | needs the proxy; also a known defect (all clients share the proxy's IP) | untested |
| Tamper detection against a DBA | by definition, the attacker has the database | out of scope, documented as a residual risk |

## CI map

| Job | What it runs |
| --- | --- |
| `backend` | restore, `dotnet list package --vulnerable`, build (Release), unit tests, then the API is started once to apply migrations and seed, then the integration tests with SQL Server and `Jwt__Secret` set |
| `frontend` | `npm ci`, `npm run typecheck`, `npm run build` |
| `e2e` | SQL Server, API, Vite, `npx playwright install chromium`, `npm run test:e2e` |

Notes on the map: the `backend` job sets both `ACCESSDESK_SQLSERVER_CONNECTION` and
`ACCESSDESK_REDIS_CONNECTION` and starts a Redis service, so both gated groups run. The
two-API-instance SQL Server suite that `docs/MULTI_INSTANCE.md` would need is **not written**;
the concurrent-approval coverage in CI is `SqlServerConcurrencyTests`. It also sets
`ASPNETCORE_ENVIRONMENT=Development` for the API bootstrap, which means the seeder runs against
the CI database; the integration tests then run in the `Testing` environment, where the hosted
services (expiry worker, outbox processor) are not registered.

## Adding a test

- If it asserts a rule, it belongs in unit tests with no engine.
- If it asserts that a request is allowed or refused, it belongs in the integration project over
  the real pipeline.
- If it asserts something about transactions, unique indexes or concurrency, it needs a real
  relational engine. Write it in `OutboxTransactionTests` style (SQLite) and, if the claim depends
  on SQL Server, add the `SqlServerFact` twin.
- If it asserts a cross-instance claim, use `TwoInstanceHarness`, and say in the test name what
  the two instances share.
- If it asserts behaviour of the store itself, add it to `InMemoryDistributedStateStoreTests` for
  the contract and to `RedisMultiInstanceTests` for the server.
