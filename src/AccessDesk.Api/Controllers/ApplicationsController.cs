using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Api.Controllers;

[ApiController]
[Route("api/applications")]
[Authorize]
public class ApplicationsController : ControllerBase
{
    private readonly IApplicationRepository _applications;
    private readonly IAuditLogRepository _auditLogs;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICorrelationContext _correlation;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAccessAuthorization _authorization;

    public ApplicationsController(
        IApplicationRepository applications,
        IAuditLogRepository auditLogs,
        IUnitOfWork unitOfWork,
        ICorrelationContext correlation,
        UserManager<ApplicationUser> userManager,
        IAccessAuthorization authorization)
    {
        _applications = applications;
        _auditLogs = auditLogs;
        _unitOfWork = unitOfWork;
        _correlation = correlation;
        _userManager = userManager;
        _authorization = authorization;
    }

    private int CurrentUserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /// <summary>The caller, as the authorization layer reasons about them.</summary>
    private AccessPrincipal CurrentPrincipal => AccessPrincipalFactory.FromClaims(User);

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var apps = await _applications.GetAllActiveAsync(ct);
        var result = apps.Select(a => new ApplicationDto(
            a.Id,
            a.Name,
            a.Description,
            a.OwnerId,
            a.Owner?.FullName ?? "Unknown",
            a.IsActive,
            a.CreatedAt));

        return Ok(result);
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id, CancellationToken ct)
    {
        var app = await _applications.GetByIdAsync(id, ct);
        if (app is null) return NotFound();

        return Ok(new ApplicationDto(
            app.Id,
            app.Name,
            app.Description,
            app.OwnerId,
            app.Owner?.FullName ?? "Unknown",
            app.IsActive,
            app.CreatedAt));
    }

    [HttpPost]
    [Authorize(Policy = AccessRoutePolicies.ManageApplication)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Create([FromBody] CreateApplicationBody body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Name))
            return BadRequest(new { message = "Application name is required." });

        var owner = await _userManager.FindByIdAsync(body.OwnerId.ToString());
        if (owner is null || !owner.IsActive)
            return BadRequest(new { message = "Assigned owner not found or inactive." });

        var app = new Domain.Entities.Application
        {
            Name = body.Name.Trim(),
            Description = body.Description?.Trim() ?? string.Empty,
            OwnerId = body.OwnerId,
            IsActive = true
        };

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _applications.AddAsync(app, token);
            await _unitOfWork.SaveChangesAsync(token);

            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ApplicationCreated,
                EntityTypes.Application,
                app.Id,
                CurrentUserId,
                correlationId: _correlation.CorrelationId,
                details: $"Created application '{app.Name}' with owner {owner.FullName}."), token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return CreatedAtAction(nameof(GetById), new { id = app.Id },
            new ApplicationDto(app.Id, app.Name, app.Description, app.OwnerId, owner.FullName, app.IsActive, app.CreatedAt));
    }

    [HttpPut("{id:int}")]
    [Authorize(Policy = AccessRoutePolicies.ManageApplication)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateApplicationBody body, CancellationToken ct)
    {
        var app = await _applications.GetByIdAsync(id, ct);
        if (app is null) return NotFound();

        var decision = _authorization.Authorize(
            CurrentPrincipal, AccessAction.ManageApplication, ApplicationResource.From(app));

        if (!decision.IsAllowed)
            return AccessDenialResult.For(decision);

        if (string.IsNullOrWhiteSpace(body.Name))
            return BadRequest(new { message = "Application name is required." });

        var owner = await _userManager.FindByIdAsync(body.OwnerId.ToString());
        if (owner is null || !owner.IsActive)
            return BadRequest(new { message = "Assigned owner not found or inactive." });

        var oldSummary = $"{app.Name} (OwnerId={app.OwnerId}, Active={app.IsActive})";

        app.Name = body.Name.Trim();
        app.Description = body.Description?.Trim() ?? string.Empty;
        app.OwnerId = body.OwnerId;
        app.IsActive = body.IsActive;

        var newSummary = $"{app.Name} (OwnerId={app.OwnerId}, Active={app.IsActive})";

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ApplicationUpdated,
                EntityTypes.Application,
                app.Id,
                CurrentUserId,
                oldValues: oldSummary,
                newValues: newSummary,
                correlationId: _correlation.CorrelationId), token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return Ok(new ApplicationDto(app.Id, app.Name, app.Description, app.OwnerId, owner.FullName, app.IsActive, app.CreatedAt));
    }

    [HttpDelete("{id:int}")]
    [Authorize(Policy = AccessRoutePolicies.ManageApplication)]
    [EnableRateLimiting("api-write")]
    public async Task<IActionResult> SoftDelete(int id, CancellationToken ct)
    {
        var app = await _applications.GetByIdAsync(id, ct);
        if (app is null) return NotFound();

        var decision = _authorization.Authorize(
            CurrentPrincipal, AccessAction.ManageApplication, ApplicationResource.From(app));

        if (!decision.IsAllowed)
            return AccessDenialResult.For(decision);

        app.SoftDelete(CurrentUserId);

        await _unitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await _auditLogs.AddAsync(AuditLog.Create(
                AuditActions.ApplicationDeleted,
                EntityTypes.Application,
                app.Id,
                CurrentUserId,
                oldValues: "IsDeleted=false",
                newValues: "IsDeleted=true",
                correlationId: _correlation.CorrelationId,
                details: $"Soft-deleted application '{app.Name}'."), token);
            await _unitOfWork.SaveChangesAsync(token);
        }, ct);

        return NoContent();
    }
}

public record ApplicationDto(
    int Id,
    string Name,
    string Description,
    int OwnerId,
    string OwnerName,
    bool IsActive,
    DateTime CreatedAt);

public record CreateApplicationBody(string Name, string? Description, int OwnerId);
public record UpdateApplicationBody(string Name, string? Description, int OwnerId, bool IsActive);
