using System.Diagnostics.Metrics;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Exposes OpenTelemetry / System.Diagnostics.Metrics instruments for key governance
/// operations, for the HTTP surface and for worker reliability.
/// <para>
/// Counter names carry the Prometheus <c>_total</c> suffix and histograms carry their unit, so a
/// scrape reads <c>accessdesk_outbox_processed_total</c> and
/// <c>accessdesk_http_request_duration_seconds_bucket</c> rather than a bare name that looks
/// like a gauge. The exposition is rendered by <see cref="PrometheusMetricsCollector"/>, which
/// does not add suffixes itself; an OpenTelemetry Prometheus exporter would, and then these
/// names would drop it.
/// </para>
/// <para>
/// Every instrument is created once, statically, so a series exists from process start rather
/// than from the first measurement.
/// </para>
/// </summary>
public sealed class AccessDeskMetrics : IAccessDeskMetrics
{
    public const string MeterName = "AccessDesk.Governance";

    // Outbox counters. The names carry the suffix because a scrape must read them as counters.
    public const string OutboxProcessedName = "accessdesk.outbox.processed_total";
    public const string OutboxFailedName = "accessdesk.outbox.failed_total";
    public const string OutboxDeadLetteredName = "accessdesk.outbox.dead_lettered_total";

    // HTTP. Route templates and status, never paths.
    public const string HttpRequestsName = "accessdesk.http.requests_total";
    public const string HttpRequestDurationName = "accessdesk.http.request.duration_seconds";

    // Security decisions.
    public const string AuthFailuresName = "accessdesk.auth.failures_total";
    public const string RateLimitRejectionsName = "accessdesk.ratelimit.rejections_total";
    public const string RateLimitStoreOutagesName = "accessdesk.ratelimit.store_outages_total";
    public const string AuditChainVerificationsName = "accessdesk.audit.chain.verifications_total";
    public const string AuditChainBreaksName = "accessdesk.audit.chain.breaks_total";
    public const string ActiveSessionsName = "accessdesk.sessions.active";

    /// <summary>
    /// Counters a scrape must see before anything has been measured. A counter that only
    /// appears after its first increment makes a processor that stopped indistinguishable from
    /// one that has nothing to do: both are a missing series, and a missing series cannot alert.
    /// </summary>
    public static IReadOnlyList<string> AlwaysExportedCounters { get; } =
        [OutboxProcessedName, OutboxFailedName, OutboxDeadLetteredName];

    private static readonly Meter Meter = new(MeterName, "1.0.0");
    private static readonly Counter<long> RequestsSubmitted = Meter.CreateCounter<long>("accessdesk.requests.submitted");
    private static readonly Counter<long> RequestsApproved = Meter.CreateCounter<long>("accessdesk.requests.approved");
    private static readonly Counter<long> RequestsRejected = Meter.CreateCounter<long>("accessdesk.requests.rejected");
    private static readonly Counter<long> SodConflicts = Meter.CreateCounter<long>("accessdesk.sod.conflicts");
    private static readonly Counter<long> AccessExpired = Meter.CreateCounter<long>("accessdesk.expiry.expired_count");
    private static readonly Counter<long> ExpiryWorkerFailures = Meter.CreateCounter<long>("accessdesk.expiry.failures");
    private static readonly Counter<long> OutboxProcessed = Meter.CreateCounter<long>(OutboxProcessedName);
    private static readonly Counter<long> OutboxFailed = Meter.CreateCounter<long>(OutboxFailedName);
    private static readonly Counter<long> OutboxDeadLettered = Meter.CreateCounter<long>(OutboxDeadLetteredName);

    private static readonly Counter<long> HttpRequests = Meter.CreateCounter<long>(
        HttpRequestsName, "requests", "HTTP requests handled, by route template and status.");

    private static readonly Histogram<double> HttpRequestDuration = Meter.CreateHistogram<double>(
        HttpRequestDurationName, "s", "HTTP request duration, by route template and status class.");

    private static readonly Counter<long> AuthFailures = Meter.CreateCounter<long>(
        AuthFailuresName, "failures", "Refused authentications, by reason.");

    private static readonly Counter<long> RateLimitRejections = Meter.CreateCounter<long>(
        RateLimitRejectionsName, "rejections", "Rate limit decisions that refused a caller.");

    private static readonly Counter<long> RateLimitStoreOutages = Meter.CreateCounter<long>(
        RateLimitStoreOutagesName, "decisions", "Rate limit decisions taken with the shared store unreachable.");

    private static readonly Counter<long> AuditChainVerifications = Meter.CreateCounter<long>(
        AuditChainVerificationsName, "verifications", "Audit chain verifications, by result.");

    private static readonly Counter<long> AuditChainBreaks = Meter.CreateCounter<long>(
        AuditChainBreaksName, "breaks", "Audit chain verifications that found the chain broken.");

    private static long _outboxLagSeconds;
    private static readonly ObservableGauge<long> OutboxLagSeconds = Meter.CreateObservableGauge(
        "accessdesk.outbox.lag_seconds",
        () => Interlocked.Read(ref _outboxLagSeconds),
        "seconds",
        "Age of the oldest undelivered outbox message.");

    private static long _activeSessions;
    private static readonly ObservableGauge<long> ActiveSessions = Meter.CreateObservableGauge(
        ActiveSessionsName,
        () => Interlocked.Read(ref _activeSessions),
        "sessions",
        "Sessions that are neither ended nor expired.");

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

    public void RecordHttpRequest(string method, string routeTemplate, int statusCode, double elapsedSeconds)
    {
        var status = statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var statusClass = StatusClass(statusCode);

        HttpRequests.Add(1,
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("route", routeTemplate),
            new KeyValuePair<string, object?>("status", status));

        HttpRequestDuration.Record(
            Math.Max(0, elapsedSeconds),
            new KeyValuePair<string, object?>("method", method),
            new KeyValuePair<string, object?>("route", routeTemplate),
            new KeyValuePair<string, object?>("status_class", statusClass));
    }

    public void RecordAuthFailure(string reason)
    {
        AuthFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    public void RecordRateLimitRejection(string policy, string reason)
    {
        RateLimitRejections.Add(1,
            new KeyValuePair<string, object?>("policy", policy),
            new KeyValuePair<string, object?>("reason", reason));
    }

    public void RecordRateLimitStoreOutage(string policy, bool failedClosed)
    {
        RateLimitStoreOutages.Add(1,
            new KeyValuePair<string, object?>("policy", policy),
            new KeyValuePair<string, object?>("decision", failedClosed ? "fail_closed" : "fail_open"));
    }

    public void RecordAuditChainVerification(bool isValid)
    {
        AuditChainVerifications.Add(1,
            new KeyValuePair<string, object?>("result", isValid ? "valid" : "broken"));

        if (!isValid)
            AuditChainBreaks.Add(1);
    }

    public void SetActiveSessions(long count)
    {
        Interlocked.Exchange(ref _activeSessions, Math.Max(0, count));
    }

    /// <summary>
    /// The status class keeps the latency histogram's label count bounded: 2xx, 4xx and 5xx
    /// are three series per route, the exact code is a hundred and a dashboard does not need it.
    /// </summary>
    private static string StatusClass(int statusCode) => statusCode switch
    {
        >= 500 => "5xx",
        >= 400 => "4xx",
        >= 300 => "3xx",
        >= 200 => "2xx",
        _ => "1xx"
    };
}
