using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Listens to the AccessDesk.Governance instruments and renders a Prometheus text scrape
/// payload for <c>/metrics</c>, without a prerelease exporter dependency.
/// <para>
/// It renders counters, gauges and histograms. The histograms matter as much as the counters:
/// a mean latency hides the slow tail that a p99 alert exists to catch, and the tail is where
/// the audit-lease and outbox failures show up first.
/// </para>
/// <para>
/// Families are declared even when they have no samples, so a scrape of a freshly started
/// process still describes itself, and a counter that should be zero is a zero rather than a
/// missing series.
/// </para>
/// </summary>
public sealed class PrometheusMetricsCollector : IDisposable
{
    /// <summary>
    /// Bucket upper bounds in seconds. They span a healthy request (single digit milliseconds)
    /// through a request that hit a 2 s shared-state timeout, which is the shape this API
    /// actually produces.
    /// </summary>
    public static readonly double[] DurationBuckets =
        [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    private static readonly Dictionary<string, (string Help, string Type)> Families = new(StringComparer.Ordinal)
    {
        [Name(AccessDeskMetrics.HttpRequestsName)] =
            ("HTTP requests handled, by route template and status.", "counter"),
        [Name(AccessDeskMetrics.HttpRequestDurationName)] =
            ("HTTP request duration in seconds, by route template and status class.", "histogram"),
        [Name(AccessDeskMetrics.OutboxProcessedName)] =
            ("Outbox messages whose handlers all applied their side effect.", "counter"),
        [Name(AccessDeskMetrics.OutboxFailedName)] =
            ("Outbox delivery attempts that threw and will be retried.", "counter"),
        [Name(AccessDeskMetrics.OutboxDeadLetteredName)] =
            ("Outbox messages that used their last attempt and will not be retried.", "counter"),
        ["accessdesk_outbox_lag_seconds"] =
            ("Age of the oldest undelivered outbox message.", "gauge"),
        [Name(AccessDeskMetrics.AuthFailuresName)] =
            ("Refused authentications, by reason.", "counter"),
        [Name(AccessDeskMetrics.RateLimitRejectionsName)] =
            ("Rate limit decisions that refused a caller, by policy and reason.", "counter"),
        [Name(AccessDeskMetrics.RateLimitStoreOutagesName)] =
            ("Rate limit decisions taken while the shared store was unreachable.", "counter"),
        [Name(AccessDeskMetrics.AuditChainVerificationsName)] =
            ("Audit chain verifications, by result.", "counter"),
        [Name(AccessDeskMetrics.AuditChainBreaksName)] =
            ("Audit chain verifications that found the chain broken.", "counter"),
        [Name(AccessDeskMetrics.ActiveSessionsName)] =
            ("Sessions that are neither ended nor expired.", "gauge"),
        ["accessdesk_requests_submitted"] = ("Access requests submitted, by level and SoD flag.", "counter"),
        ["accessdesk_requests_approved"] = ("Access requests approved, by approval stage.", "counter"),
        ["accessdesk_requests_rejected"] = ("Access requests rejected, by rejection stage.", "counter"),
        ["accessdesk_sod_conflicts"] = ("Separation-of-duties conflicts recorded.", "counter"),
        ["accessdesk_expiry_expired_count"] = ("Access grants expired by the expiry worker.", "counter"),
        ["accessdesk_expiry_failures"] = ("Expiry worker cycles that failed.", "counter")
    };

    private readonly MeterListener _listener;
    private readonly ConcurrentDictionary<string, double> _samples = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _gauges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _histograms = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _familyTypes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HistogramSeries> _histogramSamples = new(StringComparer.Ordinal);

    public PrometheusMetricsCollector()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name != AccessDeskMetrics.MeterName)
                    return;

                // A gauge reports a current value, not a running total, so it overwrites; a
                // histogram accumulates into buckets. Knowing which is which has to happen
                // before the first measurement, not at render time.
                if (instrument.IsObservable)
                {
                    _gauges[instrument.Name] = true;
                    _familyTypes[Name(instrument.Name)] = "gauge";
                }
                else if (instrument is Histogram<double>)
                {
                    _histograms[instrument.Name] = true;
                    _familyTypes[Name(instrument.Name)] = "histogram";
                }
                else
                {
                    _familyTypes[Name(instrument.Name)] = "counter";
                }

