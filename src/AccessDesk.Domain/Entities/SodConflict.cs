using AccessDesk.Domain.Common;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Domain.Entities;

/// <summary>
/// A conflict rule between two application/access-level combinations.
/// Supports soft deletion to preserve historical compliance evidence.
/// </summary>
public class SodConflict : BaseEntity
{
    public int FirstApplicationId { get; set; }
    public Application FirstApplication { get; set; } = null!;
    public AccessLevel FirstLevel { get; set; }

    public int SecondApplicationId { get; set; }
    public Application SecondApplication { get; set; } = null!;
    public AccessLevel SecondLevel { get; set; }

    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// If true, the conflicting request is auto-rejected.
    /// If false, it is flagged for SecurityAdmin review.
    /// </summary>
    public bool IsBlocking { get; set; } = false;

    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }
    public int? DeletedById { get; set; }

    public void SoftDelete(int actorId)
    {
        IsActive = false;
        IsDeleted = true;
        DeletedAt = DateTime.UtcNow;
        DeletedById = actorId;
        Touch();
    }
}
