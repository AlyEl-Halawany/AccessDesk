using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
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
    private readonly ExternalIdentityService _externalIdentity;
    private readonly MfaService _mfa;
    private readonly OidcSettings _oidcSettings;
    private readonly IAccessDeskMetrics _metrics;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        TokenService tokenService,
        ITokenRevocationStore revocationStore,
        IExternalIdentityProvider externalIdp,
        ExternalIdentityService externalIdentity,
        MfaService mfa,
        IOptions<OidcSettings> oidcSettings,
        IAccessDeskMetrics metrics,
        ILogger<AuthController> logger)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _tokenService = tokenService;
        _revocationStore = revocationStore;
        _externalIdp = externalIdp;
        _externalIdentity = externalIdentity;
        _mfa = mfa;
        _oidcSettings = oidcSettings.Value;
        _metrics = metrics;
        _logger = logger;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    [ProducesResponseType(typeof(LoginResponse), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        // A deployment that has moved to the external provider can turn the password endpoint
        // off; development and any deployment that has not migrated keeps it on.
        if (!_oidcSettings.AllowLocalLogin)
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "Local sign-in is disabled. Use the configured identity provider." });

        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user is null || !user.IsActive)
        {
            _metrics.RecordAuthFailure("invalid_credentials");
            return Unauthorized(new { message = "Invalid credentials." });
        }

        var result = await _signInManager.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        if (!result.Succeeded)
        {
            if (result.IsLockedOut)
            {
                _metrics.RecordAuthFailure("locked_out");
                return Unauthorized(new { message = "Account locked. Try again later." });
            }

            _metrics.RecordAuthFailure("invalid_credentials");
            return Unauthorized(new { message = "Invalid credentials." });
        }

        // The password is correct, but this account owes a second factor before it gets a
        // session. The challenge carries only the user id and is redeemed once, in shared state.
        if (user.TwoFactorEnabled)
        {
            var challenge = await _mfa.IssueChallengeAsync(user, ct);
            _logger.LogInformation("User {UserId} must complete a second factor to finish signing in", user.Id);

            return Ok(new
            {
                mfaRequired = true,
                challengeId = challenge.ChallengeId,
                expiresAt = challenge.ExpiresAt,
                factor = challenge.Factor
            });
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
                _metrics.RecordAuthFailure("refresh_token_reuse");
                // The presented token had already been rotated, so two parties held it. Every
                // session of the account was ended by the time this is returned.
                return Unauthorized(new
                {
                    message = "This refresh token was already used. For safety, all sessions for this account have been revoked."
                });

            case RefreshStatus.SessionEnded:
                _metrics.RecordAuthFailure("refresh_session_ended");
                return Unauthorized(new { message = "This session has ended. Sign in again." });

            default:
                _metrics.RecordAuthFailure("refresh_token_rejected");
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

    /// <summary>Starts second-factor enrolment and returns the key an authenticator app scans.</summary>
    [HttpPost("mfa/enroll")]
    [Authorize]
    public async Task<IActionResult> EnrollSecondFactor(CancellationToken ct)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null) return NotFound();

        var enrollment = await _mfa.BeginEnrollmentAsync(user);
        return Ok(new
        {
            sharedKey = enrollment.SharedKey,
            otpAuthUri = enrollment.OtpAuthUri,
            factor = _mfa.FactorName
        });
    }

    /// <summary>Confirms enrolment with a code, after which every sign-in requires the factor.</summary>
    [HttpPost("mfa/confirm")]
    [Authorize]
    public async Task<IActionResult> ConfirmSecondFactor([FromBody] MfaCodeRequest request, CancellationToken ct)
    {
        var userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null) return NotFound();

        if (!await _mfa.ConfirmEnrollmentAsync(user, request.Code, ct))
            return BadRequest(new { message = "The verification code is not valid." });

        return Ok(new { message = "Two-factor authentication is enabled.", factor = _mfa.FactorName });
    }

    /// <summary>Completes a sign-in that was challenged for a second factor.</summary>
    [HttpPost("mfa/verify")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> VerifySecondFactor([FromBody] MfaVerifyRequest request, CancellationToken ct)
    {
        var result = await _mfa.CompleteAsync(
            request.ChallengeId, request.Code, SessionContextFromRequest(), ct);

        if (result.Status != MfaSignInStatus.Succeeded)
        {
            _metrics.RecordAuthFailure("second_factor_failed");
            return Unauthorized(new { message = result.Reason });
        }

        var tokens = result.Tokens!;
        return Ok(new LoginResponse(
            AccessToken: tokens.AccessToken,
            RefreshToken: tokens.RefreshToken,
            ExpiresAt: tokens.AccessTokenExpiresAt,
            SessionId: tokens.SessionId,
            User: new UserInfo(
                result.User!.Id,
                result.User.FullName,
                result.User.Email ?? string.Empty,
                result.Roles)));
    }

    /// <summary>
    /// Exchanges an id token from the configured OpenID Connect provider for an AccessDesk
    /// session. The token is validated against the provider's published metadata and signing
    /// keys; the local account it maps to is what holds the roles.
    /// </summary>
    [HttpPost("external")]
    [AllowAnonymous]
    [EnableRateLimiting("login")]
    [ProducesResponseType(typeof(LoginResponse), 200)]
    [ProducesResponseType(401)]
    public async Task<IActionResult> ExternalLogin([FromBody] ExternalLoginRequest request, CancellationToken ct)
    {
        var result = await _externalIdentity.SignInAsync(
            request.IdToken, SessionContextFromRequest(), ct);

        switch (result.Status)
        {
            case ExternalSignInStatus.Succeeded:
                var tokens = result.Tokens!;
                return Ok(new LoginResponse(
                    AccessToken: tokens.AccessToken,
                    RefreshToken: tokens.RefreshToken,
                    ExpiresAt: tokens.AccessTokenExpiresAt,
                    SessionId: tokens.SessionId,
                    User: new UserInfo(
                        result.UserId!.Value,
                        result.DisplayName ?? result.Email ?? string.Empty,
                        result.Email ?? string.Empty,
                        result.Roles)));

            case ExternalSignInStatus.NotEnabled:
                return BadRequest(new { message = result.Reason });

            default:
                return Unauthorized(new { message = result.Reason });
        }
    }

    [HttpGet("providers")]
    [AllowAnonymous]
    public IActionResult Providers()
    {
        return Ok(new
        {
            localEnabled = _oidcSettings.AllowLocalLogin,
            externalProvider = _externalIdp.IsEnabled ? _externalIdp.ProviderName : null,
            authority = _externalIdp.IsEnabled ? _oidcSettings.Authority : null,
            clientId = _externalIdp.IsEnabled ? _oidcSettings.ClientId : null,
            scopes = _externalIdp.IsEnabled ? new[] { "openid", "profile", "email" } : Array.Empty<string>()
        });
    }
}

public record LoginRequest(string Email, string Password);
public record RefreshRequest(string RefreshToken);
public record ExternalLoginRequest(string IdToken);
public record MfaCodeRequest(string Code);
public record MfaVerifyRequest(string ChallengeId, string Code);
public record LoginResponse(
    string AccessToken,
    string RefreshToken,
    DateTime ExpiresAt,
    Guid SessionId,
    UserInfo User);
public record UserInfo(int Id, string FullName, string Email, string[] Roles);
