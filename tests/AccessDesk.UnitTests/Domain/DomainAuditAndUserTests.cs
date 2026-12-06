using FluentAssertions;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Exceptions;

namespace AccessDesk.UnitTests.Domain;

public class DomainAuditAndUserTests
{
    [Fact]
    public void AccessRequest_Create_EnforcesValidationInvariants()
    {
        var actShort = () => AccessRequest.Create(1, 2, AccessLevel.Read, "short", 10);
        var actDays = () => AccessRequest.Create(1, 2, AccessLevel.Read, "Valid justification exceeding twenty chars", 400);

        actShort.Should().Throw<DomainException>();
        actDays.Should().Throw<DomainException>();
    }

    [Fact]
    public void AccessRequest_SelfApproval_ThrowsDomainAuthorizationException()
    {
        var req = AccessRequest.Create(10, 2, AccessLevel.Write, "Valid justification exceeding twenty chars", 14);

        var actMgr = () => req.ApproveByManager(10);
        actMgr.Should().Throw<DomainAuthorizationException>();

        req.ApproveByManager(20);
        var actOwner = () => req.ApproveByOwner(10);
        actOwner.Should().Throw<DomainAuthorizationException>();
    }

    [Fact]
    public void AccessRequest_StateTransitions_RaiseExpectedDomainEvents()
    {
        var req = AccessRequest.Create(10, 2, AccessLevel.Write, "Valid justification exceeding twenty chars", 14);
        req.RecordSubmissionEvent();
        req.ApproveByManager(20);
        req.ApproveByOwner(30);
        req.Expire();

        req.DomainEvents.Should().ContainItemsAssignableTo<IDomainEvent>();
        req.DomainEvents.OfType<RequestSubmittedEvent>().Should().HaveCount(1);
        req.DomainEvents.OfType<RequestApprovedEvent>().Should().HaveCount(2);
        req.DomainEvents.OfType<AccessExpiredEvent>().Should().HaveCount(1);
    }

    [Fact]
    public void ApplicationUser_Deactivate_IncrementsTokenVersionAndRaisesLeaverEvent()
    {
        var user = new ApplicationUser { Id = 42, FirstName = "Dana", LastName = "Ops", TokenVersion = 1 };

        user.Deactivate(processedByUserId: 1, revokedAccessCount: 2, revokedTokenCount: 3);

        user.IsActive.Should().BeFalse();
        user.TokenVersion.Should().Be(2);
        user.DomainEvents.OfType<LeaverProcessedEvent>().Should().ContainSingle(e =>
            e.UserId == 42 && e.RevokedAccessCount == 2 && e.RevokedTokenCount == 3);
    }

    [Fact]
    public void AuditLog_SealChain_DetectsAnyPayloadModification()
    {
        var first = AuditLog.Create(AuditActions.RequestSubmitted, EntityTypes.AccessRequest, 1, actorId: 4, details: "original");
        first.SealChain(1, AuditLog.GenesisHash);

        var second = AuditLog.Create(AuditActions.RequestApprovedByManager, EntityTypes.AccessRequest, 1, actorId: 2, details: "approved");
        second.SealChain(2, first.RecordHash);

        first.ComputeHash().Should().Be(first.RecordHash);
        second.PreviousHash.Should().Be(first.RecordHash);
        second.ComputeHash().Should().Be(second.RecordHash);

        // Simulate tampering with details after sealing
        first.Details = "tampered";
        first.ComputeHash().Should().NotBe(first.RecordHash);
    }

    [Fact]
    public void AuditLog_ComputeHash_KeepsFieldBoundariesDistinct()
    {
        // The two records below are the same string under the old pipe-joined format: moving
        // the boundary between OldValues and NewValues leaves the joined payload identical.
        // That is what let a '|' inside a free-text value shift field boundaries. The current
        // format length-prefixes each field, so the two payloads stay distinct.
        var first = AuditLog.Create(AuditActions.RequestRejected, EntityTypes.AccessRequest, 1, actorId: 2, oldValues: "x|y", newValues: "z");
        var second = AuditLog.Create(AuditActions.RequestRejected, EntityTypes.AccessRequest, 1, actorId: 2, oldValues: "x", newValues: "y|z");
        second.Timestamp = first.Timestamp;

        first.SealChain(1, AuditLog.GenesisHash);
        second.SealChain(1, AuditLog.GenesisHash);

        first.ComputeLegacyHash().Should().Be(second.ComputeLegacyHash());
        first.ComputeHash().Should().NotBe(second.ComputeHash());
    }

    [Fact]
    public void AuditLog_ComputeHash_MatchesAfterSqlServerUnspecifiedKindRoundTrip()
    {
        var log = AuditLog.Create(AuditActions.RequestSubmitted, EntityTypes.AccessRequest, 1, actorId: 4, details: "sql");
        log.SealChain(1, AuditLog.GenesisHash);

        // SQL Server datetime2 materializes DateTime with DateTimeKind.Unspecified
        log.Timestamp = DateTime.SpecifyKind(log.Timestamp, DateTimeKind.Unspecified);

        log.ComputeHash().Should().Be(log.RecordHash);
    }

    [Fact]
    public void AccessReviewItem_Confirm_WhenActorIsTheRequester_Throws()
    {
        var item = new AccessReviewItem
        {
            AccessRequestId = 1,
            ReviewerId = 7,
            AccessRequest = AccessRequest.Create(7, 1, AccessLevel.Read, "Valid justification for the review test.", 30)
        };

        var act = () => item.Confirm("still needed", actingUserId: 7);

        act.Should().Throw<DomainAuthorizationException>();
        item.Decision.Should().BeNull();
    }
}
