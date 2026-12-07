using AccessDesk.Domain.Entities;

namespace AccessDesk.Application.Provisioning;

/// <summary>
/// Everything a SCIM call needs: where to call, what to call it with, and which group carries the
/// application's access. Built from a <see cref="ProvisioningTarget"/> plus the token resolved
/// from configuration, so the token never reaches the database.
/// </summary>
public sealed record ScimTargetEndpoint(
    int TargetId,
    string TargetName,
    string BaseUrl,
    string? BearerToken,
    string GroupDisplayName);

/// <summary>The person as the target should hold them, before the target assigns its own id.</summary>
public sealed record ScimUserDraft(
    string UserName,
    string ExternalId,
    string GivenName,
    string FamilyName,
    string? Email,
    bool Active);

/// <summary>What the target reported about a person, including the groups it actually shows.</summary>
public sealed record ScimUserResource(
    string Id,
    string UserName,
    bool Active,
    IReadOnlyList<string> GroupDisplayNames);

/// <summary>
/// The SCIM 2.0 surface AccessDesk uses. Every write carries an idempotency key: SCIM has no
/// native idempotency, so the key is what lets a target that supports it deduplicate, and it is
/// also what AccessDesk records locally so a retry stops before it calls at all.
/// </summary>
public interface IScimClient
{
    /// <summary>
    /// Looks a person up by <c>userName</c>. This is the pre-flight every create does: a target
    /// that already has the person means an earlier attempt succeeded and its response was lost.
    /// </summary>
    Task<ScimUserResource?> FindUserAsync(ScimTargetEndpoint target, string userName, CancellationToken ct = default);

    Task<ScimUserResource> CreateUserAsync(
        ScimTargetEndpoint target, ScimUserDraft draft, string idempotencyKey, CancellationToken ct = default);

    Task<ScimUserResource> SetActiveAsync(
        ScimTargetEndpoint target, ScimUserResource user, bool active, string idempotencyKey, CancellationToken ct = default);

    /// <summary>Adds or removes the person from the target's access group.</summary>
    Task<ScimUserResource> SetGroupMembershipAsync(
        ScimTargetEndpoint target, ScimUserResource user, bool member, string idempotencyKey, CancellationToken ct = default);

    /// <summary>Every person the target holds. Used by reconciliation, never by a single-operation path.</summary>
    Task<IReadOnlyList<ScimUserResource>> ListUsersAsync(ScimTargetEndpoint target, CancellationToken ct = default);
}

/// <summary>
/// Resolves the bearer token a target's <c>CredentialReference</c> names. Kept as an interface so
/// the provisioning handler has no dependency on configuration, and so a test can supply a token
/// without an environment.
/// </summary>
public interface IScimCredentialResolver
{
    /// <summary>Returns the token for a reference, or null when the reference is empty or unset.</summary>
    string? Resolve(string? credentialReference);
}

/// <summary>Raised when a target refuses a call. Carries enough for the outbox to record a useful error.</summary>
public sealed class ScimTargetException : Exception
{
    public ScimTargetException(string message) : base(message) { }

    public ScimTargetException(string message, Exception inner) : base(message, inner) { }

    /// <summary>The HTTP status the target answered with, when there was one.</summary>
    public int? StatusCode { get; init; }
}
