using Squid.Core.Services.Machines;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class UpdateMachinePolicyCommandHandler(IMachinePolicyService service) : ICommandHandler<UpdateMachinePolicyCommand, UpdateMachinePolicyResponse>
{
    public async Task<UpdateMachinePolicyResponse> Handle(IReceiveContext<UpdateMachinePolicyCommand> context, CancellationToken cancellationToken)
    {
        return await service.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
