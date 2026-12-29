using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class StoreAppSourceCommandHandler(IAppVersionService versions) : ICommandHandler<StoreAppSourceCommand, StoreAppSourceResponse>
{
    public async Task<StoreAppSourceResponse> Handle(IReceiveContext<StoreAppSourceCommand> context, CancellationToken cancellationToken)
    {
        var data = await versions.StoreSourceAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new StoreAppSourceResponse { Data = data };
    }
}
