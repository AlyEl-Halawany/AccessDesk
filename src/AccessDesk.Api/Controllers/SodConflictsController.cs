using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.Persistence;

namespace AccessDesk.Api.Controllers;

[ApiController]
[Route("api/sod-conflicts")]
[Authorize(Policy = AccessRoutePolicies.ManageSodRules)]
public class SodConflictsController : ControllerBase
{
    private readonly ISodConflictRepository _conflicts;
    private readonly IApplicationRepository _applications;
    private readonly IAuditLogRepository _auditLogs;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly AccessDeskDbContext _db;

    public SodConflictsController(
        ISodConflictRepository conflicts,
        IApplicationRepository applications,
        IAuditLogRepository auditLogs,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        AccessDeskDbContext db)
    {
        _conflicts = conflicts;
        _applications = applications;
        _auditLogs = auditLogs;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _db = db;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var rules = await _conflicts.GetActiveConflictsAsync(ct);
        var result = rules.Select(r => new SodConflictDto(
            r.Id,
            r.FirstApplicationId,
            r.FirstApplication?.Name ?? "Unknown",
            r.FirstLevel.ToString(),
            r.SecondApplicationId,
            r.SecondApplication?.Name ?? "Unknown",
            r.SecondLevel.ToString(),
            r.Description,
            r.IsBlocking,
            r.IsActive));

        return Ok(result);
    }

    [HttpPost]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Create([FromBody] CreateSodConflictBody body, CancellationToken ct)
    {
        var app1 = await _applications.GetByIdAsync(body.FirstApplicationId, ct);
        var app2 = await _applications.GetByIdAsync(body.SecondApplicationId, ct);

        if (app1 is null || app2 is null)
            return BadRequest(new { message = "Both applications must exist." });

        if (body.FirstApplicationId == body.SecondApplicationId && body.FirstLevel == body.SecondLevel)
            return BadRequest(new { message = "A conflict rule must pair two distinct application/level combinations." });

        if (string.IsNullOrWhiteSpace(body.Description))
            return BadRequest(new { message = "Description is required." });

        var rule = new SodConflict
        {
            FirstApplicationId = body.FirstApplicationId,
            FirstLevel = body.FirstLevel,
            SecondApplicationId = body.SecondApplicationId,
            SecondLevel = body.SecondLevel,
            Description = body.Description.Trim(),
            IsBlocking = body.IsBlocking,
            IsActive = true
        };

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _conflicts.AddAsync(rule, token);
            await _unitOfWork.SaveChangesAsync(token);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.SodConflictCreated,
                EntityTypes.SodConflict,
                rule.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"{app1.Name} ({rule.FirstLevel}) <-> {app2.Name} ({rule.SecondLevel}), Blocking={rule.IsBlocking}"), token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return CreatedAtAction(nameof(GetAll), new { id = rule.Id }, new { id = rule.Id });
    }

    [HttpDelete("{id:int}")]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> SoftDelete(int id, CancellationToken ct)
    {
        var rule = await _db.SodConflicts.FindAsync([id], ct);
        if (rule is null) return NotFound();

        rule.SoftDelete(CurrentUserId);

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.SodConflictDeleted,
                EntityTypes.SodConflict,
                rule.Id,
                CurrentUserId,
                oldValues: "IsDeleted=false",
                newValues: "IsDeleted=true",
                correlationId: _correlation.CorrelationId,
                details: $"Soft-deleted SoD conflict rule: {rule.Description}"), token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return NoContent();
    }
}

public record SodConflictDto(
    int Id,
    int FirstApplicationId,
    string FirstApplicationName,
    string FirstLevel,
    int SecondApplicationId,
    string SecondApplicationName,
    string SecondLevel,
    string Description,
    bool IsBlocking,
    bool IsActive);

public record CreateSodConflictBody(
    int FirstApplicationId,
    AccessLevel FirstLevel,
    int SecondApplicationId,
    AccessLevel SecondLevel,
    string Description,
    bool IsBlocking);
