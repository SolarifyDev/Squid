using Squid.Core.Services.Apps.Sources;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class RemoveAppAccessTokenCommandHandler(IAppSourceService sources) : ICommandHandler<RemoveAppAccessTokenCommand, RemoveAppAccessTokenResponse>
{
    public async Task<RemoveAppAccessTokenResponse> Handle(IReceiveContext<RemoveAppAccessTokenCommand> context, CancellationToken cancellationToken)
    {
        await sources.RemoveAccessTokenAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new RemoveAppAccessTokenResponse();
    }
}
