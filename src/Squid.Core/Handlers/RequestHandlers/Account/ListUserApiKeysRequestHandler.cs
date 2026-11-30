using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Identity;
using Squid.Message.Requests.Account;

namespace Squid.Core.Handlers.RequestHandlers.Account;

public class ListUserApiKeysRequestHandler(IApiKeyManagementService apiKeys, ICurrentUser currentUser) : IRequestHandler<ListUserApiKeysRequest, ListUserApiKeysResponse>
{
    public async Task<ListUserApiKeysResponse> Handle(IReceiveContext<ListUserApiKeysRequest> context, CancellationToken cancellationToken)
    {
        var page = await apiKeys.ListForUserAsync(context.Message.TargetUserId(currentUser), context.Message, cancellationToken).ConfigureAwait(false);

        return new ListUserApiKeysResponse { Data = page };
    }
}
