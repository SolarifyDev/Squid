using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Enums;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Plans.Reach;

/// <summary>An environment reaches itself.</summary>
public sealed class EnvironmentReachContributor : IEnvironmentReachContributor
{
    public ResourceKind Kind => ResourceKind.Environment;

    public Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct) => Task.FromResult(ids);
}

/// <summary>A machine reaches every environment it is in (so a variable scoped to it, or a change to it, touches them).</summary>
public sealed class MachineReachContributor(IRepository repository) : IEnvironmentReachContributor
{
    public ResourceKind Kind => ResourceKind.Machine;

    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var placements = await repository.QueryNoTracking<Machine>(m => ids.Contains(m.Id)).Select(m => m.EnvironmentIds).ToListAsync(ct).ConfigureAwait(false);

        return placements.SelectMany(DeploymentTargetFinder.ParseIds).Distinct().ToList();
    }
}

/// <summary>A machine policy reaches the environments of every machine it applies to: its health-check script runs on each of them.</summary>
public sealed class MachinePolicyReachContributor(IRepository repository) : IEnvironmentReachContributor
{
    public ResourceKind Kind => ResourceKind.MachinePolicy;

    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var placements = await repository.QueryNoTracking<Machine>(m => m.MachinePolicyId != null && ids.Contains(m.MachinePolicyId.Value)).Select(m => m.EnvironmentIds).ToListAsync(ct).ConfigureAwait(false);

        return placements.SelectMany(DeploymentTargetFinder.ParseIds).Distinct().ToList();
    }
}

/// <summary>A lifecycle reaches the environments its stored phases deploy to, automatic and optional alike: a project or channel moved onto it, or the lifecycle edited, can deploy there.</summary>
public sealed class LifecycleReachContributor(IRepository repository) : IEnvironmentReachContributor
{
    public ResourceKind Kind => ResourceKind.Lifecycle;

    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        return await (from phase in repository.QueryNoTracking<LifecyclePhase>(p => ids.Contains(p.LifecycleId))
            join target in repository.QueryNoTracking<LifecyclePhaseEnvironment>() on phase.Id equals target.PhaseId
            select target.EnvironmentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>A library variable set reaches the environments its stored variables are scoped to (by environment, machine or target tag, matched as a deployment matches them): a project that includes it applies them there.</summary>
public sealed class LibraryVariableSetReachContributor(IRepository repository, IVariableScopeReach variableScopes) : IEnvironmentReachContributor
{
    public ResourceKind Kind => ResourceKind.LibraryVariableSet;

    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var types = VariableScopeReach.ReachingTypes.ToList();
        var scopes = await (from library in repository.QueryNoTracking<LibraryVariableSet>(l => ids.Contains(l.Id))
            join variable in repository.QueryNoTracking<Variable>() on library.VariableSetId equals variable.VariableSetId
            join scope in repository.QueryNoTracking<VariableScope>(s => types.Contains(s.ScopeType)) on variable.Id equals scope.VariableId
            select new { library.SpaceId, scope.ScopeType, scope.ScopeValue }).ToListAsync(ct).ConfigureAwait(false);
        var reached = new HashSet<int>();

        foreach (var space in scopes.GroupBy(s => s.SpaceId))
            reached.UnionWith(await variableScopes.EnvironmentIdsAsync(space.Key, space.Select(s => (s.ScopeType, s.ScopeValue)).ToList(), ct).ConfigureAwait(false));

        return reached;
    }
}

/// <summary>A Runbook reaches the environments its allow-list permits, or every environment in its space when its allow-list is empty (unrestricted).</summary>
public sealed class RunbookReachContributor(IRepository repository) : IEnvironmentReachContributor
{
    public ResourceKind Kind => ResourceKind.Runbook;

    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var runbooks = await repository.QueryNoTracking<Runbook>(r => ids.Contains(r.Id))
            .Select(r => new { r.SpaceId, r.AllowedEnvironmentIds })
            .ToListAsync(ct).ConfigureAwait(false);

        var reached = new HashSet<int>();
        var unrestrictedSpaces = new HashSet<int>();

        foreach (var runbook in runbooks)
        {
            if (runbook.AllowedEnvironmentIds is { Length: > 0 } allowed)
                reached.UnionWith(allowed);
            else if (runbook.SpaceId > 0)
                unrestrictedSpaces.Add(runbook.SpaceId);
        }

        if (unrestrictedSpaces.Count > 0)
        {
            var spaceEnvironments = await repository.QueryNoTracking<DeploymentEnvironment>(e => unrestrictedSpaces.Contains(e.SpaceId))
                .Select(e => e.Id)
                .ToListAsync(ct).ConfigureAwait(false);

            reached.UnionWith(spaceEnvironments);
        }

        return reached;
    }
}
