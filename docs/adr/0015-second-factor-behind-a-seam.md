# ADR 0015: A Second Factor Behind a Seam, With a Mock That Cannot Run in Production

- **Status:** Accepted
- **Date:** 2026-12-07

## Context

Authentication was single factor. ASP.NET Core Identity already held the material a TOTP factor
needs (`TwoFactorEnabled`, the authenticator key, the recovery-code table), but no endpoint or
sign-in path used any of it. A stolen password was a full session.

The product needs a second factor. It also needs the sign-in path to be testable without a phone,
and it needs a reviewer to be able to tell whether a deployment actually has a second factor or a
placeholder. Those two requirements pull in opposite directions: the easiest way to make tests pass
is to stub the factor, and the easiest way to ship a stub is to leave it wired in.

## Options considered

1. **TOTP only, no seam.** Fewest moving parts, nothing to accidentally enable. Every integration
   test that signs in as an MFA-enabled user then needs a real TOTP computation against a real
   secret, which is possible but puts a clock and a secret in every test that touches sign-in.
2. **A hosted provider (Duo, Auth0, Okta Verify) behind the same seam.** Stronger factor, per-user
   cost, an external dependency on the sign-in path, and a contract that has to be re-negotiated for
   every deployment.
3. **WebAuthn as the primary factor.** Phishing-resistant, and the right long-term answer for an
   admin console. It needs a credential store, attestation policy and browser flows that do not
   exist here yet.
4. **A one-method seam with a real TOTP implementation and a mock that refuses to construct in
   Production.** Chosen.

## Decision

1. `ISecondFactorVerifier` has one method, `VerifyAsync(user, code)`, and a `Name` the challenge
   response echoes so a client knows which factor to ask for.
2. `TotpSecondFactorVerifier` is the real implementation. It validates the code against the
   identity's authenticator key and refuses a code that has already been accepted for its time step,
   using `mfa:totp-step:{userId}:{step}` with a 5-minute TTL as the claim. A replayed code loses
   that race wherever it is replayed from.
3. `MockSecondFactorVerifier` accepts one configured code and is selected only when
   `Authentication:Mfa:Provider` is `Mock`. The registration throws if that happens in a Production
   environment, so a deployment that ships with the mock does not start. It fails at startup rather
   than at first sign-in.
4. The challenge is a server-side record in shared state, not a claim in a token: issued at login
   with a 300-second TTL, redeemed once, and redeemable on any instance because the store is shared.
   A password accepted on one instance can be completed on another.
5. The audit rows for challenge issued, challenge failed and sign-in completed are added to the same
   `SaveChanges` as the state change, so a completed sign-in cannot exist without its record.
6. Enrolment is begin, then confirm with a code. The secret is not returned twice; a client that
   loses it starts again.

## Consequences

- **Positive.** The whole flow is real code under test, including challenge issue, redemption, session
  issuance and audit, while the factor itself is a constant in tests.
- **Positive.** A deployment that ships the mock does not start, which is the strongest form of
  "do not use this in production" available without removing the code.
- **Negative.** The mock exists in shipped code. Anyone who can set `Authentication:Mfa:Provider` and
  clear `ASPNETCORE_ENVIRONMENT` has a one-code factor. The startup check is the only thing standing
  between them and that, and configuration is trusted input.
- **Negative.** TOTP is phishable. A code relayed in real time by an attacker works, and no amount of
  step-replay protection changes that. WebAuthn would not have this problem and is not implemented.
- **Negative.** No recovery codes and no alternate factor. A user who loses the authenticator needs an
  administrator to clear MFA on the account. See `docs/KNOWN_LIMITATIONS.md` entry 5.
- **Negative.** Sign-in for an MFA-enabled user now depends on shared state at two points, the
  challenge record and the version publish. Both fail closed, so a store outage locks those users
  out.

## What it costs

One interface, two implementations, a startup guard, and a permanent "which factor is this
deployment using" question that a reviewer has to answer from configuration rather than from the
code. In exchange the sign-in path is testable end to end and a real factor can be added without
touching the flow. WebAuthn would be the next step, behind the same seam.
