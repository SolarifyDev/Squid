using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class GetBuiltInRepositoryRetentionRequestHandler(IBuiltInRetentionService service) : IRequestHandler<GetBuiltInRepositoryRetentionRequest, GetBuiltInRepositoryRetentionResponse>
{
    public async Task<GetBuiltInRepositoryRetentionResponse> Handle(IReceiveContext<GetBuiltInRepositoryRetentionRequest> context, CancellationToken cancellationToken)
    {
        var data = await service.GetAsync(context.Message.SpaceId.GetValueOrDefault(), cancellationToken).ConfigureAwait(false);

        return new GetBuiltInRepositoryRetentionResponse { Data = data };
    }
}
