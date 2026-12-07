using Microsoft.Extensions.Logging;
using AccessDesk.Application.Common.Outbox;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;

namespace AccessDesk.Application.Provisioning;

/// <summary>
/// Pushes joiner, mover and leaver changes into the downstream targets over SCIM.
///
/// It rides the existing outbox rather than a scheduler of its own, which is what makes a target
/// outage survivable: the change is already a durable row before the first HTTP call, the
/// processor retries it with backoff, and a message that never lands is dead-lettered where an
/// operator can see it. Two guards stop a retry from doing the work twice:
///
///   * the delivery receipt, keyed by (message, handler), which the outbox already enforces;
///   * <see cref="ProvisionedIdentity.LastOperationKey"/>, keyed by the event that asked for the
///     change, which survives even if the receipt was never written because the process died
///     between the target's 2xx and the local commit.
///
/// And a third that does not depend on us at all: every create looks the person up by
/// <c>userName</c> first, so a target that already holds them is adopted instead of duplicated.
/// That is the case a lost response creates, and it is the one a receipt cannot cover.
/// </summary>
public sealed class ProvisioningOutboxHandler : IOutboxHandler
{
    private static readonly string[] HandledEvents =
    [
        nameof(RequestApprovedEvent),
        nameof(AccessExpiredEvent),
        nameof(LeaverProcessedEvent),
        nameof(ProvisioningRequested)
    ];

    private readonly IOutboxSerializer _serializer;
    private readonly IProvisioningStore _store;
    private readonly IScimClient _scim;
    private readonly IScimCredentialResolver _credentials;
    private readonly IDeliveryReceiptStore _receipts;
    private readonly IAuditLogRepository _auditLogs;
    private readonly ILogger<ProvisioningOutboxHandler> _logger;

    public ProvisioningOutboxHandler(
        IOutboxSerializer serializer,
        IProvisioningStore store,
        IScimClient scim,
        IScimCredentialResolver credentials,
        IDeliveryReceiptStore receipts,
        IAuditLogRepository auditLogs,
        ILogger<ProvisioningOutboxHandler> logger)
    {
        _serializer = serializer;
        _store = store;
        _scim = scim;
        _credentials = credentials;
        _receipts = receipts;
        _auditLogs = auditLogs;
        _logger = logger;
    }

    public string Name => "provisioning";

