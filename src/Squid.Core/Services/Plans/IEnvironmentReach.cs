using Squid.Message.Enums;

namespace Squid.Core.Services.Plans;

/// <summary>
/// The environments a set of resources reaches: an environment itself, the environments a machine is in, the environments of every machine a
/// machine policy (and so its health-check script) runs on. The one answer the AI-agent gate, the plan preview and the apply recompute read
/// to tell whether a change touches a protected environment; each kind answers through its own <see cref="IEnvironmentReachContributor"/>,
/// so a new kind plugs in without touching the callers. A kind without a contributor reaches no environment.
/// </summary>
public interface IEnvironmentReach : IScopedDependency
{
    Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IEnumerable<(ResourceKind Kind, int Id)> resources, CancellationToken ct);
}

/// <summary>The environments the resources of one <see cref="Kind"/> reach, by id.</summary>
public interface IEnvironmentReachContributor : IScopedDependency
{
    ResourceKind Kind { get; }

    Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);
}

public sealed class EnvironmentReach(IEnumerable<IEnvironmentReachContributor> contributors) : IEnvironmentReach
{
    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IEnumerable<(ResourceKind Kind, int Id)> resources, CancellationToken ct)
    {
        var reached = new HashSet<int>();

        foreach (var kind in resources.Where(r => r.Id > 0).Distinct().GroupBy(r => r.Kind))
        {
            if (contributors.FirstOrDefault(c => c.Kind == kind.Key) is not { } contributor) continue;

            reached.UnionWith(await contributor.EnvironmentIdsAsync(kind.Select(r => r.Id).ToList(), ct).ConfigureAwait(false));
        }

        return reached;
    }
}
