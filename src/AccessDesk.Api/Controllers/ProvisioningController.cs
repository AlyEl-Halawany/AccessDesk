using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Application.Provisioning;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Exceptions;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// The downstream targets AccessDesk provisions into, what each one actually holds, and the
/// reconciliation pass that reports the difference.
///
/// Nothing here pushes a change directly. A resync enqueues the same outbox message the lifecycle
/// events use, so a manual retry has exactly the durability and idempotency guarantees as an
/// automatic one - there is no second, weaker path into a target.
/// </summary>
[ApiController]
[Route("api/provisioning")]
[Authorize(Policy = AccessRoutePolicies.ManageProvisioningTargets)]
public class ProvisioningController : ControllerBase
{
    private readonly AccessDeskDbContext _db;
    private readonly IProvisioningStore _store;
    private readonly ProvisioningReconciler _reconciler;
    private readonly IOutbox _outbox;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditLogRepository _auditLogs;
    private readonly ICorrelationContext _correlation;

    public ProvisioningController(
        AccessDeskDbContext db,
        IProvisioningStore store,
        ProvisioningReconciler reconciler,
        IOutbox outbox,
        IUnitOfWork unitOfWork,
        IAuditLogRepository auditLogs,
        ICorrelationContext correlation)
    {
        _db = db;
        _store = store;
        _reconciler = reconciler;
        _outbox = outbox;
        _unitOfWork = unitOfWork;
        _auditLogs = auditLogs;
        _correlation = correlation;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("targets")]
    public async Task<IActionResult> GetTargets(CancellationToken ct)
    {
        var targets = await _db.ProvisioningTargets
            .OrderBy(t => t.Name)
            .Select(t => new
            {
                t.Id,
                t.Name,
                t.ApplicationId,
                ApplicationName = t.Application.Name,
                t.BaseUrl,
                t.CredentialReference,
                t.GroupDisplayName,
                t.IsEnabled,
                t.LastReconciledAt,
                t.LastDriftCount,
                LinkedIdentities = _db.ProvisionedIdentities.Count(l => l.ProvisioningTargetId == t.Id)
            })
            .ToListAsync(ct);

        return Ok(targets);
    }

