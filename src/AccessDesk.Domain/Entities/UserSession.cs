namespace AccessDesk.Domain.Entities;

/// <summary>
/// One authenticated session: a sign-in from one client, with the refresh-token family it
/// issued and the access tokens that carry its id.
/// <para>
/// The session is the unit a user sees in their session list and the unit they end. Ending one
/// revokes its refresh-token family and every access token that carries its id, on every
/// instance, without touching the user's other devices.
/// </para>
/// </summary>
public class UserSession
{
    /// <summary>
    /// Session identifier. It is embedded in the access token as the <c>sid</c> claim, so the
    /// token can be tied to this row and revoked individually.
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    public int UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;

    /// <summary>Short human-readable device description derived from the user agent.</summary>
    public string? DeviceLabel { get; set; }

    /// <summary>Raw user agent recorded at sign-in, kept so the label can be re-derived.</summary>
    public string? UserAgent { get; set; }

    /// <summary>Client address at sign-in.</summary>
    public string? IpAddress { get; set; }

    /// <summary>Client address seen on the most recent refresh.</summary>
    public string? LastIpAddress { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Last time the session was exercised (sign-in or refresh).</summary>
    public DateTime LastUsedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Absolute expiry. The session does not slide: refreshing a token does not extend it, so a
    /// stolen refresh token cannot keep a session alive indefinitely.
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    /// <summary>Why the session ended, e.g. <see cref="Constants.SessionRevocationReasons"/>.</summary>
    public string? RevokedReason { get; set; }

    /// <summary>The administrator who ended the session, or null when the user or the system did.</summary>
    public int? RevokedByUserId { get; set; }

    public bool IsActive => RevokedAt is null && DateTime.UtcNow < ExpiresAt;

    public void Touch(DateTime now, string? ipAddress)
    {
        LastUsedAt = now;
        if (!string.IsNullOrWhiteSpace(ipAddress))
            LastIpAddress = ipAddress;
    }

    public void Revoke(DateTime now, string reason, int? revokedByUserId = null)
    {
        if (RevokedAt is not null)
            return;

        RevokedAt = now;
        RevokedReason = reason;
        RevokedByUserId = revokedByUserId;
    }
}

/// <summary>
/// The reasons a session can end. They are written to the row and to the audit trail, so they
/// are constants rather than free text at the call site.
/// </summary>
public static class SessionRevocationReasons
{
    /// <summary>The user signed out of this device.</summary>
    public const string SignedOut = "SignedOut";

    /// <summary>The user ended this session from their session list.</summary>
    public const string EndedByUser = "EndedByUser";

    /// <summary>An administrator ended the session.</summary>
    public const string EndedByAdministrator = "EndedByAdministrator";

    /// <summary>The user ended every session.</summary>
    public const string RevokedAllSessions = "RevokedAllSessions";

    /// <summary>A replayed refresh token was presented, so the family was revoked.</summary>
    public const string RefreshTokenReuse = "RefreshTokenReuse";

    /// <summary>The user was deactivated by the joiner/mover/leaver process.</summary>
    public const string UserDeactivated = "UserDeactivated";
}
