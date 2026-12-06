using AccessDesk.Domain.Common;

namespace AccessDesk.Application.Common.Outbox;

/// <summary>Knobs for the outbox processor and the readiness check that watches it.</summary>
public sealed class OutboxProcessingOptions
{
    public const string SectionName = "Outbox";

    /// <summary>How many messages one cycle claims. Claiming is per row, so keep this small.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How long to wait between cycles when the queue is empty.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a claimed message stays leased to one processor. Long enough for the slowest
    /// handler, short enough that a crashed processor's work is picked up promptly.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    public OutboxRetryPolicy RetryPolicy { get; set; } = OutboxRetryPolicy.Default;

    /// <summary>Age of the oldest undelivered message above which readiness reports degraded.</summary>
    public TimeSpan LagThreshold { get; set; } = TimeSpan.FromMinutes(5);
}
