using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Handlers.RequestHandlers.BuiltInPackages;

public class PreviewBuiltInRepositoryRetentionRequestHandler(IBuiltInRetentionService service) : IRequestHandler<PreviewBuiltInRepositoryRetentionRequest, PreviewBuiltInRepositoryRetentionResponse>
{
    public async Task<PreviewBuiltInRepositoryRetentionResponse> Handle(IReceiveContext<PreviewBuiltInRepositoryRetentionRequest> context, CancellationToken cancellationToken)
    {
        var data = await service.PreviewAsync(context.Message.SpaceId.GetValueOrDefault(), context.Message.Days, cancellationToken).ConfigureAwait(false);

        return new PreviewBuiltInRepositoryRetentionResponse { Data = data };
    }
}
