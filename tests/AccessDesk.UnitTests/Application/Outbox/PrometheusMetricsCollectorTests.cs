using FluentAssertions;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.UnitTests.Application.Outbox;

/// <summary>
/// The outbox counters have to be on the scrape from the first request, not from the first
/// message: a worker that stopped is a zero that keeps being zero, and only a series that
/// exists can show that.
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
}
