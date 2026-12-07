namespace AccessDesk.Domain.Enums;

/// <summary>
/// How far outside the organisation's own perimeter a thing sits. It is attached to both the
/// person (an employee, a partner, a contractor with a public account) and the application (an
/// internal system, a partner integration, a public SaaS tenant), so a grant can be described as
/// staying inside one boundary or crossing from one to another.
///
/// The order matters: a higher value is a wider boundary, and the distance between two values is
/// how much the grant crosses.
/// </summary>
public enum TrustBoundary
{
    /// <summary>Inside the organisation: staff and the systems they run.</summary>
    Internal = 0,

    /// <summary>A contracted partner: their staff, or a system operated on our behalf.</summary>
    Partner = 1,

    /// <summary>Public: a consumer-facing tenant or an account we do not administer.</summary>
    Public = 2
}
