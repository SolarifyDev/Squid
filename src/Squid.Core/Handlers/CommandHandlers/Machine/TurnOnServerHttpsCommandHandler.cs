using Squid.Core.Services.Publishing.Https;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class TurnOnServerHttpsCommandHandler(IServerHttpsService https) : ICommandHandler<TurnOnServerHttpsCommand, TurnOnServerHttpsResponse>
{
    public async Task<TurnOnServerHttpsResponse> Handle(IReceiveContext<TurnOnServerHttpsCommand> context, CancellationToken cancellationToken)
    {
        return new TurnOnServerHttpsResponse { Data = await https.TurnOnAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}
