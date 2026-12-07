# Identity and session security

This document describes how AccessDesk authenticates a person, how it keeps a session honest
after the sign-in, and exactly which of those claims is proven against a real component, which
against a stub, and which is not proven at all.

## What exists now

```
POST /api/auth/login        password  ->  session + access token + refresh token
POST /api/auth/external     id token  ->  session + access token + refresh token
POST /api/auth/mfa/verify   challenge + code -> session + access token + refresh token
POST /api/auth/refresh      refresh token -> new pair inside the same family
POST /api/auth/logout       ends the session behind a refresh token
GET  /api/auth/sessions     the caller's sessions
DELETE /api/auth/sessions/{id}
GET  /api/auth/users/{userId}/sessions                    (SecurityAdmin)
DELETE /api/auth/users/{userId}/sessions/{sessionId}      (SecurityAdmin, audited)
POST /api/auth/revoke-sessions                            (every session of the caller)
POST /api/auth/mfa/enroll | /mfa/confirm
```

## Sessions

A sign-in creates one row in `UserSessions`. The session id is embedded in the access token as
the `sid` claim, and every refresh token issued by that sign-in belongs to it
(`RefreshTokens.SessionId`, with `Generation` counting the rotations).

The session is the unit a person sees and the unit they end. It records the derived device label,
the raw user agent, the address at sign-in and at the last refresh, when it started, when it was
last used, and an **absolute** expiry. The expiry does not slide on refresh: a stolen refresh
token cannot keep a session alive forever.

```
UserSessions 1 --- n RefreshTokens (one family)
     |                    |
     |                    +-- Generation 0, 1, 2 ... one live at a time
     +-- sid claim in every access token issued for this session
```

### What a delete removes

The schema has exactly one cascade path into `RefreshTokens`, and it runs through the session:

```
AspNetUsers  -> UserSessions   ON DELETE CASCADE    a user's sessions go with the user
UserSessions -> RefreshTokens  ON DELETE CASCADE    a session owns its token family
AspNetUsers  -> RefreshTokens  ON DELETE NO ACTION  UserId is a copy of the session's user
```

`RefreshTokens.UserId` is a denormalised copy of the session's user, kept so a token can be found
and revoked per user without joining through the session. It is a reference, not an ownership edge.
When it cascaded as well, `RefreshTokens` had two delete paths from `AspNetUsers` and SQL Server
refused the schema outright (`Introducing FOREIGN KEY constraint ... may cause cycles or multiple
cascade paths`), so no fresh database could be built at all. The migration that introduced the
second path is the one that removes the first, and `SqlServerMigrationCascadePathTests` fails on the
generated DDL if another one appears.

The consequence worth knowing: a refresh token with no `SessionId` (issued before sessions existed)
has no delete path from `AspNetUsers`. `TokenService` adopts it into a session on its next rotation;
until then, a hard delete of its user fails on the foreign key instead of quietly leaving the row
behind. The product never hard-deletes users - the leaver path deactivates and revokes - so this is
a fail-loud edge, not a live path.

## Rotation and reuse detection across instances

Rotation is a conditional update. `RefreshToken.Version` is an optimistic concurrency token, so
the `UPDATE` that revokes a token carries `WHERE Id = @id AND Version = @version`. Two instances
cannot both rotate the same token:

- the winner writes the successor into the family;
- the loser gets `DbUpdateConcurrencyException`, re-reads the row, sees it revoked and rotated,
  and classifies the presentation as a **replay**.

That is the whole cross-instance mechanism. It does not need a lock, a leader, or a local cache,
because the database is the arbiter and the version column is what makes the decision atomic.

On a replay the family is finished. Every session of the account is revoked, every live refresh
token is revoked, and `TokenVersion` is raised. The blast radius is the whole account rather than
one family because a leaked refresh token cannot be scoped to the device it was taken from. A
token that was revoked **without** being replaced (sign-out, ended session, leaver) is a stale
client, not an attack, and is refused without further damage.

`RefreshToken:ReuseGraceSeconds` (default `0`) can widen the window in which a second
presentation is treated as a client double submit. The default is strict on purpose: a false
positive signs the user out and is visible and recoverable, while a missed replay is silent.

## Revocation that every instance sees

![Token revocation across two instances](diagrams/revocation.png)


Two keys in shared state (`IDistributedStateStore`, Redis in deployment) decide whether an
access token is still good:

| Key | Value | Meaning |
| --- | --- | --- |
| `auth:token-version:{userId}` | integer | lowest token version the user may present |
| `auth:session:{sessionId}` | `active` / `revoked` | whether the session still exists |

Both are read in **one round trip** (`GetStringsAsync`, `MGET` on Redis), which is why
`ITokenRevocationStore.GetAccessTokenStateAsync` exists instead of two separate lookups.

Ordering is deliberate: a revocation is published to shared state **before** the rows commit. If
the store cannot be reached the operation fails and nothing is reported as done, because "the
session has ended" must not be a claim that is only true on the instance that made it. If the
commit then fails, the marker is put back. A missing entry is never a missed revocation: a miss
falls back to SQL Server, and if SQL is unreachable too the token is refused.

Ending **one** session does not move the token version. That is the difference between "sign out
of this device" and "sign out everywhere": the session marker alone retires the access tokens
that carry the session id, so the user's other devices keep working.

## External OpenID Connect provider

`Authentication:Oidc` is off by default, and the local Identity path is untouched while it is off.
When it is on:

