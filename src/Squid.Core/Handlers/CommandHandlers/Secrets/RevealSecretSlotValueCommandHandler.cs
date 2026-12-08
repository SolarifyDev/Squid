using Squid.Core.Services.Identity;
using Squid.Core.Services.Secrets;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Message.Commands.Secrets;

namespace Squid.Core.Handlers.CommandHandlers.Secrets;

public class RevealSecretSlotValueCommandHandler(ISecretSlotService slots, ICurrentUser currentUser) : ICommandHandler<RevealSecretSlotValueCommand, RevealSecretSlotValueResponse>
{
    public async Task<RevealSecretSlotValueResponse> Handle(IReceiveContext<RevealSecretSlotValueCommand> context, CancellationToken cancellationToken)
    {
        var command = context.Message;
        var revealed = await slots.RevealAsync(command.SlotId, currentUser.Id ?? throw new SecretSlotNotFoundException(command.SlotId), cancellationToken).ConfigureAwait(false);

        return new RevealSecretSlotValueResponse { Data = revealed };
    }
}