    [HttpPost("targets")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> CreateTarget([FromBody] CreateTargetBody body, CancellationToken ct)
    {
        var application = await _db.Applications.FirstOrDefaultAsync(a => a.Id == body.ApplicationId && !a.IsDeleted, ct);
        if (application is null)
            return BadRequest(new { message = "That application does not exist." });

        var alreadyConnected = await _db.ProvisioningTargets.AnyAsync(t => t.ApplicationId == body.ApplicationId, ct);
        if (alreadyConnected)
            return Conflict(new { message = "That application already has a provisioning target." });

        var target = new ProvisioningTarget
        {
            Name = body.Name?.Trim() ?? string.Empty,
            ApplicationId = body.ApplicationId,
            BaseUrl = body.BaseUrl?.Trim() ?? string.Empty,
            CredentialReference = string.IsNullOrWhiteSpace(body.CredentialReference) ? null : body.CredentialReference.Trim(),
            GroupDisplayName = body.GroupDisplayName?.Trim() ?? string.Empty,
            IsEnabled = true
        };

        try
        {
            target.Validate();
        }
        catch (DomainException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            _db.ProvisioningTargets.Add(target);
            await _unitOfWork.SaveChangesAsync(token);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ProvisioningTargetCreated,
                EntityTypes.ProvisioningTarget,
                target.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Connected target '{target.Name}' for application '{application.Name}' at {target.BaseUrl}, group '{target.GroupDisplayName}'."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return CreatedAtAction(nameof(GetTargets), new { id = target.Id }, new
        {
            target.Id,
            target.Name,
            target.ApplicationId,
            target.BaseUrl,
            target.GroupDisplayName,
            target.IsEnabled
        });
    }

    [HttpPost("targets/{id:int}/disable")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> DisableTarget(int id, CancellationToken ct)
    {
        var target = await _db.ProvisioningTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null) return NotFound(new { message = "Target not found." });
        if (!target.IsEnabled) return Conflict(new { message = "That target is already disabled." });

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            target.Disable();
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ProvisioningTargetDisabled,
                EntityTypes.ProvisioningTarget,
                target.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Disabled target '{target.Name}'. No further changes are pushed to it."), token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new { target.Id, target.IsEnabled });
    }

    /// <summary>What one target holds for the people AccessDesk knows about, with the last difference.</summary>
    [HttpGet("targets/{id:int}/identities")]
    public async Task<IActionResult> GetIdentities(
        int id, [FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] bool driftOnly = false,
        CancellationToken ct = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var target = await _db.ProvisioningTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null) return NotFound(new { message = "Target not found." });

        var query = _db.ProvisionedIdentities.Where(l => l.ProvisioningTargetId == id);

        if (driftOnly)
        {
            query = query.Where(l => l.LastError != null
                || (l.ExternalId == null && l.LastAppliedAt != null));
        }

        var total = await query.CountAsync(ct);

        var identities = await query
            .OrderByDescending(l => l.LastAppliedAt)
            .ThenBy(l => l.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(l => new
            {
                l.Id,
                l.UserId,
                UserName = l.User.UserName,
                FullName = l.User.FirstName + " " + l.User.LastName,
                l.ExternalId,
                l.ObservedActive,
                l.ObservedGroups,
                l.ObservedAt,
                l.LastOperation,
                l.LastAppliedAt,
                l.LastOperationKey,
                l.LastError
            })
            .ToListAsync(ct);

        return Ok(new
        {
            target.Id,
            target.Name,
            target.GroupDisplayName,
            target.LastReconciledAt,
            target.LastDriftCount,
            Page = page,
            PageSize = pageSize,
            TotalCount = total,
            Items = identities
        });
    }

    /// <summary>Reconciles every enabled target and returns one report per target.</summary>
    [HttpPost("reconcile")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> ReconcileAll(CancellationToken ct)
    {
        var reports = await _reconciler.ReconcileAllAsync(ct);
        await RecordReconciliationAsync(reports, ct);
        return Ok(new { reports = reports.Select(ToDto) });
    }

    /// <summary>Reconciles one target. Reports drift; never writes to the target.</summary>
    [HttpPost("targets/{id:int}/reconcile")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Reconcile(int id, CancellationToken ct)
    {
        var target = await _db.ProvisioningTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null) return NotFound(new { message = "Target not found." });

        var report = await _reconciler.ReconcileAsync(id, ct);
        await RecordReconciliationAsync([report], ct);

        return Ok(ToDto(report));
    }

    /// <summary>
    /// Re-pushes what AccessDesk intends for one person into one target. This is the operator's
    /// answer to a drift finding: the same outbox message the lifecycle events produce, with a
    /// fresh key so it is not skipped as already applied.
    /// </summary>
    [HttpPost("targets/{id:int}/identities/{userId:int}/resync")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Resync(int id, int userId, CancellationToken ct)
    {
        var target = await _db.ProvisioningTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null) return NotFound(new { message = "Target not found." });

        var intended = await _store.ReadIntendedAsync(userId, id, ct);
        if (intended is null) return NotFound(new { message = "That person does not exist." });

        var link = await _store.FindLinkAsync(userId, id, ct);

        // The operation is derived from intended state, not chosen by the caller: an operator
        // asking for a resync wants the person to match what AccessDesk says, and which SCIM call
        // that takes is the product's decision.
        var operation = DecideOperation(intended, link);
        var key = $"resync:{userId}:{id}:{DateTime.UtcNow:O}";

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            _outbox.Enqueue(new ProvisioningRequested(
                userId,
                operation,
                key,
                $"Operator {CurrentUserId} requested a resync against target '{target.Name}'."));

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ProvisioningApplied,
                EntityTypes.ProvisionedIdentity,
                link?.Id ?? 0,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Queued {operation} for {intended.UserName} against target '{target.Name}'."), token);

            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Accepted(new { userId, targetId = id, operation, idempotencyKey = key });
    }

    private static ProvisioningOperation DecideOperation(IntendedIdentity intended, ProvisionedIdentity? link)
    {
        if (link?.ExternalId is null)
            return ProvisioningOperation.CreateUser;

        if (!intended.ShouldBeActive)
            return ProvisioningOperation.DeactivateUser;

        return intended.ShouldBeInGroup
            ? ProvisioningOperation.AddGroupMembership
            : ProvisioningOperation.RemoveGroupMembership;
    }

    private async Task RecordReconciliationAsync(
        IReadOnlyList<ReconciliationReport> reports, CancellationToken ct)
    {
        var at = DateTime.UtcNow;

        foreach (var report in reports)
        {
            var target = await _db.ProvisioningTargets.FirstOrDefaultAsync(t => t.Id == report.TargetId, ct);
            if (target is null) continue;

            target.RecordReconciliation(report.CompletedAt, report.DriftCount);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ProvisioningReconciled,
                EntityTypes.ProvisioningTarget,
                target.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                outcome: report.IsClean ? AuditOutcomes.Success : AuditOutcomes.Failure,
                details: $"Reconciled '{target.Name}': {report.CheckedUsers} intended, {report.DriftCount} finding(s), {report.UnmanagedInTarget} unmanaged account(s), {report.Duration.TotalMilliseconds:F0} ms."), ct);
        }

        await _db.SaveChangesAsync(ct);
    }

    private static object ToDto(ReconciliationReport report) => new
    {
        report.TargetId,
        report.TargetName,
        report.StartedAt,
        report.CompletedAt,
        DurationMs = (int)report.Duration.TotalMilliseconds,
        report.CheckedUsers,
        report.UnmanagedInTarget,
        report.DriftCount,
        report.IsClean,
        findings = report.Findings.Select(f => new
        {
            f.Kind,
            f.UserId,
            f.UserName,
            f.Detail,
            f.Intended,
            f.Actual
        })
    };
}

public record CreateTargetBody(
    int ApplicationId,
    string? Name,
    string? BaseUrl,
    string? CredentialReference,
    string? GroupDisplayName);
