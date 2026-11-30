using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Requests.Account;

namespace Squid.Core.Handlers.RequestHandlers.Account;

public class ListApiKeysRequestHandler(IApiKeyManagementService apiKeys) : IRequestHandler<ListApiKeysRequest, ListApiKeysResponse>
{
    public async Task<ListApiKeysResponse> Handle(IReceiveContext<ListApiKeysRequest> context, CancellationToken cancellationToken)
    {
        var page = await apiKeys.ListAllAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListApiKeysResponse { Data = page };
    }
}
