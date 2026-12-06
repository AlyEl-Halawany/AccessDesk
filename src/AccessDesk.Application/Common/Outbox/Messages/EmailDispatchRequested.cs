namespace AccessDesk.Application.Common.Outbox.Messages;

/// <summary>
/// A request to send one email, recorded in the outbox instead of being sent after the
/// commit. Delivery is retried and deduplicated like any other outbox message, so a crash
/// between the business transaction and the SMTP call no longer drops the email.
/// </summary>
public sealed record EmailDispatchRequested(
    string ToEmail,
    string ToName,
    string Subject,
    string HtmlBody);
