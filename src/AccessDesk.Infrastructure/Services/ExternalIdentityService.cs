using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Turns a validated external identity into an AccessDesk session.
/// <para>
/// The external provider authenticates; AccessDesk still authorizes. A user is linked to the
/// provider's subject on first sign-in (or provisioned locally when JIT provisioning is on), and
/// from then on the local account is the one that holds roles, so an identity provider outage or
/// a change at the provider cannot silently grant access here.
/// </para>
/// </summary>
public class ExternalIdentityService
{
    private readonly IExternalIdentityProvider _provider;
    private readonly OidcSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly TokenService _tokens;
    private readonly ITokenRevocationStore _revocationStore;
    private readonly DbContext _db;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<ExternalIdentityService> _logger;

    public ExternalIdentityService(
        IExternalIdentityProvider provider,
        IOptions<OidcSettings> settings,
        UserManager<ApplicationUser> userManager,
        TokenService tokens,
        ITokenRevocationStore revocationStore,
        DbContext db,
        ICorrelationContext correlation,
        ILogger<ExternalIdentityService> logger)
    {
        _provider = provider;
        _settings = settings.Value;
        _userManager = userManager;
        _tokens = tokens;
        _revocationStore = revocationStore;
        _db = db;
        _correlation = correlation;
        _logger = logger;
    }

    public bool IsEnabled => _provider.IsEnabled;

    public async Task<ExternalSignInResult> SignInAsync(
        string idToken, SessionContext context, CancellationToken ct = default)
    {
        if (!_provider.IsEnabled)
            return ExternalSignInResult.NotEnabled;

        var identity = await _provider.ValidateExternalTokenAsync(idToken, ct);
        if (identity is null)
            return ExternalSignInResult.Rejected("The identity token could not be validated.");

        var user = await _userManager.Users
            .FirstOrDefaultAsync(u =>
                u.ExternalProvider == _provider.ProviderName &&
                u.ExternalSubject == identity.Subject, ct);

        if (user is null)
            user = await _userManager.FindByEmailAsync(identity.Email);

        if (user is null)
        {
            if (!_settings.JitProvisionUsers)
                return ExternalSignInResult.Rejected("No AccessDesk account is linked to this identity.");

            user = await ProvisionAsync(identity, ct);
            if (user is null)
                return ExternalSignInResult.Rejected("The account could not be provisioned.");
        }

        if (!user.IsActive)
            return ExternalSignInResult.Rejected("This account has been deactivated.");

        if (user.ExternalProvider is null)
        {
            user.ExternalProvider = _provider.ProviderName;
            user.ExternalSubject = identity.Subject;
            await _userManager.UpdateAsync(user);

            _db.Set<AuditLog>().Add(AuditLog.Create(
                AuditActions.ExternalIdentityLinked,
                EntityTypes.ApplicationUser,
                user.Id,
                actorId: user.Id,
                correlationId: _correlation.CorrelationId,
                details: $"Linked to {_provider.ProviderName} subject {identity.Subject}."));
            await _db.SaveChangesAsync(ct);
        }

        await _revocationStore.SetMinimumValidTokenVersionAsync(user.Id, user.TokenVersion, ct);

        var tokens = await _tokens.StartSessionAsync(user, context, ct);
        var roles = await _userManager.GetRolesAsync(user);

        _logger.LogInformation(
            "User {UserId} signed in through {Provider} (subject {Subject}) in session {SessionId}",
            user.Id, _provider.ProviderName, identity.Subject, tokens.SessionId);

        return ExternalSignInResult.Success(
            tokens, user.Id, user.FullName, user.Email ?? identity.Email, roles.ToArray());
    }

    private async Task<ApplicationUser?> ProvisionAsync(ExternalIdentityResult identity, CancellationToken ct)
    {
        var user = new ApplicationUser
        {
            UserName = identity.Email,
            Email = identity.Email,
            EmailConfirmed = true,
            FirstName = string.IsNullOrWhiteSpace(identity.FirstName) ? "External" : identity.FirstName,
            LastName = string.IsNullOrWhiteSpace(identity.LastName) ? "User" : identity.LastName,
            ExternalProvider = _provider.ProviderName,
            ExternalSubject = identity.Subject
        };

        // No password: this account signs in through the provider only.
        var created = await _userManager.CreateAsync(user);
        if (!created.Succeeded)
        {
            _logger.LogError(
                "Could not provision an account for external subject {Subject}: {Errors}",
                identity.Subject, string.Join("; ", created.Errors.Select(e => e.Description)));
            return null;
        }

        var role = await _userManager.AddToRoleAsync(user, _settings.DefaultRole);
        if (!role.Succeeded)
        {
            // The role table is seeded outside production migrations, so a missing role is a
            // configuration problem, not a reason to refuse the sign-in. The account exists and
            // holds no authorization until an administrator grants one.
            _logger.LogWarning(
                "Provisioned user {UserId} without role {Role}: {Errors}",
                user.Id, _settings.DefaultRole, string.Join("; ", role.Errors.Select(e => e.Description)));
        }

        _db.Set<AuditLog>().Add(AuditLog.Create(
            AuditActions.ExternalIdentityLinked,
            EntityTypes.ApplicationUser,
            user.Id,
            actorId: user.Id,
            correlationId: _correlation.CorrelationId,
            details: $"Provisioned from {_provider.ProviderName} subject {identity.Subject}."));
        await _db.SaveChangesAsync(ct);

        return user;
    }
}

public enum ExternalSignInStatus
{
    Succeeded,
    NotEnabled,
    Rejected
}

public sealed record ExternalSignInResult(
    ExternalSignInStatus Status,
    IssuedTokens? Tokens,
    int? UserId,
    string? DisplayName,
    string? Email,
    string[] Roles,
    string? Reason)
{
    public static ExternalSignInResult NotEnabled { get; } =
        new(ExternalSignInStatus.NotEnabled, null, null, null, null, [], "The external identity provider is not enabled.");

    public static ExternalSignInResult Rejected(string reason) =>
        new(ExternalSignInStatus.Rejected, null, null, null, null, [], reason);

    public static ExternalSignInResult Success(
        IssuedTokens tokens, int userId, string displayName, string email, string[] roles) =>
        new(ExternalSignInStatus.Succeeded, tokens, userId, displayName, email, roles, null);
}
