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

/// <summary>
/// Certification campaigns.
///
/// A campaign is created with a scope, so it selects a population rather than "whatever was
/// approved that day". It can be decided one item at a time or in bulk, closed while items are
/// still outstanding (which is where non-response becomes a decision), and reopened without
/// losing the decisions already made.
///
/// The list endpoints project counts in SQL rather than loading every item: a campaign of a few
/// thousand items is the normal size, and <c>Include(c =&gt; c.Items)</c> would move all of them
/// across the wire to count four numbers.
/// </summary>
[ApiController]
[Route("api/reviews")]
[Authorize]
public class ReviewsController : ControllerBase
{
    /// <summary>How many items one bulk decision may carry. Above this the client should page.</summary>
    private const int MaxBulkItems = 5000;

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
            .Select(c => new
            {
                c.Id,
                c.Name,
                InitiatedByName = c.InitiatedBy.FullName,
                c.StartDate,
                c.DueDate,
                c.CompletedAt,
                c.Scope,
                c.ScopeApplicationId,
                c.ScopeManagerId,
                c.RevokeOnNonResponse,
                c.ClosureReason,
                c.ReopenCount,
                TotalItems = c.Items.Count(),
                PendingItems = c.Items.Count(i => i.Decision == null),
                ConfirmedItems = c.Items.Count(i => i.Decision == ReviewDecision.Confirmed),
                RevokedItems = c.Items.Count(i => i.Decision == ReviewDecision.Revoked)
            })
            .OrderByDescending(c => c.StartDate)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var result = campaigns.Select(c => new
        {
            c.Id,
            c.Name,
            c.InitiatedByName,
            c.StartDate,
            c.DueDate,
            c.CompletedAt,
            IsCompleted = c.CompletedAt is not null,
            IsOverdue = c.CompletedAt is null && now > c.DueDate,
            c.Scope,
            c.ScopeApplicationId,
            c.ScopeManagerId,
            c.RevokeOnNonResponse,
            c.ClosureReason,
            c.ReopenCount,
            c.TotalItems,
            c.PendingItems,
            c.ConfirmedItems,
            c.RevokedItems
        });

