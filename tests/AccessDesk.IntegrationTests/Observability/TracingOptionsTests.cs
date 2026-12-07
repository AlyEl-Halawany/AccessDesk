using FluentAssertions;
using Microsoft.Extensions.Configuration;
using AccessDesk.Api.Observability;

namespace AccessDesk.IntegrationTests.Observability;

/// <summary>
/// Tracing is off by default, and the two ways to switch it on have to agree with the
/// documentation: the configuration section, or the standard OTLP environment variable.
/// </summary>
public class TracingOptionsTests
{
    [Fact]
    public void Tracing_is_off_when_nothing_is_configured()
    {
        var options = TracingServiceExtensions.ReadOptions(new ConfigurationBuilder().Build());

        options.Enabled.Should().BeFalse("a fresh clone has no collector to reach");
    }

    [Fact]
    public void The_configuration_section_turns_it_on_and_names_the_endpoint()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Observability:Tracing:Enabled"] = "true",
                ["Observability:Tracing:Endpoint"] = "http://collector:4317",
                ["Observability:Tracing:ServiceName"] = "accessdesk-api-test"
            })
            .Build();

        var options = TracingServiceExtensions.ReadOptions(configuration);

        options.Enabled.Should().BeTrue();
        options.Endpoint.Should().Be("http://collector:4317");
        options.ServiceName.Should().Be("accessdesk-api-test");
    }

    [Fact]
    public void The_standard_otlp_environment_variable_is_enough_on_its_own()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://otel:4317"
            })
            .Build();

        var options = TracingServiceExtensions.ReadOptions(configuration);

        options.Enabled.Should().BeTrue();
        options.Endpoint.Should().Be("http://otel:4317");
    }
}
