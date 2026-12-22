using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Commands.Assistant;

namespace Squid.Core.Handlers.CommandHandlers.Assistant;

public class TestAssistantModelConnectionCommandHandler(IAssistantModelSettingsService service) : ICommandHandler<TestAssistantModelConnectionCommand, TestAssistantModelConnectionResponse>
{
    public async Task<TestAssistantModelConnectionResponse> Handle(IReceiveContext<TestAssistantModelConnectionCommand> context, CancellationToken cancellationToken)
    {
        var result = await service.TestAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestAssistantModelConnectionResponse { Data = result };
    }
}
