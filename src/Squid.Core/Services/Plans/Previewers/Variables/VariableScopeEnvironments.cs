using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.Plans.Previewers.Variables;

/// <summary>The environments variables are scoped to by id, read the way the scope matcher and the same-space check read a scope value.</summary>
public static class VariableScopeEnvironments
{
    public static IEnumerable<int> IdsOf(IEnumerable<VariableModel> variables) => IdsOf((variables ?? []).SelectMany(v => v.Scopes ?? []).Select(s => (s.ScopeType, s.ScopeValue)));

    public static IEnumerable<int> IdsOf(IEnumerable<(VariableScopeType Type, string Value)> scopes) => VariableScopeSpaceReferences.IdScopes(scopes).Where(s => s.Type == VariableScopeType.Environment).Select(s => s.Id);
}
