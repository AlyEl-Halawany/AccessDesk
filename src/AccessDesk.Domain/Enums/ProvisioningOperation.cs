namespace AccessDesk.Domain.Enums;

/// <summary>
/// The one change a provisioning message asks a downstream target to make. Each operation maps
/// onto a single SCIM call, so a retry can be reasoned about without replaying a sequence.
/// </summary>
public enum ProvisioningOperation
{
    /// <summary>Create the person in the target, or confirm they are already there.</summary>
    CreateUser,

    /// <summary>Set <c>active = false</c> on the person in the target.</summary>
    DeactivateUser,

    /// <summary>Set <c>active = true</c> on the person in the target.</summary>
    ReactivateUser,

    /// <summary>Add the person to the target's access group.</summary>
    AddGroupMembership,

    /// <summary>Remove the person from the target's access group.</summary>
    RemoveGroupMembership
}
