using Squid.Core.Services.Publishing.Advice;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Handlers.CommandHandlers.Publishing;

internal class CancelPackageAdviceCommandHandler(IPackageAdviceService advice) : ICommandHandler<CancelPackageAdviceCommand, CancelPackageAdviceResponse>
{
    public async Task<CancelPackageAdviceResponse> Handle(IReceiveContext<CancelPackageAdviceCommand> context, CancellationToken cancellationToken)
    {
        var data = await advice.CancelAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CancelPackageAdviceResponse { Data = data };
    }
}
