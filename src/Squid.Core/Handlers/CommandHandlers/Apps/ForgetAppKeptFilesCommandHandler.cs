using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class ForgetAppKeptFilesCommandHandler(IAppKeptFilesService keptFiles) : ICommandHandler<ForgetAppKeptFilesCommand, ForgetAppKeptFilesResponse>
{
    public async Task<ForgetAppKeptFilesResponse> Handle(IReceiveContext<ForgetAppKeptFilesCommand> context, CancellationToken cancellationToken)
    {
        await keptFiles.ForgetAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ForgetAppKeptFilesResponse();
    }
}
