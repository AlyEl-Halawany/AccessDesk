using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// The API wired to a shared store that answers everything except writes to the session
/// markers: the publish that happens after a revocation has committed.
/// </summary>
public sealed class SessionMarkerOutageFactory : AccessDeskWebApplicationFactory
{
    public SessionMarkerFailingStore Store { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDistributedStateStore>();
            services.AddSingleton<IDistributedStateStore>(Store);
        });
    }
}
