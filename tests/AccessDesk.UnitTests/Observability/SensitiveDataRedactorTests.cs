using FluentAssertions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using AccessDesk.Infrastructure.Observability;

namespace AccessDesk.UnitTests.Observability;

/// <summary>
/// T21 in <c>docs/THREAT_MODEL.md</c> says personal data reaches the log with no redaction
/// pipeline in front of it. These tests pin the layer that closes it: what a sink is handed,
/// not what a call site intended.
/// </summary>
public class SensitiveDataRedactorTests
{
    [Theory]
    [InlineData("aly@example.com")]
    [InlineData("first.last+tag@sub.example.co.uk")]
    [InlineData("Admin@AccessDesk.dev")]
    public void An_email_address_never_reaches_a_sink(string address)
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        logger.Information("Queued an invitation for {Email:l} on request {RequestId}", address, 42);

        var record = capture.Single();
        record.RenderMessage().Should().Be("Queued an invitation for [redacted-email] on request 42");
        record.Properties["Email"].ToString().Should().Be("\"[redacted-email]\"");
        record.RenderMessage().Should().NotContain(address);
    }

    [Fact]
    public void An_email_interpolated_into_the_message_text_is_redacted_too()
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);
        const string address = "manager@example.com";

        // String interpolation puts the value in the template text, not in a property. A
        // property-name rule alone would miss it, which is why the template is scrubbed.
        logger.Information($"Approval needed from {address} for request 7");

        var record = capture.Single();
        record.RenderMessage().Should().NotContain(address);
        record.RenderMessage().Should().Contain("[redacted-email]");
    }

    [Theory]
    [InlineData("Password")]
    [InlineData("password")]
    [InlineData("RefreshToken")]
    [InlineData("AccessToken")]
    [InlineData("AuthenticatorKey")]
    [InlineData("TotpSecret")]
    [InlineData("ClientSecret")]
    [InlineData("ApiKey")]
    [InlineData("Authorization")]
    [InlineData("ConnectionString")]
    public void A_credential_property_is_replaced_whatever_it_holds(string propertyName)
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        logger.Information("Value is {" + propertyName + "}", "super-secret-value");

        var record = capture.Single();
        record.Properties[propertyName].ToString().Should().Be("\"[redacted-secret]\"");
        record.RenderMessage().Should().NotContain("super-secret-value");
    }

    [Theory]
    [InlineData("FullName")]
    [InlineData("DisplayName")]
    [InlineData("FirstName")]
    [InlineData("ApproverName")]
    public void A_personal_name_property_is_replaced(string propertyName)
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        logger.Information("Decided by {" + propertyName + "}", "Aly ElHalawany");

        var record = capture.Single();
        record.Properties[propertyName].ToString().Should().Be("\"[redacted-name]\"");
        record.RenderMessage().Should().NotContain("ElHalawany");
    }

    [Theory]
    [InlineData("Authorization: Bearer abcdef0123456789abcdef", "abcdef0123456789abcdef")]
    [InlineData("token=eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJlMTIzNDU2", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("password=hunter2;Server=db;", "hunter2")]
    [InlineData("client_secret: s3cr3t-value", "s3cr3t-value")]
    public void A_credential_written_as_text_is_scrubbed(string message, string mustNotAppear)
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        logger.Information("Relay said: {Detail:l}", message);

        capture.Single().RenderMessage().Should().NotContain(mustNotAppear);
    }

    [Fact]
    public void An_exception_message_keeps_its_type_and_trace_and_loses_the_address()
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        Exception thrown;
        try
        {
            throw new InvalidOperationException("SMTP rejected recipient person@example.com");
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        logger.Error(thrown, "Email dispatch failed");

        var record = capture.Single();
        record.Exception.Should().NotBeNull();
        var rendered = record.Exception!.ToString();

        rendered.Should().Contain("InvalidOperationException");
        rendered.Should().Contain("at ");
        rendered.Should().NotContain("person@example.com");
        rendered.Should().Contain("[redacted-email]");
        record.Exception.Should().BeOfType<RedactedLogException>();
        ((RedactedLogException)record.Exception!).OriginalTypeName.Should().Contain("InvalidOperationException");
    }

    [Fact]
    public void An_exception_with_nothing_to_redact_is_passed_through_untouched()
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);
        var thrown = new TimeoutException("The database did not answer within 30s");

        logger.Error(thrown, "Query failed");

        capture.Single().Exception.Should().BeSameAs(thrown);
    }

    [Fact]
    public void Identifiers_an_operator_needs_are_left_alone()
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        logger.Information(
            "Request {RequestId} approved by user {UserId} in session {SessionId:l} with status {StatusCode}",
            12, 5, "8f14e45fceea167a5a36dedd4bea2543", 200);

        var record = capture.Single();
        record.RenderMessage().Should()
            .Be("Request 12 approved by user 5 in session 8f14e45fceea167a5a36dedd4bea2543 with status 200");
    }

    [Fact]
    public void A_destructured_object_is_walked_rather_than_trusted()
    {
        var capture = new CapturingSink();
        using var logger = Logger(capture);

        logger.Information("Payload {@Payload}", new
        {
            Email = "someone@example.com",
            Password = "p@ssw0rd",
            Count = 3
        });

        var rendered = capture.Single().RenderMessage();
        rendered.Should().NotContain("someone@example.com");
        rendered.Should().NotContain("p@ssw0rd");
        rendered.Should().Contain("3");
    }

    [Fact]
    public void The_original_event_is_not_mutated()
    {
        var property = new LogEventProperty("Email", new ScalarValue("someone@example.com"));
        var original = new LogEvent(
            DateTimeOffset.UnixEpoch,
            LogEventLevel.Information,
            null,
            new MessageTemplateParser().Parse("Mail to {Email}"),
            [property]);

        var redacted = SensitiveDataRedactor.Redact(original);

        original.Properties["Email"].ToString().Should().Be("\"someone@example.com\"");
        redacted.Properties["Email"].ToString().Should().Be("\"[redacted-email]\"");
    }

    private static Logger Logger(ILogEventSink sink) =>
        new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new RedactingSink(sink))
            .CreateLogger();

    private sealed class CapturingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        public void Emit(LogEvent logEvent) => _events.Add(logEvent);

        public LogEvent Single()
        {
            _events.Should().ContainSingle();
            return _events[0];
        }
    }
}
