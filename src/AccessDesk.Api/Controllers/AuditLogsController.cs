using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AccessDesk.Api.Authorization;
using AccessDesk.Application.Authorization;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Api.Controllers;

/// <summary>
/// Read-only audit log search and hash-chain integrity verification endpoint.
/// </summary>
[ApiController]
[Route("api/audit-logs")]
[Authorize(Policy = AccessRoutePolicies.ReadAuditLog)]
public class AuditLogsController : ControllerBase
{
    private readonly IAuditLogRepository _auditLogs;
    private readonly IAccessAuthorization _authorization;

    public AuditLogsController(IAuditLogRepository auditLogs, IAccessAuthorization authorization)
    {
        _auditLogs = auditLogs;
        _authorization = authorization;
    }

    /// <summary>
    /// The trail is read record by record, so a narrower rule ("a person may read the records
    /// about their own access") has somewhere to live later. Today only a security administrator
    /// may read any record.
    /// </summary>
    private IActionResult? RefuseUnlessReadable(IEnumerable<Domain.Entities.AuditLog> records)
    {
        var principal = AccessPrincipalFactory.FromClaims(User);

        foreach (var record in records)
        {
            var decision = _authorization.Authorize(
                principal, AccessAction.ReadAuditLog, AuditRecordResource.From(record));

            if (!decision.IsAllowed)
                return AccessDenialResult.For(decision);
        }

        return null;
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

        var refusal = RefuseUnlessReadable(items);
        if (refusal is not null) return refusal;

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
