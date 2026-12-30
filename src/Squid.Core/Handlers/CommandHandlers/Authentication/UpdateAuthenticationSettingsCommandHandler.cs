using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Authentication;

namespace Squid.Core.Handlers.CommandHandlers.Authentication;

public class UpdateAuthenticationSettingsCommandHandler(
    IAuthenticationSettingsService service,
    ICurrentUser currentUser) : ICommandHandler<UpdateAuthenticationSettingsCommand, UpdateAuthenticationSettingsResponse>
{
    public async Task<UpdateAuthenticationSettingsResponse> Handle(IReceiveContext<UpdateAuthenticationSettingsCommand> context, CancellationToken cancellationToken)
    {
        var callerUserId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(UpdateAuthenticationSettingsCommand));

        var settings = await service.UpdateAsync(callerUserId, context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateAuthenticationSettingsResponse { Data = settings };
    }
}
