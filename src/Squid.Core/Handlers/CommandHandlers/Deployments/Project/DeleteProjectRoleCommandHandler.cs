using Squid.Core.Services.Authorization;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Project;

public class DeleteProjectRoleCommandHandler(IProjectRoleService projectRoles) : ICommandHandler<DeleteProjectRoleCommand, DeleteProjectRoleResponse>
{
    public async Task<DeleteProjectRoleResponse> Handle(IReceiveContext<DeleteProjectRoleCommand> context, CancellationToken cancellationToken)
    {
        await projectRoles.DeleteAsync(context.Message.ProjectId, context.Message.ProjectRoleId, cancellationToken).ConfigureAwait(false);

        return new DeleteProjectRoleResponse();
    }
}