- the provider reads `{Authority}/.well-known/openid-configuration` over HTTP, caches it, and
  fetches the advertised `jwks_uri`;
- an id token is validated for signature (RS256 against the published keys), issuer, audience
  (`ClientId`) and lifetime, with two minutes of clock skew;
- `POST /api/auth/external` maps the subject to a local account, links it on first use (or
  provisions it when `JitProvisionUsers` is true), and issues a normal AccessDesk session;
- the **local account keeps the roles**. The provider authenticates; AccessDesk authorizes.
  Roles in the id token are read and reported, but they are not mapped onto local roles, because
  an unreviewed mapping from a tenant's group claim to a governance role is an access grant.
- `AllowLocalLogin` (default `true`) keeps the password endpoint as a fallback and can be turned
  off once a tenant has migrated.

The provider seam is `IExternalIdentityProvider`. Nothing outside `OidcExternalIdentityProvider`
knows which vendor is behind it: Entra ID and Okta are both a discovery document and a key set.

## Proof boundaries

| Claim | Proven by | Against |
| --- | --- | --- |
| A replay on instance B revokes the family and instance A rejects the session and the rotated token | `RefreshTokenFamilyMultiInstanceTests.A_replay_on_one_instance_revokes_the_family_everywhere` | Two service containers, one SQLite database with real transactions and a real conditional update, one shared state store |
| A session ended on instance B is rejected by instance A, without moving the token version | `RefreshTokenFamilyMultiInstanceTests.A_session_ended_on_one_instance_is_rejected_by_the_other` | as above |
| Two instances rotating at once produce one rotation and at most one live token | `RefreshTokenFamilyMultiInstanceTests.Two_instances_rotating_at_once_never_fork_the_family` | as above |
| Ending a session kills its access token and its refresh token over HTTP | `SessionSecurityIntegrationTests.Ending_a_session_kills_its_access_token_and_its_refresh_token` | In-process API over the real pipeline, EF InMemory database |
| The session list identifies a device and marks the current session | `SessionSecurityIntegrationTests.The_session_list_identifies_the_device_and_marks_the_current_session` | as above |
| An administrator can end another user's session and the action is audited | `SessionSecurityIntegrationTests.An_administrator_can_end_another_users_session_and_the_action_is_audited` | as above |
| A non-administrator cannot read or end another user's sessions | `SessionSecurityIntegrationTests` (two cases) | as above |
| A valid id token from a discovery-speaking provider signs in and provisions an account | `OidcSignInIntegrationTests.A_valid_id_token_signs_in_and_provisions_a_linked_account` | A stub provider serving a real discovery document, a real JWKS and RS256-signed tokens over loopback HTTP |
| A broken signature, wrong audience or expired token is refused | `OidcSignInIntegrationTests` (three cases) | as above |
| The external endpoint is closed when the provider is off, and local login still works when it is on | `OidcSignInIntegrationTests` (two cases) | as above |
| Every statement in the migration history leaves at most one cascade path into a table, and the model agrees with the migrations about every delete behaviour | `SqlServerMigrationCascadePathTests` (five cases) | The DDL the SQL Server provider generates from the migrations. No engine runs it; the script is read, not executed |

### What the two-container proof does not cover

The shared store in the harness is `InMemoryDistributedStateStore`, one lock over a dictionary
shared by two containers in one process. It proves the coordination logic and the key layout
across two containers that share nothing else. It does **not** prove Redis: the `MGET` behaviour,
TTL expiry, eviction, failover, or recovery from a real outage. `RedisMultiInstanceTests` covers
those scenarios and is skipped on a machine without a server, exactly as it is for token versions
and rate limiting.

The database in the harness is SQLite, not SQL Server. The conditional update it exercises is the
same `UPDATE ... WHERE Version = @version` EF generates for SQL Server, and the concurrency token
is mapped the same way, but the two engines are not identical. `SqlServerConcurrencyTests` is the
place a SQL Server run would repeat the claim.

### What the OIDC proof does not cover

The stub provider is not a tenant. Not proven, and required before a real deployment:

- the **authorization-code exchange** (the current seam validates a token the client already
  has; a production deployment with a client secret should redeem the code server-side);
- `nonce` and PKCE binding between the authorization request and the id token;
- tenant-specific claim shapes: `preferred_username` vs `email` vs `upn`, group overage claims,
  and the `roles` claim only existing for app roles;
- conditional access, device compliance and the MFA claims a tenant can attach;
- key rollover at the provider, which the `ConfigurationManager` cache should handle but has not
  been observed against a real rotation.

Until those are run against a real tenant, treat the external path as *implemented and exercised
against the protocol*, not as *verified against a vendor*.

## The amended migration, and who has to act

`20261206230442_AddUserSessionsAndRefreshTokenFamilies` was amended in place. As written first, it
left `RefreshTokens` reachable from `AspNetUsers` by two cascade paths (the direct
`FK_RefreshTokens_AspNetUsers_UserId` and `AspNetUsers -> UserSessions -> RefreshTokens`), which SQL
Server refuses, so no fresh database could be built. The file now drops the direct foreign key
before it creates the session path and re-adds `RefreshTokens.UserId` as `ON DELETE NO ACTION`.

Anyone who applied the earlier version locally keeps a schema SQL Server would not have created, and
`__EFMigrationsHistory` still holds the row for this migration, so it never runs again. Recreate the
database: `dotnet ef database drop --force` then `dotnet ef database update`. There is no in-place
repair, and a database that was never built from this migration is not affected.
