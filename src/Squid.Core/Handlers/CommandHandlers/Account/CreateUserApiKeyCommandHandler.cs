using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;

namespace Squid.Core.Handlers.CommandHandlers.Account;

public class CreateUserApiKeyCommandHandler(IApiKeyManagementService apiKeys, ICurrentUser currentUser) : ICommandHandler<CreateUserApiKeyCommand, CreateUserApiKeyResponse>
{
    public async Task<CreateUserApiKeyResponse> Handle(IReceiveContext<CreateUserApiKeyCommand> context, CancellationToken cancellationToken)
    {
        var created = await apiKeys.CreateForUserAsync(currentUser.Id!.Value, context.Message.TargetUserId(currentUser), context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateUserApiKeyResponse { Data = created };
    }
}
