namespace AccessDesk.IntegrationTests;

/// <summary>
/// A clock the test moves.
///
/// The outbox stamps <c>NextAttemptAt</c> from the clock it is handed. A test that freezes time
/// has to give the writer the same clock, otherwise the row is stamped with the real wall clock,
/// is never due in the test's world, and the processor correctly claims nothing. That is what
/// happened to the outbox and SCIM suites: they froze time at a fixed date and the enqueue path
/// read <see cref="DateTime.UtcNow"/>, so the day the real clock passed that date the tests
/// stopped being about the code and started being about the calendar.
/// </summary>
public sealed class TestClock(Func<DateTime> utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow()
        => new(DateTime.SpecifyKind(utcNow(), DateTimeKind.Utc), TimeSpan.Zero);
}
