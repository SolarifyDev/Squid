using Squid.Core.Services.Packages.BuiltIn;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class GetBuiltInRepositorySummaryRequestHandler(IBuiltInRepositorySummaryService service) : IRequestHandler<GetBuiltInRepositorySummaryRequest, GetBuiltInRepositorySummaryResponse>
{
    public async Task<GetBuiltInRepositorySummaryResponse> Handle(IReceiveContext<GetBuiltInRepositorySummaryRequest> context, CancellationToken cancellationToken)
    {
        var data = await service.GetAsync(context.Message.SpaceId.GetValueOrDefault(), cancellationToken).ConfigureAwait(false);

        return new GetBuiltInRepositorySummaryResponse { Data = data };
    }
}
