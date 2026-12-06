using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Common;
using AccessDesk.Domain.Entities;
using AccessDesk.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AccessDesk.IntegrationTests.MultiInstance;

/// <summary>
/// The audit chain under two instances writing at the same time.
/// <para>
/// This is the case the old process-local <c>SemaphoreSlim</c> could not survive. Two
/// instances, each with its own context and its own transaction, read the chain head, seal the
/// next sequence number and commit. Without a shared gate both read the same head, both claim
/// the same sequence number, and the chain either collides on the unique index or forks into
/// two links pointing at one predecessor.
/// </para>
/// <para>
/// SQLite in shared-cache mode gives the two instances a real relational engine with real
/// transactions and a real unique index on <c>SequenceNumber</c>, so a collision fails the
/// test the same way it would fail in SQL Server.
/// </para>
/// </summary>
public class AuditChainMultiInstanceTests
{
    private const int WritesPerInstance = 5;

    [Fact]
    public async Task Two_instances_appending_at_once_never_share_a_sequence_number()
    {
        await using var harness = await TwoInstanceHarness.CreateAsync();

        await Task.WhenAll(
            AppendAsync(harness, instanceA: true, WritesPerInstance),
            AppendAsync(harness, instanceA: false, WritesPerInstance));

        var sequenceNumbers = await ReadSequenceNumbersAsync(harness);

        sequenceNumbers.Should().BeEquivalentTo(
            Enumerable.Range(1, WritesPerInstance * 2).Select(i => (long)i),
            "every append takes its own sequence number");
    }

    [Fact]
    public async Task The_chain_stays_linear_and_verifiable_after_concurrent_writers()
    {
        await using var harness = await TwoInstanceHarness.CreateAsync();

        await Task.WhenAll(
            AppendAsync(harness, instanceA: true, WritesPerInstance),
            AppendAsync(harness, instanceA: false, WritesPerInstance));

        await using var scope = harness.CreateScope(instanceA: true);
        var db = scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
        var rows = await db.AuditLogs.AsNoTracking().OrderBy(log => log.SequenceNumber).ToListAsync();

        rows.Should().HaveCount(WritesPerInstance * 2);

        var expectedSequence = 1L;
        var expectedPreviousHash = AuditLog.GenesisHash;

        foreach (var row in rows)
        {
            row.SequenceNumber.Should().Be(expectedSequence);
            row.PreviousHash.Should().Be(expectedPreviousHash);
            row.RecordHash.Should().Be(row.ComputeHash());

            expectedSequence++;
            expectedPreviousHash = row.RecordHash;
        }
    }

    [Fact]
    public async Task Every_instance_reads_the_same_linear_chain()
    {
        await using var harness = await TwoInstanceHarness.CreateAsync();

        await Task.WhenAll(
            AppendAsync(harness, instanceA: true, WritesPerInstance),
            AppendAsync(harness, instanceA: false, WritesPerInstance));

        foreach (var instanceA in new[] { true, false })
        {
            await using var scope = harness.CreateScope(instanceA);
            var db = scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
            var rows = await db.AuditLogs.AsNoTracking().OrderBy(log => log.SequenceNumber).ToListAsync();

            var report = AuditChainVerifier.Verify(rows);
            report.IsValid.Should().BeTrue(report.Reason);
            report.TotalRecords.Should().Be(WritesPerInstance * 2);
        }
    }

    [Fact]
    public async Task A_writer_holds_the_chain_lease_until_its_transaction_commits()
    {
        // This is the specific defect the old semaphore had: it was released when the save
        // returned, not when the transaction committed, so the next instance could read a chain
        // head that was about to change.
        await using var harness = await TwoInstanceHarness.CreateAsync();

        var gateB = harness.GetRequiredService<IAuditChainGate>(instanceA: false);
        var instanceBCouldAppendBeforeCommit = true;

        await using (var scopeA = harness.CreateScope(instanceA: true))
        {
            var dbA = scopeA.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
            var unitOfWorkA = scopeA.ServiceProvider.GetRequiredService<EfUnitOfWork>();

            await unitOfWorkA.ExecuteInTransactionAsync(async ct =>
            {
                await dbA.AuditLogs.AddAsync(AuditLog.Create("MultiInstance.First", "AuditProbe", 1), ct);
                await unitOfWorkA.SaveChangesAsync(ct);

                // The row is written but the transaction is still open. The second instance
                // must not be able to take the chain.
                try
                {
                    await using var lease = await gateB.AcquireAsync(TimeSpan.FromMilliseconds(300), ct);
                    instanceBCouldAppendBeforeCommit = true;
                }
                catch (DistributedStateUnavailableException)
                {
                    instanceBCouldAppendBeforeCommit = false;
                }
            });
        }

        instanceBCouldAppendBeforeCommit.Should().BeFalse(
            "the lease has to outlive the save and be released only after the commit");

        // After the commit the second instance takes the chain and links to the committed head.
        await AppendAsync(harness, instanceA: false, writes: 1);

        await using var scope = harness.CreateScope(instanceA: true);
        var db = scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
        var rows = await db.AuditLogs.AsNoTracking().OrderBy(log => log.SequenceNumber).ToListAsync();

        rows.Select(row => row.SequenceNumber).Should().Equal(1L, 2L);
        AuditChainVerifier.Verify(rows).IsValid.Should().BeTrue();
    }

    private static async Task AppendAsync(TwoInstanceHarness harness, bool instanceA, int writes)
    {
        for (var i = 0; i < writes; i++)
        {
            await using var scope = harness.CreateScope(instanceA);
            var db = scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<EfUnitOfWork>();

            await unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                await db.AuditLogs.AddAsync(AuditLog.Create(
                    "MultiInstance.Append",
                    "AuditProbe",
                    entityId: i,
                    details: $"instance {(instanceA ? "A" : "B")} write {i}"), ct);

                await unitOfWork.SaveChangesAsync(ct);
            });
        }
    }

    private static async Task<List<long>> ReadSequenceNumbersAsync(TwoInstanceHarness harness)
    {
        await using var scope = harness.CreateScope(instanceA: true);
        var db = scope.ServiceProvider.GetRequiredService<AuditChainProbeContext>();
        return await db.AuditLogs.AsNoTracking().Select(log => log.SequenceNumber).ToListAsync();
    }
}