        return Ok(result);
    }

    /// <summary>
    /// One campaign with its items, paged. The counts come from the same aggregate the list uses,
    /// so the detail screen and the list cannot disagree about how much is outstanding.
    /// </summary>
    [HttpGet("{id:int}")]
    [Authorize(Policy = AccessRoutePolicies.ViewReviewCampaigns)]
    public async Task<IActionResult> GetById(int id, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var campaign = await _db.AccessReviews
            .Where(c => c.Id == id)
            .Select(c => new
            {
                c.Id,
                c.Name,
                InitiatedByName = c.InitiatedBy.FullName,
                c.StartDate,
                c.DueDate,
                c.CompletedAt,
                c.Scope,
                c.ScopeApplicationId,
                c.ScopeManagerId,
                c.RevokeOnNonResponse,
                c.ClosureReason,
                c.ReopenCount,
                TotalItems = c.Items.Count(),
                PendingItems = c.Items.Count(i => i.Decision == null),
                ConfirmedItems = c.Items.Count(i => i.Decision == ReviewDecision.Confirmed),
                RevokedItems = c.Items.Count(i => i.Decision == ReviewDecision.Revoked)
            })
            .FirstOrDefaultAsync(ct);

        if (campaign is null) return NotFound();

        var items = await _db.AccessReviewItems
            .Where(i => i.AccessReviewId == id)
            .OrderBy(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(i => new
            {
                i.Id,
                i.AccessRequestId,
                EmployeeName = i.AccessRequest.Requester.FullName,
                EmployeeEmail = i.AccessRequest.Requester.Email,
                ApplicationName = i.AccessRequest.Application.Name,
                RequestedLevel = i.AccessRequest.RequestedLevel,
                AccessGrantedAt = i.AccessRequest.AccessGrantedAt,
                ExpiresAt = i.AccessRequest.ExpiresAt,
                ReviewerId = i.ReviewerId,
                ReviewerName = i.Reviewer.FullName,
                Decision = i.Decision,
                i.DecidedAt,
                i.ReviewNote
            })
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        return Ok(new
        {
            campaign.Id,
            campaign.Name,
            campaign.InitiatedByName,
            campaign.StartDate,
            campaign.DueDate,
            campaign.CompletedAt,
            IsCompleted = campaign.CompletedAt is not null,
            IsOverdue = campaign.CompletedAt is null && now > campaign.DueDate,
            campaign.Scope,
            campaign.ScopeApplicationId,
            campaign.ScopeManagerId,
            campaign.RevokeOnNonResponse,
            campaign.ClosureReason,
            campaign.ReopenCount,
            campaign.TotalItems,
            campaign.PendingItems,
            campaign.ConfirmedItems,
            campaign.RevokedItems,
            Page = page,
            PageSize = pageSize,
            Items = items
        });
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

        if (body.Scope == ReviewScope.Application && body.ApplicationId is null)
            return BadRequest(new { message = "An application-scoped campaign needs an application." });

        if (body.Scope == ReviewScope.Manager && body.ManagerId is null)
            return BadRequest(new { message = "A manager-scoped campaign needs a manager." });

        if (body.Scope == ReviewScope.Application)
        {
            var exists = await _db.Applications.AnyAsync(a => a.Id == body.ApplicationId && !a.IsDeleted, ct);
            if (!exists) return BadRequest(new { message = "That application does not exist." });
        }

        if (body.Scope == ReviewScope.Manager)
        {
            var exists = await _db.Users.AnyAsync(u => u.Id == body.ManagerId && u.DeactivatedAt == null, ct);
            if (!exists) return BadRequest(new { message = "That manager does not exist or is deactivated." });
        }

        var selected = await SelectScope(body.Scope, body.ApplicationId, body.ManagerId)
            .Select(r => new { r.Id, ManagerId = r.Requester.ManagerId!.Value })
            .ToListAsync(ct);

        var review = new AccessReview
        {
            Name = body.Name.Trim(),
            InitiatedById = CurrentUserId,
            StartDate = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(dueInDays),
            Scope = body.Scope,
            ScopeApplicationId = body.Scope == ReviewScope.Application ? body.ApplicationId : null,
            ScopeManagerId = body.Scope == ReviewScope.Manager ? body.ManagerId : null,
            RevokeOnNonResponse = body.RevokeOnNonResponse
        };

        foreach (var grant in selected)
        {
            review.Items.Add(new AccessReviewItem
            {
                AccessRequestId = grant.Id,
                ReviewerId = grant.ManagerId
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
                details: $"Started campaign '{review.Name}' scoped to {DescribeScope(review)} with {review.Items.Count} review items."), token);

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

        return CreatedAtAction(nameof(GetById), new { id = review.Id }, new
        {
            review.Id,
            review.Name,
            ItemsCreated = review.Items.Count,
            review.DueDate,
            review.Scope,
            review.RevokeOnNonResponse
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
            ApplyDecision(item, body.Confirm, body.Note);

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

    /// <summary>
    /// Decides many items in one call.
    ///
    /// Every item is authorized before any is written, so a batch either applies completely or
    /// not at all. The one thing that is skipped rather than refused is an item that is already
    /// decided - a second reviewer, or the same one twice - because that is a race, not a
    /// permission problem, and failing the whole batch for it would make a large decision
    /// impossible to retry.
    /// </summary>
    [HttpPost("{id:int}/items/bulk-decide")]
    [Authorize(Policy = AccessRoutePolicies.DecideReviewItem)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> BulkDecide(int id, [FromBody] BulkDecideBody body, CancellationToken ct)
    {
        var ids = body.ItemIds?.Distinct().ToList() ?? [];
        if (ids.Count == 0)
            return BadRequest(new { message = "Select at least one item." });
        if (ids.Count > MaxBulkItems)
            return BadRequest(new { message = $"A bulk decision cannot carry more than {MaxBulkItems} items." });

        var campaign = await _db.AccessReviews.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (campaign is null) return NotFound(new { message = "Campaign not found." });
        if (!campaign.AcceptsDecisions)
            return Conflict(new { message = "This campaign is closed. Reopen it before deciding items." });

        var items = await _db.AccessReviewItems
            .Include(i => i.AccessReview)
            .Include(i => i.AccessRequest).ThenInclude(r => r.Application)
            .Include(i => i.AccessRequest).ThenInclude(r => r.Requester)
            .Where(i => i.AccessReviewId == id && ids.Contains(i.Id))
            .ToListAsync(ct);

        var found = items.Select(i => i.Id).ToHashSet();
        var skipped = ids.Where(itemId => !found.Contains(itemId))
            .Select(itemId => new { itemId, reason = "Not part of this campaign." })
            .ToList();

        var applicable = new List<AccessReviewItem>();
        var decisions = new Dictionary<int, AccessDecision>();

        foreach (var item in items)
        {
            var decision = _authorization.Authorize(
                CurrentPrincipal, AccessAction.DecideReviewItem, ReviewItemResource.From(item));

            if (decision.IsAllowed)
            {
                applicable.Add(item);
                decisions[item.Id] = decision;
                continue;
            }

            // A rule violation is something the world has moved past - already decided, or the
            // item covers the caller's own access. Anything else is a refusal to act, and a bulk
            // decision that half-applied would be worse than one that did not apply.
            if (decision.DenialKind == AccessDenialKind.RuleViolation)
            {
                skipped.Add(new { itemId = item.Id, reason = decision.DenialReason ?? "This item cannot be decided." });
                continue;
            }

            return AccessDenialResult.For(decision);
        }

        if (applicable.Count == 0)
            return Ok(new { decided = 0, skipped, message = "Nothing was decidable in this batch." });

        var revokedRequests = 0;

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            foreach (var item in applicable)
            {
                ApplyDecision(item, body.Confirm, body.Note);

                if (!body.Confirm && item.AccessRequest.Status == RequestStatus.Expired)
                    revokedRequests++;

                await _auditLogs.AddAsync(AuditLog.Create(
                    body.Confirm ? AuditActions.AccessReviewItemConfirmed : AuditActions.AccessReviewItemRevoked,
                    EntityTypes.AccessReviewItem,
                    item.Id,
                    CurrentUserId,
                    correlationId: _correlation.CorrelationId,
                    details: decisions[item.Id].AnnotateAuditDetails(
                        $"Bulk decision in review '{item.AccessReview.Name}' for {item.AccessRequest.Requester.FullName} on {item.AccessRequest.Application.Name}. Note: {body.Note}"),
                    accessRequestId: item.AccessRequestId), token);
            }

            // The decisions have to be saved before the outstanding count can be trusted: a
            // query does not see this context's unsaved changes, so counting first would always
            // find the batch it is holding. Save, count, then save the closure if the last item
            // has just been decided.
            await _unitOfWork.SaveChangesAsync(token);

            await CompleteIfNothingOutstandingAsync(campaign, token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new
        {
            decided = applicable.Count,
            revokedRequests,
            skipped
        });
    }

    /// <summary>
    /// Closes a campaign. With <see cref="AccessReview.RevokeOnNonResponse"/> set, every item
    /// still undecided at that moment is revoked: a reviewer who never answered has not certified
    /// the access, and silence is not consent.
    /// </summary>
    [HttpPost("{id:int}/close")]
    [Authorize(Policy = AccessRoutePolicies.CloseReviewCampaign)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Close(int id, [FromBody] CloseCampaignBody? body, CancellationToken ct)
    {
        var campaign = await _db.AccessReviews.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (campaign is null) return NotFound(new { message = "Campaign not found." });
        if (campaign.IsCompleted)
            return Conflict(new { message = "This campaign is already closed." });

        var reason = string.IsNullOrWhiteSpace(body?.Reason)
            ? (DateTime.UtcNow > campaign.DueDate ? ReviewClosureReasons.DueDateReached : ReviewClosureReasons.ClosedByAdministrator)
            : body!.Reason!.Trim();

        var outstanding = await _db.AccessReviewItems
            .Where(i => i.AccessReviewId == id && i.Decision == null)
            .Include(i => i.AccessRequest).ThenInclude(r => r.Requester)
            .Include(i => i.AccessRequest).ThenInclude(r => r.Application)
            .ToListAsync(ct);

        var revoked = new List<AccessReviewItem>();
        var revokedByRequester = new Dictionary<int, int>();

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            if (campaign.RevokeOnNonResponse)
            {
                foreach (var item in outstanding)
                {
                    // A security administrator closing the round is not the reviewer deciding, so
                    // this is recorded as a non-response rather than as the reviewer's revocation.
                    item.Revoke($"Revoked on non-response: campaign '{campaign.Name}' closed ({reason}).");

                    if (item.AccessRequest.Status == RequestStatus.Approved)
                    {
                        item.AccessRequest.Expire();
                        revoked.Add(item);
                        revokedByRequester[item.AccessRequest.RequesterId] =
                            revokedByRequester.GetValueOrDefault(item.AccessRequest.RequesterId) + 1;
                    }
                }

                foreach (var item in revoked)
                {
                    await _auditLogs.AddAsync(AuditLog.Create(
                        AuditActions.AccessReviewNonResponseRevoked,
                        EntityTypes.AccessReviewItem,
                        item.Id,
                        CurrentUserId,
                        correlationId: _correlation.CorrelationId,
                        details: $"Review '{campaign.Name}' closed as {reason}; {item.AccessRequest.Requester.FullName} did not respond for {item.AccessRequest.Application.Name}.",
                        accessRequestId: item.AccessRequestId), token);
                }

                // One notification per person rather than per item: somebody who did not answer
                // for four applications needs to know their access is gone, not to read four
                // identical paragraphs.
                foreach (var (requesterId, count) in revokedByRequester)
                {
                    await _notifications.AddAsync(new Notification
                    {
                        RecipientId = requesterId,
                        Type = NotificationType.AccessExpired,
                        Message = $"{count} access grant(s) were revoked because access review '{campaign.Name}' closed without a decision from your manager.",
                        Link = "/my-access"
                    }, token);
                }
            }

            campaign.Close(reason, DateTime.UtcNow);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.AccessReviewClosed,
                EntityTypes.AccessReview,
                campaign.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Closed campaign '{campaign.Name}' as {reason} with {outstanding.Count} undecided item(s); revoked {revoked.Count} grant(s) on non-response."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new
        {
            campaign.Id,
            campaign.ClosureReason,
            campaign.CompletedAt,
            UndecidedAtClose = outstanding.Count,
            RevokedOnNonResponse = revoked.Count,
            RevokedWithoutActiveGrant = outstanding.Count - revoked.Count
        });
    }

    /// <summary>
    /// Reopens a closed campaign. Decisions already made stay made; the items that were
    /// outstanding become decidable again. With <c>reselect</c> the campaign re-reads its scope and
    /// adds items for grants that appeared since - which is what makes a second round a
    /// continuation of the same campaign rather than a new one with a fresh name.
    /// </summary>
    [HttpPost("{id:int}/reopen")]
    [Authorize(Policy = AccessRoutePolicies.ReopenReviewCampaign)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Reopen(int id, [FromBody] ReopenCampaignBody? body, CancellationToken ct)
    {
        var campaign = await _db.AccessReviews.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (campaign is null) return NotFound(new { message = "Campaign not found." });
        if (!campaign.IsCompleted)
            return Conflict(new { message = "This campaign is already open." });

        var reselect = body?.Reselect ?? true;
        var added = 0;

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            campaign.Reopen(DateTime.UtcNow);

            if (reselect)
            {
                var existing = await _db.AccessReviewItems
                    .Where(i => i.AccessReviewId == id)
                    .Select(i => i.AccessRequestId)
                    .ToListAsync(token);

                var known = existing.ToHashSet();

                var candidates = await SelectScope(campaign.Scope, campaign.ScopeApplicationId, campaign.ScopeManagerId)
                    .Where(r => !known.Contains(r.Id))
                    .Select(r => new { r.Id, ManagerId = r.Requester.ManagerId!.Value })
                    .ToListAsync(token);

                foreach (var grant in candidates)
                {
                    _db.AccessReviewItems.Add(new AccessReviewItem
                    {
                        AccessReviewId = campaign.Id,
                        AccessRequestId = grant.Id,
                        ReviewerId = grant.ManagerId
                    });
                    added++;
                }
            }

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.AccessReviewReopened,
                EntityTypes.AccessReview,
                campaign.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Reopened campaign '{campaign.Name}' (round {campaign.ReopenCount + 1}); reselect={reselect}, {added} item(s) added. Prior decisions kept."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new
        {
            campaign.Id,
            campaign.ReopenCount,
            campaign.CompletedAt,
            ItemsAdded = added
        });
    }

    /// <summary>
    /// Applies one decision. Revoking also ends the grant, because a certification that says "this
    /// is not needed" and leaves the access standing is not a decision at all.
    /// </summary>
    private void ApplyDecision(AccessReviewItem item, bool confirm, string? note)
    {
        if (confirm)
        {
            item.Confirm(note, CurrentUserId);
            return;
        }

        item.Revoke(note, CurrentUserId);
        if (item.AccessRequest.Status == RequestStatus.Approved)
            item.AccessRequest.Expire();
    }

    private async Task CompleteIfNothingOutstandingAsync(AccessReview campaign, CancellationToken ct)
    {
        var remaining = await _db.AccessReviewItems
            .CountAsync(i => i.AccessReviewId == campaign.Id && i.Decision == null, ct);

        if (remaining == 0)
            campaign.Close(ReviewClosureReasons.AllItemsDecided, DateTime.UtcNow);
    }

    /// <summary>
    /// The grants a campaign selects. Every scope requires a manager, because a review item with
    /// nobody to answer it would sit in the campaign forever.
    /// </summary>
    private IQueryable<AccessRequest> SelectScope(ReviewScope scope, int? applicationId, int? managerId)
    {
        var query = _db.AccessRequests.Where(r =>
            r.Status == RequestStatus.Approved && r.Requester.ManagerId != null);

        return scope switch
        {
            ReviewScope.Application => query.Where(r => r.ApplicationId == applicationId),
            ReviewScope.Manager => query.Where(r => r.Requester.ManagerId == managerId),
            _ => query
        };
    }

    private static string DescribeScope(AccessReview review) => review.Scope switch
    {
        ReviewScope.Application => $"application {review.ScopeApplicationId}",
        ReviewScope.Manager => $"manager {review.ScopeManagerId}",
        _ => "every approved grant"
    };
}

public record StartReviewBody(
    string Name,
    int DueInDays = 14,
    ReviewScope Scope = ReviewScope.AllActiveGrants,
    int? ApplicationId = null,
    int? ManagerId = null,
    bool RevokeOnNonResponse = true);

public record DecideReviewItemBody(bool Confirm, string? Note);

public record BulkDecideBody(IReadOnlyList<int> ItemIds, bool Confirm, string? Note);

public record CloseCampaignBody(string? Reason);

public record ReopenCampaignBody(bool Reselect = true);
