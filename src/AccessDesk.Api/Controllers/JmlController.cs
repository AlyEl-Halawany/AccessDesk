using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// Simulates HR Joiner / Mover / Leaver lifecycle events inside transactional UnitOfWork
/// boundaries, immediately revoking active JWTs and refresh tokens on Leaver events.
/// </summary>
[ApiController]
[Route("api/jml")]
[Authorize(Policy = AccessRoutePolicies.RunJmlOperation)]
public class JmlController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AccessDeskDbContext _db;
    private readonly IAuditLogRepository _auditLogs;
    private readonly INotificationRepository _notifications;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenRevocationStore _revocationStore;
    private readonly ICorrelationContext _correlation;

    public JmlController(
        UserManager<ApplicationUser> userManager,
        AccessDeskDbContext db,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        ITokenRevocationStore revocationStore,
        ICorrelationContext correlation)
    {
        _userManager = userManager;
        _db = db;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _revocationStore = revocationStore;
        _correlation = correlation;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpPost("joiner")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Joiner([FromBody] JoinerBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrWhiteSpace(body.FirstName) || string.IsNullOrWhiteSpace(body.LastName))
            return BadRequest(new { message = "Email, FirstName, and LastName are required." });

        var existing = await _userManager.FindByEmailAsync(body.Email);
        if (existing is not null)
            return BadRequest(new { message = "A user with this email already exists." });

        if (!string.IsNullOrWhiteSpace(body.Role) && !Roles.All.Contains(body.Role))
            return BadRequest(new { message = $"Unknown role '{body.Role}'." });

        var user = new ApplicationUser
        {
            UserName = body.Email.Trim(),
            Email = body.Email.Trim(),
            FirstName = body.FirstName.Trim(),
            LastName = body.LastName.Trim(),
            EmailConfirmed = true
        };
        user.AssignManager(body.ManagerId);

        var password = string.IsNullOrWhiteSpace(body.InitialPassword) ? "Welcome@123!" : body.InitialPassword;
        var result = await _userManager.CreateAsync(user, password);
        if (!result.Succeeded)
            return BadRequest(new { message = string.Join(", ", result.Errors.Select(e => e.Description)) });

        await _userManager.AddToRoleAsync(user, Roles.Employee);
        if (!string.IsNullOrWhiteSpace(body.Role) && body.Role != Roles.Employee)
            await _userManager.AddToRoleAsync(user, body.Role);

        await _auditLogs.AddAsync(AuditLog.Create(
            AuditActions.JmlJoiner,
            EntityTypes.ApplicationUser,
            user.Id,
            CurrentUserId,
            correlationId: _correlation.CorrelationId,
            details: $"Onboarded {user.FullName} ({user.Email}) with ManagerId={body.ManagerId}"), ct);
        await _unitOfWork.SaveChangesAsync(ct);

        return Ok(new { userId = user.Id, user.Email, user.FullName, message = "Joiner onboarded." });
    }

    [HttpPost("mover")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Mover([FromBody] MoverBody body, CancellationToken ct)
    {
        var user = await _userManager.FindByIdAsync(body.UserId.ToString());
        if (user is null || !user.IsActive)
            return NotFound(new { message = "Active user not found." });

        var newManager = await _userManager.FindByIdAsync(body.NewManagerId.ToString());
        if (newManager is null || !newManager.IsActive)
            return BadRequest(new { message = "New manager not found or inactive." });

        var oldManagerId = user.ManagerId;
        user.AssignManager(body.NewManagerId);

        int reviewId = 0;
        int itemsFlagged = 0;

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            var updateResult = await _userManager.UpdateAsync(user);
            if (!updateResult.Succeeded)
                throw new InvalidOperationException("Failed to update user manager.");

            var activeRequests = await _db.AccessRequests
                .Where(r => r.RequesterId == user.Id && r.Status == RequestStatus.Approved)
                .ToListAsync(token);

            itemsFlagged = activeRequests.Count;
            if (activeRequests.Count > 0)
            {
                var review = new AccessReview
                {
                    Name = $"Mover Review: {user.FullName} ({DateTime.UtcNow:yyyy-MM-dd})",
                    InitiatedById = CurrentUserId,
                    StartDate = DateTime.UtcNow,
                    DueDate = DateTime.UtcNow.AddDays(7)
                };

                foreach (var req in activeRequests)
                {
                    review.Items.Add(new AccessReviewItem
                    {
                        AccessRequestId = req.Id,
                        ReviewerId = newManager.Id
                    });
                }

                _db.AccessReviews.Add(review);
                await _unitOfWork.SaveChangesAsync(token);
                reviewId = review.Id;

                await _notifications.AddAsync(new Notification
                {
                    RecipientId = newManager.Id,
                    Type = NotificationType.ReviewRequired,
                    Message = $"{user.FullName} transferred to your team. Please review their {activeRequests.Count} existing access grant(s).",
                    Link = "/reviews"
                }, token);
            }

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.JmlMover,
                EntityTypes.ApplicationUser,
                user.Id,
                CurrentUserId,
                oldValues: $"ManagerId={oldManagerId}",
                newValues: $"ManagerId={body.NewManagerId}",
                correlationId: _correlation.CorrelationId,
                details: $"Triggered mover review (ReviewId={reviewId}, Items={itemsFlagged})."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new
        {
            userId = user.Id,
            newManagerId = body.NewManagerId,
            reviewId,
            itemsFlagged,
            message = "Mover processed and access review triggered."
        });
    }

    [HttpPost("leaver")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Leaver([FromBody] LeaverBody body, CancellationToken ct)
    {
        if (body.UserId == CurrentUserId)
            return BadRequest(new { message = "Administrators cannot offboard their own active account." });

        var user = await _userManager.FindByIdAsync(body.UserId.ToString());
        if (user is null)
            return NotFound(new { message = "User not found." });

        if (!user.IsActive)
            return BadRequest(new { message = "User is already deactivated." });

        int revokedCount = 0;
        int revokedTokenCount = 0;

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            var requests = await _db.AccessRequests
                .Where(r => r.RequesterId == user.Id &&
                            (r.Status == RequestStatus.Approved ||
                             r.Status == RequestStatus.PendingManager ||
                             r.Status == RequestStatus.PendingOwner ||
                             r.Status == RequestStatus.FlaggedForReview))
                .ToListAsync(token);

            foreach (var req in requests)
            {
                if (req.Status == RequestStatus.Approved)
                {
                    req.Expire();
                    revokedCount++;
                }
                else
                {
                    req.Cancel();
                }
            }

            var tokens = await _db.RefreshTokens
                .Where(t => t.UserId == user.Id && t.RevokedAt == null)
                .ToListAsync(token);

            foreach (var refreshToken in tokens)
                refreshToken.Revoke(DateTime.UtcNow, RefreshTokenRevocationReasons.UserDeactivated);

            // The session rows are what the session list shows and what the access-token
            // validator consults, so a leaver must not leave live-looking sessions behind.
            var sessions = await _db.UserSessions
                .Where(s => s.UserId == user.Id && s.RevokedAt == null)
                .ToListAsync(token);

            foreach (var session in sessions)
                session.Revoke(DateTime.UtcNow, SessionRevocationReasons.UserDeactivated, CurrentUserId);

            revokedTokenCount = tokens.Count;
            user.Deactivate(CurrentUserId, revokedCount, revokedTokenCount);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.JmlLeaver,
                EntityTypes.ApplicationUser,
                user.Id,
                CurrentUserId,
                oldValues: "IsActive=true",
                newValues: $"IsActive=false,TokenVersion={user.TokenVersion}",
                correlationId: _correlation.CorrelationId,
                details: $"Offboarded {user.FullName}. Revoked {revokedCount} active access grant(s) and {revokedTokenCount} refresh token(s)."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        // Immediately invalidate active stateless JWTs in the revocation cache
        await _revocationStore.SetMinimumValidTokenVersionAsync(user.Id, int.MaxValue, ct);

        return Ok(new
        {
            userId = user.Id,
            revokedAccessCount = revokedCount,
            revokedTokensCount = revokedTokenCount,
            message = "Leaver processed; all access, refresh tokens, and active JWTs revoked immediately."
        });
    }

    [HttpGet("users")]
    public async Task<IActionResult> ListUsers(CancellationToken ct)
    {
        var users = await _db.Users
            .Include(u => u.Manager)
            .OrderBy(u => u.FirstName)
            .ToListAsync(ct);

        var result = new List<object>();
        foreach (var u in users)
        {
            var roles = await _userManager.GetRolesAsync(u);
            result.Add(new
            {
                u.Id,
                u.FullName,
                u.Email,
                u.ManagerId,
                ManagerName = u.Manager?.FullName,
                u.IsActive,
                u.DeactivatedAt,
                Roles = roles
            });
        }

        return Ok(result);
    }
}

public record JoinerBody(string FirstName, string LastName, string Email, int? ManagerId, string? Role, string? InitialPassword);
public record MoverBody(int UserId, int NewManagerId);
public record LeaverBody(int UserId);
