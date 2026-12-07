using AccessDesk.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AccessDesk.Infrastructure.Distributed;

/// <summary>
/// Serialises appends to the audit hash chain across every API instance, using a lease on a
/// shared key as the mutex.
/// <para>
/// The previous implementation was a process-local <c>SemaphoreSlim</c> released before the
/// transaction committed. Two instances could therefore both read the same chain head, both
/// seal sequence number N, and only discover the collision when the unique index rejected one
/// of them - or worse, one could link a predecessor that another transaction later rolled
/// back. The gate below is held from the moment the chain head is read until the write is
/// committed, which is what makes the chain linear.
/// </para>
/// <para>
/// The lease is renewed while it is held, so the value only has to survive one renewal round
/// trip rather than the whole transaction. If the lease cannot be acquired before the caller's
/// timeout, the append fails closed: a governance write that cannot be sequenced is refused
/// rather than committed into a forked chain.
/// </para>
/// </summary>
public sealed class DistributedAuditChainGate : IAuditChainGate
{
    /// <summary>Key holding the chain lock. Prefixed by the store's configured key prefix.</summary>
    public const string LockKey = "audit:chain-lock";

    private readonly IDistributedStateStore _store;
    private readonly ILogger<DistributedAuditChainGate> _logger;
    private readonly DistributedStateOptions _options;

    public DistributedAuditChainGate(
        IDistributedStateStore store,
        IOptions<DistributedStateOptions> options,
        ILogger<DistributedAuditChainGate> logger)
        : this(store, options.Value, logger)
    {
    }

    public DistributedAuditChainGate(
        IDistributedStateStore store,
        DistributedStateOptions options,
        ILogger<DistributedAuditChainGate> logger)
    {
        _store = store;
        _options = options;
        _logger = logger;
    }

    public async Task<IAsyncDisposable> AcquireAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var leaseDuration = TimeSpan.FromSeconds(_options.AuditChainLeaseSeconds);
        var token = Guid.NewGuid().ToString("N");
        var deadline = DateTime.UtcNow + timeout;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            bool acquired;
            try
            {
                acquired = await _store.SetStringIfAbsentAsync(LockKey, token, leaseDuration, ct);
            }
            catch (DistributedStateUnavailableException)
            {
                // No shared store, no linear chain: refuse the append.
                throw;
            }

            if (acquired)
                return new Lease(_store, _logger, token, leaseDuration);

            if (DateTime.UtcNow >= deadline)
            {
                throw new DistributedStateUnavailableException(
                    $"Could not acquire the audit chain lock within {timeout.TotalSeconds:0.#}s. " +
                    "The append is refused so the chain cannot fork.");
            }

            await Task.Delay(Random.Shared.Next(15, 45), ct);
        }
    }

    private sealed class Lease : IAsyncDisposable
    {
        private readonly IDistributedStateStore _store;
        private readonly ILogger _logger;
        private readonly string _token;
        private readonly TimeSpan _leaseDuration;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _renewal;
        private int _disposed;

        public Lease(IDistributedStateStore store, ILogger logger, string token, TimeSpan leaseDuration)
        {
            _store = store;
            _logger = logger;
            _token = token;
            _leaseDuration = leaseDuration;
            _renewal = Task.Run(RenewAsync);
        }

        private async Task RenewAsync()
        {
            var interval = TimeSpan.FromMilliseconds(Math.Max(_leaseDuration.TotalMilliseconds / 3, 250));
            using var timer = new PeriodicTimer(interval);

            try
            {
                while (await timer.WaitForNextTickAsync(_cancellation.Token))
                {
                    var renewed = await _store.ExtendIfValueMatchesAsync(LockKey, _token, _leaseDuration, _cancellation.Token);
                    if (!renewed)
                    {
                        _logger.LogWarning(
                            "The audit chain lock lease was lost while held; another instance may now be writing the chain");
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Released normally.
            }
            catch (Exception ex)
            {
                // The lease lapses on its own; the writer that took over will renew it.
                _logger.LogWarning(ex, "Failed to renew the audit chain lock lease");
            }
        }

        /// <summary>
        /// Releases the lease. Idempotent: a lease released by a caller that then disposes it
        /// (a <c>finally</c> around an explicit release, an <c>await using</c> after a manual
        /// release) must not throw, because a throw here would mask whatever the caller was
        /// already unwinding.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _cancellation.CancelAsync();
            try
            {
                await _renewal;
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }

            try
            {
                await _store.DeleteIfValueMatchesAsync(LockKey, _token, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The lease expires on its own, so a failed release delays the next writer
                // rather than corrupting anything.
                _logger.LogWarning(ex, "Failed to release the audit chain lock; it will expire on its own");
            }
            finally
            {
                _cancellation.Dispose();
            }
        }
    }
}
