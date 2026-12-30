using Squid.Core.Services.Publishing.Advice;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Handlers.CommandHandlers.Publishing;

internal class AnswerPackageAdviceCommandHandler(IPackageAdviceRunner runner) : ICommandHandler<AnswerPackageAdviceCommand, AnswerPackageAdviceResponse>
{
    public async Task<AnswerPackageAdviceResponse> Handle(IReceiveContext<AnswerPackageAdviceCommand> context, CancellationToken cancellationToken)
    {
        await runner.AnswerAsync(context.Message.AdviceId, cancellationToken).ConfigureAwait(false);

        return new AnswerPackageAdviceResponse();
    }
}
