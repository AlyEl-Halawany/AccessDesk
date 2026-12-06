using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AccessDesk.Application.AccessRequests.Commands;
using AccessDesk.Application.Authorization;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AppEntity = AccessDesk.Domain.Entities.Application;

namespace AccessDesk.UnitTests.Application;

public class ApprovalHandlerTests
{
    private readonly Mock<IAccessRequestRepository> _requests = new();
    private readonly Mock<IAuditLogRepository> _auditLogs = new();
    private readonly Mock<INotificationRepository> _notifications = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ICorrelationContext> _correlation = new();

    // The real engine and the real rule book: these handlers no longer carry authorization
    // logic of their own, so the tests exercise the same rules the running system uses.
    private readonly AccessAuthorization _authorization = new(AccessPolicyCatalog.Default);

    private static AccessPrincipal Approver(int id, params string[] roles) => new(id, roles);

    public ApprovalHandlerTests()
    {
        _correlation.Setup(c => c.CorrelationId).Returns("test-corr-id");
        _unitOfWork
            .Setup(u => u.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task>, CancellationToken>((op, ct) => op(ct));
    }

    private static AccessRequest BuildRequest(int requesterId = 10, int managerId = 20, int ownerId = 30) => new()
    {
        RequesterId = requesterId,
        Requester = new ApplicationUser { Id = requesterId, ManagerId = managerId, FirstName = "Charlie", LastName = "Dev" },
        ApplicationId = 5,
        Application = new AppEntity { Name = "GitHub", OwnerId = ownerId },
        RequestedLevel = AccessLevel.Write,
        Justification = "Need write access for sprint tasks.",
        DurationDays = 30,
        Status = RequestStatus.PendingManager
    };

    [Fact]
    public async Task Approve_WhenCallerIsNotRequesterManager_ReturnsFailure()
    {
        var req = BuildRequest(requesterId: 10, managerId: 20);
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new ApproveRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<ApproveRequestHandler>.Instance);
        var result = await handler.Handle(new ApproveRequestCommand(1, Approver(999, Roles.Manager)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not the manager");
    }

    [Fact]
    public async Task Approve_WhenRequesterTriesSelfApproval_ReturnsFailure()
    {
        var req = BuildRequest(requesterId: 10, managerId: 10, ownerId: 10);
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new ApproveRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<ApproveRequestHandler>.Instance);
        var result = await handler.Handle(new ApproveRequestCommand(1, Approver(10, Roles.Manager)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Self-approval");
    }

    [Fact]
    public async Task Approve_WhenManagerApproves_TransitionsAndNotifiesRequester()
    {
        var req = BuildRequest(requesterId: 10, managerId: 20);
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new ApproveRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<ApproveRequestHandler>.Instance);
        var result = await handler.Handle(new ApproveRequestCommand(1, Approver(20, Roles.Manager)), CancellationToken.None);

        result.Success.Should().BeTrue();
        req.Status.Should().Be(RequestStatus.PendingOwner);
        _auditLogs.Verify(a => a.AddAsync(It.Is<AuditLog>(l => l.Action == AuditActions.RequestApprovedByManager), It.IsAny<CancellationToken>()), Times.Once);
        _notifications.Verify(n => n.AddAsync(It.Is<Notification>(x => x.RecipientId == 10), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Approve_WithNote_StoresTheNoteOnTheAuditRecord()
    {
        var req = BuildRequest(requesterId: 10, managerId: 20);
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new ApproveRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<ApproveRequestHandler>.Instance);
        var result = await handler.Handle(
            new ApproveRequestCommand(1, Approver(20, Roles.Manager), Note: "  Approved for the Q4 migration.  "), CancellationToken.None);

        result.Success.Should().BeTrue();
        _auditLogs.Verify(a => a.AddAsync(
            It.Is<AuditLog>(l => l.Details != null && l.Details.Contains("Approved for the Q4 migration.")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reject_WhenOwnerRejectsWithReason_TransitionsAndNotifies()
    {
        var req = BuildRequest(requesterId: 10, managerId: 20, ownerId: 30);
        req.ApproveByManager(20);
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new RejectRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<RejectRequestHandler>.Instance);
        var result = await handler.Handle(new RejectRequestCommand(1, Approver(30, Roles.AppOwner), Reason: "Access not needed"), CancellationToken.None);

        result.Success.Should().BeTrue();
        req.Status.Should().Be(RequestStatus.Rejected);
        _auditLogs.Verify(a => a.AddAsync(It.Is<AuditLog>(l => l.Action == AuditActions.RequestRejected), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cancel_WhenCalledByDifferentUser_ReturnsFailure()
    {
        var req = BuildRequest(requesterId: 10);
        _requests.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new CancelRequestHandler(
            _requests.Object, _auditLogs.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<CancelRequestHandler>.Instance);
        var result = await handler.Handle(new CancelRequestCommand(1, Approver(999, Roles.Employee)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("only cancel your own");
    }

    [Fact]
    public async Task Approve_WhenCallerIsBothManagerAndOwner_CompletesOwnerStep()
    {
        // The same person manages the requester and owns the application. Once the manager
        // step is done the request sits in PendingOwner, and this caller must be able to
        // finish the owner approval instead of being pinned to the manager step.
        var req = BuildRequest(requesterId: 10, managerId: 20, ownerId: 20);
        req.ApproveByManager(20);
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new ApproveRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<ApproveRequestHandler>.Instance);
        var result = await handler.Handle(
            new ApproveRequestCommand(1, Approver(20, Roles.Manager, Roles.AppOwner)), CancellationToken.None);

        result.Success.Should().BeTrue();
        req.Status.Should().Be(RequestStatus.Approved);
        req.OwnerApproverId.Should().Be(20);
        _auditLogs.Verify(a => a.AddAsync(It.Is<AuditLog>(l => l.Action == AuditActions.RequestApprovedByOwner), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Approve_WhenRequestIsNotAwaitingApproval_ReturnsFailure()
    {
        var req = BuildRequest(requesterId: 10, managerId: 20);
        req.FlagForSodReview("SoD conflict");
        _requests.Setup(r => r.GetByIdWithDetailsAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(req);

        var handler = new ApproveRequestHandler(
            _requests.Object, _auditLogs.Object, _notifications.Object, _unitOfWork.Object, _correlation.Object, _authorization, NullLogger<ApproveRequestHandler>.Instance);
        var result = await handler.Handle(new ApproveRequestCommand(1, Approver(20, Roles.Manager)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not awaiting approval");
    }
}
