using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Handlers;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.UnitTests.Application.Outbox;

/// <summary>
/// Idempotency of the two side effects the outbox delivers: an email send and an in-app
/// notification. Both are driven twice with the same message, which is what a redelivery looks
/// like to a handler.
/// </summary>
public class OutboxHandlerIdempotencyTests
{
    private readonly OutboxSerializer _serializer = new();
    private readonly FakeDeliveryReceiptStore _receipts = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();

    public OutboxHandlerIdempotencyTests()
    {
        _unitOfWork
            .Setup(u => u.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task>, CancellationToken>((operation, ct) => operation(ct));
        _unitOfWork
            .Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
    }

    private EmailOutboxHandler CreateEmailHandler(IEmailService email) => new(
        _serializer,
        email,
        _receipts,
        _unitOfWork.Object,
        NullLogger<EmailOutboxHandler>.Instance);

    [Fact]
    public async Task EmailHandler_OnRedelivery_SendsExactlyOneEmail()
    {
        var message = OutboxMessageFactory.Persisted(
            new EmailDispatchRequested("reviewer@accessdesk.dev", "Rita Reviewer", "Review required", "<p>Hello</p>"));
        var email = new CountingEmailService();
        var handler = CreateEmailHandler(email);

        await handler.HandleAsync(message);
        await handler.HandleAsync(message);

        email.Sent.Should().ContainSingle();
        email.Sent[0].ToEmail.Should().Be("reviewer@accessdesk.dev");
        email.Sent[0].Subject.Should().Be("Review required");
    }

    [Fact]
    public async Task EmailHandler_WhenTheSendFails_RecordsNoReceiptSoTheMessageIsRetried()
    {
        var message = OutboxMessageFactory.Persisted(
            new EmailDispatchRequested("reviewer@accessdesk.dev", "Rita Reviewer", "Review required", "<p>Hello</p>"));
        var email = new CountingEmailService { FailuresBeforeSuccess = 1 };
        var handler = CreateEmailHandler(email);

        var firstAttempt = async () => await handler.HandleAsync(message);
        await firstAttempt.Should().ThrowAsync<InvalidOperationException>();

        (await _receipts.HasReceiptAsync(message.Id, "email")).Should().BeFalse();

        await handler.HandleAsync(message);
        await handler.HandleAsync(message);

        email.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task NotificationHandler_OnRedelivery_WritesOneNotificationPerRecipient()
    {
        var message = OutboxMessageFactory.Persisted(
            new SodConflictDetectedEvent(0, 5, 3, AccessLevel.Admin, true, "Toxic combination", DateTime.UtcNow));
        var notifications = new Mock<INotificationRepository>();
        var directory = new Mock<IUserDirectory>();
        directory
            .Setup(d => d.GetUserIdsInRoleAsync(Roles.SecurityAdmin, It.IsAny<CancellationToken>()))
            .ReturnsAsync([11, 12, 5]);

        var handler = new NotificationOutboxHandler(
            _serializer,
            notifications.Object,
            directory.Object,
            _receipts,
            _unitOfWork.Object,
            NullLogger<NotificationOutboxHandler>.Instance);

        await handler.HandleAsync(message);
        await handler.HandleAsync(message);

        // Two security admins, and the requester is not told about their own attempt.
        notifications.Verify(
            n => n.AddAsync(It.Is<Notification>(x => x.Type == NotificationType.SodConflictDetected), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        notifications.Verify(
            n => n.AddAsync(It.Is<Notification>(x => x.RecipientId == 5), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task NotificationHandler_IgnoresNonBlockingConflictsButStillRecordsTheReceipt()
    {
        var message = OutboxMessageFactory.Persisted(
            new SodConflictDetectedEvent(0, 5, 3, AccessLevel.Read, false, "Advisory only", DateTime.UtcNow));
        var notifications = new Mock<INotificationRepository>();
        var directory = new Mock<IUserDirectory>();

        var handler = new NotificationOutboxHandler(
            _serializer,
            notifications.Object,
            directory.Object,
            _receipts,
            _unitOfWork.Object,
            NullLogger<NotificationOutboxHandler>.Instance);

        await handler.HandleAsync(message);

        notifications.Verify(n => n.AddAsync(It.IsAny<Notification>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _receipts.HasReceiptAsync(message.Id, "notification")).Should().BeTrue();
    }

    [Fact]
    public async Task GovernanceMetricsHandler_OnRedelivery_CountsTheEventOnce()
    {
        var metrics = new RecordingMetrics();
        var handler = new GovernanceMetricsOutboxHandler(
            _serializer,
            metrics,
            _receipts,
            _unitOfWork.Object,
            NullLogger<GovernanceMetricsOutboxHandler>.Instance);
        var message = OutboxMessageFactory.Persisted(
            new RequestSubmittedEvent(1, 2, 3, AccessLevel.Write, false, DateTime.UtcNow));

        await handler.HandleAsync(message);
        await handler.HandleAsync(message);

        metrics.Submitted.Should().Be(1);
    }

    private sealed class CountingEmailService : IEmailService
    {
        public List<(string ToEmail, string ToName, string Subject, string HtmlBody)> Sent { get; } = [];

        public int FailuresBeforeSuccess { get; init; }

        private int _failures;

        public Task SendAsync(string toEmail, string toName, string subject, string htmlBody, CancellationToken ct = default)
        {
            if (_failures < FailuresBeforeSuccess)
            {
                _failures++;
                throw new InvalidOperationException("SMTP relay refused the connection.");
            }

            Sent.Add((toEmail, toName, subject, htmlBody));
            return Task.CompletedTask;
        }
    }
}
