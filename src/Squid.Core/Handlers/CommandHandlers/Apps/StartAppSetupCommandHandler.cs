using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class StartAppSetupCommandHandler(IAppSetupService setups) : ICommandHandler<StartAppSetupCommand, StartAppSetupResponse>
{
    public async Task<StartAppSetupResponse> Handle(IReceiveContext<StartAppSetupCommand> context, CancellationToken cancellationToken)
    {
        var data = await setups.StartAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new StartAppSetupResponse { Data = data };
    }
}
