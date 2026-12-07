# ADR 0014: Rate Limits Fail Closed Only Where They Protect a Credential

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

Four policies guard the API: `login` (5 per minute), `auth-refresh` (15), `api-write` (60) and a
global 180. They are enforced against shared state so the budget is the deployment's, not each
instance's, which means every one of them can be asked to make a decision while the store is
unreachable.

The two available answers are both wrong in some situation. Refuse and a store outage becomes a
sign-in outage. Allow and a store outage becomes an unlimited window against whatever the limit was
protecting.

The policies are not protecting the same thing. `login` and `auth-refresh` protect a credential:
without them, a password or a refresh token can be guessed at whatever rate the attacker can
sustain, and nothing downstream stops it. `api-write` and `global` shed load. There is no attacker
behind them; they exist so one caller cannot take the deployment down.

## Options considered

1. **All fail open.** Maximum availability. During a store outage, login is unbounded, which is the
   one thing a rate limit on login exists to prevent.
2. **All fail closed.** Maximum safety. A store outage then stops every request in the deployment,
   which is a worse outage than the load the limits were preventing.
3. **Fail closed on the credential paths, open on the load-shedding paths.** Chosen.
4. **Per-instance fallback counters in memory when the store is down.** Closer to correct than
   either extreme, but the budget silently becomes N times the configured value with N instances,
   and the number an operator reads is then wrong in a way nothing reports.

## Decision

1. `login` and `auth-refresh` fail closed. When the store is unreachable the limiter refuses with a
   synthetic 30-second `Retry-After` and records the rejection with reason `store_unavailable`.
2. `api-write` and the global limiter fail open. When the store is unreachable the request is
   allowed and the outage is counted.
3. Every decision taken during an outage increments
   `accessdesk_ratelimit.store_outages_total{policy,fail_closed}`, whether it let traffic through or
   refused it. An outage that lets traffic through is still a decision, and without the series it
   reads as calm traffic.
4. The window is fixed at 60 seconds per policy and per partition, where the partition is the user
   id once authenticated and the client IP before that. The policy name is part of the key, so the
   login budget and the global budget are separate counters.
5. Under `Testing` the budgets are raised (1000/1000/2000/5000) so the suite does not rate-limit
   itself.

## Consequences

- **Positive.** The failure mode of each policy matches what it protects. An operator reading
  `/health/ready` sees `distributed_state: Unhealthy` and can predict that sign-in is refused and
  ordinary traffic is not.
- **Positive.** The outage counter makes the difference visible in a dashboard instead of in a
  post-incident guess.
- **Negative.** A store outage is a sign-in outage. Nobody can log in while Redis is down, even
  though the passwords and the database are fine. That is deliberate and it is the single most
  visible consequence of this decision.
- **Negative.** A fixed window allows twice the stated rate across a boundary: the full budget in
  the last second of one window and the full budget in the first second of the next. Login is 5 per
  minute, so the peak is 10 in a second at a boundary. A sliding window or a token bucket would fix
  it and cost a sorted set per partition instead of one counter.
- **Negative.** Fail-open policies do nothing at all during an outage. An attacker who can take the
  store down gets unlimited write traffic, which is a denial-of-service on the database rather than
  on the API.

## What it costs

Sign-in availability now depends on Redis, permanently. That is a real dependency added to the
authentication path, and it was accepted because the alternative, an unbounded login endpoint, is
worse in exactly the incident where someone is trying to exploit it. The cost is documented in
`docs/FAILURE_MODES.md` entry 1c so an operator does not spend an hour diagnosing 429s as an auth
bug.
