using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Infrastructure.Observability;

/// <summary>
/// Publishes the number of sessions that are neither ended nor expired.
/// <para>
/// The count is a database question, and a scrape must not turn into a query per scrape: a
/// collector polling every fifteen seconds would put a COUNT on the same connection pool the
/// request path uses. So the value is refreshed on its own cadence and the gauge reads the last
/// answer. A failed refresh leaves the previous value in place rather than reporting zero, which
/// would look like every user being signed out.
/// </para>
/// </summary>
public sealed class SessionMetricsService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAccessDeskMetrics _metrics;
    private readonly ObservabilityOptions _options;
    private readonly ILogger<SessionMetricsService> _logger;

    public SessionMetricsService(
        IServiceScopeFactory scopeFactory,
        IAccessDeskMetrics metrics,
        IOptions<ObservabilityOptions> options,
        ILogger<SessionMetricsService> logger)
    {
        _scopeFactory = scopeFactory;
        _metrics = metrics;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _options.SessionCountRefreshSeconds));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // The previous value stays published: a database blip is not "no sessions".
                _logger.LogDebug(ex, "Could not refresh the active session count");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Counts the live sessions and publishes the gauge. Public so a test can drive it.</summary>
    public async Task<long> RefreshAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDeskDbContext>();

        var now = DateTime.UtcNow;
        var count = await db.UserSessions
            .AsNoTracking()
            .CountAsync(session => session.RevokedAt == null && session.ExpiresAt > now, ct);

        _metrics.SetActiveSessions(count);
        return count;
    }
}
