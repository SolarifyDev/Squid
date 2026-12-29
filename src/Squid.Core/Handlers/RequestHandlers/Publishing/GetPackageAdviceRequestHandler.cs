using Squid.Core.Services.Publishing.Advice;
using Squid.Message.Requests.Publishing;

namespace Squid.Core.Handlers.RequestHandlers.Publishing;

internal class GetPackageAdviceRequestHandler(IPackageAdviceService advice) : IRequestHandler<GetPackageAdviceRequest, GetPackageAdviceResponse>
{
    public async Task<GetPackageAdviceResponse> Handle(IReceiveContext<GetPackageAdviceRequest> context, CancellationToken cancellationToken)
    {
        var data = await advice.GetAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetPackageAdviceResponse { Data = data };
    }
}
