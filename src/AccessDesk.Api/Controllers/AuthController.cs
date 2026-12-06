using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AccessDesk.Application.Common.Interfaces;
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

        var accessToken = await _tokenService.CreateAccessTokenAsync(user);
        var refreshToken = await _tokenService.CreateRefreshTokenAsync(user);
        var roles = await _userManager.GetRolesAsync(user);

        _logger.LogInformation("User {UserId} authenticated successfully", user.Id);

        return Ok(new LoginResponse(
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            ExpiresAt: DateTime.UtcNow.AddMinutes(15),
            User: new UserInfo(user.Id, user.FullName, user.Email!, roles.ToArray())
        ));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting("auth-refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request, CancellationToken ct)
    {
        var result = await _tokenService.RefreshAsync(request.RefreshToken, ct);
        if (result is null)
            return Unauthorized(new { message = "Invalid or expired refresh token." });

        return Ok(new { accessToken = result.Value.AccessToken, refreshToken = result.Value.NewRefreshToken });
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout([FromBody] RefreshRequest request, CancellationToken ct)
    {
        await _tokenService.RevokeRefreshTokenAsync(request.RefreshToken, ct);
        _logger.LogInformation("User {UserId} logged out", User.FindFirstValue(ClaimTypes.NameIdentifier));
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

        user.IncrementTokenVersion();
        await _userManager.UpdateAsync(user);
        await _revocationStore.SetMinimumValidTokenVersionAsync(user.Id, user.TokenVersion, ct);

        return Ok(new { message = "All active sessions invalidated." });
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
public record LoginResponse(string AccessToken, string RefreshToken, DateTime ExpiresAt, UserInfo User);
public record UserInfo(int Id, string FullName, string Email, string[] Roles);
