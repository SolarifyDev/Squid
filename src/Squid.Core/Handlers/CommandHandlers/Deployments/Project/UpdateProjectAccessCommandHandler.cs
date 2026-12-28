using Squid.Core.Services.Authorization;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Project;

public class UpdateProjectAccessCommandHandler(IProjectAccessService projectAccess) : ICommandHandler<UpdateProjectAccessCommand, UpdateProjectAccessResponse>
{
    public async Task<UpdateProjectAccessResponse> Handle(IReceiveContext<UpdateProjectAccessCommand> context, CancellationToken cancellationToken)
    {
        var access = await projectAccess.SetAsync(context.Message.ProjectId, context.Message.Access!.Value, cancellationToken).ConfigureAwait(false);

        return new UpdateProjectAccessResponse { Data = access };
    }
}
