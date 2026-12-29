using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class BackUpAppDatabaseCommandHandler(IAppDatabaseService databases) : ICommandHandler<BackUpAppDatabaseCommand, BackUpAppDatabaseResponse>
{
    public async Task<BackUpAppDatabaseResponse> Handle(IReceiveContext<BackUpAppDatabaseCommand> context, CancellationToken cancellationToken)
    {
        var data = await databases.BackUpAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new BackUpAppDatabaseResponse { Data = data };
    }
}
