namespace AccessDesk.Application.Common.Interfaces;

/// <summary>
/// Tracks revoked / rotated access-token versions so stateless JWTs can be invalidated
/// immediately upon user offboarding or privilege changes.
/// <para>
/// The authoritative copy lives in shared state, not in this process: a token revoked on one
/// instance has to be rejected by every other one. SQL Server stays the durable backstop, so a
/// lost or expired entry costs a query rather than a missed revocation.
/// </para>
/// </summary>
public interface ITokenRevocationStore
{
    Task<int> GetMinimumValidTokenVersionAsync(int userId, CancellationToken ct = default);

    /// <summary>
    /// Raises the minimum accepted token version for a user. Throws
    /// <see cref="DistributedStateUnavailableException"/> when the shared store cannot be
    /// reached, so a caller never reports a revocation that did not propagate.
    /// </summary>
    Task SetMinimumValidTokenVersionAsync(int userId, int tokenVersion, CancellationToken ct = default);

    /// <summary>
    /// Everything access-token validation needs, resolved in one round trip: the minimum token
    /// version for the user and whether the token's session is still usable. A token issued
    /// before sessions existed has no session id, and only the version applies to it.
    /// </summary>
    Task<AccessTokenState> GetAccessTokenStateAsync(
        int userId, Guid? sessionId, CancellationToken ct = default);

    /// <summary>
    /// Records that a session exists in shared state, so validation of its access tokens is a
    /// cache hit rather than a database read. Best effort: a miss costs a query, not a decision.
    /// </summary>
    Task MarkSessionActiveAsync(Guid sessionId, TimeSpan timeToLive, CancellationToken ct = default);

    /// <summary>
    /// Records that a session has ended. Throws
    /// <see cref="DistributedStateUnavailableException"/> when the shared store cannot be
    /// reached, so a caller never reports "session ended" while other instances still accept it.
    /// </summary>
    Task MarkSessionRevokedAsync(Guid sessionId, CancellationToken ct = default);
}

/// <summary>
/// The answers an access token needs from shared state. <see cref="MinimumTokenVersion"/> is the
/// lowest token version the user may present; <see cref="SessionActive"/> is false once the
/// token's session has ended, on any instance.
/// </summary>
public readonly record struct AccessTokenState(
    int MinimumTokenVersion,
    bool SessionActive,
    string? SessionRevokedReason);

/// <summary>Provides the correlation ID for the active request or background job.</summary>
public interface ICorrelationContext
{
    /// <summary>The id of the work in flight, or <c>system</c> outside any scope.</summary>
    string CorrelationId { get; }

    /// <summary>
    /// The id of the work in flight, or null when there is none. Logging uses this so a record
    /// written outside a request is not stamped with a made-up id.
    /// </summary>
    string? CorrelationIdOrNull { get; }

    /// <summary>
    /// Makes <paramref name="correlationId"/> the ambient id until the returned scope is
    /// disposed. Background work uses it to adopt the id of the row it is processing.
    /// </summary>
    IDisposable BeginScope(string correlationId);
}

/// <summary>
/// Abstraction for authenticating users against an external OpenID Connect
/// identity provider (e.g., Microsoft Entra ID, Okta) alongside local Identity.
/// </summary>
public interface IExternalIdentityProvider
{
    string ProviderName { get; }
    bool IsEnabled { get; }
    Task<ExternalIdentityResult?> ValidateExternalTokenAsync(string idToken, CancellationToken ct = default);
}

public sealed record ExternalIdentityResult(
    string Subject,
    string Email,
    string FirstName,
    string LastName,
    IReadOnlyCollection<string> Roles);

/// <summary>
/// Configuration for the external OpenID Connect provider. The section is absent by default,
/// which is what keeps the local Identity path the only way in until an operator turns this on.
/// </summary>
public sealed class OidcSettings
{
    public const string SectionName = "Authentication:Oidc";

    /// <summary>False keeps the deployment on local Identity only.</summary>
    public bool Enabled { get; set; }

    /// <summary>Display name of the provider, e.g. EntraId or Okta.</summary>
    public string ProviderName { get; set; } = "EntraId";

    /// <summary>Issuer base URL. Discovery is read from {Authority}/.well-known/openid-configuration.</summary>
    public string Authority { get; set; } = string.Empty;

    /// <summary>The audience the id token must be issued for.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Reject a plain-HTTP authority. Only a test against a stub provider turns this off.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>Claim that carries the user's roles. Entra ID uses "roles", Okta often "groups".</summary>
    public string RoleClaimType { get; set; } = "roles";

    /// <summary>Create a local user on first successful external sign-in.</summary>
    public bool JitProvisionUsers { get; set; } = true;

    /// <summary>Role given to a just-in-time provisioned user.</summary>
    public string DefaultRole { get; set; } = "Employee";

    /// <summary>
    /// Whether the local password endpoint stays available while the external provider is on.
    /// A deployment that has migrated its users turns this off; development keeps it on.
    /// </summary>
    public bool AllowLocalLogin { get; set; } = true;
}

/// <summary>Application-level operational metrics recorder.</summary>
public interface IAccessDeskMetrics
{
    void RecordRequestSubmitted(string level, bool hasSodConflict);
    void RecordRequestApproved(bool isFinalOwnerApproval);
    void RecordRequestRejected(bool isManagerStage);
    void RecordSodConflict(bool isBlocking);
    void RecordAccessExpired(int count = 1);
    void RecordExpiryWorkerFailure();

    /// <summary>An outbox message whose handlers all applied their side effect.</summary>
    void RecordOutboxProcessed(int count = 1);

    /// <summary>An outbox attempt that threw and will be retried.</summary>
    void RecordOutboxFailed(int count = 1);

    /// <summary>An outbox message that used its last attempt and will not be retried.</summary>
    void RecordOutboxDeadLettered(int count = 1);

    /// <summary>Age of the oldest undelivered outbox message, as a gauge.</summary>
    void RecordOutboxLag(TimeSpan lag);

    /// <summary>
    /// One handled request. <paramref name="routeTemplate"/> is the matched route pattern
    /// (<c>api/requests/{id:int}</c>), never the path: a label per request id would end the
    /// scrape, not measure it.
    /// </summary>
    void RecordHttpRequest(string method, string routeTemplate, int statusCode, double elapsedSeconds);

    /// <summary>A refused authentication, by reason. The reasons are a closed set so the
    /// series count stays bounded.</summary>
    void RecordAuthFailure(string reason);

    /// <summary>A rate limit decision that refused a caller, by policy and reason.</summary>
    void RecordRateLimitRejection(string policy, string reason);

    /// <summary>
    /// A rate limit decision taken while the shared store was unreachable. Failing open is a
    /// decision, not an absence: it has to be countable or an outage looks like calm traffic.
    /// </summary>
    void RecordRateLimitStoreOutage(string policy, bool failedClosed);

    /// <summary>The outcome of one audit chain verification.</summary>
    void RecordAuditChainVerification(bool isValid);

    /// <summary>Sessions that are neither ended nor expired.</summary>
    void SetActiveSessions(long count);
}
