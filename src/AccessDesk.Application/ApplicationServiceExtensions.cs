using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Behaviors;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Handlers;
using AccessDesk.Application.Provisioning;

namespace AccessDesk.Application;

/// <summary>
/// Registers all Application layer services into the DI container.
/// Called from the API project's Program.cs.
/// </summary>
public static class ApplicationServiceExtensions
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        // Register all MediatR handlers from this assembly
        services.AddMediatR(cfg =>
            cfg.RegisterServicesFromAssembly(typeof(ApplicationServiceExtensions).Assembly));
        // Outbox delivery: handlers run from the background processor, not from the request.
        services.AddSingleton<IOutboxSerializer, OutboxSerializer>();
        services.AddScoped<IOutboxHandler, GovernanceMetricsOutboxHandler>();
        services.AddScoped<IOutboxHandler, NotificationOutboxHandler>();
        services.AddScoped<IOutboxHandler, EmailOutboxHandler>();

        // Provisioning rides the same outbox. It is registered here rather than beside the
        // lifecycle controllers so that a change raised anywhere - an approval, an expiry, a
        // leaver - reaches the targets without that caller having to know provisioning exists.
        services.AddScoped<IOutboxHandler, ProvisioningOutboxHandler>();
        services.AddScoped<ProvisioningReconciler>();

        services.AddScoped<OutboxHandlerDispatcher>();

        // Resource-aware authorization: one catalogue of rules, one stateless engine. Both are
        // singletons because a decision is a pure function of the principal and the resource
        // facts handed to it, so nothing here holds request state.
        services.AddSingleton(AccessPolicyCatalog.Default);
        services.AddSingleton<IAccessPolicyCatalog>(AccessPolicyCatalog.Default);
        services.AddSingleton<IAccessAuthorization, AccessAuthorization>();

        // Register all FluentValidation validators from this assembly
        services.AddValidatorsFromAssembly(typeof(ApplicationServiceExtensions).Assembly);

        // Tracing runs outermost, so a validation rejection is inside the span that shows the
        // decision rather than outside it. It costs a null check when no collector is listening.
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(TracingBehavior<,>));

        // Add the validation pipeline behavior — it runs validators before every handler
        services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));

        return services;
    }
}
