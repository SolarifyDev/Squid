using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class DeleteAppDatabaseCommandHandler(IAppDatabaseService databases) : ICommandHandler<DeleteAppDatabaseCommand, DeleteAppDatabaseResponse>
{
    public async Task<DeleteAppDatabaseResponse> Handle(IReceiveContext<DeleteAppDatabaseCommand> context, CancellationToken cancellationToken)
    {
        var data = await databases.DeleteAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteAppDatabaseResponse { Data = data };
    }
}
