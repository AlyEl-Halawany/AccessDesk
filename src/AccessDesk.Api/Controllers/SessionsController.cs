using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AccessDesk.Api.Authorization;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// Session management: what a person is signed in on, and the ability to end any of it.
/// <para>
/// A user sees and ends their own sessions. A security administrator can do the same for another
/// user, and that action is written to the audit chain in the same transaction as the
/// revocation. Ending a session revokes its refresh-token family and the access tokens that
/// carry its id, on every instance, because the verdict is published to shared state before the
/// response is returned.
/// </para>
/// </summary>
[ApiController]
[Route("api/auth")]
[Authorize]
public class SessionsController : ControllerBase
{
    private readonly SessionQueryService _sessions;
    private readonly TokenService _tokens;
    private readonly ILogger<SessionsController> _logger;

    public SessionsController(
        SessionQueryService sessions,
        TokenService tokens,
        ILogger<SessionsController> logger)
    {
        _sessions = sessions;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>The caller's active and recent sessions, newest first.</summary>
    [HttpGet("sessions")]
    public async Task<IActionResult> GetMySessions(CancellationToken ct)
    {
        var (userId, sessionId) = Caller();
        var sessions = await _sessions.ListForUserAsync(userId, sessionId, ct);
        return Ok(sessions);
    }

    /// <summary>Ends one of the caller's own sessions.</summary>
    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> EndMySession(Guid sessionId, CancellationToken ct)
    {
        var (userId, currentSessionId) = Caller();

        if (!await _sessions.SessionBelongsToUserAsync(sessionId, userId, ct))
            return NotFound(new { message = "Session not found." });

        var ended = await _tokens.EndSessionAsync(
            sessionId,
            expectedUserId: userId,
            SessionRevocationReasons.EndedByUser,
            isAdministrator: false,
            ct: ct);

        if (!ended)
            return NotFound(new { message = "Session not found." });

        _logger.LogInformation("User {UserId} ended session {SessionId} (current: {IsCurrent})",
            userId, sessionId, sessionId == currentSessionId);

        return Ok(new { message = "Session ended.", sessionId, wasCurrentSession = sessionId == currentSessionId });
    }

    /// <summary>Another user's sessions. Security administrators only.</summary>
    [HttpGet("users/{userId:int}/sessions")]
    [Authorize(Policy = AccessRoutePolicies.AdministerSessions)]
    public async Task<IActionResult> GetUserSessions(int userId, CancellationToken ct)
    {
        var sessions = await _sessions.ListForUserAsync(userId, currentSessionId: null, ct);
        return Ok(sessions);
    }

    /// <summary>Ends one session belonging to another user, and audits it. Security administrators only.</summary>
    [HttpDelete("users/{userId:int}/sessions/{sessionId:guid}")]
    [Authorize(Policy = AccessRoutePolicies.AdministerSessions)]
    public async Task<IActionResult> EndUserSession(int userId, Guid sessionId, CancellationToken ct)
    {
        var (actorId, _) = Caller();

        if (!await _sessions.SessionBelongsToUserAsync(sessionId, userId, ct))
            return NotFound(new { message = "Session not found for that user." });

        var ended = await _tokens.EndSessionAsync(
            sessionId,
            expectedUserId: userId,
            SessionRevocationReasons.EndedByAdministrator,
            isAdministrator: true,
            auditActorId: actorId,
            auditAction: AuditActions.SessionRevokedByAdministrator,
            ct: ct);

        if (!ended)
            return NotFound(new { message = "Session not found for that user." });

        _logger.LogInformation(
            "Administrator {ActorId} ended session {SessionId} for user {UserId}", actorId, sessionId, userId);

        return Ok(new { message = "Session ended.", sessionId, userId });
    }

    private (int UserId, Guid? SessionId) Caller()
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var sid = User.FindFirstValue(TokenService.SessionIdClaim);
        return (userId, Guid.TryParse(sid, out var sessionId) ? sessionId : null);
    }
}
