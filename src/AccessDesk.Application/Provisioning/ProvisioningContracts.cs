using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;

namespace AccessDesk.Application.Provisioning;

/// <summary>
/// One change to push into a target, derived from a lifecycle event.
///
/// <see cref="IdempotencyKey"/> comes from the event that caused the change, never from the
/// delivery attempt, so the same logical change produces the same key on every retry. That is
/// what makes "a retry cannot double-provision" a property of the data rather than of the
/// scheduler. <see cref="ApplicationId"/> null means every enabled target; a value narrows the
/// plan to the one target bound to that application.
/// </summary>
public sealed record ProvisioningPlan(
    int UserId,
    int? ApplicationId,
    ProvisioningOperation Operation,
    string IdempotencyKey,
    string Reason);

/// <summary>
/// The message the joiner path enqueues, because a joiner has no domain event of its own. The
/// other three lifecycle changes arrive as the domain events they already raise, so the
/// provisioning handler subscribes to those instead of a controller having to remember to call it.
/// </summary>
public sealed record ProvisioningRequested(
    int UserId,
    ProvisioningOperation Operation,
    string IdempotencyKey,
    string Reason);

/// <summary>
/// Turns lifecycle events into provisioning plans. Pure, so the mapping is unit tested without a
/// database, a target or an outbox.
/// </summary>
public static class ProvisioningPlanner
{
    /// <summary>
    /// An approval only provisions at the final step: the manager step grants nothing, so there is
    /// nothing for a target to hold yet.
    /// </summary>
    public static ProvisioningPlan? FromApproval(RequestApprovedEvent approved)
    {
        ArgumentNullException.ThrowIfNull(approved);

        return approved.IsFinalOwnerApproval
            ? new ProvisioningPlan(
                approved.RequesterId,
                approved.ApplicationId,
                ProvisioningOperation.AddGroupMembership,
                $"request-approved:{approved.RequestId}",
                $"Access request {approved.RequestId} was approved, so the person belongs in the application's access group.")
            : null;
    }

    /// <summary>An expiry takes the access away, so the person leaves the group.</summary>
    public static ProvisioningPlan? FromExpiry(AccessExpiredEvent expired)
    {
        ArgumentNullException.ThrowIfNull(expired);

        return new ProvisioningPlan(
            expired.RequesterId,
            expired.ApplicationId,
            ProvisioningOperation.RemoveGroupMembership,
            $"request-expired:{expired.RequestId}",
            $"Access request {expired.RequestId} expired, so the person leaves the application's access group.");
    }

    /// <summary>A leaver is deactivated everywhere, whatever groups they were in.</summary>
    public static ProvisioningPlan FromLeaver(LeaverProcessedEvent leaver)
    {
        ArgumentNullException.ThrowIfNull(leaver);

        return new ProvisioningPlan(
            leaver.UserId,
            ApplicationId: null,
            ProvisioningOperation.DeactivateUser,
            $"leaver:{leaver.UserId}",
            "The person left, so every target must deactivate them.");
    }

    public static ProvisioningPlan FromJoiner(ProvisioningRequested requested)
    {
        ArgumentNullException.ThrowIfNull(requested);

        return new ProvisioningPlan(
            requested.UserId,
            ApplicationId: null,
            requested.Operation,
            requested.IdempotencyKey,
            requested.Reason);
    }

    /// <summary>The joiner message for a new account, with the key that makes a redelivery a no-op.</summary>
    public static ProvisioningRequested JoinerMessage(int userId) =>
        new(
            userId,
            ProvisioningOperation.CreateUser,
            $"joiner:{userId}",
            "The person joined, so every target must hold their identity.");
}

/// <summary>What AccessDesk intends a target to hold for one person, before any target is consulted.</summary>
public sealed record IntendedIdentity(
    int UserId,
    string UserName,
    string GivenName,
    string FamilyName,
    string? Email,
    bool ShouldBeActive,
    bool ShouldBeInGroup);

/// <summary>
/// Persistence for provisioning: the targets, the per-person link rows, and the intended state
/// reconciliation compares against. Kept behind an interface so the handler and the reconciler
/// hold no EF Core reference.
/// </summary>
public interface IProvisioningStore
{
    /// <summary>Enabled targets, narrowed to one application when an id is given.</summary>
    Task<IReadOnlyList<ProvisioningTarget>> GetTargetsAsync(int? applicationId, CancellationToken ct = default);

    Task<IReadOnlyList<ProvisioningTarget>> GetAllTargetsAsync(CancellationToken ct = default);

    Task<ProvisioningTarget?> FindTargetAsync(int targetId, CancellationToken ct = default);

    Task<ProvisionedIdentity?> FindLinkAsync(int userId, int targetId, CancellationToken ct = default);

    /// <summary>Loads the link row, creating an empty one the first time this person meets this target.</summary>
    Task<ProvisionedIdentity> GetOrCreateLinkAsync(int userId, ProvisioningTarget target, CancellationToken ct = default);

    /// <summary>The intended state for one person against one target, or null when the person is unknown.</summary>
    Task<IntendedIdentity?> ReadIntendedAsync(int userId, int targetId, CancellationToken ct = default);

    /// <summary>Every person AccessDesk intends the target to hold, for a reconciliation pass.</summary>
    Task<IReadOnlyList<IntendedIdentity>> ReadIntendedPopulationAsync(int targetId, CancellationToken ct = default);

    Task SaveAsync(CancellationToken ct = default);
}
