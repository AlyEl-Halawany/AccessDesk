using FluentAssertions;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;

namespace AccessDesk.UnitTests.Domain;

public class OutboxMessageTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private static OutboxMessage NewMessage() =>
        OutboxMessage.Create("RequestSubmitted", "{\"requestId\":1}", Now, Now);

    [Fact]
    public void Create_StartsPendingAndImmediatelyClaimable()
    {
        var message = NewMessage();

        message.Status.Should().Be(OutboxMessageStatus.Pending);
        message.AttemptCount.Should().Be(0);
        message.NextAttemptAt.Should().Be(Now);
        message.CanBeClaimed(Now).Should().BeTrue();
    }

    [Fact]
    public void Create_RejectsBlankEventType()
    {
        var act = () => OutboxMessage.Create("  ", "{}", Now, Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Replay_ResetsEveryFieldTheClaimQueryReads()
    {
        var message = NewMessage();
        var policy = new OutboxRetryPolicy(2, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5));

        message.TryClaim("processor-a", Now, Lease).Should().BeTrue();
        message.MarkAttemptFailed("boom", Now, policy);
        message.TryClaim("processor-a", Now.AddMinutes(1), Lease).Should().BeTrue();
        message.MarkAttemptFailed("boom", Now.AddMinutes(1), policy);
        message.IsDeadLettered.Should().BeTrue();

        message.Replay(Now.AddMinutes(5)).Should().BeTrue();

        message.Status.Should().Be(OutboxMessageStatus.Pending);
        message.AttemptCount.Should().Be(0);
        message.NextAttemptAt.Should().Be(Now.AddMinutes(5));
        message.LockedBy.Should().BeNull();
        message.LockedUntil.Should().BeNull();
        message.LastError.Should().BeNull();
        message.DeadLetteredAt.Should().BeNull();
        message.CanBeClaimed(Now.AddMinutes(5)).Should().BeTrue("the processor has to be able to take it back");
    }

    [Fact]
    public void Replay_RefusesAMessageThatIsNotDeadLettered()
    {
        var message = NewMessage();

        message.Replay(Now.AddMinutes(1)).Should().BeFalse("a pending message is already in flight");

        message.Status.Should().Be(OutboxMessageStatus.Pending);
        message.NextAttemptAt.Should().Be(Now, "a refused replay changes nothing");

        message.TryClaim("processor-a", Now, Lease).Should().BeTrue();
        message.MarkProcessed(Now);
        message.Replay(Now.AddMinutes(1)).Should().BeFalse("a delivered message must not be redelivered");
        message.Status.Should().Be(OutboxMessageStatus.Processed);
    }

    [Fact]
    public void TryClaim_LeasesTheMessageToTheFirstProcessorOnly()
    {
        var message = NewMessage();

        message.TryClaim("processor-a", Now, Lease).Should().BeTrue();
        message.LockedBy.Should().Be("processor-a");
        message.LockedUntil.Should().Be(Now.Add(Lease));

        // A second processor reading the same row while the lease is live must not take it.
        message.TryClaim("processor-b", Now.AddSeconds(5), Lease).Should().BeFalse();
        message.LockedBy.Should().Be("processor-a");
    }

    [Fact]
    public void TryClaim_SucceedsAgainOnceTheLeaseExpires()
    {
        var message = NewMessage();
        message.TryClaim("processor-a", Now, Lease);

        message.TryClaim("processor-b", Now.Add(Lease).AddSeconds(1), Lease).Should().BeTrue();
        message.LockedBy.Should().Be("processor-b");
    }

    [Fact]
    public void MarkProcessed_ClearsTheLeaseAndIsTerminal()
    {
        var message = NewMessage();
        message.TryClaim("processor-a", Now, Lease);

        message.MarkProcessed(Now.AddSeconds(1));

        message.Status.Should().Be(OutboxMessageStatus.Processed);
        message.ProcessedAt.Should().Be(Now.AddSeconds(1));
        message.LockedBy.Should().BeNull();
        message.LockedUntil.Should().BeNull();
        message.CanBeClaimed(Now.AddHours(1)).Should().BeFalse();
    }

    [Fact]
    public void MarkProcessed_KeepsTheFirstTimestampWhenAppliedTwice()
    {
        var message = NewMessage();

        message.MarkProcessed(Now.AddSeconds(1));
        message.MarkProcessed(Now.AddMinutes(5));

        message.ProcessedAt.Should().Be(Now.AddSeconds(1));
    }

    [Fact]
    public void MarkAttemptFailed_BacksOffExponentiallyBeforeTheNextAttempt()
    {
        var policy = new OutboxRetryPolicy(maxAttempts: 5, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5));
        var message = NewMessage();
        message.TryClaim("processor-a", Now, Lease);

        message.MarkAttemptFailed("smtp timed out", Now, policy);

        message.Status.Should().Be(OutboxMessageStatus.Pending);
        message.AttemptCount.Should().Be(1);
        message.LastError.Should().Be("smtp timed out");
        message.NextAttemptAt.Should().Be(Now.AddSeconds(2));
        message.LockedBy.Should().BeNull();
        message.CanBeClaimed(Now.AddSeconds(1)).Should().BeFalse();
        message.CanBeClaimed(Now.AddSeconds(2)).Should().BeTrue();

        message.TryClaim("processor-a", Now.AddSeconds(2), Lease);
        message.MarkAttemptFailed("smtp timed out", Now.AddSeconds(2), policy);
        message.NextAttemptAt.Should().Be(Now.AddSeconds(2).AddSeconds(4));

        message.TryClaim("processor-a", Now.AddSeconds(6), Lease);
        message.MarkAttemptFailed("smtp timed out", Now.AddSeconds(6), policy);
        message.NextAttemptAt.Should().Be(Now.AddSeconds(6).AddSeconds(8));
    }

    [Fact]
    public void MarkAttemptFailed_DeadLettersOnTheLastConfiguredAttempt()
    {
        var policy = new OutboxRetryPolicy(maxAttempts: 3, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        var message = NewMessage();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var at = Now.AddMinutes(attempt);
            message.TryClaim("processor-a", at, Lease);
            message.MarkAttemptFailed("poison", at, policy);
        }

        message.Status.Should().Be(OutboxMessageStatus.DeadLettered);
        message.AttemptCount.Should().Be(3);
        message.DeadLetteredAt.Should().Be(Now.AddMinutes(3));
        message.IsDeadLettered.Should().BeTrue();

        // Dead letters are terminal: no amount of time makes them claimable again.
        message.CanBeClaimed(Now.AddDays(30)).Should().BeFalse();
    }

    [Fact]
    public void MarkAttemptFailed_TruncatesLongErrorsToTheColumnLength()
    {
        var message = NewMessage();
        message.TryClaim("processor-a", Now, Lease);

        message.MarkAttemptFailed(new string('x', OutboxMessage.MaxErrorLength + 500), Now, OutboxRetryPolicy.Default);

        message.LastError.Should().HaveLength(OutboxMessage.MaxErrorLength);
    }

    [Fact]
    public void ReleaseLease_ReturnsTheMessageToTheQueueWithoutCountingAnAttempt()
    {
        var message = NewMessage();
        message.TryClaim("processor-a", Now, Lease);

        message.ReleaseLease();

        message.LockedBy.Should().BeNull();
        message.AttemptCount.Should().Be(0);
        message.CanBeClaimed(Now).Should().BeTrue();
    }

    [Fact]
    public void RetryPolicy_CapsTheDelayAtTheMaximum()
    {
        var policy = new OutboxRetryPolicy(maxAttempts: 10, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));

        policy.DelayFor(1).Should().Be(TimeSpan.FromSeconds(1));
        policy.DelayFor(2).Should().Be(TimeSpan.FromSeconds(2));
        policy.DelayFor(3).Should().Be(TimeSpan.FromSeconds(4));
        policy.DelayFor(4).Should().Be(TimeSpan.FromSeconds(8));
        policy.DelayFor(5).Should().Be(TimeSpan.FromSeconds(10));
        policy.DelayFor(9).Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void RetryPolicy_RejectsImpossibleSettings()
    {
        var tooFewAttempts = () => new OutboxRetryPolicy(0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        var negativeDelay = () => new OutboxRetryPolicy(3, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        var invertedCap = () => new OutboxRetryPolicy(3, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));

        tooFewAttempts.Should().Throw<ArgumentOutOfRangeException>();
        negativeDelay.Should().Throw<ArgumentOutOfRangeException>();
        invertedCap.Should().Throw<ArgumentOutOfRangeException>();
    }
}
