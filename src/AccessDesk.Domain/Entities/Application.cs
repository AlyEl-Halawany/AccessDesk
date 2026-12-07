using AccessDesk.Domain.Common;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// Represents a company application that employees can request access to.
/// Supports soft deletion to preserve historical request and audit integrity.
/// </summary>
public class Application : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>The user who is responsible for approving/rejecting access to this app.</summary>
    public int OwnerId { get; set; }
    public ApplicationUser Owner { get; set; } = null!;

    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }
    public int? DeletedById { get; set; }

    /// <summary>
    /// Where this application sits relative to the organisation's perimeter. A grant that crosses
    /// from one boundary to another is scored as riskier than one that stays inside, and the
    /// distance between the two is what reconciliation and the risk score read.
    /// </summary>
    public TrustBoundary TrustBoundary { get; set; } = TrustBoundary.Internal;

    // Navigation
    public ICollection<AccessRequest> AccessRequests { get; set; } = new List<AccessRequest>();
    public ICollection<SodConflict> SodConflictsAsFirst { get; set; } = new List<SodConflict>();
    public ICollection<SodConflict> SodConflictsAsSecond { get; set; } = new List<SodConflict>();

    public void SoftDelete(int actorId)
    {
        IsActive = false;
        IsDeleted = true;
        DeletedAt = DateTime.UtcNow;
        DeletedById = actorId;
        Touch();
    }
}
