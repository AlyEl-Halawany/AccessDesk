using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Listens to AccessDesk.Governance System.Diagnostics.Metrics instruments and exposes
/// a Prometheus-compatible text scrape payload for /metrics without prerelease dependencies.
/// </summary>
public sealed class PrometheusMetricsCollector : IDisposable
{
    private readonly MeterListener _listener;
    private readonly ConcurrentDictionary<string, double> _counters = new();
    private readonly ConcurrentDictionary<string, bool> _gauges = new();

    private long _httpTotal;
    private long _httpErrors;
    private double _httpDurationSumMs;
    private readonly object _httpGate = new();

    public PrometheusMetricsCollector()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name != AccessDeskMetrics.MeterName)
                    return;

                // Gauges report a current value, not a running total, so they overwrite.
                if (instrument.IsObservable)
                    _gauges[instrument.Name] = true;

                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>(OnMeasurement);
        _listener.Start();

        // Publish the counters that must be visible from the first scrape at zero, so a worker
        // that never ran and a worker that stopped are both a readable value rather than a
        // missing series.
        foreach (var name in AccessDeskMetrics.AlwaysExportedCounters)
            _counters[BuildMetricKey(name, default)] = 0;
    }

    private void OnMeasurement(Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        var key = BuildMetricKey(instrument.Name, tags);

        if (_gauges.ContainsKey(instrument.Name))
            _counters[key] = measurement;
        else
            _counters.AddOrUpdate(key, measurement, (_, existing) => existing + measurement);
    }

    public void RecordHttpRequest(int statusCode, double elapsedMs)
    {
        lock (_httpGate)
        {
            _httpTotal++;
            if (statusCode >= 500)
                _httpErrors++;
            _httpDurationSumMs += elapsedMs;
        }
    }

    public string RenderPrometheusText()
    {
        // Pull the current gauge values before rendering, since they only publish on demand.
        _listener.RecordObservableInstruments();

        var sb = new StringBuilder();
        sb.AppendLine("# HELP accessdesk_http_requests_total Total HTTP requests handled.");
        sb.AppendLine("# TYPE accessdesk_http_requests_total counter");
        long total, errors;
        double sumMs;
        lock (_httpGate)
        {
            total = _httpTotal;
            errors = _httpErrors;
            sumMs = _httpDurationSumMs;
        }
        sb.AppendLine($"accessdesk_http_requests_total {total}");
        sb.AppendLine("# HELP accessdesk_http_requests_errors_total Total 5xx HTTP responses.");
        sb.AppendLine("# TYPE accessdesk_http_requests_errors_total counter");
        sb.AppendLine($"accessdesk_http_requests_errors_total {errors}");
        sb.AppendLine("# HELP accessdesk_http_request_duration_ms_sum Cumulative HTTP latency in milliseconds.");
        sb.AppendLine("# TYPE accessdesk_http_request_duration_ms_sum counter");
        sb.AppendLine($"accessdesk_http_request_duration_ms_sum {sumMs.ToString("F2", CultureInfo.InvariantCulture)}");

        foreach (var kv in _counters.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sb.AppendLine($"{kv.Key} {kv.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        return sb.ToString();
    }

    private static string BuildMetricKey(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var promName = name.Replace('.', '_');
        if (tags.Length == 0)
            return promName;

        var parts = new List<string>(tags.Length);
        foreach (var tag in tags)
            parts.Add($"{tag.Key}=\"{tag.Value}\"");
        return $"{promName}{{{string.Join(",", parts)}}}";
    }

    public void Dispose() => _listener.Dispose();
}
