using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Infrastructure.BackgroundServices;

public sealed class ExpiryWorkerState
{
    private readonly object _gate = new();
    public DateTime? LastRunStartedAt { get; private set; }
    public DateTime? LastSuccessAt { get; private set; }
    public string? LastError { get; private set; }
    public int LastBatchExpiredCount { get; private set; }
    public int LastBatchDeadLetterCount { get; private set; }

    public void RecordSuccess(int expiredCount, int deadLetterCount)
    {
        lock (_gate)
        {
            LastRunStartedAt ??= DateTime.UtcNow;
            LastSuccessAt = DateTime.UtcNow;
            LastError = deadLetterCount > 0 ? $"{deadLetterCount} request(s) failed after retries." : null;
            LastBatchExpiredCount = expiredCount;
            LastBatchDeadLetterCount = deadLetterCount;
        }
    }

    public void MarkStarted()
    {
        lock (_gate)
        {
            LastRunStartedAt = DateTime.UtcNow;
        }
    }

    public void RecordFailure(string error)
    {
        lock (_gate)
        {
            LastError = error;
        }
    }
}

/// <summary>
/// Idempotent background service that expires temporary access grants with
/// bounded per-item retries and isolated error handling so one failed item
/// cannot block expiration of remaining grants.
/// </summary>
public class AccessExpiryService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ExpiryWorkerState _state;
    private readonly IAccessDeskMetrics _metrics;
    private readonly ILogger<AccessExpiryService> _logger;
    private readonly TimeSpan _checkInterval = TimeSpan.FromHours(1);
    private const int MaxItemAttempts = 3;

    public AccessExpiryService(
        IServiceScopeFactory scopeFactory,
        ExpiryWorkerState state,
        IAccessDeskMetrics metrics,
        ILogger<AccessExpiryService> logger)
    {
        _scopeFactory = scopeFactory;
        _state = state;
        _metrics = metrics;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AccessExpiryService started");

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunCycleAsync(stoppingToken);
            await Task.Delay(_checkInterval, stoppingToken);
        }
    }

    public async Task RunCycleAsync(CancellationToken ct = default)
    {
        _state.MarkStarted();

        try
        {
            using var queryScope = _scopeFactory.CreateScope();
            var requestRepo = queryScope.ServiceProvider.GetRequiredService<IAccessRequestRepository>();
            var expiredIds = (await requestRepo.GetExpiredApprovedRequestsAsync(ct))
                .Select(r => r.Id)
                .ToList();

            int succeeded = 0;
            int deadLettered = 0;

            foreach (var requestId in expiredIds)
            {
                bool processed = await TryExpireWithRetryAsync(requestId, ct);
                if (processed)
                    succeeded++;
                else
                    deadLettered++;
            }

            _state.RecordSuccess(succeeded, deadLettered);
            if (succeeded > 0)
                _logger.LogInformation("Expired {Count} access request(s)", succeeded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _metrics.RecordExpiryWorkerFailure();
            _state.RecordFailure(ex.Message);
            _logger.LogError(ex, "Error during access expiry check");
        }
    }

    private async Task<bool> TryExpireWithRetryAsync(int requestId, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= MaxItemAttempts; attempt++)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var requestRepo = scope.ServiceProvider.GetRequiredService<IAccessRequestRepository>();
                var auditRepo = scope.ServiceProvider.GetRequiredService<IAuditLogRepository>();
                var notifRepo = scope.ServiceProvider.GetRequiredService<INotificationRepository>();
                var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

                var request = await requestRepo.GetByIdWithDetailsAsync(requestId, ct);
                if (request is null || request.Status != RequestStatus.Approved)
                    return true; // Already transitioned (idempotent)

                await unitOfWork.ExecuteInTransactionAsync(async token =>
                {
                    request.Expire();

                    await auditRepo.AddAsync(AuditLog.Create(
                        AuditActions.RequestExpired,
                        EntityTypes.AccessRequest,
                        request.Id,
                        actorId: null,
                        oldValues: nameof(RequestStatus.Approved),
                        newValues: nameof(RequestStatus.Expired),
                        details: $"Access expired after {request.DurationDays} days.",
                        accessRequestId: request.Id,
                        correlationId: "expiry-worker"), token);

                    await notifRepo.AddAsync(new Notification
                    {
                        RecipientId = request.RequesterId,
                        Type = NotificationType.AccessExpired,
                        Message = $"Your access to {request.Application?.Name ?? "an application"} has expired and been revoked.",
                        Link = $"/requests/{request.Id}",
                        AccessRequestId = request.Id
                    }, token);

                    await unitOfWork.SaveChangesAsync(token);
                }, ct);

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _metrics.RecordExpiryWorkerFailure();
                _logger.LogWarning(ex, "Attempt {Attempt}/{MaxAttempts} failed expiring request {RequestId}",
                    attempt, MaxItemAttempts, requestId);

                if (attempt < MaxItemAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * attempt), ct);
            }
        }

        _logger.LogError("Dead-lettered expiration of request {RequestId} after {MaxAttempts} failed attempts",
            requestId, MaxItemAttempts);
        return false;
    }
}
