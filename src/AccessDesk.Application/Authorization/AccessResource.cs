using AccessDesk.Domain.Entities;
using AccessDesk.Domain.Enums;

namespace AccessDesk.Application.Authorization;

/// <summary>
/// Marker for the facts a policy decides on.
///
/// Resources are deliberately small, immutable snapshots rather than EF entities: a policy
/// reads the facts it needs and nothing else, so a decision cannot start depending on how a
/// query happened to load a graph. A requirement that does not recognise the resource it is
/// handed denies, so an unexpected resource type fails closed.
/// </summary>
public interface IAccessResource
{
    string Describe();
}

/// <summary>The resource for actions that concern no single row.</summary>
public sealed record GlobalResource : IAccessResource
{
    private GlobalResource() { }

    public static GlobalResource Instance { get; } = new();

    public string Describe() => "the system";
}

/// <summary>
/// The facts about one access request that the policies decide on: who asked, who their
/// manager is, which application is involved, who owns that application, and which stage the
/// request is waiting on.
/// </summary>
public sealed record AccessRequestResource(
    int RequestId,
    int RequesterId,
    int? RequesterManagerId,
    int ApplicationId,
    int ApplicationOwnerId,
    RequestStatus Status) : IAccessResource
{
    /// <summary>
    /// Snapshots the request. A request loaded without its requester or application yields no
    /// manager and no owner, which denies rather than silently allowing.
    /// </summary>
    public static AccessRequestResource From(AccessRequest request) => new(
        request.Id,
        request.RequesterId,
        request.Requester?.ManagerId,
        request.ApplicationId,
        request.Application?.OwnerId ?? 0,
        request.Status);

    public string Describe() => $"request {RequestId}";
}

/// <summary>The facts about one application: who owns it and whether it is still active.</summary>
public sealed record ApplicationResource(int ApplicationId, int OwnerId, bool IsActive) : IAccessResource
{
    public static ApplicationResource From(Domain.Entities.Application application) => new(
        application.Id,
        application.OwnerId,
        application.IsActive && !application.IsDeleted);

    public string Describe() => $"application {ApplicationId}";
}

/// <summary>
/// The facts about one access review item: who it is assigned to, whose access it covers, and
/// whether it has already been decided.
/// </summary>
public sealed record ReviewItemResource(
    int ReviewItemId,
    int ReviewerId,
    int AccessRequestId,
    int RequesterId,
    bool IsDecided) : IAccessResource
{
    public static ReviewItemResource From(AccessReviewItem item) => new(
        item.Id,
        item.ReviewerId,
        item.AccessRequestId,
        item.AccessRequest?.RequesterId ?? 0,
        item.Decision is not null);

    public string Describe() => $"review item {ReviewItemId}";
}

/// <summary>
/// The facts about one audit record: who acted and which access request it concerns. The
/// current policy answers from the actor's roles alone, but the resource is what a narrower
/// rule ("a person may read the records about their own access") would need, so the decision
/// is asked per record rather than per endpoint.
/// </summary>
public sealed record AuditRecordResource(int AuditLogId, int? ActorId, int? AccessRequestId) : IAccessResource
{
    public static AuditRecordResource From(AuditLog record) => new(record.Id, record.ActorId, record.AccessRequestId);

    public string Describe() => $"audit record {AuditLogId}";
}
