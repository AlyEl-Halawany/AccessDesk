using System.Net.Mail;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Provisioning;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.Persistence;
using AccessDesk.Infrastructure.Services;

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
    private readonly TokenService _tokens;
    private readonly ICorrelationContext _correlation;
    private readonly IOutbox _outbox;

    public JmlController(
        UserManager<ApplicationUser> userManager,
        AccessDeskDbContext db,
        IAuditLogRepository auditLogs,
        INotificationRepository notifications,
        IUnitOfWork unitOfWork,
        TokenService tokens,
        ICorrelationContext correlation,
        IOutbox outbox)
    {
        _userManager = userManager;
        _db = db;
        _auditLogs = auditLogs;
        _notifications = notifications;
        _unitOfWork = unitOfWork;
        _tokens = tokens;
        _correlation = correlation;
        _outbox = outbox;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpPost("joiner")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Joiner([FromBody] JoinerBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrWhiteSpace(body.FirstName) || string.IsNullOrWhiteSpace(body.LastName))
            return BadRequest(new { message = "Email, FirstName, and LastName are required." });

        // The address is the identity: it is the user name, the key SCIM matches on and the
        // address every notification goes to. A typo that parses as a user name but not as an
        // address creates an account nothing can reach, so it is refused here rather than
        // discovered when the welcome mail bounces.
        if (!MailAddress.TryCreate(body.Email.Trim(), out var parsed) || parsed.Address != body.Email.Trim())
            return BadRequest(new { message = "Email is not a valid address." });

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

        if (!string.IsNullOrWhiteSpace(body.TrustBoundary))
        {
            if (!Enum.TryParse<TrustBoundary>(body.TrustBoundary, ignoreCase: true, out var boundary))
                return BadRequest(new { message = $"Unknown trust boundary '{body.TrustBoundary}'." });

            user.TrustBoundary = boundary;
            await _userManager.UpdateAsync(user);
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.JmlJoiner,
                EntityTypes.ApplicationUser,
                user.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Onboarded {user.FullName} ({user.Email}) with ManagerId={body.ManagerId}"), token);

            // The identity has to exist in every connected target before anything can be granted
            // in it, so the joiner asks for it in the same transaction that creates the account.
            // The outbox carries it from here: a target that is down delays the provisioning, it
            // does not fail the onboarding.
            _outbox.Enqueue(ProvisioningPlanner.JoinerMessage(user.Id));

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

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
        SessionRevocation? staged = null;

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

            // One revocation path, shared with forced sign-out and reuse detection: the same
            // rows are revoked inside this transaction and the same markers are published once
            // it commits, so offboarding cannot drift away from the other two again.
            staged = await _tokens.StageRevokeAllSessionsAsync(
                user,
                SessionRevocationReasons.UserDeactivated,
                RefreshTokenRevocationReasons.UserDeactivated,
                CurrentUserId,
                raiseTokenVersion: false, // Deactivate raises it as part of this same change
                ct: token);

            user.Deactivate(CurrentUserId, revokedCount, staged.RefreshTokenCount);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.JmlLeaver,
                EntityTypes.ApplicationUser,
                user.Id,
                CurrentUserId,
                oldValues: "IsActive=true",
                newValues: $"IsActive=false,TokenVersion={user.TokenVersion}",
                correlationId: _correlation.CorrelationId,
                details: $"Offboarded {user.FullName}. Revoked {revokedCount} active access grant(s) and {staged.RefreshTokenCount} refresh token(s)."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        // Published after the commit: the rows above are what make the revocation true, and a
        // store outage must not turn a completed offboarding into an error the admin retries.
        var revocation = staged!;
        await _tokens.PublishRevocationAsync(user, revocation, ct);

        return Ok(new
        {
            userId = user.Id,
            revokedAccessCount = revokedCount,
            revokedTokensCount = revocation.RefreshTokenCount,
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

public record JoinerBody(string FirstName, string LastName, string Email, int? ManagerId, string? Role, string? InitialPassword, string? TrustBoundary = null);
public record MoverBody(int UserId, int NewManagerId);
public record LeaverBody(int UserId);
