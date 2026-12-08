using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Commands.Deployments.Variable;

namespace Squid.Core.Services.Plans.Previewers.Variables;

/// <summary>A delete posts no variables: it touches the environments the set's stored variables are scoped to.</summary>
public sealed class DeleteVariableSetPreviewer(IVariableScopeSpaceReferences scopeReferences, IRepository repository, IVariableScopeReach variableScopes) : VariableSetPreviewer<DeleteVariableSetCommand>(scopeReferences, repository, variableScopes)
{
    protected override Write WriteOf(DeleteVariableSetCommand command) => new(command.SpaceId ?? 0, [], command.Id, null);
}
