using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AccessDesk.Application.AccessRequests.Commands;
using AccessDesk.Application.Common.Events;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Constants;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Events;
using AccessDesk.Domain.Interfaces;
using AppEntity = AccessDesk.Domain.Entities.Application;

namespace AccessDesk.UnitTests.Application;

public class SubmitAccessRequestHandlerTests
{
    private readonly Mock<IAccessRequestRepository> _requests = new();
    private readonly Mock<IApplicationRepository> _applications = new();
    private readonly Mock<ISodConflictRepository> _sodConflicts = new();
    private readonly Mock<IAuditLogRepository> _auditLogs = new();
    private readonly Mock<INotificationRepository> _notifications = new();
    private readonly Mock<IUserDirectory> _userDirectory = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<ICorrelationContext> _correlation = new();
    private readonly Mock<IDomainEventDispatcher> _domainEventDispatcher = new();

    public SubmitAccessRequestHandlerTests()
    {
        _correlation.Setup(c => c.CorrelationId).Returns("test-corr-id");
        _userDirectory
            .Setup(u => u.GetUserIdsInRoleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<int>());
        _unitOfWork
            .Setup(u => u.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task>, CancellationToken>((op, ct) => op(ct));
    }

    private SubmitAccessRequestHandler CreateHandler() => new(
        _requests.Object,
        _applications.Object,
        _sodConflicts.Object,
        _auditLogs.Object,
        _notifications.Object,
        _userDirectory.Object,
        _unitOfWork.Object,
        _correlation.Object,
        _domainEventDispatcher.Object,
        NullLogger<SubmitAccessRequestHandler>.Instance);

    [Fact]
    public async Task Handle_WhenApplicationNotFound_ReturnsFailure()
    {
        _applications.Setup(a => a.GetByIdAsync(99, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AppEntity?)null);

        var cmd = new SubmitAccessRequestCommand(1, 99, AccessLevel.Read, "Valid justification for testing.", 30);
        var result = await CreateHandler().Handle(cmd, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task Handle_WhenBlockingSodConflictExists_BlocksAndLogsAudit()
    {
        _applications.Setup(a => a.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppEntity { Name = "Payroll", IsActive = true });

        _sodConflicts.Setup(s => s.FindConflictsForRequestAsync(1, 1, AccessLevel.Admin, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new SodConflict
                {
                    Description = "Cannot hold Payroll Admin and Audit Admin simultaneously",
                    IsBlocking = true
                }
            });

        var cmd = new SubmitAccessRequestCommand(1, 1, AccessLevel.Admin, "Need admin access to payroll for Q4.", 30);
        var result = await CreateHandler().Handle(cmd, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.HasSodConflict.Should().BeTrue();
        _requests.Verify(r => r.AddAsync(It.IsAny<AccessRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _auditLogs.Verify(a => a.AddAsync(
            It.Is<AuditLog>(l => l.Action == AuditActions.RequestBlockedBySoD && l.Outcome == AuditOutcomes.Blocked),
            It.IsAny<CancellationToken>()), Times.Once);
        _domainEventDispatcher.Verify(p => p.DispatchAsync(It.IsAny<SodConflictDetectedEvent>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_WhenNonBlockingSodConflictExists_FlagsRequestForReview()
    {
        _applications.Setup(a => a.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppEntity { Name = "Payroll", IsActive = true });

        _sodConflicts.Setup(s => s.FindConflictsForRequestAsync(1, 1, AccessLevel.Admin, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new SodConflict { Description = "SoD warning", IsBlocking = false }
            });

        AccessRequest? saved = null;
        _requests.Setup(r => r.AddAsync(It.IsAny<AccessRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AccessRequest, CancellationToken>((req, _) => saved = req);

        var cmd = new SubmitAccessRequestCommand(1, 1, AccessLevel.Admin, "Need admin access to payroll for Q4.", 30);
        var result = await CreateHandler().Handle(cmd, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.HasSodConflict.Should().BeTrue();
        saved.Should().NotBeNull();
        saved!.Status.Should().Be(RequestStatus.FlaggedForReview);
        saved.HasSodConflict.Should().BeTrue();
        saved.DomainEvents.Should().Contain(e => e is RequestSubmittedEvent);
        saved.DomainEvents.Should().Contain(e => e is SodConflictDetectedEvent);
    }

    [Fact]
    public async Task Handle_WhenRequestIsSubmitted_NotifiesTheRequestersManager()
    {
        _applications.Setup(a => a.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppEntity { Name = "Payroll", IsActive = true });
        _sodConflicts.Setup(s => s.FindConflictsForRequestAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<AccessLevel>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SodConflict>());

        AccessRequest? saved = null;
        _requests.Setup(r => r.AddAsync(It.IsAny<AccessRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AccessRequest, CancellationToken>((req, _) =>
            {
                req.Requester = new ApplicationUser { Id = 1, ManagerId = 20, FirstName = "Charlie", LastName = "Dev" };
                saved = req;
            });
        _requests.Setup(r => r.GetByIdWithDetailsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => saved);

        var cmd = new SubmitAccessRequestCommand(1, 1, AccessLevel.Read, "Need read access for the audit task.", 30);
        var result = await CreateHandler().Handle(cmd, CancellationToken.None);

        result.Success.Should().BeTrue();
        _notifications.Verify(n => n.AddAsync(
            It.Is<Notification>(x => x.RecipientId == 20 && x.Type == NotificationType.RequestSubmitted),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_WhenRequestIsFlaggedForReview_NotifiesSecurityAdmins()
    {
        _applications.Setup(a => a.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppEntity { Name = "Payroll", IsActive = true });
        _sodConflicts.Setup(s => s.FindConflictsForRequestAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<AccessLevel>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SodConflict { Description = "SoD warning", IsBlocking = false } });
        _userDirectory
            .Setup(u => u.GetUserIdsInRoleAsync(Roles.SecurityAdmin, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { 99 });

        AccessRequest? saved = null;
        _requests.Setup(r => r.AddAsync(It.IsAny<AccessRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AccessRequest, CancellationToken>((req, _) =>
            {
                req.Requester = new ApplicationUser { Id = 1, ManagerId = 20, FirstName = "Charlie", LastName = "Dev" };
                saved = req;
            });
        _requests.Setup(r => r.GetByIdWithDetailsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => saved);

        var cmd = new SubmitAccessRequestCommand(1, 1, AccessLevel.Admin, "Need admin access to payroll for Q4.", 30);
        var result = await CreateHandler().Handle(cmd, CancellationToken.None);

        result.Success.Should().BeTrue();
        _notifications.Verify(n => n.AddAsync(
            It.Is<Notification>(x => x.RecipientId == 99 && x.Type == NotificationType.RequestSubmitted),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Too short", 30, false)]
    [InlineData("Valid justification with more than twenty characters.", 0, false)]
    [InlineData("Valid justification with more than twenty characters.", 400, false)]
    [InlineData("Valid justification with more than twenty characters.", 90, true)]
    public void Validator_EnforcesJustificationAndDurationRules(string justification, int days, bool expectedValid)
    {
        var validator = new SubmitAccessRequestValidator();
        var cmd = new SubmitAccessRequestCommand(1, 1, AccessLevel.Read, justification, days);

        var result = validator.Validate(cmd);

        result.IsValid.Should().Be(expectedValid);
    }
}
