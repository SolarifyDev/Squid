using Squid.Core.Services.Authorization;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Project;

public class UpdateProjectRoleCommandHandler(IProjectRoleService projectRoles) : ICommandHandler<UpdateProjectRoleCommand, UpdateProjectRoleResponse>
{
    public async Task<UpdateProjectRoleResponse> Handle(IReceiveContext<UpdateProjectRoleCommand> context, CancellationToken cancellationToken)
    {
        var role = await projectRoles.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateProjectRoleResponse { Data = role };
    }
}
