using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// Read-only audit log search and hash-chain integrity verification endpoint.
/// </summary>
[ApiController]
[Route("api/audit-logs")]
[Authorize(Roles = Roles.SecurityAdmin)]
public class AuditLogsController : ControllerBase
{
    private readonly IAuditLogRepository _auditLogs;

    public AuditLogsController(IAuditLogRepository auditLogs)
    {
        _auditLogs = auditLogs;
    }

    [HttpGet]
    public async Task<IActionResult> Search(
        [FromQuery] string? action,
        [FromQuery] string? entityType,
        [FromQuery] int? entityId,
        [FromQuery] int? actorId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var items = await _auditLogs.SearchAsync(action, entityType, entityId, actorId, from, to, page, pageSize, ct);
        var total = await _auditLogs.CountAsync(action, entityType, entityId, actorId, from, to, ct);

        var dtos = items.Select(l => new AuditLogDto(
            l.Id,
            l.SequenceNumber,
            l.ActorId,
            l.Actor?.FullName ?? "System",
            l.Action,
            l.EntityType,
            l.EntityId,
            l.Outcome,
            l.CorrelationId,
            l.OldValues,
            l.NewValues,
            l.Details,
            l.Timestamp,
            l.AccessRequestId,
            l.PreviousHash,
            l.RecordHash));

        return Ok(new
        {
            items = dtos,
            totalCount = total,
            page,
            pageSize
        });
    }

    /// <summary>
    /// Walks the SHA-256 audit hash chain and detects modified, deleted, or reordered records.
    /// </summary>
    [HttpGet("verify")]
    public async Task<IActionResult> VerifyIntegrity(CancellationToken ct)
    {
        var report = await _auditLogs.VerifyIntegrityAsync(ct);
        return Ok(report);
    }
}

public record AuditLogDto(
    int Id,
    long SequenceNumber,
    int? ActorId,
    string ActorName,
    string Action,
    string EntityType,
    int EntityId,
    string Outcome,
    string? CorrelationId,
    string? OldValues,
    string? NewValues,
    string? Details,
    DateTime Timestamp,
    int? AccessRequestId,
    string PreviousHash,
    string RecordHash);
