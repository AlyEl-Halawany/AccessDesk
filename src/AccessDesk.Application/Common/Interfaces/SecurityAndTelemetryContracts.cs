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
    string CorrelationId { get; }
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

public sealed class OidcSettings
{
    public const string SectionName = "Authentication:Oidc";
    public bool Enabled { get; set; } = false;
    public string ProviderName { get; set; } = "EntraId";
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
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
}
