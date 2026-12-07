using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;
using AccessDesk.Domain.Interfaces;
using AccessDesk.Infrastructure.BackgroundServices;

namespace AccessDesk.UnitTests.Application.Expiry;

/// <summary>
/// The expiry worker's decisions, with the claim modelled the way the database implements it:
/// one atomic compare-and-set per grant, and a live claim hides the grant from every other
/// worker. The SQL behind the claim is exercised against a real relational engine in
/// <c>ExpiryClaimTransactionTests</c> and against SQL Server in the multi-instance suite.
/// </summary>
public class AccessExpiryServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>Two workers, one set of grants, the same atomicity a conditional UPDATE gives.</summary>
    private sealed class FakeExpiryStore : IAccessRequestExpiryStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, (string Worker, DateTime Until)> _claims = [];
        private readonly HashSet<int> _notApproved = [];

        public List<(int RequestId, string Worker)> Released { get; } = [];

        public void MarkNotApproved(int requestId)
        {
            lock (_gate) _notApproved.Add(requestId);
        }

        public Task<bool> TryClaimAsync(int requestId, string workerId, DateTime now, TimeSpan lease, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_notApproved.Contains(requestId))
                    return Task.FromResult(false);

                if (_claims.TryGetValue(requestId, out var existing) && existing.Until > now)
                    return Task.FromResult(false);

                _claims[requestId] = (workerId, now.Add(lease));
                return Task.FromResult(true);
            }
        }

        public Task ReleaseAsync(int requestId, string workerId, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_claims.TryGetValue(requestId, out var existing) && existing.Worker == workerId)
                {
                    _claims.Remove(requestId);
                    Released.Add((requestId, workerId));
                }

                return Task.CompletedTask;
            }
        }
    }

    private sealed class Harness
    {
        public FakeExpiryStore Claims { get; } = new();
        public List<AuditLog> AuditRows { get; } = [];
        public List<Notification> Notifications { get; } = [];
        public Dictionary<int, AccessRequest> Requests { get; } = [];

        /// <summary>
        /// When true the repository hands back a fresh copy on every read, which is what a new
        /// DbContext sees after a rolled-back attempt. The other tests read the canonical row so
        /// they can assert on the state the worker left behind.
        /// </summary>
        public bool ReturnFreshCopies { get; set; }

        public AccessExpiryService Worker { get; }
        public ExpiryWorkerState State { get; } = new();
        private readonly IServiceScopeFactory _scopeFactory;

        public Harness(Func<int, Exception?>? saveFailure = null)
        {
            var requests = Mock.Of<IAccessRequestRepository>();
            Mock.Get(requests)
                .Setup(r => r.GetExpiredApprovedRequestsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Requests.Values.ToList());
            Mock.Get(requests)
                .Setup(r => r.GetByIdWithDetailsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int id, CancellationToken _) =>
                {
                    var stored = Requests.GetValueOrDefault(id);
                    if (stored is null)
                        return null;

                    return ReturnFreshCopies ? Clone(stored) : stored;
                });

            var audits = new Mock<IAuditLogRepository>();
            audits.Setup(a => a.AddAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>()))
                .Callback((AuditLog log, CancellationToken _) => AuditRows.Add(log))
                .Returns(Task.CompletedTask);

            var notifications = new Mock<INotificationRepository>();
            notifications.Setup(n => n.AddAsync(It.IsAny<Notification>(), It.IsAny<CancellationToken>()))
                .Callback((Notification notification, CancellationToken _) => Notifications.Add(notification))
                .Returns(Task.CompletedTask);

            var unitOfWork = new Mock<IUnitOfWork>();
            unitOfWork
                .Setup(u => u.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
                .Returns((Func<CancellationToken, Task> operation, CancellationToken ct) => operation(ct));
            unitOfWork
                .Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    var failure = saveFailure?.Invoke(0);
                    return failure is null ? Task.FromResult(0) : Task.FromException<int>(failure);
                });

            var services = new ServiceCollection();
            services.AddSingleton(requests);
            services.AddSingleton<IAccessRequestExpiryStore>(Claims);
            services.AddSingleton(audits.Object);
            services.AddSingleton(notifications.Object);
            services.AddSingleton(unitOfWork.Object);
            var provider = services.BuildServiceProvider();
            _scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            Worker = new AccessExpiryService(
                _scopeFactory,
                State,
                Mock.Of<IAccessDeskMetrics>(),
                NullLogger<AccessExpiryService>.Instance,
                () => Now);
        }

        /// <summary>A second instance's worker over the same database and the same claims.</summary>
        public AccessExpiryService CreateWorker() => new(
            _scopeFactory,
            State,
            Mock.Of<IAccessDeskMetrics>(),
            NullLogger<AccessExpiryService>.Instance,
            () => Now);

        private static AccessRequest Clone(AccessRequest source) =>
            (AccessRequest)typeof(AccessRequest)
                .GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(source, null)!;

        /// <summary>An approved grant whose time has run out.</summary>
        public AccessRequest AddExpiredGrant(int id, DateTime? grantedAt = null)
        {
            var request = AccessRequest.Create(
                requesterId: 4,
                applicationId: 1,
                AccessLevel.Read,
                "A grant that has already run out of its window.",
                durationDays: 1);
            request.ApproveByManager(2);
            request.ApproveByOwner(3);

            // Granted ten days ago with a one-day duration: expired.
            request.AccessGrantedAt = grantedAt ?? Now.AddDays(-10);

            typeof(AccessRequest).GetProperty(nameof(AccessRequest.Id))!.SetValue(request, id);
            Requests[id] = request;
            return request;
        }
    }

    [Fact]
    public async Task A_grant_expires_once_and_writes_one_audit_row_and_one_notification()
    {
        var harness = new Harness();
        harness.AddExpiredGrant(11);

        await harness.Worker.RunCycleAsync();

        harness.Requests[11].Status.Should().Be(RequestStatus.Expired);
        harness.AuditRows.Should().ContainSingle(row => row.Action == "AccessRequest.Expired");
        harness.Notifications.Should().ContainSingle();
        harness.State.LastBatchExpiredCount.Should().Be(1);
        harness.State.LastBatchDeadLetterCount.Should().Be(0);
    }

    [Fact]
    public async Task Two_workers_running_at_once_expire_the_grant_once_between_them()
    {
        var harness = new Harness();
        harness.AddExpiredGrant(12);
        harness.AddExpiredGrant(13);

        // Two instances, each with its own worker, sharing one database and one set of claims.
        var second = harness.CreateWorker();

        await Task.WhenAll(harness.Worker.RunCycleAsync(), second.RunCycleAsync());

        harness.Requests.Values.Should().OnlyContain(r => r.Status == RequestStatus.Expired);
        harness.AuditRows.Count(row => row.Action == "AccessRequest.Expired")
            .Should().Be(2, "one per grant, and never two for the same grant");
        harness.Notifications.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_grant_that_left_the_approved_state_is_skipped_not_dead_lettered()
    {
        var harness = new Harness();
        var grant = harness.AddExpiredGrant(14);
        grant.Cancel();
        harness.Claims.MarkNotApproved(14);

        await harness.Worker.RunCycleAsync();

        harness.AuditRows.Should().BeEmpty("a cancelled request is not expired");
        harness.State.LastBatchDeadLetterCount.Should().Be(0, "losing the race is not an expiry failure");
        harness.State.LastBatchSkippedCount.Should().Be(1);
    }

    [Fact]
    public async Task A_grant_that_is_still_in_its_window_is_left_alone()
    {
        var harness = new Harness();
        var grant = harness.AddExpiredGrant(15);
        grant.DurationDays = 30;

        await harness.Worker.RunCycleAsync();

        harness.Requests[15].Status.Should().Be(RequestStatus.Approved);
        harness.AuditRows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_grant_that_cannot_be_expired_releases_its_claim_so_the_next_cycle_retries_it()
    {
        var harness = new Harness(_ => new InvalidOperationException("the database went away"));
        harness.AddExpiredGrant(16);
        harness.ReturnFreshCopies = true;

        await harness.Worker.RunCycleAsync();

        harness.State.LastBatchDeadLetterCount.Should().Be(1);
        harness.Claims.Released.Should().Contain((16, harness.Worker.WorkerId),
            "a grant the worker gave up on must not stay claimed until the lease lapses");
    }

}
