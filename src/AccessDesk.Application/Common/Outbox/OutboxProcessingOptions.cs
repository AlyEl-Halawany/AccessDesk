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

    /// <summary>
    /// Age of the oldest undelivered message above which readiness reports degraded. Delivery
    /// is late, but it is happening, and taking the instance out of rotation would not make it
    /// faster: the processor lives in this process.
    /// </summary>
    public TimeSpan LagThreshold { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Age above which readiness reports unhealthy. Past this point the honest reading is no
    /// longer "late" but "not being delivered", and the instance should stop advertising itself
    /// as ready until someone looks.
    /// </summary>
    public TimeSpan LagCriticalThreshold { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long after its last cycle a processor is presumed gone. The cycle interval is
    /// <see cref="PollInterval"/>, so this is deliberately several times longer: a slow batch is
    /// not a dead worker, and a worker that stopped mid-batch is.
    /// </summary>
    public TimeSpan ProcessorStaleAfter { get; set; } = TimeSpan.FromMinutes(2);
}
