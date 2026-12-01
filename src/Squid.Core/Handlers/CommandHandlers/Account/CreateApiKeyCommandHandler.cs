using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;

namespace Squid.Core.Handlers.CommandHandlers.Account;

public class CreateApiKeyCommandHandler(IApiKeyManagementService apiKeys, ICurrentUser currentUser) : ICommandHandler<CreateApiKeyCommand, CreateApiKeyResponse>
{
    public async Task<CreateApiKeyResponse> Handle(IReceiveContext<CreateApiKeyCommand> context, CancellationToken cancellationToken)
    {
        var result = await apiKeys.CreateForCallerAsync(currentUser.Id!.Value, context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateApiKeyResponse { Data = result };
    }
}
