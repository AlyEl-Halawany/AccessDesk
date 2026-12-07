using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Custom WebApplicationFactory that swaps SQL Server for an isolated EF Core InMemory database
/// so integration tests run fast without needing a live SQL Server instance.
/// </summary>
public class AccessDeskWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _dbName = $"AccessDeskTest_{Guid.NewGuid()}";
    private readonly IEnumerable<IInterceptor> _interceptors;

    public AccessDeskWebApplicationFactory() : this([]) { }

    /// <summary>
    /// Interceptors for the test context. A test that needs to observe or fail a save passes
    /// them here rather than re-registering the context: a second registration would get its own
    /// in-memory database and lose the seed.
    /// </summary>
    protected AccessDeskWebApplicationFactory(IEnumerable<IInterceptor> interceptors)
        => _interceptors = interceptors;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Jwt:Secret", "IntegrationTest-Super-Secret-Key-32Chars!");
        builder.UseSetting("Jwt:Issuer", "AccessDesk");
        builder.UseSetting("Jwt:Audience", "AccessDesk");

        // Every class gets its own in-memory database, but a shared Redis is one namespace and
        // the seeded users have the same ids in every database. Without this prefix, one class
        // revoking all sessions for user 6 bumps the token version another class's user 6 is
        // holding, and that class's fresh token is refused. Isolate the keys the same way the
        // database is isolated.
        builder.UseSetting("DistributedState:KeyPrefix", $"accessdesk:test:{_dbName}:");

        builder.ConfigureServices(services =>
        {
            // Remove the real SQL Server DbContext and EF Core 9 provider configuration
            var descriptors = services
                .Where(d => d.ServiceType == typeof(DbContextOptions<AccessDeskDbContext>)
                         || d.ServiceType == typeof(DbContextOptions)
                         || d.ServiceType == typeof(IDbContextOptionsConfiguration<AccessDeskDbContext>))
                .ToList();

            foreach (var d in descriptors)
                services.Remove(d);

            // Register InMemory database for isolated test runs
            services.AddDbContext<AccessDeskDbContext>(options =>
                options.UseInMemoryDatabase(_dbName).AddInterceptors(_interceptors));

            // Seed demo users, roles, apps, and sample requests
            var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();
            var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("TestSeeder");
            DatabaseSeeder.SeedAsync(scope.ServiceProvider, logger).GetAwaiter().GetResult();
        });
    }
}
