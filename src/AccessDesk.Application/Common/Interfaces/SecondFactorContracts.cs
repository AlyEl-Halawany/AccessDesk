using AccessDesk.Domain.Entities;

namespace AccessDesk.Application.Common.Interfaces;

/// <summary>
/// A second factor that can be required after a password (or an external identity) has been
/// accepted. The interface exists so the code path is exercised without a real factor: the
/// production implementation is RFC 6238 TOTP over the key ASP.NET Core Identity already stores,
/// and a mock implementation stands in for it when a deployment or a test needs one.
/// </summary>
public interface ISecondFactorVerifier
{
    /// <summary>"Totp" or "Mock"; surfaced in logs and status payloads.</summary>
    string Name { get; }

    /// <summary>Checks a code for this user. Never throws for a wrong code.</summary>
    Task<bool> VerifyAsync(ApplicationUser user, string code, CancellationToken ct = default);
}

/// <summary>
/// A short-lived, single-use handle that says "this password was correct, the second factor is
/// still owed". It is kept in shared state so the challenge can be redeemed on any instance.
/// </summary>
public interface IMfaChallengeStore
{
    Task<string> IssueAsync(int userId, TimeSpan timeToLive, CancellationToken ct = default);

    /// <summary>Redeems the challenge exactly once. Returns the user id, or null.</summary>
    Task<int?> RedeemAsync(string challengeId, CancellationToken ct = default);
}

public sealed class MfaOptions
{
    public const string SectionName = "Authentication:Mfa";

    /// <summary>"Totp" (default) or "Mock". Mock is refused in Production.</summary>
    public string Provider { get; set; } = "Totp";

    /// <summary>The code the mock factor accepts.</summary>
    public string MockCode { get; set; } = "000000";

    /// <summary>How long a challenge stays redeemable.</summary>
    public int ChallengeTtlSeconds { get; set; } = 300;

    /// <summary>Label shown by authenticator apps.</summary>
    public string Issuer { get; set; } = "AccessDesk";
}
