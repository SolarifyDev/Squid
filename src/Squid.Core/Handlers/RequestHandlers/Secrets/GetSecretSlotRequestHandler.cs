using Squid.Core.Services.Identity;
using Squid.Core.Services.Secrets;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Message.Requests.Secrets;

namespace Squid.Core.Handlers.RequestHandlers.Secrets;

public class GetSecretSlotRequestHandler(ISecretSlotService slots, ICurrentUser currentUser) : IRequestHandler<GetSecretSlotRequest, GetSecretSlotResponse>
{
    public async Task<GetSecretSlotResponse> Handle(IReceiveContext<GetSecretSlotRequest> context, CancellationToken cancellationToken)
    {
        var slot = await slots.GetAsync(context.Message.SlotId, currentUser.Id ?? throw new SecretSlotNotFoundException(context.Message.SlotId), cancellationToken).ConfigureAwait(false);

        return new GetSecretSlotResponse { Data = slot };
    }
}
