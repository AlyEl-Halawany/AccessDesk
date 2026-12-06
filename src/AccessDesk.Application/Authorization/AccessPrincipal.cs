namespace AccessDesk.Application.Authorization;

/// <summary>
/// The caller as the authorization layer sees them: a stable user id and the roles the
/// caller held when the request was authenticated.
///
/// The layer never reaches back to Identity, EF Core or HTTP. The API builds this once per
/// request from the authenticated claims, and tests build it directly, which is what makes a
/// policy decision a pure function of the principal and the resource facts.
/// </summary>
public sealed class AccessPrincipal
{
    private readonly HashSet<string> _roles;

    public AccessPrincipal(int userId, IEnumerable<string>? roles = null, bool isAuthenticated = true)
    {
        UserId = userId;
        IsAuthenticated = isAuthenticated && userId > 0;
        _roles = new HashSet<string>(roles ?? [], StringComparer.Ordinal);
    }

    /// <summary>A caller with no authenticated identity. Every policy denies it.</summary>
    public static AccessPrincipal Anonymous { get; } = new(0, null, isAuthenticated: false);

    public int UserId { get; }

    public bool IsAuthenticated { get; }

    /// <summary>The role names the caller held when the request was authenticated.</summary>
    public IReadOnlyCollection<string> Roles => _roles;

    public bool HasRole(string role) => _roles.Contains(role);

    public bool HasAnyRole(params string[] roles) => roles.Any(_roles.Contains);

    public override string ToString() =>
        IsAuthenticated
            ? $"user:{UserId} [{string.Join(',', _roles.Order(StringComparer.Ordinal))}]"
            : "anonymous";
}
