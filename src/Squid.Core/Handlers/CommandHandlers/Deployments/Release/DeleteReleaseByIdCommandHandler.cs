using Squid.Core.Services.Deployments.Release;
using Squid.Message.Commands.Deployments.Release;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Release;

public class DeleteReleaseByIdCommandHandler(IReleaseService releaseService) : ICommandHandler<DeleteReleaseByIdCommand, DeleteReleaseByIdResponse>
{
    public async Task<DeleteReleaseByIdResponse> Handle(IReceiveContext<DeleteReleaseByIdCommand> context, CancellationToken cancellationToken)
    {
        await releaseService.DeleteReleaseAsync(new DeleteReleaseCommand
        {
            SpaceId = context.Message.SpaceId,
            ReleaseId = context.Message.Id,
            DeleteDeployments = context.Message.DeleteDeployments,
            ExpectedDeploymentCount = context.Message.ExpectedDeploymentCount,
            ExpectedDeploymentVersion = context.Message.ExpectedDeploymentVersion
        }, cancellationToken).ConfigureAwait(false);

        return new DeleteReleaseByIdResponse();
    }
}
