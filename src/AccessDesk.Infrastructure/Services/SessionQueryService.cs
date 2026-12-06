using Microsoft.EntityFrameworkCore;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Reads the sessions a person can see: their own, or any user's when an administrator asks.
/// <para>
/// The list is the readable half of the session model. It answers "where am I signed in" with
/// the facts that identify a device (label, address, when it started, when it was last used,
/// when it expires), and it marks which entry is the caller's own session so ending it is a
/// deliberate act rather than an accident.
/// </para>
/// </summary>
public class SessionQueryService
{
    private readonly AccessDeskDbContext _db;

    public SessionQueryService(AccessDeskDbContext db) => _db = db;

    public async Task<IReadOnlyList<SessionSummary>> ListForUserAsync(
        int userId, Guid? currentSessionId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        var rows = await _db.UserSessions
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.RevokedAt == null)
            .ThenByDescending(s => s.LastUsedAt)
            .Select(s => new
            {
                s.Id,
                s.UserId,
                s.DeviceLabel,
                s.UserAgent,
                s.IpAddress,
                s.LastIpAddress,
                s.CreatedAt,
                s.LastUsedAt,
                s.ExpiresAt,
                s.RevokedAt,
                s.RevokedReason,
                UserEmail = s.User.Email
            })
            .ToListAsync(ct);

        return rows.Select(row => new SessionSummary(
            row.Id,
            row.UserId,
            row.UserEmail,
            row.DeviceLabel,
            row.UserAgent,
            row.IpAddress,
            row.LastIpAddress,
            row.CreatedAt,
            row.LastUsedAt,
            row.ExpiresAt,
            row.Id == currentSessionId,
            Describe(row.RevokedAt, row.ExpiresAt, now),
            row.RevokedAt,
            row.RevokedReason)).ToList();
    }

    public async Task<bool> SessionBelongsToUserAsync(Guid sessionId, int userId, CancellationToken ct = default)
        => await _db.UserSessions
            .AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.UserId == userId, ct);

    private static string Describe(DateTime? revokedAt, DateTime expiresAt, DateTime now)
    {
        if (revokedAt is not null)
            return SessionStatus.Ended;

        return expiresAt <= now ? SessionStatus.Expired : SessionStatus.Active;
    }
}

public static class SessionStatus
{
    public const string Active = "Active";
    public const string Ended = "Ended";
    public const string Expired = "Expired";
}

/// <summary>One row of a session list.</summary>
public sealed record SessionSummary(
    Guid Id,
    int UserId,
    string? UserEmail,
    string? Device,
    string? UserAgent,
    string? IpAddress,
    string? LastIpAddress,
    DateTime CreatedAt,
    DateTime LastUsedAt,
    DateTime ExpiresAt,
    bool IsCurrent,
    string Status,
    DateTime? RevokedAt,
    string? RevokedReason);
