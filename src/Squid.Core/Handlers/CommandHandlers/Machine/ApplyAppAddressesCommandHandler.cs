using Squid.Core.Services.Publishing.Https;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class ApplyAppAddressesCommandHandler(IAppAddresses addresses) : ICommandHandler<ApplyAppAddressesCommand, ApplyAppAddressesResponse>
{
    public async Task<ApplyAppAddressesResponse> Handle(IReceiveContext<ApplyAppAddressesCommand> context, CancellationToken cancellationToken)
    {
        await addresses.ApplyDueAsync(context.Message.MachineId, cancellationToken).ConfigureAwait(false);

        return new ApplyAppAddressesResponse();
    }
}
