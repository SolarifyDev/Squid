using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Commands.Deployments.Variable;

namespace Squid.Core.Services.Plans.Previewers.Variables;

public sealed class UpdateVariableSetPreviewer(IVariableScopeSpaceReferences scopeReferences, IRepository repository, IVariableScopeReach variableScopes) : VariableSetPreviewer<UpdateVariableSetCommand>(scopeReferences, repository, variableScopes)
{
    protected override Write WriteOf(UpdateVariableSetCommand command) => new(command.SpaceId, command.Variables ?? [], command.Id, command.Version);
}
