using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Commands.Assistant;

namespace Squid.Core.Handlers.CommandHandlers.Assistant;

public class CreateAssistantRunnerPairingCommandHandler(IAssistantRunnerService runners) : ICommandHandler<CreateAssistantRunnerPairingCommand, CreateAssistantRunnerPairingResponse>
{
    public async Task<CreateAssistantRunnerPairingResponse> Handle(IReceiveContext<CreateAssistantRunnerPairingCommand> context, CancellationToken cancellationToken)
    {
        var pairing = await runners.CreatePairingAsync(cancellationToken).ConfigureAwait(false);

        return new CreateAssistantRunnerPairingResponse { Data = pairing };
    }
}

public class DeleteAssistantRunnerCommandHandler(IAssistantRunnerService runners) : ICommandHandler<DeleteAssistantRunnerCommand, DeleteAssistantRunnerResponse>
{
    public async Task<DeleteAssistantRunnerResponse> Handle(IReceiveContext<DeleteAssistantRunnerCommand> context, CancellationToken cancellationToken)
    {
        await runners.RevokeAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteAssistantRunnerResponse();
    }
}
