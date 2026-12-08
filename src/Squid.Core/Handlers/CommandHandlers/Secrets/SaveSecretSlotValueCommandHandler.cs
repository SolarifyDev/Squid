using Squid.Core.Services.Identity;
using Squid.Core.Services.Secrets;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Message.Commands.Secrets;

namespace Squid.Core.Handlers.CommandHandlers.Secrets;

public class SaveSecretSlotValueCommandHandler(ISecretSlotService slots, ICurrentUser currentUser) : ICommandHandler<SaveSecretSlotValueCommand, SaveSecretSlotValueResponse>
{
    public async Task<SaveSecretSlotValueResponse> Handle(IReceiveContext<SaveSecretSlotValueCommand> context, CancellationToken cancellationToken)
    {
        var command = context.Message;
        var slot = await slots.SaveValueAsync(command.SlotId, currentUser.Id ?? throw new SecretSlotNotFoundException(command.SlotId), command.Value, cancellationToken).ConfigureAwait(false);

        return new SaveSecretSlotValueResponse { Data = slot };
    }
}
