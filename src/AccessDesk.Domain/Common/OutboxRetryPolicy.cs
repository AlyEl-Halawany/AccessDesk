namespace AccessDesk.Domain.Common;

/// <summary>
/// Retry policy for outbox delivery: how many attempts a message gets before it is
/// dead-lettered, and how long to wait between them. The delay doubles per failed
/// attempt and is capped so a poison message does not monopolize a processor while
/// still backing off far enough for a transient dependency to recover.
/// </summary>
public sealed record OutboxRetryPolicy
{
    /// <summary>Five attempts, 2s base delay, 5 minute cap: roughly 2s, 4s, 8s, 16s apart.</summary>
    public static readonly OutboxRetryPolicy Default = new(5, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5));

    public OutboxRetryPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        if (maxAttempts < 1)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts), maxAttempts, "At least one attempt is required.");
        if (baseDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(baseDelay), baseDelay, "The base delay must be positive.");
        if (maxDelay < baseDelay)
            throw new ArgumentOutOfRangeException(nameof(maxDelay), maxDelay, "The maximum delay cannot be shorter than the base delay.");

        MaxAttempts = maxAttempts;
        BaseDelay = baseDelay;
        MaxDelay = maxDelay;
    }

    public int MaxAttempts { get; }
    public TimeSpan BaseDelay { get; }
    public TimeSpan MaxDelay { get; }

    /// <summary>
    /// Delay after the given number of failed attempts: base * 2^(attempts-1), capped at
    /// <see cref="MaxDelay"/>. Attempt 1 waits the base delay, attempt 2 twice that, and so on.
    /// </summary>
    public TimeSpan DelayFor(int failedAttempts)
    {
        if (failedAttempts < 1)
            return TimeSpan.Zero;

        var exponent = Math.Min(failedAttempts - 1, 30);
        var scaled = BaseDelay.Ticks * Math.Pow(2, exponent);
        return TimeSpan.FromTicks((long)Math.Min(scaled, MaxDelay.Ticks));
    }
}
