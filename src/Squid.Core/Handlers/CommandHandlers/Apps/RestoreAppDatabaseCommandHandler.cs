using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class RestoreAppDatabaseCommandHandler(IAppDatabaseService databases) : ICommandHandler<RestoreAppDatabaseCommand, RestoreAppDatabaseResponse>
{
    public async Task<RestoreAppDatabaseResponse> Handle(IReceiveContext<RestoreAppDatabaseCommand> context, CancellationToken cancellationToken)
    {
        var data = await databases.RestoreAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new RestoreAppDatabaseResponse { Data = data };
    }
}
