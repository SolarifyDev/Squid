using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class UploadAppVersionWithTicketCommandHandler(IAppVersionService versions) : ICommandHandler<UploadAppVersionWithTicketCommand, UploadAppVersionWithTicketResponse>
{
    public async Task<UploadAppVersionWithTicketResponse> Handle(IReceiveContext<UploadAppVersionWithTicketCommand> context, CancellationToken cancellationToken)
    {
        var data = await versions.UploadWithTicketAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UploadAppVersionWithTicketResponse { Data = data };
    }
}
