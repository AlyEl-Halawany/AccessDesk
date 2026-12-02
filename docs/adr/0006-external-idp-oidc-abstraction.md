# ADR 0006: External Identity Provider (OIDC) Abstraction

- **Status:** Accepted
- **Date:** 2026-12-03

## Context
Enterprise deployments of an IGA system authenticate employees via corporate Single Sign-On (Microsoft Entra ID, Okta, PingFederate) rather than local passwords, while local development and isolated CI require self-contained Identity credentials.

## Decision
Introduce `IExternalIdentityProvider` and `OidcSettings` (`Authentication:Oidc`) in `AccessDesk.Application` with a configuration-driven `ConfiguredExternalIdentityProvider` implementation and `GET /api/auth/providers` discovery endpoint. Local ASP.NET Core Identity remains active for development/testing while keeping the seam clean to plug in OIDC `id_token` validation and JIT user provisioning without refactoring controllers or authorization policies.

## Consequences
- **Positive:** Clear separation between identity verification and internal RBAC/IGA authorization (`Employee`, `Manager`, `AppOwner`, `SecurityAdmin`).
- **Negative:** Full OIDC JWKS validation and group-to-role claim mapping are stubbed behind configuration until a real IdP tenant is bound.

## Alternatives Considered
1. **Hardcoding ASP.NET Identity everywhere with no abstraction:** Makes migrating to enterprise SSO invasive later.
2. **Requiring Entra ID / Keycloak immediately:** Breaks frictionless local setup and offline CI execution.
