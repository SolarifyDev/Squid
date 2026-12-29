using Squid.Core.Services.Publishing.Https;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class TurnOffServerHttpsCommandHandler(IServerHttpsService https) : ICommandHandler<TurnOffServerHttpsCommand, TurnOffServerHttpsResponse>
{
    public async Task<TurnOffServerHttpsResponse> Handle(IReceiveContext<TurnOffServerHttpsCommand> context, CancellationToken cancellationToken)
    {
        return new TurnOffServerHttpsResponse { Data = await https.TurnOffAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}
