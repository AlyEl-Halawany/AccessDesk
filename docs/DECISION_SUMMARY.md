# Decision summary

For someone with ten minutes. The full reasoning is in `docs/adr/`, the weaknesses in
`docs/KNOWN_LIMITATIONS.md`, and the operational behaviour in `docs/RUNBOOK.md`.

## What this is

AccessDesk is access governance for a company that has to prove who approved what. A person requests
an entitlement; their manager approves; the application's owner approves; the grant expires on its
own; every decision lands in a hash-chained audit log; a background worker pushes the result into
downstream systems over SCIM. .NET 10, SQL Server, a React SPA, and Redis for the state that has to
agree across instances.

The product is a governance record with a workflow attached, not a workflow with a log attached.
That ordering explains most of the decisions below.

## The decisions that shape everything

**One linear audit chain, serialised by a lease, sealed inside the transaction.** A governance
change and its audit row commit together or not at all, so there is no state that exists without its
record. The cost is that governance writes are serialised across the whole deployment for the length
of a transaction, and that a process which is alive but stuck blocks every other writer until it is
killed. There is no fencing token, so nothing breaks that deadlock automatically. ADR 0003, 0008.

**Redis for shared state, with SQL as the backstop.** Token revocation is read on every request from
shared state, falling back to SQL when the store is unreachable. The cost is a hard dependency on
Redis for sign-in: the login and refresh rate limits fail closed, so a store outage is a sign-in
outage even though the passwords and the database are fine. The benefit is that revocation,
single-session sign-out and replay containment take effect on the next request on every instance.
ADR 0007, 0009.

**A replayed refresh token revokes the account, not the token family.** Deliberately blunt. The cost
is that a client with a clock skew or a double-submit can sign a user out of everything; the
mitigation is a configurable grace window that defaults to zero. The alternative, revoking only the
family, leaves the attacker's other sessions alive, which is the case the detection exists for.
ADR 0010.

**Optimistic concurrency on the request row, not locks.** Two approvers acting at once produce one
commit and one 409 with no partial state. The cost is that the guarantee depends on the provider
honouring `rowversion`, so it is proven against SQL Server in CI and silently not proven by a
`dotnet test` run without one. ADR 0004.

**The outbox is the only path to a side effect.** Notifications and provisioning are rows in the
same transaction as the governance change, claimed with a lease, retried with backoff, dead-lettered
after five attempts, and replayed through an audited endpoint. The cost is that delivery capacity is
the web tier's spare time: 20 messages per 5-second poll per instance, about 345,600 a day, shared
with request handling. ADR 0005, 0012, 0013.

**Authorization is resource-aware and lives in one catalog.** Every route asks the catalog whether
this principal may do this to this row, and the catalog states the reason for each rule. The cost is
that a new route without a catalog entry fails closed and looks like a bug to whoever added it,
which is the correct failure and an annoying one. ADR 0011.

**Provisioning reads back every write and the reconciler never writes.** A target that answers 200
and applies nothing is recorded as it reported and shows up as drift. The cost is an extra round trip
per write and a divergence that needs a human, because silently correcting would destroy the evidence
of how the two systems disagree. ADR 0012.

## What was deliberately not built

A second deployable for the outbox worker. A fencing token on the chain lease. An external anchor
for the audit chain. Recovery codes for the second factor. WebAuthn. Component tests for the SPA.
Keyset pagination on audit search. Each is in `docs/KNOWN_LIMITATIONS.md` with what it would take.

## Remaining high-priority debt

1. **Nothing outside the database anchors the audit chain.** A DBA can rewrite the chain from
   `GENESIS` and verification reports it as valid. The fix is an append-only external sink.
2. **The refresh token is in `localStorage`.** One XSS is a seven-day session. The fix is an
   `HttpOnly` cookie plus CSRF protection.
3. **The chain lease has no fencing token.** One hung writer stops every governance write in the
   deployment. The fix is a lease number the database checks.
4. **A revocation whose publish fails is invisible for 24 hours.** The rows are right, the other
   instances do not look at them. The fix is a publish-first ordering or a much shorter version TTL.
5. **No second-factor recovery path.** A lost authenticator is an administrator task. The fix is
   recovery codes.

## What a reviewer should check first

Whether the audit chain's isolation claim holds in the deployment they are buying: one database, one
chain, one lease. Whether they can accept that sign-in depends on Redis. Whether the 345,600
messages a day ceiling is above their joiner/mover/leaver volume. And whether "the reconciler reports
drift" is enough, or whether they expect the tool to fix it.
