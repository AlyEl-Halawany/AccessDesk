# Multi-factor authentication

This is the written story for the second factor: what the system did before, what it does now,
what a real deployment would do, and where the line between "tested" and "asserted" sits.

## Before this change

Nothing. Authentication was a single factor: a password checked by ASP.NET Core Identity, or an
id token from an external provider. A stolen password was a full session, and the only thing
standing between the attacker and the account was the login rate limit.

ASP.NET Core Identity was already storing the material a TOTP factor needs
(`TwoFactorEnabled`, the authenticator key and its recovery codes), but no endpoint or sign-in
path used it.

## What the system does now

**Enrolment** (`POST /api/auth/mfa/enroll`, authenticated):

1. reads the user's authenticator key from Identity, generating one if it does not exist;
2. returns the shared key and the `otpauth://totp/...` URI an authenticator app scans.

**Confirmation** (`POST /api/auth/mfa/confirm`, authenticated): verifies one code from the app and
sets `TwoFactorEnabled`. Until a code has been verified, the account is not protected, so enabling
is a two-step action rather than a flag.

**Sign-in** (`POST /api/auth/login`): a correct password for an account with `TwoFactorEnabled`
does **not** produce a session. It produces a challenge:

```json
{ "mfaRequired": true, "challengeId": "...", "expiresAt": "...", "factor": "Totp" }
```

The challenge is a random 32-byte handle held in shared state with a five-minute TTL. It carries
only the user id, and it is redeemed with a compare-and-delete, so it works once on any instance
and cannot be redeemed twice by two instances racing.

**Completion** (`POST /api/auth/mfa/verify`, anonymous, rate limited like login): redeems the
challenge, verifies the code, and only then starts the session. The session, its refresh-token
family and the audit entries are the same code paths as a password sign-in, so a session that
required a second factor is indistinguishable afterwards from one that did not, except in the
audit trail (`Security.MfaSucceeded` / `Security.MfaFailed`).

**Replay protection**: the accepted time step is written to shared state with
`SetStringIfAbsentAsync`, so the same six digits cannot be used twice, on the same instance or a
different one. This is the failure a per-process cache cannot prevent.

## The factor behind the seam

```csharp
public interface ISecondFactorVerifier
{
    string Name { get; }
    Task<bool> VerifyAsync(ApplicationUser user, string code, CancellationToken ct = default);
}
```

Two implementations ship:

| Implementation | What it is | When it is registered |
| --- | --- | --- |
| `TotpSecondFactorVerifier` | Real RFC 6238 TOTP: HMAC-SHA1 over the 30-second step, six digits, one step of drift either way, replay-protected through shared state | `Authentication:Mfa:Provider = "Totp"` (the default) |
| `MockSecondFactorVerifier` | Accepts one configured code and nothing else. It exercises the whole flow and is not a factor | `Authentication:Mfa:Provider = "Mock"` |

The container **refuses to build the mock in Production**: `AddInfrastructure` throws at
resolution time if the environment is Production and the provider is Mock. A mock factor in
production would be worse than no factor, because it would look like one.

## What a real deployment would do

The seam is the point. Replacing TOTP with something stronger changes one registration:

- **WebAuthn / passkeys**: a `WebAuthnSecondFactorVerifier` holding credential ids on the user,
  with the challenge issued by the server and signed by the authenticator. Phishing-resistant, and
  the right default for administrators.
- **Push approval**: the same `ISecondFactorVerifier` shape, with the verification step waiting on
  a shared-state key that the approval writes.
- **Recovery codes**: Identity already supports them (`GenerateNewTwoFactorRecoveryCodesAsync`).
  They are not exposed by this API yet; a deployment that enables a factor needs them, or a lost
  phone becomes a locked account and a support ticket.
- **Step-up authorization**: the same challenge mechanism can be required for a single sensitive
  action rather than the whole sign-in, by issuing a challenge from the action instead of from
  login.

Two things are deliberately **not** done:

- the external OIDC path does not itself demand a second factor. Whether the provider already
  applied one is a claim in the token (`amr`, conditional-access claims) that this code does not
  interpret, and interpreting it wrongly is worse than not interpreting it. A deployment that
  needs "provider MFA must have happened" must add that check explicitly.
- there is no "remember this device". Every sign-in on an MFA-enabled account needs a code. That
  is the safe default, not a finished product.

## Proof

| Claim | Proven by |
| --- | --- |
| Enrolment, confirmation, challenge at sign-in, completion with a real TOTP code | `MfaIntegrationTests.Enrolling_a_totp_factor_makes_every_later_sign_in_require_a_code` |
| A wrong code is refused | same test |
| A challenge cannot be redeemed twice | same test |
| The factor is swappable by configuration | `MfaIntegrationTests.The_factor_can_be_swapped_for_the_mock_by_configuration` |
| An account without a factor signs in with one request | `MfaIntegrationTests.A_user_without_a_second_factor_signs_in_with_one_request` |

What the tests do not prove: that a real authenticator app and this implementation agree on the
clock, because the tests compute the code with the same helper the verifier uses. The algorithm is
RFC 6238 and the digits/period are standard, but the only way to prove interoperability is to scan
the QR code with a phone and type the six digits.
