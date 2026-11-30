using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;

namespace Squid.Core.Handlers.CommandHandlers.Account;

public class DeleteUserApiKeyCommandHandler(IApiKeyManagementService apiKeys, ICurrentUser currentUser) : ICommandHandler<DeleteUserApiKeyCommand, DeleteUserApiKeyResponse>
{
    public async Task<DeleteUserApiKeyResponse> Handle(IReceiveContext<DeleteUserApiKeyCommand> context, CancellationToken cancellationToken)
    {
        await apiKeys.RevokeForUserAsync(context.Message.TargetUserId(currentUser), context.Message.Id, cancellationToken).ConfigureAwait(false);

        return new DeleteUserApiKeyResponse();
    }
}
