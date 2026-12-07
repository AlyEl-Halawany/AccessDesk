namespace AccessDesk.Domain.Enums;

/// <summary>
/// What a certification campaign selects. The scope is recorded on the campaign so that a
/// reopened campaign re-selects the same population instead of quietly widening to everything.
/// </summary>
public enum ReviewScope
{
    /// <summary>Every approved grant whose holder has a manager.</summary>
    AllActiveGrants,

    /// <summary>Every approved grant on one application, reviewed by each holder's manager.</summary>
    Application,

    /// <summary>Every approved grant held by the direct reports of one manager.</summary>
    Manager
}
