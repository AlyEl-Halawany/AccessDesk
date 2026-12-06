using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.Common.Outbox.Handlers;

/// <summary>
/// Sends an outbox-recorded email exactly once per message. The delivery receipt is written
/// after a successful send, so a failed send is retried with backoff and a redelivered
/// message is skipped. A crash in the moment between the send and the receipt commit can
/// still repeat an email: SMTP has no idempotency key, and losing mail is the worse failure,
/// so this handler prefers a possible duplicate over a silent drop.
/// </summary>
public sealed class EmailOutboxHandler : IOutboxHandler
{
    private static readonly string[] HandledEvents = [nameof(EmailDispatchRequested)];

    private readonly IOutboxSerializer _serializer;
    private readonly IEmailService _email;
    private readonly IDeliveryReceiptStore _receipts;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<EmailOutboxHandler> _logger;

    public EmailOutboxHandler(
        IOutboxSerializer serializer,
        IEmailService email,
        IDeliveryReceiptStore receipts,
        IUnitOfWork unitOfWork,
        ILogger<EmailOutboxHandler> logger)
    {
        _serializer = serializer;
        _email = email;
        _receipts = receipts;
        _unitOfWork = unitOfWork;
        _logger = logger;
    }

    public string Name => "email";

    public IReadOnlyCollection<string> EventTypes => HandledEvents;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct = default)
    {
        if (await _receipts.HasReceiptAsync(message.Id, Name, ct))
        {
            _logger.LogDebug("Skipping email for outbox message {MessageId}: already delivered.", message.Id);
            return;
        }

        var request = _serializer.Deserialize<EmailDispatchRequested>(message.Payload);

        await _email.SendAsync(request.ToEmail, request.ToName, request.Subject, request.HtmlBody, ct);

        _receipts.Record(message.Id, Name);
        await _unitOfWork.SaveChangesAsync(ct);
    }
}
