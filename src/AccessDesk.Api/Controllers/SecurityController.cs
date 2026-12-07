using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Risk;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// The security administrator's queue, ordered by risk instead of by age or id.
///
/// Two kinds of item land here. A <c>StandingGrant</c> is access somebody holds right now; a
/// <c>SodFlag</c> is a request a separation-of-duties rule stopped and a person has to resolve.
/// Both are scored from the same five inputs, so the queue is one list rather than two sorted
/// lists, and the top of it is the thing that most needs a decision.
///
/// The score is not a black box: every item carries the factors that produced it, each with the
/// input it read, the weight it carries, the normalised value and the points it contributed, and
/// those points add up to the score. A reviewer who disagrees with a ranking can see which input
/// put the item there and argue with that input instead of the number.
/// </summary>
[ApiController]
[Route("api/security")]
[Authorize]
public class SecurityController : ControllerBase
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;

    private readonly AccessDeskDbContext _db;

    public SecurityController(AccessDeskDbContext db) => _db = db;

    [HttpGet("queue")]
    [Authorize(Policy = AccessRoutePolicies.ViewSecurityQueue)]
    public async Task<IActionResult> GetQueue(
        [FromQuery] int limit = DefaultLimit,
        [FromQuery] string? band = null,
        [FromQuery] string? kind = null,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, MaxLimit);

        var now = DateTime.UtcNow;

        // Everything the scorer reads, in five queries, before any scoring happens. Scoring is
        // then pure, so the same rows always produce the same order.
        var candidates = await _db.AccessRequests
            .Where(r => r.Status == RequestStatus.Approved || r.Status == RequestStatus.FlaggedForReview)
            .Select(r => new Candidate(
                r.Id,
                r.RequesterId,
                r.Requester.FullName,
                r.Requester.TrustBoundary,
                r.ApplicationId,
                r.Application.Name,
                r.Application.TrustBoundary,
                r.RequestedLevel,
                r.ExpiresAt,
                r.Status,
                r.HasSodConflict,
                r.CreatedAt))
            .ToListAsync(ct);

        if (candidates.Count == 0)
            return Ok(new { generatedAt = now, considered = 0, returned = 0, items = Array.Empty<object>() });

        var userIds = candidates.Select(c => c.RequesterId).Distinct().ToList();

        // Held grants per person, so a separation-of-duties rule can be evaluated against what the
        // person actually has rather than against the rule alone.
        var held = await _db.AccessRequests
            .Where(r => r.Status == RequestStatus.Approved && userIds.Contains(r.RequesterId))
            .Select(r => new HeldGrant(r.RequesterId, r.ApplicationId, r.RequestedLevel))
            .ToListAsync(ct);

        var heldByUser = held
            .GroupBy(h => h.UserId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var rules = await _db.SodConflicts
            .Where(s => s.IsActive && !s.IsDeleted)
            .Select(s => new SodRule(
                s.FirstApplicationId, s.FirstLevel, s.SecondApplicationId, s.SecondLevel, s.IsBlocking))
            .ToListAsync(ct);

        // Dormancy is measured from the account's most recent session. That is a proxy and the
        // queue says so: AccessDesk sees sign-ins, not use of the downstream application.
        var lastActivity = await _db.UserSessions
            .Where(s => userIds.Contains(s.UserId))
            .GroupBy(s => s.UserId)
            .Select(g => new { UserId = g.Key, Last = g.Max(s => s.LastUsedAt) })
            .ToDictionaryAsync(x => x.UserId, x => x.Last, ct);

        var created = await _db.Users
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.CreatedAt })
            .ToDictionaryAsync(u => u.Id, u => u.CreatedAt, ct);

        var items = new List<SecurityQueueItem>(candidates.Count);

        foreach (var candidate in candidates)
        {
            var severity = SodSeverityFor(candidate, heldByUser.GetValueOrDefault(candidate.RequesterId) ?? [], rules);

            DateTime lastSeen = lastActivity.TryGetValue(candidate.RequesterId, out var seen)
                ? seen
                : created.TryGetValue(candidate.RequesterId, out var made) ? made : candidate.RequestedAt;

            var daysSinceActivity = (int)Math.Floor((now - lastSeen).TotalDays);

            int? daysToExpiry = candidate.ExpiresAt is null
                ? null
                : (int)Math.Floor((candidate.ExpiresAt.Value - now).TotalDays);

            var assessment = RiskScorer.Score(new RiskInputs(
                candidate.Level,
                severity,
                daysToExpiry,
                daysSinceActivity,
                candidate.UserBoundary,
                candidate.ApplicationBoundary));

            items.Add(new SecurityQueueItem(
                Kind: candidate.Status == RequestStatus.FlaggedForReview ? "SodFlag" : "StandingGrant",
                RequestId: candidate.RequestId,
                UserId: candidate.RequesterId,
                EmployeeName: candidate.EmployeeName,
                ApplicationId: candidate.ApplicationId,
                ApplicationName: candidate.ApplicationName,
                Level: candidate.Level.ToString(),
                Status: candidate.Status.ToString(),
                ExpiresAt: candidate.ExpiresAt,
                DaysToExpiry: daysToExpiry,
                DaysSinceLastActivity: daysSinceActivity,
                SodSeverity: severity.ToString(),
                Score: assessment.Score,
                Band: assessment.Band.ToString(),
                Factors: assessment.Factors.Select(f => new RiskFactorDto(
                    f.Key, f.Label, f.Weight, f.Input, f.Normalized, f.Points, f.Explanation)).ToList()));
        }

        var filtered = items.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(band))
        {
            var wanted = band.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(b => b.ToLowerInvariant())
                .ToHashSet();
            filtered = filtered.Where(i => wanted.Contains(i.Band.ToLowerInvariant()));
        }

        if (!string.IsNullOrWhiteSpace(kind))
        {
            var wanted = kind.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => k.ToLowerInvariant())
                .ToHashSet();
            filtered = filtered.Where(i => wanted.Contains(i.Kind.ToLowerInvariant()));
        }

        // Highest score first. Ties break towards the grant that ends soonest, then by id, so the
        // order is stable between calls and a reviewer who refreshes does not see rows swap.
        var ordered = filtered
            .OrderByDescending(i => i.Score)
            .ThenBy(i => i.ExpiresAt ?? DateTime.MaxValue)
            .ThenBy(i => i.RequestId)
            .ToList();

        return Ok(new
        {
            generatedAt = now,
            considered = items.Count,
            matched = ordered.Count,
            returned = Math.Min(ordered.Count, limit),
            thresholds = new
            {
                critical = RiskScorer.CriticalThreshold,
                high = RiskScorer.HighThreshold,
                moderate = RiskScorer.ModerateThreshold,
                totalWeight = RiskScorer.TotalWeight
            },
            items = ordered.Take(limit)
        });
    }

    /// <summary>
    /// The worst separation-of-duties exposure this grant carries: does the person hold the other
    /// half of an active rule as well? A rule that matches only one side of the pair is not a
    /// conflict yet, so it contributes nothing.
    /// </summary>
    private static SodSeverity SodSeverityFor(
        Candidate candidate, IReadOnlyList<HeldGrant> held, IReadOnlyList<SodRule> rules)
    {
        var severity = SodSeverity.None;

        foreach (var rule in rules)
        {
            var isFirst = rule.FirstApplicationId == candidate.ApplicationId && rule.FirstLevel == candidate.Level;
            var isSecond = rule.SecondApplicationId == candidate.ApplicationId && rule.SecondLevel == candidate.Level;

            if (!isFirst && !isSecond)
                continue;

            var otherApplicationId = isFirst ? rule.SecondApplicationId : rule.FirstApplicationId;
            var otherLevel = isFirst ? rule.SecondLevel : rule.FirstLevel;

            var holdsOther = held.Any(h => h.ApplicationId == otherApplicationId && h.Level == otherLevel);
            if (!holdsOther)
                continue;

            var thisSeverity = rule.IsBlocking ? SodSeverity.Blocking : SodSeverity.Advisory;
            if (thisSeverity > severity)
                severity = thisSeverity;
        }

        return severity;
    }

    private sealed record Candidate(
        int RequestId,
        int RequesterId,
        string EmployeeName,
        TrustBoundary UserBoundary,
        int ApplicationId,
        string ApplicationName,
        TrustBoundary ApplicationBoundary,
        AccessLevel Level,
        DateTime? ExpiresAt,
        RequestStatus Status,
        bool HasSodConflict,
        DateTime RequestedAt);

    private sealed record HeldGrant(int UserId, int ApplicationId, AccessLevel Level);

    private sealed record SodRule(
        int FirstApplicationId,
        AccessLevel FirstLevel,
        int SecondApplicationId,
        AccessLevel SecondLevel,
        bool IsBlocking);

    private sealed record RiskFactorDto(
        string Key,
        string Label,
        int Weight,
        string Input,
        decimal Normalized,
        int Points,
        string Explanation);

    private sealed record SecurityQueueItem(
        string Kind,
        int RequestId,
        int UserId,
        string EmployeeName,
        int ApplicationId,
        string ApplicationName,
        string Level,
        string Status,
        DateTime? ExpiresAt,
        int? DaysToExpiry,
        int DaysSinceLastActivity,
        string SodSeverity,
        int Score,
        string Band,
        IReadOnlyList<RiskFactorDto> Factors);
}