                listener.EnableMeasurementEvents(instrument);
            }
        };

        _listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _listener.Start();

        // Publish the counters that must be visible from the first scrape at zero, so a worker
        // that never ran and a worker that stopped are both a readable value rather than a
        // missing series.
        foreach (var name in AccessDeskMetrics.AlwaysExportedCounters)
            _samples[Name(name)] = 0;
    }

    private void OnLongMeasurement(
        Instrument instrument, long measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        var key = BuildSampleKey(instrument.Name, tags);

        if (_gauges.ContainsKey(instrument.Name))
            _samples[key] = measurement;
        else
            _samples.AddOrUpdate(key, measurement, (_, existing) => existing + measurement);
    }

    private void OnDoubleMeasurement(
        Instrument instrument, double measurement, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (!_histograms.ContainsKey(instrument.Name))
            return;

        var series = _histogramSamples.GetOrAdd(
            BuildSampleKey(instrument.Name, tags),
            _ => new HistogramSeries(DurationBuckets.Length));

        series.Record(measurement, DurationBuckets);
    }

    /// <summary>
    /// The scrape payload. Samples are grouped by family and families are emitted in the order
    /// they are declared, so a diff between two scrapes is readable.
    /// </summary>
    public string RenderPrometheusText()
    {
        // Pull the current gauge values before rendering, since they only publish on demand.
        _listener.RecordObservableInstruments();

        var sb = new StringBuilder();

        foreach (var (family, declaration) in Families)
        {
            var samples = _samples
                .Where(s => FamilyOf(s.Key) == family)
                .OrderBy(s => s.Key, StringComparer.Ordinal)
                .ToList();

            var histograms = _histogramSamples
                .Where(s => FamilyOf(s.Key) == family)
                .OrderBy(s => s.Key, StringComparer.Ordinal)
                .ToList();

            if (samples.Count == 0 && histograms.Count == 0)
            {
                // Declared but not measured: the type is still useful to a scraper.
                AppendHeader(sb, family, declaration.Help, declaration.Type);
                continue;
            }

            AppendHeader(sb, family, declaration.Help, declaration.Type);

            foreach (var sample in samples)
                sb.AppendLine($"{sample.Key} {Format(sample.Value)}");

            foreach (var histogram in histograms)
                AppendHistogram(sb, histogram.Key, histogram.Value);
        }

        // Anything measured whose family was not declared still has to appear; a series a
        // dashboard needs is not allowed to vanish because nobody wrote a help string.
        foreach (var family in _samples.Keys.Select(FamilyOf)
                     .Concat(_histogramSamples.Keys.Select(FamilyOf))
                     .Distinct(StringComparer.Ordinal)
                     .Where(f => !Families.ContainsKey(f))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            AppendHeader(sb, family, family, _familyTypes.GetValueOrDefault(family, "counter"));

            foreach (var sample in _samples.Where(s => FamilyOf(s.Key) == family).OrderBy(s => s.Key, StringComparer.Ordinal))
                sb.AppendLine($"{sample.Key} {Format(sample.Value)}");

            foreach (var histogram in _histogramSamples.Where(s => FamilyOf(s.Key) == family).OrderBy(s => s.Key, StringComparer.Ordinal))
                AppendHistogram(sb, histogram.Key, histogram.Value);
        }

        return sb.ToString();
    }

    private static void AppendHeader(StringBuilder sb, string family, string help, string type)
    {
        sb.AppendLine($"# HELP {family} {help}");
        sb.AppendLine($"# TYPE {family} {type}");
    }

    private static void AppendHistogram(StringBuilder sb, string key, HistogramSeries series)
    {
        var (name, labels) = Split(key);

        for (var i = 0; i < series.Buckets.Length; i++)
            sb.AppendLine($"{name}_bucket{WithLabel(labels, $"le=\"{Format(DurationBuckets[i])}\"")} {series.Buckets[i]}");

        sb.AppendLine($"{name}_bucket{WithLabel(labels, "le=\"+Inf\"")} {series.Count}");
        sb.AppendLine($"{name}_sum{labels} {Format(series.Sum)}");
        sb.AppendLine($"{name}_count{labels} {series.Count}");
    }

    private static string WithLabel(string labels, string label)
    {
        if (labels.Length <= 2)
            return $"{{{label}}}";

        return "{" + label + "," + labels[1..];
    }

    private static string BuildSampleKey(string instrumentName, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var name = Name(instrumentName);
        if (tags.Length == 0)
            return name;

        var parts = new List<string>(tags.Length);
        foreach (var tag in tags)
            parts.Add($"{tag.Key}=\"{Escape(Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? string.Empty)}\"");

        return $"{name}{{{string.Join(",", parts)}}}";
    }

    private static string Name(string instrumentName) => instrumentName.Replace('.', '_');

    private static string FamilyOf(string sampleKey)
    {
        var brace = sampleKey.IndexOf('{');
        return brace < 0 ? sampleKey : sampleKey[..brace];
    }

    private static (string Name, string Labels) Split(string sampleKey)
    {
        var brace = sampleKey.IndexOf('{');
        return brace < 0 ? (sampleKey, string.Empty) : (sampleKey[..brace], sampleKey[brace..]);
    }

    /// <summary>Prometheus text format: backslash, quote and newline are the only escapes.</summary>
    private static string Escape(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Format(double value) =>
        value.ToString("0.######", CultureInfo.InvariantCulture);

    public void Dispose() => _listener.Dispose();

    /// <summary>One histogram series: cumulative buckets, a sum and a count.</summary>
    private sealed class HistogramSeries(int bucketCount)
    {
        private readonly object _gate = new();

        public long[] Buckets { get; } = new long[bucketCount];

        public long Count { get; private set; }

        public double Sum { get; private set; }

        public void Record(double value, double[] bounds)
        {
            lock (_gate)
            {
                for (var i = 0; i < bounds.Length; i++)
                {
                    if (value <= bounds[i])
                        Buckets[i]++;
                }

                Count++;
                Sum += value;
            }
        }
    }
}
