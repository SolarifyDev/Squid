using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class CancelAppSetupCommandHandler(IAppSetupService setups) : ICommandHandler<CancelAppSetupCommand, CancelAppSetupResponse>
{
    public async Task<CancelAppSetupResponse> Handle(IReceiveContext<CancelAppSetupCommand> context, CancellationToken cancellationToken)
    {
        var data = await setups.CancelAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.SetupId, cancellationToken).ConfigureAwait(false);

        return new CancelAppSetupResponse { Data = data };
    }
}
