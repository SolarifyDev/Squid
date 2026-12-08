using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Plans.Reach;

/// <summary>
/// <see cref="IVariableScopeReach"/> by asking the deployment's own matcher: every environment and machine of the space is put to
/// <see cref="VariableScopeEvaluator.IsApplicable"/> with each scope, so what counts as reached is exactly what a deployment would apply the
/// variable to, and the two can never drift apart.
/// </summary>
public sealed class VariableScopeReach(IRepository repository) : IVariableScopeReach
{
    /// <summary>The scope types whose values reach environments.</summary>
    public static readonly IReadOnlyCollection<VariableScopeType> ReachingTypes = [VariableScopeType.Environment, VariableScopeType.Machine, VariableScopeType.Role];

    public async Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(int spaceId, IReadOnlyCollection<(VariableScopeType Type, string Value)> scopes, CancellationToken ct)
    {
        var reaching = scopes.Where(s => ReachingTypes.Contains(s.Type) && !string.IsNullOrEmpty(s.Value)).Distinct().ToList();

        if (spaceId <= 0 || reaching.Count == 0) return [];

        var environments = await EnvironmentsMatchedAsync(spaceId, reaching.Where(s => s.Type == VariableScopeType.Environment).ToList(), ct).ConfigureAwait(false);
        var machines = await MachineEnvironmentsMatchedAsync(spaceId, reaching.Where(s => s.Type != VariableScopeType.Environment).ToList(), ct).ConfigureAwait(false);

        return environments.Concat(machines).Distinct().ToList();
    }

    private async Task<IEnumerable<int>> EnvironmentsMatchedAsync(int spaceId, List<(VariableScopeType Type, string Value)> scopes, CancellationToken ct)
    {
        if (scopes.Count == 0) return [];

        var environments = await repository.QueryNoTracking<DeploymentEnvironment>(e => e.SpaceId == spaceId).Select(e => new { e.Id, e.Name }).ToListAsync(ct).ConfigureAwait(false);

        return environments.Where(e => scopes.Any(s => Applies(s, new VariableScopeContext { EnvironmentId = e.Id, EnvironmentName = e.Name }))).Select(e => e.Id);
    }

    private async Task<IEnumerable<int>> MachineEnvironmentsMatchedAsync(int spaceId, List<(VariableScopeType Type, string Value)> scopes, CancellationToken ct)
    {
        if (scopes.Count == 0) return [];

        var machines = await repository.QueryNoTracking<Machine>(m => m.SpaceId == spaceId).Select(m => new { m.Id, m.Name, m.Roles, m.EnvironmentIds }).ToListAsync(ct).ConfigureAwait(false);

        return machines.Where(m => scopes.Any(s => Applies(s, new VariableScopeContext { MachineId = m.Id, MachineName = m.Name, Roles = DeploymentTargetFinder.ParseRoles(m.Roles) }))).SelectMany(m => DeploymentTargetFinder.ParseIds(m.EnvironmentIds));
    }

    /// <summary>Whether a variable scoped only with <paramref name="scope"/> applies in <paramref name="context"/>, as a deployment decides it.</summary>
    public static bool Applies((VariableScopeType Type, string Value) scope, VariableScopeContext context) => VariableScopeEvaluator.IsApplicable(new VariableDto { Scopes = [new VariableScopeDto { ScopeType = scope.Type, ScopeValue = scope.Value }] }, context);
}
