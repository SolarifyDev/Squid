using Squid.Core.Services.Apps;
using Squid.Message.Requests.Apps;

namespace Squid.Core.Handlers.RequestHandlers.Apps;

public class GetAppVariablesRequestHandler(IAppVariablesQueryService variables) : IRequestHandler<GetAppVariablesRequest, GetAppVariablesResponse>
{
    public async Task<GetAppVariablesResponse> Handle(IReceiveContext<GetAppVariablesRequest> context, CancellationToken cancellationToken)
    {
        var data = await variables.GetAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.ProjectId, cancellationToken).ConfigureAwait(false);

        return new GetAppVariablesResponse { Data = data };
    }
}
