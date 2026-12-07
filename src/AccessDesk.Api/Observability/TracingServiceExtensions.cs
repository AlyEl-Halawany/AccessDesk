using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using AccessDesk.Application.Common.Observability;

namespace AccessDesk.Api.Observability;

/// <summary>Where the traces go, and whether they go anywhere at all.</summary>
public sealed class TracingOptions
{
    public const string SectionName = "Observability:Tracing";

    /// <summary>
    /// Off unless something turns it on. A fresh clone has no collector, and a process that
    /// spends its first minute failing to reach one has taught the operator to ignore its logs.
    /// </summary>
    public bool Enabled { get; set; }

    public string ServiceName { get; set; } = "accessdesk-api";

    /// <summary>OTLP endpoint. Left empty, the exporter's own default applies.</summary>
    public string? Endpoint { get; set; }
}

public static class TracingServiceExtensions
{
    /// <summary>
    /// Wires OpenTelemetry across the API, the handlers and the outbox processor, exporting
    /// over OTLP. Registration is skipped entirely when tracing is off, so nothing in the
    /// request path pays for a span nobody collects.
    /// </summary>
    public static IServiceCollection AddAccessDeskTracing(
        this IServiceCollection services, IConfiguration configuration)
    {
        var options = ReadOptions(configuration);
        if (!options.Enabled)
            return services;

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(options.ServiceName))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(
                        AccessDeskActivitySources.Application,
                        AccessDeskActivitySources.Outbox)
                    .AddAspNetCoreInstrumentation(instrumentation => instrumentation.RecordException = true)
                    .AddHttpClientInstrumentation();

                if (!string.IsNullOrWhiteSpace(options.Endpoint))
                    tracing.AddOtlpExporter(exporter => exporter.Endpoint = new Uri(options.Endpoint));
                else
                    tracing.AddOtlpExporter();
            });

        return services;
    }

    /// <summary>
    /// Configuration first, then the standard OpenTelemetry environment variable: a deployment
    /// that already sets <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> should not also need a flag in
    /// appsettings.
    /// </summary>
    public static TracingOptions ReadOptions(IConfiguration configuration)
    {
        var options = configuration.GetSection(TracingOptions.SectionName).Get<TracingOptions>()
            ?? new TracingOptions();

        if (configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] is { Length: > 0 } endpoint)
        {
            options.Enabled = true;
            options.Endpoint ??= endpoint;
        }

        return options;
    }
}
