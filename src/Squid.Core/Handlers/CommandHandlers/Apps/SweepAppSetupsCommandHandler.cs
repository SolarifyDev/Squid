using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class SweepAppSetupsCommandHandler(IAppSetupMaintenance setups) : ICommandHandler<SweepAppSetupsCommand, SweepAppSetupsResponse>
{
    public async Task<SweepAppSetupsResponse> Handle(IReceiveContext<SweepAppSetupsCommand> context, CancellationToken cancellationToken)
    {
        await setups.SweepAsync(cancellationToken).ConfigureAwait(false);

        return new SweepAppSetupsResponse();
    }
}
