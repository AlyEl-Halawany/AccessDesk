using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Services;

namespace AccessDesk.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly TokenService _tokenService;
    private readonly ITokenRevocationStore _revocationStore;
    private readonly IExternalIdentityProvider _externalIdp;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        TokenService tokenService,
        ITokenRevocationStore revocationStore,
        IExternalIdentityProvider externalIdp,
        ILogger<AuthController> logger)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _tokenService = tokenService;
        _revocationStore = revocationStore;
        _externalIdp = externalIdp;
        _logger = logger;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    [ProducesResponseType(typeof(LoginResponse), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user is null || !user.IsActive)
            return Unauthorized(new { message = "Invalid credentials." });

        var result = await _signInManager.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            if (result.IsLockedOut)
                return Unauthorized(new { message = "Account locked. Try again later." });

            return Unauthorized(new { message = "Invalid credentials." });
        }

        await _revocationStore.SetMinimumValidTokenVersionAsync(user.Id, user.TokenVersion, ct);

        var tokens = await _tokenService.StartSessionAsync(user, SessionContextFromRequest(), ct);
        var roles = await _userManager.GetRolesAsync(user);

        _logger.LogInformation("User {UserId} authenticated successfully in session {SessionId}",
            user.Id, tokens.SessionId);

        return Ok(new LoginResponse(
            AccessToken: tokens.AccessToken,
            RefreshToken: tokens.RefreshToken,
            ExpiresAt: tokens.AccessTokenExpiresAt,
            SessionId: tokens.SessionId,
            User: new UserInfo(user.Id, user.FullName, user.Email!, roles.ToArray())
        ));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request, CancellationToken ct)
    {
        var result = await _tokenService.RefreshAsync(
            request.RefreshToken, SessionContextFromRequest(), ct);

        switch (result.Status)
        {
            case RefreshStatus.Rotated:
                var tokens = result.Tokens!;
                return Ok(new
                {
                    accessToken = tokens.AccessToken,
                    refreshToken = tokens.RefreshToken,
                    sessionId = tokens.SessionId,
                    expiresAt = tokens.AccessTokenExpiresAt
                });

            case RefreshStatus.ReuseDetected:
                // The presented token had already been rotated, so two parties held it. Every
                // session of the account was ended by the time this is returned.
                return Unauthorized(new
                {
                    message = "This refresh token was already used. For safety, all sessions for this account have been revoked."
                });

            case RefreshStatus.SessionEnded:
                return Unauthorized(new { message = "This session has ended. Sign in again." });

            default:
                return Unauthorized(new { message = "Invalid or expired refresh token." });
        }
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout([FromBody] RefreshRequest request, CancellationToken ct)
    {
        var ended = await _tokenService.EndSessionForRefreshTokenAsync(
            request.RefreshToken, SessionRevocationReasons.SignedOut, ct);

        _logger.LogInformation("User {UserId} logged out (session ended: {Ended})",
            User.FindFirstValue(ClaimTypes.NameIdentifier), ended);

        return Ok(new { message = "Logged out successfully." });
    }

    /// <summary>Immediately invalidates all active access JWTs for the current user.</summary>
    [HttpPost("revoke-sessions")]
    [Authorize]
    public async Task<IActionResult> RevokeSessions(CancellationToken ct)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null) return NotFound();

        var ended = await _tokenService.EndAllSessionsAsync(
            user.Id,
            SessionRevocationReasons.RevokedAllSessions,
            revokedByUserId: userId,
            AuditActions.AllSessionsRevoked,
            ct);

        return Ok(new { message = "All active sessions invalidated.", sessionsEnded = ended });
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null) return NotFound();

        var roles = await _userManager.GetRolesAsync(user);
        return Ok(new UserInfo(user.Id, user.FullName, user.Email!, roles.ToArray()));
    }

    private SessionContext SessionContextFromRequest()
    {
        var userAgent = Request.Headers.UserAgent.ToString();
        return new SessionContext(
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            string.IsNullOrWhiteSpace(userAgent) ? null : userAgent);
    }

    [HttpGet("providers")]
    [AllowAnonymous]
    public IActionResult Providers()
    {
        return Ok(new
        {
            localEnabled = true,
            externalProvider = _externalIdp.IsEnabled ? _externalIdp.ProviderName : null
        });
    }
}

public record LoginRequest(string Email, string Password);
public record RefreshRequest(string RefreshToken);
public record LoginResponse(
    string AccessToken,
    string RefreshToken,
    DateTime ExpiresAt,
    Guid SessionId,
    UserInfo User);
public record UserInfo(int Id, string FullName, string Email, string[] Roles);
