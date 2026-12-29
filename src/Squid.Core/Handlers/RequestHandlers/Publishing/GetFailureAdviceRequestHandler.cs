using Squid.Core.Services.Publishing.Advice.Failures;
using Squid.Message.Requests.Publishing;

namespace Squid.Core.Handlers.RequestHandlers.Publishing;

internal class GetFailureAdviceRequestHandler(IFailureAdviceService advice) : IRequestHandler<GetFailureAdviceRequest, GetFailureAdviceResponse>
{
    public async Task<GetFailureAdviceResponse> Handle(IReceiveContext<GetFailureAdviceRequest> context, CancellationToken cancellationToken)
    {
        var data = await advice.GetAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetFailureAdviceResponse { Data = data };
    }
}
