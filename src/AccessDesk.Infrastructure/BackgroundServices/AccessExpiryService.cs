using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// Grants this cycle found expired but did not touch because another instance had claimed
    /// them, or because they had already left the approved state. Normal in a multi-instance
    /// deployment, and not a failure.
    /// </summary>
    public int LastBatchSkippedCount { get; private set; }

    public void RecordSuccess(int expiredCount, int deadLetterCount, int skippedCount = 0)
    {
        lock (_gate)
        {
            LastRunStartedAt ??= DateTime.UtcNow;
            LastSuccessAt = DateTime.UtcNow;
            LastError = deadLetterCount > 0 ? $"{deadLetterCount} request(s) failed after retries." : null;
            LastBatchExpiredCount = expiredCount;
            LastBatchDeadLetterCount = deadLetterCount;
            LastBatchSkippedCount = skippedCount;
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
/// Idempotent background service that expires temporary access grants with bounded per-item
/// retries and isolated error handling so one failed item cannot block expiration of the
/// remaining grants.
/// <para>
/// The worker runs in every API instance, so the candidate list it reads is the list every
/// other instance reads too. Before doing any work on a grant it claims that grant with a
/// row-version-guarded update (<see cref="IAccessRequestExpiryStore"/>); a grant another instance has
/// claimed is skipped, not expired again. That is the same shape the outbox uses to lease a
/// message, and it replaces the previous select-then-update loop, which relied on the row
/// version to fail the loser and counted that failure as an expiry failure.
/// </para>
/// </summary>
public class AccessExpiryService : BackgroundService
{
    /// <summary>How long a worker holds a claimed grant before another instance may take it.</summary>
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ExpiryWorkerState _state;
    private readonly IAccessDeskMetrics _metrics;
    private readonly ILogger<AccessExpiryService> _logger;
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _checkInterval = TimeSpan.FromHours(1);
    private const int MaxItemAttempts = 3;

    public AccessExpiryService(
        IServiceScopeFactory scopeFactory,
        ExpiryWorkerState state,
        IAccessDeskMetrics metrics,
        ILogger<AccessExpiryService> logger,
        Func<DateTime>? clock = null)
    {
        _scopeFactory = scopeFactory;
        _state = state;
        _metrics = metrics;
        _logger = logger;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Identifies this worker for the duration of the process, so claims are attributable.</summary>
    public string WorkerId { get; } =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AccessExpiryService {WorkerId} started", WorkerId);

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
            var expiryStore = queryScope.ServiceProvider.GetRequiredService<IAccessRequestExpiryStore>();

            var candidates = (await requestRepo.GetExpiredApprovedRequestsAsync(ct))
                .Select(r => r.Id)
                .ToList();

            int succeeded = 0;
            int deadLettered = 0;
            int skipped = 0;

            foreach (var requestId in candidates)
            {
                // Claim before touching the row. Another instance running this cycle at the same
                // moment loses the row-version check and skips the grant instead of expiring it twice.
                if (!await expiryStore.TryClaimAsync(requestId, WorkerId, _clock(), ClaimLease, ct))
                {
                    skipped++;
                    continue;
                }

                if (await TryExpireWithRetryAsync(requestId, ct))
                {
                    succeeded++;
                }
                else
                {
                    // Give the grant back so the next cycle can retry it rather than waiting for
                    // the claim to lapse.
                    await expiryStore.ReleaseAsync(requestId, WorkerId, ct);
                    deadLettered++;
                }
            }

            _state.RecordSuccess(succeeded, deadLettered, skipped);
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

    /// <summary>
    /// Expires one claimed grant.
    /// </summary>
    /// <returns>
    /// True when the grant is no longer this worker's problem - it expired, or it had already
    /// left the approved state. False only when every attempt failed, which is what the health
    /// check reports as a dead letter.
    /// </returns>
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

                if (request.ExpiresAt is { } expiresAt && expiresAt > _clock())
                    return true; // A concurrent approval extended it; it is not expired after all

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
            catch (DbUpdateConcurrencyException ex)
            {
                // Someone changed the row between the claim and this save - the requester
                // cancelled it, or a leaver expired it. That is not an expiry failure: the grant
                // is not ours to expire any more.
                _logger.LogInformation(ex,
                    "Request {RequestId} changed while the expiry worker held it; leaving it alone",
                    requestId);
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
