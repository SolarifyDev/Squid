using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class WorkOnAppDatabaseCommandHandler(IAppDatabaseService databases) : ICommandHandler<WorkOnAppDatabaseCommand, WorkOnAppDatabaseResponse>
{
    public async Task<WorkOnAppDatabaseResponse> Handle(IReceiveContext<WorkOnAppDatabaseCommand> context, CancellationToken cancellationToken)
    {
        await databases.WorkAsync(context.Message.WorkId, cancellationToken).ConfigureAwait(false);

        return new WorkOnAppDatabaseResponse();
    }
}
