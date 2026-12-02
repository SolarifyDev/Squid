using Squid.Core.Services.Account;
using Squid.Message.Requests.Account;

namespace Squid.Core.Handlers.RequestHandlers.Account;

public class ListUsersRequestHandler(IAccountService accountService) : IRequestHandler<ListUsersRequest, ListUsersResponse>
{
    public async Task<ListUsersResponse> Handle(IReceiveContext<ListUsersRequest> context, CancellationToken cancellationToken)
    {
        var page = await accountService.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListUsersResponse { Data = page };
    }
}
