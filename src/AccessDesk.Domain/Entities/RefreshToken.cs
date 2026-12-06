using AccessDesk.Domain.Common;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// Stores a refresh token issued to a user. Refresh tokens are long-lived,
/// stored in the database (so we can revoke them), and each one maps to exactly one user.
/// When a refresh token is used, it is replaced by a new one (rotation).
/// <para>
/// Every token issued by one sign-in belongs to one family, identified by
/// <see cref="SessionId"/>, and each rotation increments <see cref="Generation"/>. Presenting a
/// token that has already been rotated means the token leaked, so the whole family is revoked.
/// </para>
/// </summary>
public class RefreshToken : BaseEntity
{
    public int UserId { get; set; }
    public ApplicationUser User { get; set; } = null!;

    /// <summary>SHA-256 hash of the opaque token sent to the client.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? ReplacedByTokenHash { get; set; }

    /// <summary>
    /// The session (and therefore the token family) this token belongs to. Null only for rows
    /// issued before sessions existed; the next rotation adopts them into a new session.
    /// </summary>
    public Guid? SessionId { get; set; }

    /// <summary>Position in the rotation chain. The token issued at sign-in is generation 0.</summary>
    public int Generation { get; set; }

    /// <summary>Why the token was revoked, e.g. <see cref="SessionRevocationReasons"/>.</summary>
    public string? RevokedReason { get; set; }

    /// <summary>
    /// Optimistic concurrency token. Rotation is a conditional update on this value, so two
    /// instances cannot both rotate the same token: the loser's update matches no row and EF
    /// raises <c>DbUpdateConcurrencyException</c>, which is how reuse is detected across
    /// processes rather than only inside one.
    /// </summary>
    public int Version { get; set; }

    public bool IsExpired => DateTime.UtcNow >= ExpiresAt;
    public bool IsRevoked => RevokedAt is not null;
    public bool IsActive => !IsRevoked && !IsExpired;

    /// <summary>True when this token was rotated, which is what makes a later presentation reuse.</summary>
    public bool WasRotated => RevokedAt is not null && ReplacedByTokenHash is not null;

    public void Revoke(DateTime now, string reason)
    {
        if (RevokedAt is not null)
            return;

        RevokedAt = now;
        RevokedReason = reason;
        Version++;
    }
}

/// <summary>
/// Why a refresh token was revoked. Recorded on the row so a presented token can be classified
/// as a stale client (revoked by sign-out) or as a replay (revoked by rotation).
/// </summary>
public static class RefreshTokenRevocationReasons
{
    /// <summary>Rotated: replaced by the next token in its family.</summary>
    public const string Rotated = "Rotated";

    /// <summary>Revoked because its session ended.</summary>
    public const string SessionEnded = "SessionEnded";

    /// <summary>Revoked because a replay of an earlier token in the family was detected.</summary>
    public const string ReuseDetected = "ReuseDetected";

    /// <summary>Revoked because the user was deactivated.</summary>
    public const string UserDeactivated = "UserDeactivated";
}
