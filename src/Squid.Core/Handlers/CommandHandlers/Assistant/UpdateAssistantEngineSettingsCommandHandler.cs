using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Commands.Assistant;

namespace Squid.Core.Handlers.CommandHandlers.Assistant;

public class UpdateAssistantEngineSettingsCommandHandler(IAssistantEngineSettingsService service) : ICommandHandler<UpdateAssistantEngineSettingsCommand, UpdateAssistantEngineSettingsResponse>
{
    public async Task<UpdateAssistantEngineSettingsResponse> Handle(IReceiveContext<UpdateAssistantEngineSettingsCommand> context, CancellationToken cancellationToken)
    {
        var settings = await service.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateAssistantEngineSettingsResponse { Data = settings };
    }
}
