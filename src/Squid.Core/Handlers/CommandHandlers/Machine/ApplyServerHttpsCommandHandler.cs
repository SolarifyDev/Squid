using Squid.Core.Services.Publishing.Https;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class ApplyServerHttpsCommandHandler(IServerHttpsService https) : ICommandHandler<ApplyServerHttpsCommand, ApplyServerHttpsResponse>
{
    public async Task<ApplyServerHttpsResponse> Handle(IReceiveContext<ApplyServerHttpsCommand> context, CancellationToken cancellationToken)
    {
        await https.ApplyAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ApplyServerHttpsResponse();
    }
}
