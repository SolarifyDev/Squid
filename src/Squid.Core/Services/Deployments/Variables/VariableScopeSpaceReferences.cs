using System.Globalization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.Deployments.Variables;

/// <summary>
/// A variable of a set may only be scoped to environments, machines, channels, deployment actions and deployment processes of the set's
/// space. A scope value is a reference only when it is such an id as the scope matcher compares it (its plain decimal text); a role, a name
/// or any other text is not looked up. Each kind is looked up once for the whole save, and only for the ids the save newly adds to the set.
/// </summary>
public interface IVariableScopeSpaceReferences : IScopedDependency
{
    /// <summary>Throws <see cref="ReferencesOutsideSpaceException"/> for the first kind holding a newly added id outside <paramref name="spaceId"/>; <paramref name="storedVariableSetId"/> is the set whose stored scopes are kept (0 when nothing is stored yet).</summary>
    Task EnsureInSpaceAsync(int spaceId, IEnumerable<VariableModel> variables, int storedVariableSetId, CancellationToken ct);
}

public sealed class VariableScopeSpaceReferences(IRepository repository, ISpaceReferenceValidator spaceReferences) : IVariableScopeSpaceReferences
{
    private static readonly IReadOnlyDictionary<VariableScopeType, ResourceKind> IdScopeKinds = new Dictionary<VariableScopeType, ResourceKind>
    {
        [VariableScopeType.Environment] = ResourceKind.Environment,
        [VariableScopeType.Machine] = ResourceKind.Machine,
        [VariableScopeType.Channel] = ResourceKind.Channel,
        [VariableScopeType.Action] = ResourceKind.DeploymentAction,
        [VariableScopeType.Process] = ResourceKind.DeploymentProcess
    };

    public async Task EnsureInSpaceAsync(int spaceId, IEnumerable<VariableModel> variables, int storedVariableSetId, CancellationToken ct)
    {
        var incoming = IdScopes((variables ?? []).SelectMany(v => v.Scopes ?? []).Select(s => (s.ScopeType, s.ScopeValue)));

        if (incoming.Count == 0) return;

        var stored = await StoredIdScopesAsync(storedVariableSetId, ct).ConfigureAwait(false);

        foreach (var (type, kind) in IdScopeKinds)
            await spaceReferences.EnsureInSpaceAsync(spaceId, kind, IdsOf(incoming, type), IdsOf(stored, type), ct).ConfigureAwait(false);
    }

    /// <summary>The scopes that reference a resource by id, as (type, id).</summary>
    public static List<(VariableScopeType Type, int Id)> IdScopes(IEnumerable<(VariableScopeType Type, string Value)> scopes) => scopes.Where(s => IdScopeKinds.ContainsKey(s.Type)).Select(s => (s.Type, Id: AsId(s.Value))).Where(s => s.Id > 0).ToList();

    // The scope matcher compares a value to the id's invariant text, so only that exact text can ever match a resource by id.
    private static int AsId(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id.ToString(CultureInfo.InvariantCulture) == value ? id : 0;

    private static IEnumerable<int> IdsOf(List<(VariableScopeType Type, int Id)> scopes, VariableScopeType type) => scopes.Where(s => s.Type == type).Select(s => s.Id);

    private async Task<List<(VariableScopeType Type, int Id)>> StoredIdScopesAsync(int variableSetId, CancellationToken ct)
    {
        if (variableSetId <= 0) return [];

        var rows = await (from scope in repository.QueryNoTracking<VariableScope>()
            join variable in repository.QueryNoTracking<Variable>(v => v.VariableSetId == variableSetId) on scope.VariableId equals variable.Id
            select new { scope.ScopeType, scope.ScopeValue }).ToListAsync(ct).ConfigureAwait(false);

        return IdScopes(rows.Select(r => (r.ScopeType, r.ScopeValue)));
    }
}