    public IReadOnlyCollection<string> EventTypes => HandledEvents;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct = default)
    {
        if (await _receipts.HasReceiptAsync(message.Id, Name, ct))
        {
            _logger.LogDebug("Skipping provisioning for outbox message {MessageId}: already delivered.", message.Id);
            return;
        }

        var plan = PlanFor(message);
        if (plan is null)
        {
            // A manager-step approval grants nothing, so there is nothing to push.
            _receipts.Record(message.Id, Name);
            await _store.SaveAsync(ct);
            return;
        }

        var failures = await ApplyAsync(plan, ct);

        if (failures.Count > 0)
        {
            // No receipt on a failed attempt. A receipt means "this message is delivered", and
            // writing one here would make the retry a no-op - the outbox would reschedule, the
            // handler would see the receipt, return, and the change would never land. What stops
            // the retry from repeating work is the per-target key, which each target that
            // accepted its change already recorded.
            await _store.SaveAsync(ct);

            // Rethrow so the outbox reschedules with backoff.
            throw new AggregateException(
                $"Provisioning for '{plan.IdempotencyKey}' failed against {failures.Count} target(s).",
                failures);
        }

        _receipts.Record(message.Id, Name);
        await _store.SaveAsync(ct);
    }

    /// <summary>
    /// Applies the plan to every target it reaches. Each target commits on its own, so one
    /// unreachable target cannot roll back the ones that already answered.
    /// </summary>
    private async Task<List<Exception>> ApplyAsync(ProvisioningPlan plan, CancellationToken ct)
    {
        var failures = new List<Exception>();
        var targets = await _store.GetTargetsAsync(plan.ApplicationId, ct);

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();

            var link = await _store.GetOrCreateLinkAsync(plan.UserId, target, ct);
            if (link.HasApplied(plan.IdempotencyKey))
            {
                _logger.LogDebug(
                    "Provisioning {Key} already applied to target {Target}; skipping.",
                    plan.IdempotencyKey, target.Name);
                continue;
            }

            var intended = await _store.ReadIntendedAsync(plan.UserId, target.Id, ct);
            if (intended is null)
            {
                // The person is gone from AccessDesk; there is nothing left to express.
                continue;
            }

            try
            {
                var observed = await ExecuteAsync(Endpoint(target), intended, plan, ct);

                link.RecordApplied(
                    plan.Operation,
                    plan.IdempotencyKey,
                    observed?.Id,
                    observed?.Active ?? !intended.ShouldBeActive,
                    observed?.GroupDisplayNames ?? [],
                    DateTime.UtcNow);

                await _auditLogs.AddAsync(AuditLog.Create(
                    AuditActions.ProvisioningApplied,
                    EntityTypes.ProvisionedIdentity,
                    link.Id,
                    actorId: null,
                    details: $"{plan.Operation} applied to target '{target.Name}' for {intended.UserName}. Key {plan.IdempotencyKey}. {plan.Reason}"), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                link.RecordFailure(ex.Message);
                failures.Add(ex);

                _logger.LogWarning(ex,
                    "Provisioning {Operation} for {UserName} against target {Target} failed",
                    plan.Operation, intended.UserName, target.Name);

                await _auditLogs.AddAsync(AuditLog.Create(
                    AuditActions.ProvisioningFailed,
                    EntityTypes.ProvisionedIdentity,
                    link.Id,
                    actorId: null,
                    details: $"{plan.Operation} failed against target '{target.Name}' for {intended.UserName}: {ex.Message}",
                    outcome: AuditOutcomes.Failure), ct);
            }

            // Committed per target on purpose: the next target's failure must not undo this one,
            // and the next retry must be able to see this key and skip.
            await _store.SaveAsync(ct);
        }

        return failures;
    }

    private async Task<ScimUserResource?> ExecuteAsync(
        ScimTargetEndpoint endpoint, IntendedIdentity intended, ProvisioningPlan plan, CancellationToken ct)
    {
        // The lookup that makes a create safe to retry. A target that already holds the person is
        // adopted; a target that lost the earlier response is no longer able to cause a duplicate.
        var existing = await _scim.FindUserAsync(endpoint, intended.UserName, ct);

        ScimUserResource? written = null;

        switch (plan.Operation)
        {
            case ProvisioningOperation.CreateUser:
                written = existing ?? await _scim.CreateUserAsync(endpoint, Draft(intended), plan.IdempotencyKey, ct);
                break;

            case ProvisioningOperation.DeactivateUser:
                if (existing is not null && existing.Active)
                    written = await _scim.SetActiveAsync(endpoint, existing, false, plan.IdempotencyKey, ct);
                else
                    written = existing;
                break;

            case ProvisioningOperation.ReactivateUser:
                if (existing is null)
                    written = await _scim.CreateUserAsync(endpoint, Draft(intended), plan.IdempotencyKey, ct);
                else if (!existing.Active)
                    written = await _scim.SetActiveAsync(endpoint, existing, true, plan.IdempotencyKey, ct);
                else
                    written = existing;
                break;

            case ProvisioningOperation.AddGroupMembership:
                existing ??= await _scim.CreateUserAsync(
                    endpoint, Draft(intended), $"{plan.IdempotencyKey}:create", ct);

                written = IsMember(existing, endpoint)
                    ? existing
                    : await _scim.SetGroupMembershipAsync(endpoint, existing, member: true, plan.IdempotencyKey, ct);
                break;

            case ProvisioningOperation.RemoveGroupMembership:
                if (existing is null)
                    return null;

                written = IsMember(existing, endpoint)
                    ? await _scim.SetGroupMembershipAsync(endpoint, existing, member: false, plan.IdempotencyKey, ct)
                    : existing;
                break;

            default:
                throw new InvalidOperationException($"Unknown provisioning operation '{plan.Operation}'.");
        }

        return await ReadBackAsync(endpoint, intended.UserName, written, ct);
    }

    /// <summary>
    /// Records what the target actually has, not what the write returned. A target that accepts a
    /// write and then does not reflect it is exactly the case reconciliation exists for, so the
    /// observed columns have to come from a read.
    /// </summary>
    private async Task<ScimUserResource?> ReadBackAsync(
        ScimTargetEndpoint endpoint, string userName, ScimUserResource? written, CancellationToken ct)
    {
        var reread = await _scim.FindUserAsync(endpoint, userName, ct);
        return reread ?? written;
    }

    private static bool IsMember(ScimUserResource user, ScimTargetEndpoint endpoint) =>
        user.GroupDisplayNames.Any(g => string.Equals(g, endpoint.GroupDisplayName, StringComparison.OrdinalIgnoreCase));

    private static ScimUserDraft Draft(IntendedIdentity intended) =>
        new(intended.UserName, intended.UserName, intended.GivenName, intended.FamilyName, intended.Email, Active: true);

    private ScimTargetEndpoint Endpoint(ProvisioningTarget target) =>
        new(target.Id, target.Name, target.BaseUrl, _credentials.Resolve(target.CredentialReference), target.GroupDisplayName);

    private ProvisioningPlan? PlanFor(OutboxMessage message) => message.EventType switch
    {
        nameof(RequestApprovedEvent) =>
            ProvisioningPlanner.FromApproval(_serializer.Deserialize<RequestApprovedEvent>(message.Payload)),
        nameof(AccessExpiredEvent) =>
            ProvisioningPlanner.FromExpiry(_serializer.Deserialize<AccessExpiredEvent>(message.Payload)),
        nameof(LeaverProcessedEvent) =>
            ProvisioningPlanner.FromLeaver(_serializer.Deserialize<LeaverProcessedEvent>(message.Payload)),
        nameof(ProvisioningRequested) =>
            ProvisioningPlanner.FromJoiner(_serializer.Deserialize<ProvisioningRequested>(message.Payload)),
        _ => throw new InvalidOperationException(
            $"The provisioning handler was given an event type it does not plan for: '{message.EventType}'.")
    };
}
