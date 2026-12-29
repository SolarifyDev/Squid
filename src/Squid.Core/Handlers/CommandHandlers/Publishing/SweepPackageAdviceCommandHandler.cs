using Squid.Core.Services.Publishing.Advice;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Handlers.CommandHandlers.Publishing;

internal class SweepPackageAdviceCommandHandler(IPackageAdviceQueue queue) : ICommandHandler<SweepPackageAdviceCommand, SweepPackageAdviceResponse>
{
    public async Task<SweepPackageAdviceResponse> Handle(IReceiveContext<SweepPackageAdviceCommand> context, CancellationToken cancellationToken)
    {
        await queue.SweepAsync(cancellationToken).ConfigureAwait(false);

        return new SweepPackageAdviceResponse();
    }
}
