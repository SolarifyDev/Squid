using System.Globalization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppVariables;

/// <summary>A stored variable of an app, its value as it is stored: encrypted when it is sensitive.</summary>
public sealed record StoredAppVariable(int Id, string Name, bool IsSensitive, string StoredValue, int SortOrder, IReadOnlyList<(VariableScopeType Type, string Value)> Scopes)
{
    /// <summary>Publishing keeps its variables for one environment each. One with any other scope was made by a person and is never changed here.</summary>
    public bool IsOwnedIn(int environmentId) => Scopes is [(VariableScopeType.Environment, var only)] && only == Text(environmentId);

    public bool AppliesIn(int environmentId)
    {
        var environments = Scopes.Where(s => s.Type == VariableScopeType.Environment).ToList();

        return environments.Count == 0 || environments.Any(s => s.Value == Text(environmentId));
    }

    public bool IsNamed(string name) => string.Equals(Name, name, StringComparison.OrdinalIgnoreCase);

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);
}

public interface IAppVariableDataProvider : IScopedDependency
{
    Task<List<StoredAppVariable>> GetAsync(int variableSetId, CancellationToken ct);

    /// <summary>
    /// Writes the changes for one environment under the set's lock, and moves the set's version, so a Variables page save that read the set before is refused. Returns whether anything changed.
    /// </summary>
    Task<bool> ApplyAsync(int variableSetId, int environmentId, IReadOnlyList<PlannedAppVariable> changes, CancellationToken ct);
}

public sealed class AppVariableDataProvider(IRepository repository, IVariableDataProvider variables, IVariableScopeDataProvider scopes) : IAppVariableDataProvider
{
    public async Task<List<StoredAppVariable>> GetAsync(int variableSetId, CancellationToken ct)
    {
        var rows = (await variables.GetStoredVariablesByVariableSetIdAsync(variableSetId, ct).ConfigureAwait(false)).Where(v => IsAppVariable(v.Name)).ToList();
        var ids = rows.Select(r => r.Id).ToList();
        var found = await repository.QueryNoTracking<VariableScope>(s => ids.Contains(s.VariableId)).ToListAsync(ct).ConfigureAwait(false);
        var byVariable = found.ToLookup(s => s.VariableId, s => (s.ScopeType, s.ScopeValue));

        return rows.Select(r => new StoredAppVariable(r.Id, r.Name[AppVariableNames.Prefix.Length..], r.IsSensitive, r.Value, r.SortOrder, byVariable[r.Id].ToList())).ToList();
    }

    public Task<bool> ApplyAsync(int variableSetId, int environmentId, IReadOnlyList<PlannedAppVariable> changes, CancellationToken ct)
    {
        return variables.ExecuteWithVariableSetLockedAsync(variableSetId, token => ApplyLockedAsync(variableSetId, environmentId, changes, token), ct);
    }

    private static bool IsAppVariable(string name) => name.Length > AppVariableNames.Prefix.Length && name.StartsWith(AppVariableNames.Prefix, StringComparison.OrdinalIgnoreCase);

    // Read again under the lock: the plan was made before it.
    private async Task<bool> ApplyLockedAsync(int variableSetId, int environmentId, IReadOnlyList<PlannedAppVariable> changes, CancellationToken ct)
    {
        var owned = (await GetAsync(variableSetId, ct).ConfigureAwait(false)).Where(v => v.IsOwnedIn(environmentId)).ToList();
        var changed = false;

        foreach (var change in changes.Where(c => c.Change != AppVariableChange.Keep)) changed |= await ApplyOneAsync(variableSetId, environmentId, change, owned.Where(v => v.IsNamed(change.Name)).ToList(), ct).ConfigureAwait(false);

        if (changed) await BumpVersionAsync(variableSetId, ct).ConfigureAwait(false);

        return changed;
    }

    private async Task<bool> ApplyOneAsync(int variableSetId, int environmentId, PlannedAppVariable change, List<StoredAppVariable> current, CancellationToken ct)
    {
        if (change.Change == AppVariableChange.Generate && current.Count > 0) return false;
        if (change.Change == AppVariableChange.Remove && current.Count == 0) return false;

        await DeleteAsync(current, ct).ConfigureAwait(false);

        if (change.Change != AppVariableChange.Remove) await AddAsync(variableSetId, environmentId, change, current.FirstOrDefault()?.SortOrder ?? 0, ct).ConfigureAwait(false);

        return true;
    }

    private async Task DeleteAsync(List<StoredAppVariable> current, CancellationToken ct)
    {
        if (current.Count == 0) return;

        var ids = current.Select(v => v.Id).ToList();

        await repository.ExecuteDeleteAsync<VariableScope>(s => ids.Contains(s.VariableId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<Variable>(v => ids.Contains(v.Id), ct).ConfigureAwait(false);
    }

    private async Task AddAsync(int variableSetId, int environmentId, PlannedAppVariable change, int sortOrder, CancellationToken ct)
    {
        var variable = new Variable { Name = AppVariableNames.Name(change.Name), Value = change.Value, IsSensitive = change.IsSensitive, SortOrder = sortOrder, Type = VariableType.String, Description = "Given to the app when it is published" };

        await variables.AddVariablesAsync(variableSetId, [variable], ct).ConfigureAwait(false);
        await scopes.AddVariableScopesAsync([new VariableScope { VariableId = variable.Id, ScopeType = VariableScopeType.Environment, ScopeValue = environmentId.ToString(CultureInfo.InvariantCulture) }], ct).ConfigureAwait(false);
    }

    private async Task BumpVersionAsync(int variableSetId, CancellationToken ct)
    {
        var variableSet = await variables.GetVariableSetByIdAsync(variableSetId, ct).ConfigureAwait(false);

        variableSet.Version++;

        await variables.UpdateVariableSetAsync(variableSet, cancellationToken: ct).ConfigureAwait(false);
    }
}
