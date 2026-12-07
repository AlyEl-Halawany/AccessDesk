using FluentAssertions;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.UnitTests.Application.Outbox;

/// <summary>
/// The outbox counters have to be on the scrape from the first request, not from the first
/// message: a worker that stopped is a zero that keeps being zero, and only a series that
/// exists can show that.
/// <para>
/// The HTTP series are the other half: a scrape that labels by path is a scrape that dies of
/// cardinality, and one that reports only a mean latency cannot show the tail an alert needs.
/// </para>
/// </summary>
public class PrometheusMetricsCollectorTests
{
    [Fact]
    public void Outbox_counters_are_exposed_at_zero_before_anything_is_measured()
    {
        using var collector = new PrometheusMetricsCollector();

        var exposition = collector.RenderPrometheusText();

        exposition.Should().Contain("accessdesk_outbox_processed_total 0");
        exposition.Should().Contain("accessdesk_outbox_failed_total 0");
        exposition.Should().Contain("accessdesk_outbox_dead_lettered_total 0");
    }

    [Fact]
    public void Outbox_counters_are_named_the_way_prometheus_names_a_counter()
    {
        AccessDeskMetrics.AlwaysExportedCounters.Should()
            .BeEquivalentTo(
            [
                "accessdesk.outbox.processed_total",
                "accessdesk.outbox.failed_total",
                "accessdesk.outbox.dead_lettered_total"
            ]);

        using var collector = new PrometheusMetricsCollector();
        var exposition = collector.RenderPrometheusText();

        // The rendered names are what a dashboard or alert actually matches on.
        exposition.Should().Contain("accessdesk_outbox_processed_total");
        exposition.Should().NotContain("accessdesk_outbox_processed ");
        exposition.Should().NotContain("accessdesk_outbox_failed ");
    }

    [Fact]
    public void Every_family_is_declared_even_when_it_has_no_samples()
    {
        using var collector = new PrometheusMetricsCollector();

        var exposition = collector.RenderPrometheusText();

        // A scraper reading a freshly started process still learns the metric types.
        exposition.Should().Contain("# TYPE accessdesk_http_requests_total counter");
        exposition.Should().Contain("# TYPE accessdesk_http_request_duration_seconds histogram");
        exposition.Should().Contain("# TYPE accessdesk_sessions_active gauge");
        exposition.Should().Contain("# TYPE accessdesk_audit_chain_breaks_total counter");
    }

    [Fact]
    public void A_request_is_counted_by_route_template_and_status_not_by_path()
    {
        var route = $"api/requests/{Guid.NewGuid():N}" + "/{id:int}";
        var metrics = new AccessDeskMetrics();
        using var collector = new PrometheusMetricsCollector();

        metrics.RecordHttpRequest("GET", route, 200, 0.02);
        metrics.RecordHttpRequest("GET", route, 404, 0.03);

        var exposition = collector.RenderPrometheusText();

        exposition.Should().Contain($"accessdesk_http_requests_total{{method=\"GET\",route=\"{route}\",status=\"200\"}} 1");
        exposition.Should().Contain($"accessdesk_http_requests_total{{method=\"GET\",route=\"{route}\",status=\"404\"}} 1");
    }

