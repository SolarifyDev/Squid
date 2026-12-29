using Squid.Core.Services.Publishing.Advice.Failures;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Handlers.CommandHandlers.Publishing;

internal class RequestFailureAdviceCommandHandler(IFailureAdviceService advice) : ICommandHandler<RequestFailureAdviceCommand, RequestFailureAdviceResponse>
{
    public async Task<RequestFailureAdviceResponse> Handle(IReceiveContext<RequestFailureAdviceCommand> context, CancellationToken cancellationToken)
    {
        var data = await advice.RequestAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new RequestFailureAdviceResponse { Data = data };
    }
}
