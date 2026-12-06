using Squid.Core.Services.Secrets;
using Squid.Message.Commands.Secrets;

namespace Squid.Core.Handlers.CommandHandlers.Secrets;

public class PurgeSecretSlotsCommandHandler(ISecretSlotService slots) : ICommandHandler<PurgeSecretSlotsCommand, PurgeSecretSlotsResponse>
{
    public async Task<PurgeSecretSlotsResponse> Handle(IReceiveContext<PurgeSecretSlotsCommand> context, CancellationToken cancellationToken)
    {
        var purged = await slots.PurgeAsync(cancellationToken).ConfigureAwait(false);

        return new PurgeSecretSlotsResponse { Data = new PurgeSecretSlotsResponseData { Purged = purged } };
    }
}
