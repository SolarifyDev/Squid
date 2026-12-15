using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Commands.Assistant;

namespace Squid.Core.Handlers.CommandHandlers.Assistant;

public class UpdateAssistantModelSettingsCommandHandler(IAssistantModelSettingsService service) : ICommandHandler<UpdateAssistantModelSettingsCommand, UpdateAssistantModelSettingsResponse>
{
    public async Task<UpdateAssistantModelSettingsResponse> Handle(IReceiveContext<UpdateAssistantModelSettingsCommand> context, CancellationToken cancellationToken)
    {
        var settings = await service.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateAssistantModelSettingsResponse { Data = settings };
    }
}
