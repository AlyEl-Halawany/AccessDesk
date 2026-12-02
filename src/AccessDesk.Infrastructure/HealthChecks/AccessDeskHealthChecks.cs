using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using AccessDesk.Infrastructure.BackgroundServices;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.Infrastructure.HealthChecks;

public sealed class DatabaseHealthCheck : IHealthCheck
{
    private readonly AccessDeskDbContext _db;

    public DatabaseHealthCheck(AccessDeskDbContext db) => _db = db;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var canConnect = await _db.Database.CanConnectAsync(cancellationToken);
            return canConnect
                ? HealthCheckResult.Healthy("Database connection succeeded.")
                : HealthCheckResult.Unhealthy("Database connection returned false.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Database connectivity check failed.", ex);
        }
    }
}

public sealed class ExpiryWorkerHealthCheck : IHealthCheck
{
    private readonly ExpiryWorkerState _state;

    public ExpiryWorkerHealthCheck(ExpiryWorkerState state) => _state = state;

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (_state.LastError is not null && _state.LastSuccessAt is null)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"Expiry worker has not completed a clean cycle: {_state.LastError}"));
        }

        var data = new Dictionary<string, object>
        {
            ["lastRunStartedAt"] = _state.LastRunStartedAt?.ToString("O") ?? "never",
            ["lastSuccessAt"] = _state.LastSuccessAt?.ToString("O") ?? "never",
            ["lastBatchExpiredCount"] = _state.LastBatchExpiredCount,
            ["lastBatchDeadLetterCount"] = _state.LastBatchDeadLetterCount
        };

        return Task.FromResult(_state.LastBatchDeadLetterCount > 0
            ? HealthCheckResult.Degraded("Expiry worker encountered dead-lettered items.", data: data)
            : HealthCheckResult.Healthy("Expiry worker is healthy.", data));
    }
}

public sealed class SmtpHealthCheck : IHealthCheck
{
    private readonly SmtpSettings _smtp;

    public SmtpHealthCheck(IOptions<SmtpSettings> smtp) => _smtp = smtp.Value;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(500));
            await tcp.ConnectAsync(_smtp.Host, _smtp.Port, cts.Token);
            return HealthCheckResult.Healthy($"SMTP relay reachable at {_smtp.Host}:{_smtp.Port}.");
        }
        catch
        {
            return HealthCheckResult.Degraded(
                $"SMTP relay unreachable at {_smtp.Host}:{_smtp.Port}; email dispatch degrades without blocking workflows.");
        }
    }
}
