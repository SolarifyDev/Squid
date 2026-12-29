using Squid.Core.Services.Publishing.Https;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

public class GetServerHttpsRequestHandler(IServerHttpsService https) : IRequestHandler<GetServerHttpsRequest, GetServerHttpsResponse>
{
    public async Task<GetServerHttpsResponse> Handle(IReceiveContext<GetServerHttpsRequest> context, CancellationToken cancellationToken)
    {
        return new GetServerHttpsResponse { Data = await https.GetAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.MachineId, cancellationToken).ConfigureAwait(false) };
    }
}
