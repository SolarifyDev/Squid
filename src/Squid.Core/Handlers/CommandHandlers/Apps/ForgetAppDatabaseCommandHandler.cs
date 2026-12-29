using Squid.Core.Services.Publishing.Databases;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class ForgetAppDatabaseCommandHandler(IAppDatabaseService databases) : ICommandHandler<ForgetAppDatabaseCommand, ForgetAppDatabaseResponse>
{
    public async Task<ForgetAppDatabaseResponse> Handle(IReceiveContext<ForgetAppDatabaseCommand> context, CancellationToken cancellationToken)
    {
        await databases.ForgetAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ForgetAppDatabaseResponse();
    }
}
