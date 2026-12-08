using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.BuiltInPackages;

namespace Squid.Core.Handlers.CommandHandlers.BuiltInPackages;

public class UploadPackageWithTicketCommandHandler(ITicketedPackageUploader uploader) : ICommandHandler<UploadPackageWithTicketCommand, UploadPackageWithTicketResponse>
{
    public async Task<UploadPackageWithTicketResponse> Handle(IReceiveContext<UploadPackageWithTicketCommand> context, CancellationToken cancellationToken)
    {
        var data = await uploader.UploadAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UploadPackageWithTicketResponse { Data = data };
    }
}
