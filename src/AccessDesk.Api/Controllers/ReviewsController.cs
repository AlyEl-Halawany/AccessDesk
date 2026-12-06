using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Common.Outbox.Messages;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Api.Controllers;

[ApiController]
[Route("api/reviews")]
[Authorize]
public class ReviewsController : ControllerBase
{
    private readonly AccessDeskDbContext _db;
    private readonly IAccessReviewRepository _reviews;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly IOutbox _outbox;
    private readonly IAccessAuthorization _authorization;

    public ReviewsController(
        AccessDeskDbContext db,
        IAccessReviewRepository reviews,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        IOutbox outbox,
        IAccessAuthorization authorization)
    {
        _db = db;
        _reviews = reviews;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _outbox = outbox;
        _authorization = authorization;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>The caller, as the authorization layer reasons about them.</summary>
    private AccessPrincipal CurrentPrincipal => AccessPrincipalFactory.FromClaims(User);

    [HttpGet]
    [Authorize(Policy = AccessRoutePolicies.ViewReviewCampaigns)]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var campaigns = await _db.AccessReviews
            .Include(r => r.InitiatedBy)
            .Include(r => r.Items)
            .OrderByDescending(r => r.StartDate)
            .ToListAsync(ct);

        var result = campaigns.Select(c => new
        {
            c.Id,
            c.Name,
            InitiatedByName = c.InitiatedBy?.FullName ?? "System",
            c.StartDate,
            c.DueDate,
            c.CompletedAt,
            c.IsCompleted,
            c.IsOverdue,
            TotalItems = c.Items.Count,
            PendingItems = c.Items.Count(i => i.Decision is null),
            ConfirmedItems = c.Items.Count(i => i.Decision == ReviewDecision.Confirmed),
            RevokedItems = c.Items.Count(i => i.Decision == ReviewDecision.Revoked)
        });

        return Ok(result);
    }

    [HttpGet("my-pending")]
    [Authorize(Policy = AccessRoutePolicies.ViewReviewQueue)]
    public async Task<IActionResult> GetMyPending(CancellationToken ct)
    {
        var items = await _reviews.GetPendingItemsForReviewerAsync(CurrentUserId, ct);

        var result = items.Select(i => new
        {
            i.Id,
            i.AccessReviewId,
            CampaignName = i.AccessReview.Name,
            DueDate = i.AccessReview.DueDate,
            IsOverdue = i.IsOverdue(i.AccessReview.DueDate),
            i.AccessRequestId,
            EmployeeName = i.AccessRequest.Requester.FullName,
            EmployeeEmail = i.AccessRequest.Requester.Email,
            ApplicationName = i.AccessRequest.Application.Name,
            RequestedLevel = i.AccessRequest.RequestedLevel.ToString(),
            AccessGrantedAt = i.AccessRequest.AccessGrantedAt,
            ExpiresAt = i.AccessRequest.ExpiresAt
        });

        return Ok(result);
    }

    [HttpPost]
    [Authorize(Policy = AccessRoutePolicies.StartReviewCampaign)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> StartCampaign([FromBody] StartReviewBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Name))
            return BadRequest(new { message = "Campaign name is required." });

        int dueInDays = body.DueInDays is > 0 and <= 90 ? body.DueInDays : 14;

        var activeAccess = await _db.AccessRequests
            .Include(r => r.Requester)
            .Include(r => r.Application)
            .Where(r => r.Status == RequestStatus.Approved && r.Requester.ManagerId != null)
            .ToListAsync(ct);

        var review = new AccessReview
        {
            Name = body.Name.Trim(),
            InitiatedById = CurrentUserId,
            StartDate = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(dueInDays)
        };

        foreach (var req in activeAccess)
        {
            review.Items.Add(new AccessReviewItem
            {
                AccessRequestId = req.Id,
                ReviewerId = req.Requester.ManagerId!.Value
            });
        }

        var reviewerIds = review.Items.Select(i => i.ReviewerId).Distinct().ToList();
        var reviewers = await _db.Users.Where(u => reviewerIds.Contains(u.Id)).ToListAsync(ct);

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _reviews.AddAsync(review, token);
            await _unitOfWork.SaveChangesAsync(token);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.AccessReviewStarted,
                EntityTypes.AccessReview,
                review.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Started campaign '{review.Name}' with {review.Items.Count} review items."), token);

