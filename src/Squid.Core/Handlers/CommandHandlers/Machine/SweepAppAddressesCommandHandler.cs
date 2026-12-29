using Squid.Core.Services.Publishing.Https;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class SweepAppAddressesCommandHandler(IAppAddresses addresses) : ICommandHandler<SweepAppAddressesCommand, SweepAppAddressesResponse>
{
    public async Task<SweepAppAddressesResponse> Handle(IReceiveContext<SweepAppAddressesCommand> context, CancellationToken cancellationToken)
    {
        await addresses.SweepAsync(cancellationToken).ConfigureAwait(false);

        return new SweepAppAddressesResponse();
    }
}
