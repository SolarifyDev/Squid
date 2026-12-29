using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class StartDueAppDatabaseBackupsCommandHandler(IAppDatabaseService databases) : ICommandHandler<StartDueAppDatabaseBackupsCommand, StartDueAppDatabaseBackupsResponse>
{
    public async Task<StartDueAppDatabaseBackupsResponse> Handle(IReceiveContext<StartDueAppDatabaseBackupsCommand> context, CancellationToken cancellationToken)
    {
        await databases.StartDueBackupsAsync(cancellationToken).ConfigureAwait(false);

        return new StartDueAppDatabaseBackupsResponse();
    }
}
