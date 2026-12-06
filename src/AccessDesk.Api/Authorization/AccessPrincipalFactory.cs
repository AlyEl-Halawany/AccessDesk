using System.Security.Claims;
using AccessDesk.Application.Authorization;

namespace AccessDesk.Api.Authorization;

/// <summary>
/// Turns the authenticated claims into the principal the authorization layer reasons about.
///
/// This is the only place the API reads identity claims for an authorization decision. It reads
/// the role claims through the identity's configured role claim type, so it keeps working if the
/// token's role claim is renamed, and it returns an anonymous principal when the name identifier
/// is missing or malformed rather than guessing an id.
/// </summary>
public static class AccessPrincipalFactory
{
    public static AccessPrincipal FromClaims(ClaimsPrincipal user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return AccessPrincipal.Anonymous;

        if (!int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return AccessPrincipal.Anonymous;

        var roles = user.Identities
            .SelectMany(identity => identity.FindAll(identity.RoleClaimType))
            .Select(claim => claim.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal);

        return new AccessPrincipal(userId, roles);
    }
}
