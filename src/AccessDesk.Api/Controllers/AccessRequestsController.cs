using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.AccessRequests.Commands;
using AccessDesk.Application.AccessRequests.Queries;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Api.Controllers;

[ApiController]
[Route("api/requests")]
[Authorize]
public class AccessRequestsController : ControllerBase
{
    private readonly IMediator _mediator;

    public AccessRequestsController(IMediator mediator)
    {
        _mediator = mediator;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>The caller, as the authorization layer reasons about them.</summary>
    private AccessPrincipal CurrentPrincipal => AccessPrincipalFactory.FromClaims(User);

    /// <summary>
    /// Turns an authorization failure into a status. A caller with no standing on the resource is
    /// refused; a caller asking for something the workflow forbids is told what the rule is.
    /// </summary>
    private IActionResult Denied(AccessDenialKind? kind, string? message) =>
        AccessDenialResult.For(kind, message);

    [HttpGet("my")]
    public async Task<IActionResult> GetMyRequests(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] RequestStatus? status = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var result = await _mediator.Send(new GetMyRequestsQuery(CurrentUserId, page, pageSize, status, search), ct);
        return Ok(result);
    }

    [HttpGet("my-access")]
    public async Task<IActionResult> GetMyActiveAccess([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var active = await _mediator.Send(new GetMyRequestsQuery(CurrentUserId, page, pageSize, RequestStatus.Approved), ct);
        return Ok(active);
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id)
    {
        var result = await _mediator.Send(new GetRequestByIdQuery(id, CurrentPrincipal));
        if (result is null) return NotFound();
        return Ok(result);
    }

    [HttpPost]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Submit([FromBody] SubmitRequestBody body)
    {
        var cmd = new SubmitAccessRequestCommand(
            CurrentUserId,
            body.ApplicationId,
            body.RequestedLevel,
            body.Justification,
            body.DurationDays);

        var result = await _mediator.Send(cmd);

        if (!result.Success)
            return BadRequest(new { message = result.ErrorMessage, hasSodConflict = result.HasSodConflict });

        return CreatedAtAction(nameof(GetById), new { id = result.RequestId },
            new { requestId = result.RequestId, hasSodConflict = result.HasSodConflict });
    }

    [HttpPost("{id:int}/approve")]
    [Authorize(Policy = AccessRoutePolicies.ApproveRequest)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Approve(int id, [FromBody] ApproveBody body)
    {
        var result = await _mediator.Send(new ApproveRequestCommand(id, CurrentPrincipal, body.Note));

        if (!result.Success) return Denied(result.DenialKind, result.ErrorMessage);
        return Ok(new { message = "Request approved successfully." });
    }

    [HttpPost("{id:int}/reject")]
    [Authorize(Policy = AccessRoutePolicies.RejectRequest)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Reject(int id, [FromBody] RejectBody body)
    {
        var result = await _mediator.Send(new RejectRequestCommand(id, CurrentPrincipal, body.Reason));

        if (!result.Success) return Denied(result.DenialKind, result.ErrorMessage);
        return Ok(new { message = "Request rejected." });
    }

    [HttpPost("{id:int}/cancel")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Cancel(int id)
    {
        var result = await _mediator.Send(new CancelRequestCommand(id, CurrentPrincipal));
        if (!result.Success) return Denied(result.DenialKind, result.ErrorMessage);
        return Ok(new { message = "Request cancelled." });
    }

    [HttpGet("pending")]
    [Authorize(Policy = AccessRoutePolicies.ApproveRequest)]
    public async Task<IActionResult> GetPendingApprovals([FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        // Both queues when the caller holds both roles; otherwise the one they hold. This selects
        // which queue to show; the repository still filters both queues by the caller's actual
        // reporting line and ownership.
        bool includeManagerQueue = CurrentPrincipal.HasRole(Roles.Manager);
        bool includeOwnerQueue = CurrentPrincipal.HasRole(Roles.AppOwner);
        var result = await _mediator.Send(
            new GetPendingApprovalsQuery(CurrentUserId, includeManagerQueue, includeOwnerQueue, page, pageSize), ct);
        return Ok(result);
    }

    /// <summary>Lists requests flagged for SecurityAdmin SoD conflict resolution.</summary>
    [HttpGet("flagged")]
    [Authorize(Policy = AccessRoutePolicies.ResolveSodConflict)]
    public async Task<IActionResult> GetFlaggedRequests([FromServices] AccessDeskDbContext db, CancellationToken ct)
    {
        var flagged = await db.AccessRequests
            .Include(r => r.Requester)
            .Include(r => r.Application)
            .Where(r => r.Status == RequestStatus.FlaggedForReview)
            .OrderBy(r => r.CreatedAt)
            .Select(r => new
            {
                r.Id,
                r.RequesterId,
                RequesterName = r.Requester.FullName,
                r.ApplicationId,
                ApplicationName = r.Application.Name,
                RequestedLevel = r.RequestedLevel.ToString(),
                r.Justification,
                r.DurationDays,
                Status = r.Status.ToString(),
                r.CreatedAt,
                r.HasSodConflict
            })
            .ToListAsync(ct);

        return Ok(flagged);
    }

    [HttpPost("{id:int}/sod-resolve")]
    [Authorize(Policy = AccessRoutePolicies.ResolveSodConflict)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> ResolveSodConflict(
        int id,
        [FromBody] ResolveSodBody body,
        [FromServices] IAccessRequestRepository requests,
        [FromServices] IAuditLogRepository auditLogs,
        [FromServices] INotificationRepository notifications,
        [FromServices] IUnitOfWork unitOfWork,
        [FromServices] ICorrelationContext correlation,
        [FromServices] IAccessAuthorization authorization,
        CancellationToken ct)
    {
        var request = await requests.GetByIdWithDetailsAsync(id, ct);
        if (request is null) return NotFound();

        // The override is a policy path, not an implicit consequence of the administrator role:
        // it reaches flagged requests only, never the administrator's own request, and the audit
        // entry below records that an override was used.
        var decision = authorization.Authorize(
            CurrentPrincipal, AccessAction.ResolveSodConflict, AccessRequestResource.From(request));

        if (!decision.IsAllowed)
            return Denied(decision.DenialKind, decision.DenialReason);

        var oldStatus = request.Status.ToString();
        request.ResolveSodConflict(body.Allow, body.Note, CurrentUserId);

        await unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await auditLogs.AddAsync(AuditLog.Create(
                body.Allow ? AuditActions.RequestSodCleared : AuditActions.RequestSodRejected,
                EntityTypes.AccessRequest,
                request.Id,
                CurrentUserId,
                details: decision.AnnotateAuditDetails(body.Allow
                    ? $"Cleared by SecurityAdmin. Note: {body.Note}"
                    : $"Rejected by SecurityAdmin: {request.RejectionReason}"),
                oldValues: oldStatus,
                newValues: request.Status.ToString(),
                accessRequestId: request.Id,
                correlationId: correlation.CorrelationId), token);

            if (!body.Allow)
            {
                await notifications.AddAsync(new Notification
                {
                    RecipientId = request.RequesterId,
                    Type = NotificationType.RequestRejected,
                    Message = $"Your access request for {request.Application.Name} was rejected due to a Separation of Duties conflict.",
                    Link = $"/requests/{request.Id}",
                    AccessRequestId = request.Id
                }, token);
            }

            await unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new { message = body.Allow ? "Request cleared for manager approval." : "Request rejected." });
    }
}

public record SubmitRequestBody(int ApplicationId, AccessLevel RequestedLevel, string Justification, int DurationDays);
public record ApproveBody(string? Note);
public record RejectBody(string Reason);
public record ResolveSodBody(bool Allow, string? Note);
