using Squid.Core.Services.Publishing.AppVariables;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Apps;

/// <summary>What may be said of an app's variables, from what is stored and what the online version was deployed with.</summary>
public static class AppVariableProjection
{
    /// <summary><paramref name="online"/> is null when it is not known what the online version has, and empty when nothing is online.</summary>
    public static List<AppVariableDto> Describe(IReadOnlyList<StoredAppVariable> stored, IReadOnlyList<StoredAppVariable> online, int environmentId)
    {
        var deployed = online?.Where(v => v.AppliesIn(environmentId)).ToList();

        return stored.Where(v => v.AppliesIn(environmentId)).OrderBy(v => v.Part, StringComparer.Ordinal).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.Id).Select(v => new AppVariableDto
        {
            Name = v.Name,
            Part = v.Part,
            Value = v.IsSensitive ? null : v.StoredValue,
            IsSensitive = v.IsSensitive,
            IsFromVariablesPage = !v.IsOwnedIn(environmentId),
            InUse = deployed == null ? null : IsInUse(v, deployed, environmentId)
        }).ToList();
    }

    /// <summary>The variables of an app in a snapshot, as <see cref="IAppVariableDataProvider.GetAsync"/> reads the stored ones.</summary>
    public static List<StoredAppVariable> Read(IEnumerable<VariableDto> snapshot, int variableSetId)
    {
        return snapshot.Where(v => v.VariableSetId == variableSetId).Select(v => (Row: v, Key: AppVariableNames.Parse(v.Name))).Where(v => v.Key.Variable != null)
            .Select(v => new StoredAppVariable(v.Row.Id, v.Key.Variable, v.Row.IsSensitive, v.Row.Value, v.Row.SortOrder, v.Row.Scopes.Select(s => (s.ScopeType, s.ScopeValue)).ToList()) { Part = v.Key.Part }).ToList();
    }

    // A publish and a save of the Variables page write a new row for what they change, so the same row is the same variable. The page writes all of them anew, also those nobody changed.
    private static bool? IsInUse(StoredAppVariable stored, List<StoredAppVariable> deployed, int environmentId)
    {
        if (deployed.Exists(v => v.Id == stored.Id)) return true;

        var alike = deployed.Where(v => v.IsNamed(stored.Name, stored.Part) && v.IsOwnedIn(environmentId) == stored.IsOwnedIn(environmentId)).ToList();

        if (alike.Count == 0) return false;
        if (stored.IsSensitive || alike.Exists(v => v.IsSensitive)) return null;

        return alike.Exists(v => v.Name == stored.Name && v.StoredValue == stored.StoredValue);
    }
}
