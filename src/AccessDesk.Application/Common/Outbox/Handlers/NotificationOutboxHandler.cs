using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.Common.Outbox.Handlers;

/// <summary>
/// Writes in-app notifications for events that had no durable recipient before: an attempt
/// blocked by separation-of-duties rules currently leaves an audit row and nothing else, so
/// the security admins who can act on it are never told.
/// The notification and its delivery receipt are inserted in one transaction, so a
/// redelivered message produces exactly one notification.
/// </summary>
public sealed class NotificationOutboxHandler : IOutboxHandler
{
    private static readonly string[] HandledEvents = [nameof(SodConflictDetectedEvent)];

    private readonly IOutboxSerializer _serializer;
    private readonly INotificationRepository _notifications;
    private readonly IUserDirectory _userDirectory;
    private readonly IDeliveryReceiptStore _receipts;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<NotificationOutboxHandler> _logger;

    public NotificationOutboxHandler(
        IOutboxSerializer serializer,
        INotificationRepository notifications,
        IUserDirectory userDirectory,
        IDeliveryReceiptStore receipts,
        IUnitOfWork unitOfWork,
        ILogger<NotificationOutboxHandler> logger)
    {
        _serializer = serializer;
        _notifications = notifications;
        _userDirectory = userDirectory;
        _receipts = receipts;
        _unitOfWork = unitOfWork;
        _logger = logger;
    }

    public string Name => "notification";

    public IReadOnlyCollection<string> EventTypes => HandledEvents;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct = default)
    {
        if (await _receipts.HasReceiptAsync(message.Id, Name, ct))
        {
            _logger.LogDebug("Skipping notification for outbox message {MessageId}: already delivered.", message.Id);
            return;
        }

        var conflict = _serializer.Deserialize<SodConflictDetectedEvent>(message.Payload);

        // A non-blocking conflict is already visible on the flagged request itself.
        if (!conflict.IsBlocking)
        {
            _receipts.Record(message.Id, Name);
            await _unitOfWork.SaveChangesAsync(ct);
            return;
        }

        var securityAdmins = await _userDirectory.GetUserIdsInRoleAsync(Roles.SecurityAdmin, ct);
        var recipients = securityAdmins.Where(id => id != conflict.RequesterId).Distinct().ToList();

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            foreach (var adminId in recipients)
            {
                await _notifications.AddAsync(new Notification
                {
                    RecipientId = adminId,
                    Type = NotificationType.SodConflictDetected,
                    Message = $"A request was blocked by separation-of-duties rules: {conflict.Description}",
                    Link = "/applications"
                }, token);
            }

            _receipts.Record(message.Id, Name);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);
    }
}
