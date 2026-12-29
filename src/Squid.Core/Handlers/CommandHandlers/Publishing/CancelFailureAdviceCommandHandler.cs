using Squid.Core.Services.Publishing.Advice.Failures;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Handlers.CommandHandlers.Publishing;

internal class CancelFailureAdviceCommandHandler(IFailureAdviceService advice) : ICommandHandler<CancelFailureAdviceCommand, CancelFailureAdviceResponse>
{
    public async Task<CancelFailureAdviceResponse> Handle(IReceiveContext<CancelFailureAdviceCommand> context, CancellationToken cancellationToken)
    {
        var data = await advice.CancelAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CancelFailureAdviceResponse { Data = data };
    }
}
