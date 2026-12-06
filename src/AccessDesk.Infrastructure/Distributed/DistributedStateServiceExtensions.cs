using AccessDesk.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AccessDesk.Infrastructure.Distributed;

/// <summary>
/// Registers the shared state every multi-instance guarantee depends on.
/// <para>
/// With <c>DistributedState:RedisConnectionString</c> set, Redis backs revocation, rate
/// limiting and audit sequencing and the state is genuinely shared. Without it, the same
/// production code runs over <see cref="InMemoryDistributedStateStore"/>, which is correct for
/// one instance only; readiness says so, and the deployment must not be scaled out.
/// </para>
/// </summary>
public static class DistributedStateServiceExtensions
{
    public static IServiceCollection AddDistributedState(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(DistributedStateOptions.SectionName);
        services.Configure<DistributedStateOptions>(section);

        var options = section.Get<DistributedStateOptions>() ?? new DistributedStateOptions();

        if (string.IsNullOrWhiteSpace(options.RedisConnectionString))
        {
            services.AddSingleton<IDistributedStateStore, InMemoryDistributedStateStore>();
        }
        else
        {
            services.AddSingleton<IDistributedStateStore, RedisDistributedStateStore>();
        }

        services.AddSingleton<IAuditChainGate, DistributedAuditChainGate>();

        return services;
    }
}
