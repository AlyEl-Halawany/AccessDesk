using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Challenges kept in shared state, so a password accepted on one instance can be completed on
/// another and a redeemed challenge cannot be redeemed twice anywhere.
/// </summary>
public sealed class MfaChallengeStore : IMfaChallengeStore
{
    private const string KeyPrefix = "mfa:challenge:";

    private readonly IDistributedStateStore _store;

    public MfaChallengeStore(IDistributedStateStore store) => _store = store;

    public async Task<string> IssueAsync(int userId, TimeSpan timeToLive, CancellationToken ct = default)
    {
        var challengeId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await _store.SetStringAsync(
            KeyPrefix + challengeId, userId.ToString(), timeToLive, ct);
        return challengeId;
    }

    public async Task<int?> RedeemAsync(string challengeId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(challengeId))
            return null;

        var key = KeyPrefix + challengeId;
        var value = await _store.GetStringAsync(key, ct);
        if (value is null || !int.TryParse(value, out var userId))
            return null;

        // Compare-and-delete: two instances redeeming the same challenge produce one winner.
        var redeemed = await _store.DeleteIfValueMatchesAsync(key, value, ct);
        return redeemed ? userId : null;
    }
}

/// <summary>
/// The second-factor flow: enrol a factor, challenge after a password, complete with a code.
/// <para>
/// This is the whole path a real factor would take. The factor itself is behind
/// <see cref="ISecondFactorVerifier"/>, so swapping TOTP for WebAuthn or a push approval changes
/// one registration, not the flow.
/// </para>
/// </summary>
public class MfaService
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ISecondFactorVerifier _verifier;
    private readonly IMfaChallengeStore _challenges;
    private readonly TokenService _tokens;
    private readonly DbContext _db;
    private readonly MfaOptions _options;
    private readonly ICorrelationContext _correlation;
    private readonly ILogger<MfaService> _logger;

    public MfaService(
        UserManager<ApplicationUser> userManager,
        ISecondFactorVerifier verifier,
        IMfaChallengeStore challenges,
        TokenService tokens,
        DbContext db,
        IOptions<MfaOptions> options,
        ICorrelationContext correlation,
        ILogger<MfaService> logger)
    {
        _userManager = userManager;
        _verifier = verifier;
        _challenges = challenges;
        _tokens = tokens;
        _db = db;
        _options = options.Value;
        _correlation = correlation;
        _logger = logger;
    }

    public string FactorName => _verifier.Name;

    /// <summary>Starts enrolment: returns the shared key and the otpauth URI an app scans.</summary>
    public async Task<MfaEnrollment> BeginEnrollmentAsync(ApplicationUser user)
    {
        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrWhiteSpace(key))
        {
            await _userManager.ResetAuthenticatorKeyAsync(user);
            key = await _userManager.GetAuthenticatorKeyAsync(user);
        }

        var label = Uri.EscapeDataString($"{_options.Issuer}:{user.Email}");
        var issuer = Uri.EscapeDataString(_options.Issuer);
        var uri =
            $"otpauth://totp/{label}?secret={key}&issuer={issuer}&algorithm=SHA1&digits={Totp.Digits}&period={Totp.StepSeconds}";

        return new MfaEnrollment(key!, uri);
    }

    /// <summary>Confirms enrolment with a code from the factor, then requires it at sign-in.</summary>
    public async Task<bool> ConfirmEnrollmentAsync(ApplicationUser user, string code, CancellationToken ct = default)
    {
        if (!await _verifier.VerifyAsync(user, code, ct))
            return false;

        user.TwoFactorEnabled = true;
        await _userManager.UpdateAsync(user);

        _logger.LogInformation("User {UserId} enabled the {Factor} second factor", user.Id, _verifier.Name);
        return true;
    }

    /// <summary>
    /// Issues the challenge a successful password earns when a second factor is required. The
    /// password has been verified at this point, so the challenge carries only the user id.
    /// </summary>
    public async Task<MfaChallenge> IssueChallengeAsync(ApplicationUser user, CancellationToken ct = default)
    {
        var ttl = TimeSpan.FromSeconds(Math.Max(_options.ChallengeTtlSeconds, 30));
        var challengeId = await _challenges.IssueAsync(user.Id, ttl, ct);

        _logger.LogInformation(
            "Issued a second-factor challenge for user {UserId} using {Factor}", user.Id, _verifier.Name);

        return new MfaChallenge(challengeId, DateTime.UtcNow.Add(ttl), _verifier.Name);
    }

    /// <summary>Redeems a challenge with a factor code and, if it holds, starts a session.</summary>
    public async Task<MfaSignInResult> CompleteAsync(
        string challengeId, string code, SessionContext context, CancellationToken ct = default)
    {
        var userId = await _challenges.RedeemAsync(challengeId, ct);
        if (userId is null)
            return MfaSignInResult.ChallengeInvalid;

        var user = await _userManager.FindByIdAsync(userId.Value.ToString());
        if (user is null || !user.IsActive)
            return MfaSignInResult.Rejected("This account cannot sign in.");

        if (!await _verifier.VerifyAsync(user, code, ct))
        {
            _db.Set<AuditLog>().Add(AuditLog.Create(
                AuditActions.MfaFailed,
                EntityTypes.ApplicationUser,
                user.Id,
                actorId: user.Id,
                outcome: AuditOutcomes.Failure,
                correlationId: _correlation.CorrelationId,
                details: $"Second-factor verification failed ({_verifier.Name})."));
            await _db.SaveChangesAsync(ct);

            return MfaSignInResult.Rejected("The verification code is not valid.");
        }

        // The audit row commits with the session it describes. It used to be written in a second
        // transaction after the session was already visible, so a failure there left a working
        // session with no record that a second factor was ever verified - the one record an
        // investigation would start from. Handing the row to the session's own save removes the
        // window instead of narrowing it.
        var tokens = await _tokens.StartSessionAsync(
            user,
            context,
            sessionId => AuditLog.Create(
                AuditActions.MfaSucceeded,
                EntityTypes.ApplicationUser,
                user.Id,
                actorId: user.Id,
                outcome: AuditOutcomes.Success,
                correlationId: _correlation.CorrelationId,
                details: $"Second factor verified ({_verifier.Name}); session {sessionId} started."),
            ct);

        var roles = await _userManager.GetRolesAsync(user);

        return MfaSignInResult.Success(tokens, user, roles.ToArray());
    }
}

public sealed record MfaEnrollment(string SharedKey, string OtpAuthUri);

public sealed record MfaChallenge(string ChallengeId, DateTime ExpiresAt, string Factor);

public enum MfaSignInStatus
{
    Succeeded,
    ChallengeInvalid,
    Rejected
}

public sealed record MfaSignInResult(
    MfaSignInStatus Status,
    IssuedTokens? Tokens,
    ApplicationUser? User,
    string[] Roles,
    string? Reason)
{
    public static MfaSignInResult ChallengeInvalid { get; } =
        new(MfaSignInStatus.ChallengeInvalid, null, null, [], "This challenge has expired or was already used.");

    public static MfaSignInResult Rejected(string reason) =>
        new(MfaSignInStatus.Rejected, null, null, [], reason);

    public static MfaSignInResult Success(IssuedTokens tokens, ApplicationUser user, string[] roles) =>
        new(MfaSignInStatus.Succeeded, tokens, user, roles, null);
}
