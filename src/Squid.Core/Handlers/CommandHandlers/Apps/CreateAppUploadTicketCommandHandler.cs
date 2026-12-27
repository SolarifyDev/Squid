using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class CreateAppUploadTicketCommandHandler(IAppVersionService versions) : ICommandHandler<CreateAppUploadTicketCommand, CreateAppUploadTicketResponse>
{
    public async Task<CreateAppUploadTicketResponse> Handle(IReceiveContext<CreateAppUploadTicketCommand> context, CancellationToken cancellationToken)
    {
        var data = await versions.PrepareUploadAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateAppUploadTicketResponse { Data = data };
    }
}
