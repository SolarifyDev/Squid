using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class DeleteAppKeptFilesCommandHandler(IAppKeptFilesService keptFiles) : ICommandHandler<DeleteAppKeptFilesCommand, DeleteAppKeptFilesResponse>
{
    public async Task<DeleteAppKeptFilesResponse> Handle(IReceiveContext<DeleteAppKeptFilesCommand> context, CancellationToken cancellationToken)
    {
        await keptFiles.DeleteAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteAppKeptFilesResponse();
    }
}
