namespace Squid.Core.Services.DeploymentExecution.Filtering;

/// <summary>
/// Which target machines a deployment process needs. An empty role set cannot answer this on its own: it
/// would have to mean both "no step needs a target" (every enabled step runs on the server) and "a step
/// targets every machine". This type keeps the three cases apart so the Transient Deployment Targets policy
/// is applied only to machines a deployment would actually use.
/// </summary>
public sealed record TargetRoleRequirement
{
    /// <summary>Every enabled step runs on the server (or is step-level), so no machine is needed.</summary>
    public static readonly TargetRoleRequirement NoTargets = new(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>An enabled step has no target roles, so it targets every machine.</summary>
    public static readonly TargetRoleRequirement AllMachines = new(true, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private TargetRoleRequirement(bool needsTargets, IReadOnlySet<string> roles)
    {
        NeedsTargets = needsTargets;
        Roles = roles;
    }

    public bool NeedsTargets { get; }

    /// <summary>The roles the steps target; empty for <see cref="NoTargets"/> and <see cref="AllMachines"/>.</summary>
    public IReadOnlySet<string> Roles { get; }

    public static TargetRoleRequirement ForRoles(IEnumerable<string> roles)
    {
        var set = roles.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return set.Count == 0 ? AllMachines : new TargetRoleRequirement(true, set);
    }
}
