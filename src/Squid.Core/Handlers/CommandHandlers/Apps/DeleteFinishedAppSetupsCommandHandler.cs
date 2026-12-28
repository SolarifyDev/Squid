using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class DeleteFinishedAppSetupsCommandHandler(IAppSetupMaintenance setups) : ICommandHandler<DeleteFinishedAppSetupsCommand, DeleteFinishedAppSetupsResponse>
{
    public async Task<DeleteFinishedAppSetupsResponse> Handle(IReceiveContext<DeleteFinishedAppSetupsCommand> context, CancellationToken cancellationToken)
    {
        await setups.DeleteFinishedAsync(cancellationToken).ConfigureAwait(false);

        return new DeleteFinishedAppSetupsResponse();
    }
}
