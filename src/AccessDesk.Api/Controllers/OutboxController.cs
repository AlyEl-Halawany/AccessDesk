using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// The outbox's recovery surface: which messages nothing will deliver again, and putting one
/// back in the delivery queue after its cause has been fixed.
/// <para>
/// A dead letter is a side effect the governance transaction already committed and the
/// processor gave up on. Replaying it is a real action on the audit chain, because it changes
/// what the system will do next; before this endpoint existed the same recovery was an
/// unaudited <c>UPDATE</c> against the table.
/// </para>
/// </summary>
[ApiController]
[Route("api/outbox")]
[Authorize]
public class OutboxController : ControllerBase
{
    /// <summary>How many dead letters one page returns when the caller does not say.</summary>
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    private readonly IOutboxStore _outbox;
    private readonly IAuditLogRepository _auditLogs;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly IAccessAuthorization _authorization;

    public OutboxController(
        IOutboxStore outbox,
        IAuditLogRepository auditLogs,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        IAccessAuthorization authorization)
    {
        _outbox = outbox;
        _auditLogs = auditLogs;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _authorization = authorization;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private AccessPrincipal CurrentPrincipal => AccessPrincipalFactory.FromClaims(User);

    /// <summary>The dead-lettered messages, newest first.</summary>
    [HttpGet("dead-letters")]
    [Authorize(Policy = AccessRoutePolicies.ViewOutboxDeadLetters)]
    public async Task<IActionResult> ListDeadLetters([FromQuery] int? limit, CancellationToken ct)
    {
        var decision = _authorization.Authorize(
            CurrentPrincipal, AccessAction.ViewOutboxDeadLetters, GlobalResource.Instance);

        if (!decision.IsAllowed)
            return AccessDenialResult.For(decision);

        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var messages = await _outbox.GetDeadLetteredAsync(take, ct);

        return Ok(new
        {
            items = messages.Select(m => new DeadLetterDto(
                m.Id,
                m.EventType,
                m.AttemptCount,
                m.CreatedAt,
                m.OccurredAt,
                m.DeadLetteredAt,
                m.LastError)),
            count = messages.Count,
            limit = take
        });
    }

    /// <summary>
    /// Puts one dead-lettered message back in the delivery queue and records who did it.
    /// <para>
    /// A second replay of the same message is refused: the state change is a conditional update
    /// that only matches a row that is still dead-lettered, so two operators replaying at once
    /// produce one replay and one 409 rather than resetting a message that is already in flight.
    /// </para>
    /// </summary>
    [HttpPost("dead-letters/{id:long}/replay")]
    [Authorize(Policy = AccessRoutePolicies.ReplayOutboxDeadLetter)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> ReplayDeadLetter(long id, CancellationToken ct)
    {
        var decision = _authorization.Authorize(
            CurrentPrincipal, AccessAction.ReplayOutboxDeadLetter, GlobalResource.Instance);

        if (!decision.IsAllowed)
            return AccessDenialResult.For(decision);

        var message = await _outbox.FindAsync(id, ct);
        if (message is null)
            return NotFound(new { message = $"Outbox message {id} does not exist." });

        if (!message.IsDeadLettered)
            return NotADeadLetter(id, message.Status.ToString());

        var replayed = false;
        try
        {
            await _unitOfWork.ExecuteInTransactionAsync(async token =>
            {
                replayed = await _outbox.ReplayDeadLetterAsync(id, DateTime.UtcNow, token);
                if (!replayed)
                    return;

                await _auditLogs.AddAsync(AuditLog.Create(
                    AuditActions.OutboxDeadLetterReplayed,
                    EntityTypes.OutboxMessage,
                    (int)id,
                    CurrentUserId,
                    oldValues: nameof(Domain.Enums.OutboxMessageStatus.DeadLettered),
                    newValues: nameof(Domain.Enums.OutboxMessageStatus.Pending),
                    details: $"Replayed dead-lettered outbox message {id} ({message.EventType}) after {message.AttemptCount} failed attempt(s). Last error: {message.LastError}",
                    correlationId: _correlation.CorrelationId), token);

                await _unitOfWork.SaveChangesAsync(token);
            }, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Lost the race to another replay. Nothing was committed, including this request's
            // audit row, so the second replay leaves no trace to reconcile.
            replayed = false;
        }

        if (!replayed)
            return NotADeadLetter(id, nameof(Domain.Enums.OutboxMessageStatus.Pending));

        return Ok(new
        {
            messageId = id,
            eventType = message.EventType,
            status = nameof(Domain.Enums.OutboxMessageStatus.Pending),
            message = "Dead letter replayed; the processor will deliver it on its next cycle."
        });
    }

    /// <summary>
    /// The one refusal a replay can meet: the row is no longer a dead letter, either because it
    /// never was one or because another operator replayed it first. The body names the message so
    /// the caller can tell which row it lost.
    /// </summary>
    private ObjectResult NotADeadLetter(long id, string status) =>
        Problem(
            detail: $"Outbox message {id} is {status}, not DeadLettered. Only a dead letter can be replayed.",
            instance: $"/api/outbox/dead-letters/{id}",
            statusCode: StatusCodes.Status409Conflict,
            title: "Outbox message is not a dead letter",
            extensions: new Dictionary<string, object?>
            {
                ["messageId"] = id,
                ["outboxStatus"] = status
            });
}

public record DeadLetterDto(
    long Id,
    string EventType,
    int AttemptCount,
    DateTime CreatedAt,
    DateTime OccurredAt,
    DateTime? DeadLetteredAt,
    string? LastError);