            foreach (var reviewer in reviewers)
            {
                int count = review.Items.Count(i => i.ReviewerId == reviewer.Id);
                await _notifications.AddAsync(new Notification
                {
                    RecipientId = reviewer.Id,
                    Type = NotificationType.ReviewRequired,
                    Message = $"Access review '{review.Name}' requires your decision on {count} team access item(s) by {review.DueDate:yyyy-MM-dd}.",
                    Link = "/reviews"
                }, token);
            }

            // The invitations are recorded with the campaign, so a crash after the commit
            // no longer loses them: the outbox processor retries and deduplicates the sends.
            foreach (var reviewer in reviewers.Where(r => !string.IsNullOrEmpty(r.Email)))
            {
                int count = review.Items.Count(i => i.ReviewerId == reviewer.Id);
                _outbox.Enqueue(new EmailDispatchRequested(
                    reviewer.Email!,
                    reviewer.FullName,
                    $"Access Review Required: {review.Name}",
                    $"<p>Hello {reviewer.FirstName},</p><p>You have {count} access item(s) to review in <strong>{review.Name}</strong> by {review.DueDate:yyyy-MM-dd}.</p>"));
            }

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return CreatedAtAction(nameof(GetAll), new { id = review.Id }, new
        {
            review.Id,
            review.Name,
            ItemsCreated = review.Items.Count,
            review.DueDate
        });
    }

    [HttpPost("items/{itemId:int}/decide")]
    [Authorize(Policy = AccessRoutePolicies.DecideReviewItem)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> DecideItem(int itemId, [FromBody] DecideReviewItemBody body, CancellationToken ct)
    {
        var item = await _db.AccessReviewItems
            .Include(i => i.AccessReview)
            .Include(i => i.AccessRequest).ThenInclude(r => r.Application)
            .Include(i => i.AccessRequest).ThenInclude(r => r.Requester)
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null) return NotFound();

        // Who may decide this item is the DecideReviewItem policy's question: the assigned
        // reviewer, or a security administrator whose override is recorded on the audit entry
        // below. Deciding your own access and re-deciding a decided item are the same policy's
        // business, so they are not re-checked here.
        var decision = _authorization.Authorize(
            CurrentPrincipal, AccessAction.DecideReviewItem, ReviewItemResource.From(item));

        if (!decision.IsAllowed)
            return AccessDenialResult.For(decision);

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            if (body.Confirm)
            {
                item.Confirm(body.Note, CurrentUserId);
            }
            else
            {
                item.Revoke(body.Note, CurrentUserId);
                if (item.AccessRequest.Status == RequestStatus.Approved)
                    item.AccessRequest.Expire();

                await _notifications.AddAsync(new Notification
                {
                    RecipientId = item.AccessRequest.RequesterId,
                    Type = NotificationType.AccessExpired,
                    Message = $"Your access to {item.AccessRequest.Application.Name} was revoked during access review '{item.AccessReview.Name}'.",
                    Link = "/my-access",
                    AccessRequestId = item.AccessRequestId
                }, token);
            }

            var remaining = await _db.AccessReviewItems
                .CountAsync(i => i.AccessReviewId == item.AccessReviewId && i.Id != itemId && i.Decision == null, token);

            if (remaining == 0)
                item.AccessReview.CompletedAt = DateTime.UtcNow;

            await _auditLogs.AddAsync(AuditLog.Create(
                body.Confirm ? AuditActions.AccessReviewItemConfirmed : AuditActions.AccessReviewItemRevoked,
                EntityTypes.AccessReviewItem,
                item.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: decision.AnnotateAuditDetails(
                    $"Review '{item.AccessReview.Name}' for {item.AccessRequest.Requester.FullName} on {item.AccessRequest.Application.Name}. Note: {body.Note}"),
                accessRequestId: item.AccessRequestId), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new { message = body.Confirm ? "Access confirmed." : "Access revoked." });
    }
}

public record StartReviewBody(string Name, int DueInDays = 14);
public record DecideReviewItemBody(bool Confirm, string? Note);