    [Fact]
    public void The_duration_histogram_is_cumulative_and_carries_a_status_class()
    {
        var route = $"api/duration/{Guid.NewGuid():N}";
        var metrics = new AccessDeskMetrics();
        using var collector = new PrometheusMetricsCollector();

        metrics.RecordHttpRequest("POST", route, 200, 0.02);
        metrics.RecordHttpRequest("POST", route, 500, 3.5);

        var exposition = collector.RenderPrometheusText();

        exposition.Should().Contain("# TYPE accessdesk_http_request_duration_seconds histogram");

        // Both requests are under the +Inf bound; only the slow one is over one second.
        exposition.Should().Contain(
            $"accessdesk_http_request_duration_seconds_bucket{{le=\"+Inf\",method=\"POST\",route=\"{route}\",status_class=\"2xx\"}} 1");
        exposition.Should().Contain(
            $"accessdesk_http_request_duration_seconds_bucket{{le=\"+Inf\",method=\"POST\",route=\"{route}\",status_class=\"5xx\"}} 1");
        exposition.Should().Contain(
            $"accessdesk_http_request_duration_seconds_bucket{{le=\"0.025\",method=\"POST\",route=\"{route}\",status_class=\"2xx\"}} 1");
        exposition.Should().Contain(
            $"accessdesk_http_request_duration_seconds_count{{method=\"POST\",route=\"{route}\",status_class=\"5xx\"}} 1");
        exposition.Should().Contain(
            $"accessdesk_http_request_duration_seconds_sum{{method=\"POST\",route=\"{route}\",status_class=\"5xx\"}} 3.5");
    }

    [Fact]
    public void A_broken_chain_is_counted_and_also_counted_as_a_break()
    {
        using var collector = new PrometheusMetricsCollector();
        var metrics = new AccessDeskMetrics();

        metrics.RecordAuditChainVerification(true);
        metrics.RecordAuditChainVerification(false);

        var exposition = collector.RenderPrometheusText();

        exposition.Should().Contain("accessdesk_audit_chain_verifications_total{result=\"valid\"}");
        exposition.Should().Contain("accessdesk_audit_chain_verifications_total{result=\"broken\"}");
        exposition.Should().Contain("accessdesk_audit_chain_breaks_total 1");
    }

    [Fact]
    public void A_label_value_is_escaped_so_one_value_cannot_break_the_scrape()
    {
        using var collector = new PrometheusMetricsCollector();
        var metrics = new AccessDeskMetrics();

        metrics.RecordHttpRequest("GET", "api/quote\"and\\slash", 200, 0.01);

        var exposition = collector.RenderPrometheusText();

        exposition.Should().Contain("route=\"api/quote\\\"and\\\\slash\"");
    }

    [Fact]
    public void Rate_limit_rejections_and_store_outages_are_counted_by_policy()
    {
        using var collector = new PrometheusMetricsCollector();
        var metrics = new AccessDeskMetrics();
        var policy = $"login-{Guid.NewGuid():N}";

        metrics.RecordRateLimitRejection(policy, "over_limit");
        metrics.RecordRateLimitRejection(policy, "store_unavailable");
        metrics.RecordRateLimitStoreOutage(policy, failedClosed: true);
        metrics.RecordRateLimitStoreOutage(policy, failedClosed: false);

        var exposition = collector.RenderPrometheusText();

        exposition.Should().Contain($"accessdesk_ratelimit_rejections_total{{policy=\"{policy}\",reason=\"over_limit\"}} 1");
        exposition.Should().Contain($"accessdesk_ratelimit_rejections_total{{policy=\"{policy}\",reason=\"store_unavailable\"}} 1");
        exposition.Should().Contain($"accessdesk_ratelimit_store_outages_total{{policy=\"{policy}\",decision=\"fail_closed\"}} 1");
        exposition.Should().Contain($"accessdesk_ratelimit_store_outages_total{{policy=\"{policy}\",decision=\"fail_open\"}} 1");
    }

    [Fact]
    public void Auth_failures_are_counted_by_reason()
    {
        using var collector = new PrometheusMetricsCollector();
        var metrics = new AccessDeskMetrics();
        var reason = $"reason-{Guid.NewGuid():N}";

        metrics.RecordAuthFailure(reason);
        metrics.RecordAuthFailure(reason);

        collector.RenderPrometheusText()
            .Should().Contain($"accessdesk_auth_failures_total{{reason=\"{reason}\"}} 2");
    }

    [Fact]
    public void The_active_session_gauge_reports_the_last_published_value()
    {
        using var collector = new PrometheusMetricsCollector();
        var metrics = new AccessDeskMetrics();

        metrics.SetActiveSessions(7);

        collector.RenderPrometheusText().Should().Contain("accessdesk_sessions_active 7");
    }
}
