using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Variables;
using Squid.Message.Commands.Deployments.Variable;

namespace Squid.Core.Services.Plans.Previewers.Variables;

public sealed class CreateVariableSetPreviewer(IVariableScopeSpaceReferences scopeReferences, IRepository repository) : VariableSetPreviewer<CreateVariableSetCommand>(scopeReferences, repository)
{
    protected override Write WriteOf(CreateVariableSetCommand command) => new(command.SpaceId, command.Variables ?? [], 0, null);
}
