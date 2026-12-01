using Squid.Core.Services.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Process.Step;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Process.Step;

public class UpdateDeploymentStepOrderCommandHandler(IDeploymentStepService stepService) : ICommandHandler<UpdateDeploymentStepOrderCommand, UpdateDeploymentStepOrderResponse>
{
    public async Task<UpdateDeploymentStepOrderResponse> Handle(IReceiveContext<UpdateDeploymentStepOrderCommand> context, CancellationToken cancellationToken)
    {
        var @event = await stepService.UpdateDeploymentStepOrderAsync(context.Message, cancellationToken).ConfigureAwait(false);

        await context.PublishAsync(@event, cancellationToken).ConfigureAwait(false);

        return new UpdateDeploymentStepOrderResponse { Data = new UpdateDeploymentStepOrderResponseData { Steps = @event.Data } };
    }
}
