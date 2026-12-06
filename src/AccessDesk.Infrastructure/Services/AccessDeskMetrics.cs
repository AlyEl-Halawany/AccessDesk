using System.Diagnostics.Metrics;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Exposes OpenTelemetry / System.Diagnostics.Metrics counters for key governance
/// operations and worker reliability.
/// </summary>
public sealed class AccessDeskMetrics : IAccessDeskMetrics
{
    public const string MeterName = "AccessDesk.Governance";

    private static readonly Meter Meter = new(MeterName, "1.0.0");
    private static readonly Counter<long> RequestsSubmitted = Meter.CreateCounter<long>("accessdesk.requests.submitted");
    private static readonly Counter<long> RequestsApproved = Meter.CreateCounter<long>("accessdesk.requests.approved");
    private static readonly Counter<long> RequestsRejected = Meter.CreateCounter<long>("accessdesk.requests.rejected");
    private static readonly Counter<long> SodConflicts = Meter.CreateCounter<long>("accessdesk.sod.conflicts");
    private static readonly Counter<long> AccessExpired = Meter.CreateCounter<long>("accessdesk.expiry.expired_count");
    private static readonly Counter<long> ExpiryWorkerFailures = Meter.CreateCounter<long>("accessdesk.expiry.failures");
    private static readonly Counter<long> OutboxProcessed = Meter.CreateCounter<long>("accessdesk.outbox.processed");
    private static readonly Counter<long> OutboxFailed = Meter.CreateCounter<long>("accessdesk.outbox.failed");
    private static readonly Counter<long> OutboxDeadLettered = Meter.CreateCounter<long>("accessdesk.outbox.dead_lettered");

    private static long _outboxLagSeconds;
    private static readonly ObservableGauge<long> OutboxLagSeconds = Meter.CreateObservableGauge(
        "accessdesk.outbox.lag_seconds",
        () => Interlocked.Read(ref _outboxLagSeconds),
        "seconds",
        "Age of the oldest undelivered outbox message.");

    public void RecordRequestSubmitted(string level, bool hasSodConflict)
    {
        RequestsSubmitted.Add(1,
            new KeyValuePair<string, object?>("level", level),
            new KeyValuePair<string, object?>("has_sod_conflict", hasSodConflict));
    }

    public void RecordRequestApproved(bool isFinalOwnerApproval)
    {
        RequestsApproved.Add(1,
            new KeyValuePair<string, object?>("stage", isFinalOwnerApproval ? "owner" : "manager"));
    }

    public void RecordRequestRejected(bool isManagerStage)
    {
        RequestsRejected.Add(1,
            new KeyValuePair<string, object?>("stage", isManagerStage ? "manager" : "owner"));
    }

    public void RecordSodConflict(bool isBlocking)
    {
        SodConflicts.Add(1,
            new KeyValuePair<string, object?>("blocking", isBlocking));
    }

    public void RecordAccessExpired(int count = 1)
    {
        if (count > 0)
            AccessExpired.Add(count);
    }

    public void RecordExpiryWorkerFailure()
    {
        ExpiryWorkerFailures.Add(1);
    }

    public void RecordOutboxProcessed(int count = 1)
    {
        if (count > 0)
            OutboxProcessed.Add(count);
    }

    public void RecordOutboxFailed(int count = 1)
    {
        if (count > 0)
            OutboxFailed.Add(count);
    }

    public void RecordOutboxDeadLettered(int count = 1)
    {
        if (count > 0)
            OutboxDeadLettered.Add(count);
    }

    public void RecordOutboxLag(TimeSpan lag)
    {
        Interlocked.Exchange(ref _outboxLagSeconds, (long)Math.Max(0, lag.TotalSeconds));
    }
}
