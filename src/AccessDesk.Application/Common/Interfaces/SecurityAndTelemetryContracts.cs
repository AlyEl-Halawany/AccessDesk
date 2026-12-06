namespace AccessDesk.Application.Common.Interfaces;

/// <summary>
/// Tracks revoked / rotated access-token versions so stateless JWTs can be
/// invalidated immediately upon user offboarding or privilege changes without
/// querying SQL Server on every authenticated request.
/// </summary>
public interface ITokenRevocationStore
{
    Task<int> GetMinimumValidTokenVersionAsync(int userId, CancellationToken ct = default);
    void SetMinimumValidTokenVersion(int userId, int tokenVersion);
    void InvalidateUserCache(int userId);
}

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
