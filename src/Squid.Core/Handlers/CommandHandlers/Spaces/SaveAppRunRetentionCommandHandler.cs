using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Spaces;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Handlers.CommandHandlers.Spaces;

public class SaveAppRunRetentionCommandHandler(IAppRunRetentionService retention) : ICommandHandler<SaveAppRunRetentionCommand, SaveAppRunRetentionResponse>
{
    public async Task<SaveAppRunRetentionResponse> Handle(IReceiveContext<SaveAppRunRetentionCommand> context, CancellationToken cancellationToken)
    {
        var chosen = new RunbookRunRetentionPolicy(context.Message.Mode.GetValueOrDefault(), context.Message.Quantity);
        var policy = await retention.SetAsync(context.Message.SpaceId, chosen, cancellationToken).ConfigureAwait(false);

        return new SaveAppRunRetentionResponse { Data = policy };
    }
}
