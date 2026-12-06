# ADR 0010: A Replayed Refresh Token Revokes the Account, Not the Family

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

Refresh tokens rotate. When a token that has already been rotated comes back, two parties hold
it: the client that legitimately rotated it and whoever else has a copy. The question is how
much to revoke in response.

The token itself names one family (`SessionId` + `Generation`). The natural, minimal response is
to finish that family: revoke its live tokens, force that device to sign in again. The problem
is that the attacker who has a copy of an old token has had it since before the rotation, which
means the compromise is not scoped to the family. If the attacker also took the token that
replaced it, or a token from another session of the same account, revoking one family leaves
them working.

There is no evidence available at detection time that would scope the damage: the request that
presents a replayed token carries a user agent and an IP, and both are attacker-controlled.

## Decision

A replay ends the account's sessions.

`TokenService.RevokeForReuseAsync` raises `TokenVersion`, ends every `UserSession` of the
account, revokes every live refresh token of the account, publishes the session markers to
shared state, and writes `Security.RefreshTokenReuseDetected` with outcome `Blocked` in the same
transaction as the revocations.

Two cases are deliberately excluded, because a false positive here signs a user out of
everything:

- **A token revoked without being replaced** (sign-out, ended session, leaver) is a stale client.
  Refused, no account-wide action. `RefreshResult.SessionEnded` or `Rejected`.
- **A presentation within `RefreshToken:ReuseGraceSeconds`** of the rotation (default 0) is
  treated as a client double submit. The default is strict on purpose.

The losing side of a simultaneous rotation race is classified the same way as a plain replay, so
detection does not depend on which instance saw the second presentation.

## Alternatives considered

1. **Revoke the family only.** Cheaper for the user and wrong for the threat: the compromise is
   not confined to one family, and the attacker's other session survives. Rejected.
2. **Revoke the family and notify the user, but leave the account usable.** Rejected: the user
   cannot act on a notification faster than the attacker can use the token they already hold.
3. **Revoke everything but keep the session that presented the replay alive** (assume the
   presenting client is the victim). Rejected: the presenting client is as likely to be the
   attacker, and "the token was replayed from the victim's device" is not something the system
   can distinguish.
4. **A short lockout instead of revocation** (for example 15 minutes of denial). Rejected: it
   leaves every other token live.
5. **Escalate to a human and take no automated action.** Rejected: detection without containment
   means the attacker wins the race to use the token.
6. **Per-device binding of refresh tokens** (a device id the token must match). Attractive, and
   it would allow a narrower response, but it needs attestation to be worth anything: a device id
   the client supplies is just another string the attacker has.

## Consequences

- **Positive.** One stolen token cannot be used quietly. The blast radius is chosen by the
  defender, not by the attacker, and the attacker loses their own access at the same moment.
- **Positive.** The response is one transaction: the version bump, the session revocations and
  the audit row commit together, and every instance sees the new version on its next validation.
- **Negative.** A genuine client bug that replays a token signs the user out of every device. The
  grace window exists for this and defaults to zero, so the default behaviour is "the user is
  inconvenienced, visibly and recoverably".
- **Negative.** An attacker who holds a token can deliberately trigger the lockdown as a denial
  of service against the user. Accepted: a logged-out user is a recoverable state, an
  undetected intruder is not.
- **Negative.** The revocation publish happens before the commit and does not catch, so with
  Redis unreachable the whole response fails with a 500 and the account is not revoked. The
  attacker gains nothing (the presented token was already revoked by rotation) but the
  containment does not happen. Recorded in `docs/FAILURE_MODES.md` entry 8.
- **Negative.** The user is told "all sessions for this account have been revoked" and nothing
  else. There is no self-service way to see what happened; the audit row and the session list are
  administrator-facing. A real deployment wants a notification here.
