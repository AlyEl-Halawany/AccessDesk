using AccessDesk.Domain.Entities;

namespace AccessDesk.Domain.Interfaces;

/// <summary>
/// The claim that makes expiration safe when several API instances run the worker at once.
/// <para>
/// Each instance runs <c>AccessExpiryService</c>, so the candidate list every instance reads
/// is the same list. The worker claims a grant before doing any work on it: a conditional
/// update that only matches a grant that is still approved and not held by a live claim, the
/// same shape the outbox uses to lease a message. The loser of that race skips the grant
/// instead of expiring it a second time.
/// </para>
/// </summary>
public interface IAccessRequestExpiryStore
{
    /// <summary>
    /// Claims one grant for expiration until <paramref name="lease"/> elapses.
    /// </summary>
    /// <returns>
    /// False when the grant is no longer approved, or another worker holds a live claim, so the
    /// caller must not touch it.
    /// </returns>
    Task<bool> TryClaimAsync(
        int requestId, string workerId, DateTime now, TimeSpan lease, CancellationToken ct = default);

    /// <summary>
    /// Drops the caller's claim without changing the grant, for a graceful shutdown or for a
    /// grant the worker gave up on. The claim lapses on its own too, so this only makes the
    /// grant available to the next cycle sooner.
    /// </summary>
    Task ReleaseAsync(int requestId, string workerId, CancellationToken ct = default);
}
