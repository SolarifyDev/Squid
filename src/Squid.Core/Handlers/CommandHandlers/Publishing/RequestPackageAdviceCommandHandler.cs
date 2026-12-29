using Squid.Core.Services.Publishing.Advice;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Handlers.CommandHandlers.Publishing;

internal class RequestPackageAdviceCommandHandler(IPackageAdviceService advice) : ICommandHandler<RequestPackageAdviceCommand, RequestPackageAdviceResponse>
{
    public async Task<RequestPackageAdviceResponse> Handle(IReceiveContext<RequestPackageAdviceCommand> context, CancellationToken cancellationToken)
    {
        var data = await advice.RequestAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new RequestPackageAdviceResponse { Data = data };
    }
}
