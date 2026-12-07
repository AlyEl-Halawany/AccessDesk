using System.Threading.RateLimiting;
using AccessDesk.Application.Common.Interfaces;

namespace AccessDesk.Api.RateLimiting;

/// <summary>
/// A fixed-window limiter whose counter lives in shared state, so N API instances enforce one
/// budget instead of N budgets.
/// <para>
/// ASP.NET Core's <c>FixedWindowRateLimiter</c> keeps its counter in the process, which means
/// the configured limit is multiplied by the number of instances: five instances allow five
/// times the login attempts the policy says. Every permit here is one atomic increment against
/// the shared store, so the budget is the configured one no matter how many instances run.
/// </para>
/// <para>
/// <see cref="FailClosed"/> decides what happens when shared state cannot be reached. The
/// login and refresh policies fail closed, because unlimited credential guessing is not
/// recoverable; the global and write policies fail open, because they shed load rather than
/// protect a credential.
/// </para>
/// </summary>
public sealed class DistributedFixedWindowRateLimiter : RateLimiter
{
    private readonly IDistributedStateStore _store;
    private readonly IAccessDeskMetrics? _metrics;
    private readonly string _policy;
    private readonly string _key;
    private readonly int _permitLimit;
    private readonly TimeSpan _window;
    private readonly bool _failClosed;

    public DistributedFixedWindowRateLimiter(
        IDistributedStateStore store,
        string key,
        int permitLimit,
        TimeSpan window,
        bool failClosed,
        IAccessDeskMetrics? metrics = null,
        string policy = "unlabelled")
    {
        _store = store;
        _metrics = metrics;
        _policy = policy;
        _key = key;
        _permitLimit = permitLimit;
        _window = window;
        _failClosed = failClosed;
    }

    public override TimeSpan? IdleDuration => null;

    public override RateLimiterStatistics? GetStatistics() => null;

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
        => IncrementAsync(permitCount, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount, CancellationToken cancellationToken)
        => IncrementAsync(permitCount, cancellationToken);

    private async ValueTask<RateLimitLease> IncrementAsync(int permitCount, CancellationToken ct)
    {
        try
        {
            var permit = await _store.IncrementFixedWindowAsync(_key, _permitLimit, _window, ct);
            if (permit.IsPermitted)
                return DistributedRateLimitLease.Acquired(permit);

            _metrics?.RecordRateLimitRejection(_policy, "over_limit");
            return DistributedRateLimitLease.Refused(permit);
        }
        catch (DistributedStateUnavailableException)
        {
            // An outage that lets traffic through is still a decision worth counting: without
            // this series the failure mode reads as calm traffic.
            _metrics?.RecordRateLimitStoreOutage(_policy, _failClosed);

            if (_failClosed)
            {
                _metrics?.RecordRateLimitRejection(_policy, "store_unavailable");
                return DistributedRateLimitLease.Refused(TimeSpan.FromSeconds(30), "shared state unavailable; failing closed");
            }

            return DistributedRateLimitLease.Acquired();
        }
    }
}

/// <summary>The permit decision for one request, carrying the retry hint the middleware writes.</summary>
public sealed class DistributedRateLimitLease : RateLimitLease
{
    private static readonly string[] RetryAfterMetadata = [MetadataName.RetryAfter.Name];

    private readonly bool _isAcquired;
    private readonly TimeSpan _retryAfter;
    private readonly string? _reason;

    private DistributedRateLimitLease(bool isAcquired, TimeSpan retryAfter, string? reason)
    {
        _isAcquired = isAcquired;
        _retryAfter = retryAfter;
        _reason = reason;
    }

    public override bool IsAcquired => _isAcquired;

    public override IEnumerable<string> MetadataNames => _isAcquired ? [] : RetryAfterMetadata;

    public static DistributedRateLimitLease Acquired() => new(true, TimeSpan.Zero, null);

    public static DistributedRateLimitLease Acquired(FixedWindowPermit permit) => new(true, permit.RetryAfter, null);

    public static DistributedRateLimitLease Refused(FixedWindowPermit permit) => new(false, permit.RetryAfter, null);

    public static DistributedRateLimitLease Refused(TimeSpan retryAfter, string reason) => new(false, retryAfter, reason);

    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        if (!_isAcquired && metadataName == MetadataName.RetryAfter.Name)
        {
            metadata = _retryAfter;
            return true;
        }

        metadata = _reason;
        return false;
    }
}
