using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Distributed;
using AccessDesk.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// A context that maps the audit table, the Identity user and the session tables, so the
/// production save path (<see cref="AuditChainSession"/> and <see cref="AuditChainSealer"/>) and
/// the production token service can be driven against a real relational engine on a machine
/// with no SQL Server. It owns its model, but the sealing, the lease, the conditional rotation
/// and the release-after-commit ordering are the shipping code.
/// <para>
/// It deliberately does not use <c>AccessDeskDbContext</c>: that model carries SQL Server column
/// types (<c>nvarchar(max)</c>) that SQLite cannot create, and the point here is a real engine,
/// not the production schema.
/// </para>
/// </summary>
public sealed class AuditChainProbeContext : IdentityDbContext<ApplicationUser, ApplicationRole, int>, IAuditChainLeaseOwner
{
    private readonly AuditChainSession _auditChain;

    public AuditChainProbeContext(
        DbContextOptions<AuditChainProbeContext> options,
        IAuditChainGate auditChainGate,
        Microsoft.Extensions.Options.IOptions<DistributedStateOptions> stateOptions)
        : base(options)
    {
        _auditChain = new AuditChainSession(
            auditChainGate,
            TimeSpan.FromSeconds(Math.Max(stateOptions.Value.AuditChainAcquireTimeoutSeconds, 1)));
    }

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<UserSession> UserSessions => Set<UserSession>();

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        => _auditChain.SaveChangesAsync(
            this, () => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken), cancellationToken);

    public Task ReleaseAuditChainLeaseAsync() => _auditChain.ReleaseAuditChainLeaseAsync();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("AuditLogs");
            entity.HasKey(log => log.Id);
            entity.Ignore(log => log.Actor);
            entity.Ignore(log => log.AccessRequest);
        });

        builder.Entity<ApplicationUser>(entity =>
        {
            // Only what the token service touches: the user row, its version and its state.
            entity.Ignore(user => user.Manager);
            entity.Ignore(user => user.DirectReports);
            entity.Ignore(user => user.SubmittedRequests);
            entity.Ignore(user => user.Notifications);
        });

        builder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("RefreshTokens");
            entity.HasKey(token => token.Id);
            entity.Ignore(token => token.IsExpired);
            entity.Ignore(token => token.IsRevoked);
            entity.Ignore(token => token.IsActive);
            entity.Ignore(token => token.WasRotated);
            entity.Property(token => token.Version).IsConcurrencyToken();
            entity.HasOne<UserSession>()
                .WithMany()
                .HasForeignKey(token => token.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(token => token.TokenHash).IsUnique();
        });

        builder.Entity<UserSession>(entity =>
        {
            entity.ToTable("UserSessions");
            entity.HasKey(session => session.Id);
            entity.Property(session => session.Id).ValueGeneratedNever();
            entity.Ignore(session => session.IsActive);
            entity.HasOne(session => session.User)
                .WithMany()
                .HasForeignKey(session => session.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}

/// <summary>
/// Two independent service containers over one shared backing store: the closest a single
/// test process can get to two API instances.
/// <para>
/// Neither container can see the other's singletons. The only thing they have in common is
/// the store instance handed to both, which is what a shared Redis is to two real instances,
/// and the database they both write to. Swap the store for a Redis-backed one and the same
/// tests describe a real two-node deployment.
/// </para>
/// </summary>
public sealed class TwoInstanceHarness : IAsyncDisposable
{
    private readonly List<ServiceProvider> _instances = new();
    private readonly SqliteConnection _keepAlive;
    private readonly string _connectionString;

    private readonly Action<IServiceCollection>? _configureServices;

    private TwoInstanceHarness(IDistributedStateStore store, Action<IServiceCollection>? configureServices)
    {
        Store = store;
        _configureServices = configureServices;
        _connectionString =
            $"Data Source=file:accessdesk-multi-{Guid.NewGuid():N}?mode=memory&cache=shared;Default Timeout=30";

        // One connection stays open for the lifetime of the harness; without it SQLite drops
        // the in-memory database as soon as the last connection closes.
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();

        InstanceA = Build();
        InstanceB = Build();
    }

    public IDistributedStateStore Store { get; }

    public IServiceProvider InstanceA { get; }

    public IServiceProvider InstanceB { get; }

    public static async Task<TwoInstanceHarness> CreateAsync(
        Func<IDistributedStateStore>? storeFactory = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var harness = new TwoInstanceHarness(
            storeFactory?.Invoke() ?? new InMemoryDistributedStateStore(),
            configureServices);

        await using var scope = harness.InstanceA.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>().Database.EnsureCreatedAsync();

        return harness;
    }

    public AsyncServiceScope CreateScope(bool instanceA)
        => (instanceA ? InstanceA : InstanceB).CreateAsyncScope();

    public T GetRequiredService<T>(bool instanceA) where T : notnull
        => (instanceA ? InstanceA : InstanceB).GetRequiredService<T>();

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(Store);
        services.Configure<DistributedStateOptions>(_ => { });
        services.AddSingleton<IAuditChainGate, DistributedAuditChainGate>();
        services.AddDbContext<AuditChainProbeContext>(options => options.UseSqlite(_connectionString));
        services.AddSingleton<IOutboxSerializer, OutboxSerializer>();
        services.AddScoped<DbContext>(provider => provider.GetRequiredService<AuditChainProbeContext>());
        services.AddScoped<IOutbox>(provider => new EfOutbox(
            provider.GetRequiredService<DbContext>(),
            provider.GetRequiredService<IOutboxSerializer>()));
        services.AddScoped(provider => new EfUnitOfWork(
            provider.GetRequiredService<DbContext>(),
            provider.GetRequiredService<IOutbox>()));

        _configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = false
        });
        _instances.Add(provider);
        return provider;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in _instances)
            await instance.DisposeAsync();

        await _keepAlive.DisposeAsync();
    }
}

/// <summary>
/// A store whose backend is down. Used to check that each caller degrades the way it says it
/// does when Redis cannot be reached.
/// </summary>
public sealed class UnavailableDistributedStateStore : IDistributedStateStore
{
    private static DistributedStateUnavailableException Down()
        => new("The shared state store is unavailable (test double).");

    public string BackendName => "unavailable";

    public bool IsSharedAcrossProcesses => true;

    public Task<string?> GetStringAsync(string key, CancellationToken ct = default) => throw Down();

    public Task<IReadOnlyDictionary<string, string?>> GetStringsAsync(
        IReadOnlyCollection<string> keys, CancellationToken ct = default) => throw Down();

    public Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, CancellationToken ct = default)
        => throw Down();

    public Task<bool> SetStringIfAbsentAsync(string key, string value, TimeSpan timeToLive, CancellationToken ct = default)
        => throw Down();

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => throw Down();

    public Task<bool> DeleteIfValueMatchesAsync(string key, string expectedValue, CancellationToken ct = default)
        => throw Down();

    public Task<bool> ExtendIfValueMatchesAsync(string key, string expectedValue, TimeSpan timeToLive, CancellationToken ct = default)
        => throw Down();

    public Task<FixedWindowPermit> IncrementFixedWindowAsync(string key, int permitLimit, TimeSpan window, CancellationToken ct = default)
        => throw Down();

    public Task<bool> PingAsync(CancellationToken ct = default) => throw Down();
}
