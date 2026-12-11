using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Deployments.Variables.Exceptions;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Variables;

/// <summary>
/// A variable-set write's preview: the service's version check (a save read at an older version is a conflict) and its same-space check of
/// every scope reference (an environment, machine, channel, action or process of another space is a blocker, as the save would refuse it).
/// A write replaces or removes every variable of the set, so it touches each environment its variables are scoped to, those it posts and
/// those stored now, matched as a deployment matches them (by id or name; a machine's environments; a target tag's machines' environments,
/// <see cref="IVariableScopeReach"/>); it answers them for the plan service's protected-environment check. Sensitive values are kept out of the diff by the diff
/// itself (<c>[SecretWhen]</c> on a variable's value).
/// </summary>
public abstract class VariableSetPreviewer<TCommand>(IVariableScopeSpaceReferences scopeReferences, IRepository repository, IVariableScopeReach variableScopes) : OperationPreviewer<TCommand> where TCommand : ICommand
{
    /// <summary>What the write saves: its space, the variables it posts, the set it replaces (0 for a new set) and the version it was read at.</summary>
    protected sealed record Write(int SpaceId, IReadOnlyList<VariableModel> Variables, int StoredVariableSetId, int? ExpectedVersion);

    protected abstract Write WriteOf(TCommand command);

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(TCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        var write = WriteOf(command);

        preview.Blockers.AddRange(await VersionBlockersAsync(write, ct).ConfigureAwait(false));
        preview.Blockers.AddRange(await SpaceReferenceBlockersAsync(write, ct).ConfigureAwait(false));

        return await TouchedEnvironmentIdsAsync(write, ct).ConfigureAwait(false);
    }

    private async Task<List<PlanIssueDto>> VersionBlockersAsync(Write write, CancellationToken ct)
    {
        if (write.ExpectedVersion == null || write.StoredVariableSetId <= 0) return [];

        var stored = await repository.QueryNoTracking<VariableSet>(s => s.Id == write.StoredVariableSetId && s.OwnerType != VariableSetOwnerType.Runbook).SingleOrDefaultAsync(ct).ConfigureAwait(false);

        try
        {
            if (stored != null) VariableService.EnsureVersionUnchanged(stored, write.ExpectedVersion);

            return [];
        }
        catch (VariableSetVersionConflictException conflict)
        {
            return PlanIssues.Of(conflict, []).Blockers;
        }
    }

    private async Task<List<PlanIssueDto>> SpaceReferenceBlockersAsync(Write write, CancellationToken ct)
    {
        try
        {
            await scopeReferences.EnsureInSpaceAsync(write.SpaceId, write.Variables, write.StoredVariableSetId, ct).ConfigureAwait(false);

            return [];
        }
        catch (ReferencesOutsideSpaceException outside)
        {
            return PlanIssues.Of(outside, []).Blockers;
        }
    }

    private async Task<IReadOnlyCollection<int>> TouchedEnvironmentIdsAsync(Write write, CancellationToken ct)
    {
        var stored = await StoredReachingScopesAsync(write.StoredVariableSetId, ct).ConfigureAwait(false);
        var posted = (write.Variables ?? []).SelectMany(v => v.Scopes ?? []).Select(s => (s.ScopeType, s.ScopeValue));

        return await variableScopes.EnvironmentIdsAsync(write.SpaceId, posted.Concat(stored).ToList(), ct).ConfigureAwait(false);
    }

    private async Task<List<(VariableScopeType, string)>> StoredReachingScopesAsync(int variableSetId, CancellationToken ct)
    {
        if (variableSetId <= 0) return [];

        var types = Reach.VariableScopeReach.ReachingTypes.ToList();
        var rows = await (from scope in repository.QueryNoTracking<VariableScope>(s => types.Contains(s.ScopeType))
            join variable in repository.QueryNoTracking<Variable>(v => v.VariableSetId == variableSetId) on scope.VariableId equals variable.Id
            join variableSet in repository.QueryNoTracking<VariableSet>(s => s.OwnerType != VariableSetOwnerType.Runbook) on variable.VariableSetId equals variableSet.Id
            select new { scope.ScopeType, scope.ScopeValue }).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => (r.ScopeType, r.ScopeValue)).ToList();
    }
}
