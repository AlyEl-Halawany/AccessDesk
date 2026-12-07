using Microsoft.Extensions.Logging;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Application.Provisioning;

/// <summary>The kinds of difference reconciliation can find. Each one names a direction, not a cause.</summary>
public static class DriftKinds
{
    /// <summary>AccessDesk intends the target to hold this person and it does not.</summary>
    public const string MissingInTarget = "MissingInTarget";

    /// <summary>The target still has the person active after AccessDesk deactivated them.</summary>
    public const string UnexpectedlyActive = "UnexpectedlyActive";

    /// <summary>The target has the person disabled while AccessDesk still considers them active.</summary>
    public const string UnexpectedlyDisabled = "UnexpectedlyDisabled";

    /// <summary>The person holds the grant in AccessDesk but is not in the target's access group.</summary>
    public const string GroupMembershipMissing = "GroupMembershipMissing";

    /// <summary>The person is in the target's access group without an approved grant behind it.</summary>
    public const string GroupMembershipUnexpected = "GroupMembershipUnexpected";
}

/// <summary>
/// One difference between intended and actual state, with both sides spelled out. A finding that
/// only said "drift" would be a ticket to go and look; this says what was expected, what was
/// found, and which person and group it concerns.
/// </summary>
public sealed record DriftFinding(
    string Kind,
    int UserId,
    string UserName,
    string Detail,
    string Intended,
    string Actual);

/// <summary>
/// The result of one reconciliation pass against one target.
/// <see cref="UnmanagedInTarget"/> counts people the target holds that AccessDesk never intended
/// and has no link for: reported as a number rather than a finding, because a target usually holds
/// accounts that came from somewhere else and listing them all would bury the real drift.
/// </summary>
public sealed record ReconciliationReport(
    int TargetId,
    string TargetName,
    DateTime StartedAt,
    DateTime CompletedAt,
    int CheckedUsers,
    int UnmanagedInTarget,
    IReadOnlyList<DriftFinding> Findings)
{
    public int DriftCount => Findings.Count;
    public TimeSpan Duration => CompletedAt - StartedAt;
    public bool IsClean => Findings.Count == 0;
}

/// <summary>
/// Compares what AccessDesk intends a target to hold with what the target says it holds.
///
/// This is the other half of provisioning. Retries make a change eventually land; reconciliation
/// is what notices when it did not, or when something changed in the target that AccessDesk never
/// asked for. It never writes to the target: a pass reports, and an operator or a later
/// provisioning message closes the gap. Silently correcting would destroy the evidence of how the
/// target and the source of truth diverged, which is the thing a governance product is for.
/// </summary>
public sealed class ProvisioningReconciler
{
    private readonly IProvisioningStore _store;
    private readonly IScimClient _scim;
    private readonly IScimCredentialResolver _credentials;
    private readonly ILogger<ProvisioningReconciler> _logger;

    public ProvisioningReconciler(
        IProvisioningStore store,
        IScimClient scim,
        IScimCredentialResolver credentials,
        ILogger<ProvisioningReconciler> logger)
    {
        _store = store;
        _scim = scim;
        _credentials = credentials;
        _logger = logger;
    }

    /// <summary>Reconciles every enabled target. One unreachable target does not stop the others.</summary>
    public async Task<IReadOnlyList<ReconciliationReport>> ReconcileAllAsync(CancellationToken ct = default)
    {
        var targets = await _store.GetTargetsAsync(applicationId: null, ct);
        var reports = new List<ReconciliationReport>(targets.Count);

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            reports.Add(await ReconcileAsync(target.Id, ct));
        }

        return reports;
    }

    public async Task<ReconciliationReport> ReconcileAsync(int targetId, CancellationToken ct = default)
    {
        var target = await _store.FindTargetAsync(targetId, ct)
            ?? throw new InvalidOperationException($"Provisioning target {targetId} does not exist.");

        var startedAt = DateTime.UtcNow;
        var endpoint = new ScimTargetEndpoint(
            target.Id, target.Name, target.BaseUrl,
            _credentials.Resolve(target.CredentialReference), target.GroupDisplayName);

        var intended = await _store.ReadIntendedPopulationAsync(target.Id, ct);
        var actual = await _scim.ListUsersAsync(endpoint, ct);

        var actualByName = new Dictionary<string, ScimUserResource>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in actual)
            actualByName[user.UserName] = user;

        var findings = new List<DriftFinding>();
        var intendedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var want in intended)
        {
            ct.ThrowIfCancellationRequested();
            intendedNames.Add(want.UserName);

            if (!actualByName.TryGetValue(want.UserName, out var have))
            {
                if (want.ShouldBeActive)
                {
                    findings.Add(new DriftFinding(
                        DriftKinds.MissingInTarget, want.UserId, want.UserName,
                        "The person is active in AccessDesk but the target does not hold them.",
                        "present and active", "absent"));
                }

                continue;
            }

            if (have.Active != want.ShouldBeActive)
            {
                findings.Add(new DriftFinding(
                    want.ShouldBeActive ? DriftKinds.UnexpectedlyDisabled : DriftKinds.UnexpectedlyActive,
                    want.UserId, want.UserName,
                    want.ShouldBeActive
                        ? "The person is active in AccessDesk but disabled in the target."
                        : "The person left but the target still has them active.",
                    want.ShouldBeActive ? "active" : "disabled",
                    have.Active ? "active" : "disabled"));
            }

            var inGroup = have.GroupDisplayNames.Any(g =>
                string.Equals(g, target.GroupDisplayName, StringComparison.OrdinalIgnoreCase));

            if (inGroup != want.ShouldBeInGroup)
            {
                findings.Add(new DriftFinding(
                    want.ShouldBeInGroup ? DriftKinds.GroupMembershipMissing : DriftKinds.GroupMembershipUnexpected,
                    want.UserId, want.UserName,
                    want.ShouldBeInGroup
                        ? $"The person holds an approved grant but is not in '{target.GroupDisplayName}'."
                        : $"The person is in '{target.GroupDisplayName}' without an approved grant behind it.",
                    want.ShouldBeInGroup ? $"member of {target.GroupDisplayName}" : "not a member",
                    inGroup ? $"member of {target.GroupDisplayName}" : "not a member"));
            }

            // Record what the target said, so the screen behind this report shows the same facts
            // the pass just compared. Reconciliation is also the only path that refreshes observed
            // state for people nothing happened to.
            var link = await _store.FindLinkAsync(want.UserId, target.Id, ct);
            if (link is not null)
                link.RecordObserved(have.Active, have.GroupDisplayNames, DateTime.UtcNow);
        }

        var unmanaged = actual.Count(u => !intendedNames.Contains(u.UserName));

        await _store.SaveAsync(ct);

        var report = new ReconciliationReport(
            target.Id,
            target.Name,
            startedAt,
            DateTime.UtcNow,
            intended.Count,
            unmanaged,
            findings);

        _logger.LogInformation(
            "Reconciled target {Target}: {Checked} intended, {Drift} finding(s), {Unmanaged} unmanaged account(s)",
            target.Name, report.CheckedUsers, report.DriftCount, report.UnmanagedInTarget);

        return report;
    }
}
