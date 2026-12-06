namespace AccessDesk.Application.Authorization;

/// <summary>
/// One way to satisfy a policy: a named grant with an ordered set of requirements that must
/// all hold. A policy is satisfied when any one of its paths is satisfied, which is how a rule
/// like "the manager at the manager step, or the owner at the owner step" stays readable.
/// </summary>
public sealed class AccessPath
{
    public AccessPath(string name, string description, params IAccessRequirement[] requirements)
    {
        if (requirements.Length == 0)
            throw new ArgumentException("A policy path needs at least one requirement.", nameof(requirements));

        Name = name;
        Description = description;
        Requirements = requirements;
    }

    public string Name { get; }

    public string Description { get; }

    public IReadOnlyList<IAccessRequirement> Requirements { get; }

    /// <summary>True when this path exists only to let an administrator override the ordinary rule.</summary>
    public bool IsOverride => Requirements.Any(r => r is SecurityAdminOverrideRequirement);
}

/// <summary>
/// The answer to one question from <see cref="AccessAction"/>, expressed as the set of ways it
/// can be answered yes.
/// </summary>
public sealed class AccessPolicy
{
    public AccessPolicy(AccessAction action, string description, params AccessPath[] paths)
    {
        if (paths.Length == 0)
            throw new ArgumentException("A policy needs at least one path.", nameof(paths));

        Action = action;
        Description = description;
        Paths = paths;
        EligibleRoles = ResolveEligibleRoles(paths);
    }

    public AccessAction Action { get; }

    /// <summary>The rule in one sentence, as the product states it.</summary>
    public string Description { get; }

    public IReadOnlyList<AccessPath> Paths { get; }

    /// <summary>
    /// The roles that can possibly satisfy this policy. Empty when some path needs no role at
    /// all, which means any authenticated principal may reach the endpoint.
    ///
    /// The API builds its route gate from this, so the coarse "may this caller reach the route"
    /// filter and the resource check come from one definition and cannot drift apart.
    /// </summary>
    public IReadOnlyCollection<string> EligibleRoles { get; }

    private static IReadOnlyCollection<string> ResolveEligibleRoles(IEnumerable<AccessPath> paths)
    {
        var roles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var pathRoles = path.Requirements.OfType<IRoleBearingRequirement>().SelectMany(r => r.Roles).ToArray();
            if (pathRoles.Length == 0)
                return Array.Empty<string>();

            foreach (var role in pathRoles)
                roles.Add(role);
        }

        return roles.ToArray();
    }
}
