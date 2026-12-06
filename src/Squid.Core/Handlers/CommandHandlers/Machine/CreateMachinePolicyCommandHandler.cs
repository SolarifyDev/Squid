using Squid.Core.Services.Machines;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class CreateMachinePolicyCommandHandler(IMachinePolicyService service) : ICommandHandler<CreateMachinePolicyCommand, CreateMachinePolicyResponse>
{
    public async Task<CreateMachinePolicyResponse> Handle(IReceiveContext<CreateMachinePolicyCommand> context, CancellationToken cancellationToken)
    {
        return await service.CreateAsync(context.Message, cancellationToken).ConfigureAwait(false);
    }
}
