# ADR 0001: Clean Architecture and CQRS with MediatR

- **Status:** Accepted
- **Date:** 2026-12-03

## Context
AccessDesk models enterprise access governance rules (two-stage approvals, Separation of Duties, lifecycle state transitions) alongside external concerns (EF Core/SQL Server, ASP.NET Core Identity, MailKit SMTP, HTTP rate limiting). Mixing business invariants into controllers or EF repositories makes rules harder to reason about, test, and evolve.

## Decision
We structure the backend into four projects with inward-pointing dependencies:
- `AccessDesk.Domain`: entities, enums, domain exceptions, domain events, constants, and repository/Unit-of-Work contracts with no EF Core or ASP.NET Core HTTP dependencies.
- `AccessDesk.Application`: MediatR commands/queries, FluentValidation validators, `ValidationBehavior<,>`, and domain event handlers.
- `AccessDesk.Infrastructure`: EF Core `AccessDeskDbContext`, `EfUnitOfWork`, repositories, Identity/JWT services, MailKit SMTP adapter, health checks, metrics, and `AccessExpiryService`.
- `AccessDesk.Api`: thin HTTP controllers, middleware (correlation IDs, ProblemDetails, security headers), rate limiting, and DI composition root.

Simple read endpoints (e.g., dashboard aggregations, audit search) query EF/repositories directly without redundant handler wrappers, while write workflows route through MediatR + FluentValidation + `IUnitOfWork`.

## Consequences
- **Positive:** Domain state transitions and Application handlers can be unit tested rapidly without SQL Server; validation and transactional behavior are uniform.
- **Negative:** Additional project boundaries and DTO mapping boilerplate compared to vertical-slice or single-project MVC APIs.

## Alternatives Considered
1. **Single-project N-layer API:** Faster initial scaffolding, rejected because EF Core and Identity concerns tend to leak into workflow logic.
2. **Full Event Sourcing:** Unnecessary complexity for an operational CRUD + audit-log IGA core; a rich domain model + hash-chained audit table achieves clarity with lower operational overhead.
