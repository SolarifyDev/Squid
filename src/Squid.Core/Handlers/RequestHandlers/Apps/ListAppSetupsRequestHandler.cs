using Squid.Core.Services.Apps.Setups;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class ListAppSetupsRequestHandler(IAppSetupService setups) : IRequestHandler<ListAppSetupsRequest, ListAppSetupsResponse>
{
    public async Task<ListAppSetupsResponse> Handle(IReceiveContext<ListAppSetupsRequest> context, CancellationToken cancellationToken)
    {
        var data = await setups.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListAppSetupsResponse { Data = data };
    }
}
