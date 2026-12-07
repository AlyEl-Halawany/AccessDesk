using FluentAssertions;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;

namespace AccessDesk.UnitTests.Application;

public class OutboxSerializerTests
{
    private readonly OutboxSerializer _serializer = new();

    [Fact]
    public void Serialize_RoundTripsEveryRegisteredEventType()
    {
        var occurredAt = new DateTime(2026, 12, 7, 9, 30, 0, DateTimeKind.Utc);
        IDomainEvent[] events =
        [
            new RequestSubmittedEvent(1, 2, 3, AccessLevel.Write, true, occurredAt),
            new RequestApprovedEvent(1, 2, 9, 3, true, RequestStatus.Approved, occurredAt),
            new RequestRejectedEvent(1, 2, 3, "not needed", true, occurredAt),
            new AccessExpiredEvent(1, 2, 3, occurredAt),
            new SodConflictDetectedEvent(1, 2, 3, AccessLevel.Admin, true, "conflict", occurredAt),
            new LeaverProcessedEvent(1, 2, 3, 4, occurredAt)
        ];

        foreach (var domainEvent in events)
        {
            var envelope = _serializer.Serialize(domainEvent);

            envelope.EventType.Should().Be(domainEvent.GetType().Name);
            envelope.OccurredAt.Should().Be(occurredAt);
            _serializer.IsKnownEventType(envelope.EventType).Should().BeTrue();

            Restore(envelope).Should().Be(domainEvent);
        }
    }

    private object Restore(OutboxEnvelope envelope) => envelope.EventType switch
    {
        nameof(RequestSubmittedEvent) => _serializer.Deserialize<RequestSubmittedEvent>(envelope.Payload),
        nameof(RequestApprovedEvent) => _serializer.Deserialize<RequestApprovedEvent>(envelope.Payload),
        nameof(RequestRejectedEvent) => _serializer.Deserialize<RequestRejectedEvent>(envelope.Payload),
        nameof(AccessExpiredEvent) => _serializer.Deserialize<AccessExpiredEvent>(envelope.Payload),
        nameof(SodConflictDetectedEvent) => _serializer.Deserialize<SodConflictDetectedEvent>(envelope.Payload),
        nameof(LeaverProcessedEvent) => _serializer.Deserialize<LeaverProcessedEvent>(envelope.Payload),
        _ => throw new InvalidOperationException($"Unexpected event type {envelope.EventType}.")
    };

    [Fact]
    public void Serialize_WritesEnumsAsNamesSoQueuedRowsStayReadable()
    {
        var envelope = _serializer.Serialize(
            new RequestSubmittedEvent(1, 2, 3, AccessLevel.Admin, false, DateTime.UtcNow));

        envelope.Payload.Should().Contain("\"Admin\"");
        envelope.Payload.Should().Contain("\"requestedLevel\"");
    }

    [Fact]
    public void Serialize_RoundTripsAnEmailDispatchMessage()
    {
        var message = new EmailDispatchRequested("reviewer@accessdesk.dev", "Rita Reviewer", "Review required", "<p>Hello</p>");

        var envelope = _serializer.Serialize(message);
        var restored = _serializer.Deserialize<EmailDispatchRequested>(envelope.Payload);

        envelope.EventType.Should().Be(nameof(EmailDispatchRequested));
        restored.Should().Be(message);
    }

    [Fact]
    public void Serialize_RejectsAnUnregisteredMessageTypeAtEnqueueTime()
    {
        var act = () => _serializer.Serialize(new UnregisteredMessage("x"));

        act.Should().Throw<NotSupportedException>().WithMessage("*UnregisteredMessage*");
    }

    [Fact]
    public void Deserialize_RejectsAPayloadThatDoesNotMatchTheType()
    {
        var act = () => _serializer.Deserialize<RequestSubmittedEvent>("not-json");

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    private sealed record UnregisteredMessage(string Value);
}
